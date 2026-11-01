using System.Text;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services.Harness;

/// <summary>Reads one complete local session for compaction; original history is never changed.</summary>
public static class HarnessConversationHistory
{
    public const int PageSize = 50;
    public const int MaximumTurns = 10_000;
    public const int MaximumUtf8Bytes = 2 * 1024 * 1024;

    public static Task<IReadOnlyList<AiConversationTurn>> ReadEligibleAsync(IChatHistoryStore store,
        string nativeSessionId, QueryScope currentScope, CancellationToken token = default,
        IReadOnlySet<string>? selectedAttachmentIds = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(currentScope);
        if (string.IsNullOrWhiteSpace(nativeSessionId) || nativeSessionId.Length > 160 || nativeSessionId.Any(char.IsControl))
            throw new ArgumentException("A bounded history session identity is required.", nameof(nativeSessionId));
        var attachments = new HashSet<string>(selectedAttachmentIds ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
        return Task.Run<IReadOnlyList<AiConversationTurn>>(() => ReadAll(store, nativeSessionId, currentScope, attachments, token), token);
    }

    private static IReadOnlyList<AiConversationTurn> ReadAll(IChatHistoryStore store, string sessionId,
        QueryScope currentScope, IReadOnlySet<string> selectedAttachmentIds, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var account = store.AccountId;
            if (string.IsNullOrWhiteSpace(account)) throw InvalidHistory();
            var pages = new List<IReadOnlyList<AiConversationTurn>>();
            var seenTurns = new HashSet<string>(StringComparer.Ordinal);
            var seenCursors = new HashSet<long>();
            long? cursor = null;
            var scannedTurns = 0;
            var scannedBytes = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                RequireSameAccount(store, account);
                var page = store.ReadTurns(sessionId, cursor, PageSize);
                token.ThrowIfCancellationRequested();
                RequireSameAccount(store, account);
                if (page is null || page.Turns is null || page.Turns.Count > PageSize ||
                    (page.Turns.Count == 0 && page.OlderSequence.HasValue)) throw InvalidHistory();
                var eligible = new List<AiConversationTurn>();
                foreach (var turn in page.Turns)
                {
                    token.ThrowIfCancellationRequested();
                    if (++scannedTurns > MaximumTurns) throw HistoryLimit();
                    if (turn is null || string.IsNullOrWhiteSpace(turn.TurnId) || turn.TurnId.Length > 160 ||
                        turn.TurnId.Any(char.IsControl) || !seenTurns.Add(turn.TurnId) ||
                        turn.Question is null || turn.Answer is null) throw InvalidHistory();
                    var remaining = MaximumUtf8Bytes - scannedBytes;
                    // Every UTF-16 code unit contributes at least one UTF-8 byte. Reject a
                    // clearly oversized string before walking/encoding its complete content.
                    if (turn.Question.Length > remaining || turn.Answer.Length > remaining) throw HistoryLimit();
                    var bytes = (long)Encoding.UTF8.GetByteCount(turn.Question) + Encoding.UTF8.GetByteCount(turn.Answer);
                    if (bytes > remaining) throw HistoryLimit();
                    scannedBytes += (int)bytes;
                    if (turn.Status != ChatHistoryTurnStatus.Completed || turn.Scope is not { } saved ||
                        !string.Equals(saved.AccountId, account, StringComparison.Ordinal) ||
                        !saved.ToQueryScope().IsCoverageSubsetOf(currentScope)) continue;
                    if (!AttachmentsRemainSelected(turn, selectedAttachmentIds, token)) continue;
                    if (string.IsNullOrWhiteSpace(turn.Question) || string.IsNullOrWhiteSpace(turn.Answer) ||
                        turn.Question.Contains('\0') || turn.Answer.Contains('\0')) throw InvalidHistory();
                    eligible.Add(new(turn.Question, turn.Answer));
                }
                pages.Add(eligible);
                token.ThrowIfCancellationRequested();
                RequireSameAccount(store, account);
                if (page.OlderSequence is not { } next) break;
                if (next <= 0 || (cursor.HasValue && next >= cursor.Value) || !seenCursors.Add(next)) throw InvalidHistory();
                if (scannedTurns == MaximumTurns) throw HistoryLimit();
                cursor = next;
            }
            token.ThrowIfCancellationRequested();
            // EncryptedMessageArchive returns each page oldest-to-newest, while
            // requesting successively older pages. Reverse pages, not the turns in a page.
            pages.Reverse();
            return pages.SelectMany(page => page).ToArray();
        }
        catch (OperationCanceledException) { throw; }
        catch (HistoryReadFailure failure) { throw new LocalAiException(failure.Code, failure.Message); }
        catch (Exception) { throw new LocalAiException("harness_history_unavailable", "完整对话历史未能读取；没有截取部分历史用于压缩，请稍后重试。"); }
    }

    private static void RequireSameAccount(IChatHistoryStore store, string expected)
    {
        if (!string.Equals(store.AccountId, expected, StringComparison.Ordinal)) throw InvalidHistory();
    }
    private static bool AttachmentsRemainSelected(ChatHistoryTurn turn, IReadOnlySet<string> selected, CancellationToken token)
    {
        const string prefix = "attachment_";
        if (turn.Sources is null) throw InvalidHistory();
        foreach (var source in turn.Sources)
        {
            token.ThrowIfCancellationRequested();
            if (source?.MessageId is not { } id) throw InvalidHistory();
            if (!id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var tail = id.AsSpan(prefix.Length);
            if (tail.Length < 66 || tail[64] != '_' ||
                !IsHexIdentity(tail[..64]) ||
                !int.TryParse(tail[65..], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var unit) || unit < 1 ||
                !selected.Contains(tail[..64].ToString())) return false;
        }
        return true;
    }
    private static bool IsHexIdentity(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
            if (!char.IsAsciiHexDigit(character)) return false;
        return true;
    }
    private static HistoryReadFailure InvalidHistory() => new("harness_history_invalid",
        "对话历史的身份或翻页位置校验未通过；没有截取部分历史用于压缩，请重试。");
    private static HistoryReadFailure HistoryLimit() => new("harness_history_limit",
        "完整对话历史超过 10000 轮或 2 MiB 读取上限；没有静默截断，本次未执行压缩。请新建对话后继续。");
    private sealed class HistoryReadFailure(string code, string message) : Exception(message)
    { public string Code { get; } = code; }
}
