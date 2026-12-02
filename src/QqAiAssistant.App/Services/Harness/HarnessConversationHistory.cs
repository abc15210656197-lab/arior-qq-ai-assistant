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
        IReadOnlySet<string>? selectedAttachmentIds = null, bool qqImages = false, bool qqFiles = false,
        IReadOnlySet<string>? mediaGroupIds = null, IReadOnlySet<string>? carriedAcademicTurnIds = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(currentScope);
        if (string.IsNullOrWhiteSpace(nativeSessionId) || nativeSessionId.Length > 160 || nativeSessionId.Any(char.IsControl))
            throw new ArgumentException("A bounded history session identity is required.", nameof(nativeSessionId));
        var attachments = new HashSet<string>(selectedAttachmentIds ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
        return Task.Run<IReadOnlyList<AiConversationTurn>>(() =>
            ReadAll(store, nativeSessionId, currentScope, attachments, qqImages, qqFiles, token, mediaGroupIds,
                carriedAcademicTurnIds), token);
    }

    private static IReadOnlyList<AiConversationTurn> ReadAll(IChatHistoryStore store, string sessionId,
        QueryScope currentScope, IReadOnlySet<string> selectedAttachmentIds, bool qqImages, bool qqFiles, CancellationToken token,
        IReadOnlySet<string>? mediaGroupIds = null, IReadOnlySet<string>? carriedAcademicTurnIds = null)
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
                    if (turn.Status != ChatHistoryTurnStatus.Completed) continue;
                    if (turn.Sources is null) throw InvalidHistory();
                    var academicOnly = turn.IsAcademicChatContext && turn.Scope is null &&
                        turn.PublicWebSources is null && turn.Sources.Length == 0;
                    // With the advanced option to drop recording conversations after the chat range changes, only the
                    // ones the view still carries go along.
                    if (academicOnly && carriedAcademicTurnIds is not null && !carriedAcademicTurnIds.Contains(turn.TurnId)) continue;
                    var saved = academicOnly ? turn.ContextScope : turn.Scope;
                    if (saved is null || !string.Equals(saved.AccountId, account, StringComparison.Ordinal) ||
                        !saved.ToQueryScope().IsCoverageSubsetOf(currentScope) || !SourcesRemainInScope(turn.Sources, currentScope) ||
                        !MediaRemainsSelected(turn.MediaScope, turn.Sources, turn.EvidenceNotice, selectedAttachmentIds,
                            qqImages, qqFiles, token, mediaGroupIds)) continue;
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

    internal static bool SourcesRemainInScope(IReadOnlyList<AiEvidence>? sources, QueryScope scope)
    {
        foreach (var source in sources ?? [])
        {
            // A manual card mention is authorized for its own turn. Its bundled text has no per-card scope here.
            if (source is null || source.MessageId == "mentioned-items" ||
                source.Metadata?.GroupId is { } groupId && !scope.ConversationIds.Contains(groupId)) return false;
        }
        return true;
    }
    internal static bool MediaRemainsSelected(ChatHistoryMediaScope? previous, IReadOnlyList<AiEvidence>? sources,
        string evidenceNotice, IReadOnlySet<string> selected, bool qqImages, bool qqFiles, CancellationToken token = default,
        IReadOnlySet<string>? mediaGroupIds = null)
    {
        if (previous is { } captured &&
            (captured.AttachmentIds is null || captured.AttachmentIds.Any(id => !selected.Contains(id)) ||
                captured.QqImages && !qqImages || captured.QqFiles && !qqFiles ||
                // An answer that used a conversation's images or files stays out once that paperclip is off.
                captured.MediaGroupIds is { Length: > 0 } groups && (mediaGroupIds is null || groups.Any(id => !mediaGroupIds.Contains(id)))))
            return false;
        // A notice that counts supplemental material cannot identify the uncited items.
        // Keep the turn local when its media selection was not saved, including older notice formats.
        if (previous is null && (evidenceNotice.Contains("个用户附件文字单元", StringComparison.Ordinal) ||
            evidenceNotice.Contains("个本次选定的用户附件文字单元", StringComparison.Ordinal) ||
            evidenceNotice.Contains("个附加材料单元", StringComparison.Ordinal) ||
            !qqImages && evidenceNotice.Contains("QQ 图片：已向模型发送 ", StringComparison.Ordinal) ||
            // Older builds wrote "QQ 文件：目录"; newer notices say "文件材料：目录".
            !qqFiles && (evidenceNotice.Contains("文件材料：目录", StringComparison.Ordinal) ||
                evidenceNotice.Contains("QQ 文件：目录", StringComparison.Ordinal) ||
                evidenceNotice.Contains("PDF 视觉页：已向模型发送 ", StringComparison.Ordinal))))
            return false;
        const string prefix = "attachment_";
        foreach (var source in sources ?? [])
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
