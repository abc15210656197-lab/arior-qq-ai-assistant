using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public enum ChatHistoryTurnStatus { Pending, Completed, Interrupted }

public sealed record ChatHistoryScope(string AccountId, string[] ConversationIds,
    DateTimeOffset StartUtcInclusive, DateTimeOffset EndUtcExclusive, bool AllowContext)
{
    public QueryScope ToQueryScope() => new(ConversationIds, StartUtcInclusive, EndUtcExclusive, AllowContext);
    public static ChatHistoryScope Capture(string accountId, QueryScope scope) => new(accountId,
        scope.ConversationIds.Order(StringComparer.Ordinal).ToArray(), scope.StartUtcInclusive, scope.EndUtcExclusive, scope.AllowContext);
}

public sealed record ChatHistorySession(string SessionId, string Title, DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc, long TurnCount)
{
    public string Summary => $"{UpdatedAtUtc.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm} · {TurnCount} 条问答";
}

public sealed record ChatHistoryTurn(string TurnId, string Question, string Answer, string Citations,
    string EvidenceNotice, string ModelLabel, AiEvidence[] Sources, ChatHistoryScope? Scope,
    DateTimeOffset StartedAtUtc, DateTimeOffset? CompletedAtUtc, long ElapsedTicks, AiTokenUsage? TokenUsage,
    int ModelRequests, int UsageReportedRequests, ChatHistoryTurnStatus Status);
public sealed record ChatHistoryPage(IReadOnlyList<ChatHistoryTurn> Turns, long? OlderSequence);

public interface IChatHistoryStore
{
    string AccountId { get; }
    IReadOnlyList<ChatHistorySession> ListSessions(int offset = 0, int count = 50);
    ChatHistoryPage ReadTurns(string sessionId, long? beforeSequence = null, int count = 50);
    void SaveTurn(ChatHistorySession session, ChatHistoryTurn turn);
}

/// <summary>Only an adapter: all durable Q/A bytes are written through the existing SQLCipher write gate.</summary>
public sealed class EncryptedArchiveChatHistoryStore(EncryptedMessageArchive archive) : IChatHistoryStore
{
    private readonly EncryptedMessageArchive _archive = archive ?? throw new ArgumentNullException(nameof(archive));
    private string? _accountId;
    // A bound archive never switches accounts, so the first bound value is final. Caching it keeps
    // UI-thread reads (selection estimate, follow-up context) off the archive lock a backfill holds.
    public string AccountId => _accountId ??= _archive.BoundAccountId ??
        throw new InvalidOperationException("Chat history requires an account-bound archive.");
    public IReadOnlyList<ChatHistorySession> ListSessions(int offset = 0, int count = 50) =>
        _archive.ListChatHistorySessions(AccountId, offset, count).Select(item => new ChatHistorySession(item.SessionId,
            item.Title, item.CreatedAtUtc, item.UpdatedAtUtc, item.TurnCount)).ToArray();
    public ChatHistoryPage ReadTurns(string sessionId, long? beforeSequence = null, int count = 50)
    {
        var page = _archive.ReadChatHistoryTurns(AccountId, sessionId, beforeSequence, count);
        return new(page.Turns.Select(item =>
        {
            var turn = ChatHistoryCodec.Decode(item.Payload, AccountId);
            if (turn.TurnId != item.TurnId) throw new InvalidDataException("Chat turn identity mismatch.");
            return turn;
        }).ToArray(), page.OlderSequence);
    }
    public void SaveTurn(ChatHistorySession session, ChatHistoryTurn turn)
    {
        var payload = ChatHistoryCodec.Encode(turn, AccountId);
        _archive.SaveChatHistoryTurn(AccountId, session.SessionId, session.Title, session.CreatedAtUtc,
            session.UpdatedAtUtc, turn.TurnId, payload);
    }
}

internal static class ChatHistoryCodec
{
    private sealed record Envelope(int SchemaVersion, ChatHistoryTurn Turn);
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };
    internal static string Encode(ChatHistoryTurn turn, string accountId)
    {
        Validate(turn, accountId);
        // Keep the complete attachment text once in the encrypted chunk cache, not once per chat turn.
        var attachmentExcerptBytes = 512 * 1024;
        turn = turn with { Sources = turn.Sources.Select(source =>
        {
            if (!source.MessageId.StartsWith("attachment_", StringComparison.Ordinal)) return source;
            var length = Math.Min(2000, source.Text.Length);
            while (length > 0 && Encoding.UTF8.GetByteCount(source.Text.AsSpan(0, length)) > attachmentExcerptBytes) length /= 2;
            if (length > 0 && length < source.Text.Length && char.IsHighSurrogate(source.Text[length - 1])) length--;
            attachmentExcerptBytes -= Encoding.UTF8.GetByteCount(source.Text.AsSpan(0, length));
            return length == source.Text.Length ? source : source with
            { Text = source.Text[..length] + "\n[历史引用摘录；完整解析正文保存在本机附件缓存。]" };
        }).ToArray() };
        var json = JsonSerializer.Serialize(new Envelope(1, turn), Options);
        if (Encoding.UTF8.GetByteCount(json) > EncryptedMessageArchive.MaximumChatTurnBytes)
            throw new InvalidDataException("Chat history turn exceeds its storage budget.");
        return json;
    }
    internal static ChatHistoryTurn Decode(string json, string accountId)
    {
        if (Encoding.UTF8.GetByteCount(json) > EncryptedMessageArchive.MaximumChatTurnBytes)
            throw new InvalidDataException("Chat history turn exceeds its read budget.");
        var envelope = JsonSerializer.Deserialize<Envelope>(json, Options) ?? throw new InvalidDataException();
        if (envelope.SchemaVersion != 1 || envelope.Turn is null) throw new InvalidDataException("Unsupported chat history version.");
        var turn = envelope.Turn;
        Validate(turn, accountId);
        return turn;
    }
    private static void Validate(ChatHistoryTurn turn, string accountId)
    {
        if (!Guid.TryParseExact(turn.TurnId, "N", out _) || !Enum.IsDefined(turn.Status) ||
            string.IsNullOrWhiteSpace(turn.Question) || turn.Question.Length > 2000 || turn.Question.Contains('\0') ||
            turn.Answer is null || turn.Citations is null || turn.EvidenceNotice is null || turn.ModelLabel is null ||
            turn.ModelLabel.Length > 256 || turn.Sources is null || turn.Sources.Length > 20_000 ||
            turn.StartedAtUtc == default || turn.ElapsedTicks < 0 || turn.ElapsedTicks > TimeSpan.FromDays(7).Ticks ||
            turn.ModelRequests < 0 || turn.UsageReportedRequests < 0 || turn.UsageReportedRequests > turn.ModelRequests ||
            (turn.Status == ChatHistoryTurnStatus.Completed && (turn.CompletedAtUtc is null || string.IsNullOrWhiteSpace(turn.Answer))) ||
            (turn.CompletedAtUtc is { } completed && completed < turn.StartedAtUtc)) throw new InvalidDataException("Invalid chat history turn.");
        if (turn.TokenUsage is { } usage && (usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.TotalTokens < 0 ||
            usage.InputTokens > long.MaxValue - usage.OutputTokens || usage.InputTokens + usage.OutputTokens != usage.TotalTokens ||
            usage.CachedInputTokens is < 0 || usage.CachedInputTokens > usage.InputTokens ||
            usage.CachedInputReportedRequests < 0 || usage.CachedInputReportedRequests > turn.UsageReportedRequests ||
            (usage.CachedInputTokens.HasValue != (usage.CachedInputReportedRequests > 0))))
            throw new InvalidDataException("Invalid chat history token usage.");
        if (turn.Scope is { } scope)
        {
            if (scope.AccountId != accountId) throw new InvalidDataException("Chat history belongs to another account.");
            _ = scope.ToQueryScope();
        }
        if (turn.Sources.Any(source => source is null || source.MessageId is null || source.Text is null))
            throw new InvalidDataException("Invalid chat history sources.");
    }
}
