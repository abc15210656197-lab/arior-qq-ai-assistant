using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Search.Query;

public sealed record MessageSearchHit(
    string MessageId,
    string GroupId,
    string GroupDisplayName,
    string SenderDisplayName,
    DateTimeOffset ServerTimestampUtc,
    string Excerpt)
{
    public string Citation =>
        $"[QQ | {GroupDisplayName} | {SenderDisplayName} | " +
        $"{ServerTimestampUtc:yyyy-MM-dd HH:mm:ss 'UTC'} | {MessageId}]";
}

public sealed class ScopedMessageQueryService(
    ActiveQueryScopeManager scopeManager,
    IMessageQueryStore messageStore)
{
    private readonly ActiveQueryScopeManager _scopeManager = scopeManager ??
        throw new ArgumentNullException(nameof(scopeManager));
    private readonly IMessageQueryStore _messageStore = messageStore ??
        throw new ArgumentNullException(nameof(messageStore));

    public IReadOnlyList<MessageSearchHit> Search(
        Guid scopeGeneration,
        string query,
        int maximumResults = 20)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var normalizedQuery = query.Trim();
        if (normalizedQuery.Length > 200)
        {
            throw new ArgumentException("Search query is too long.", nameof(query));
        }
        if (maximumResults is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumResults));
        }

        var active = _scopeManager.GetActive(scopeGeneration);
        var hits = _messageStore.SnapshotMessages()
            .Where(message => active.Scope.Contains(
                message.GroupId,
                message.ServerTimestampUtc))
            .Where(message =>
                message.VisibleText.Contains(
                    normalizedQuery,
                    StringComparison.OrdinalIgnoreCase) ||
                message.SenderDisplayName.Contains(
                    normalizedQuery,
                    StringComparison.OrdinalIgnoreCase))
            .OrderBy(message => message.ServerTimestampUtc)
            .ThenBy(message => message.MessageId, StringComparer.Ordinal)
            .Take(maximumResults)
            .Select(ToHit)
            .ToArray();

        // A revocation or scope change during the query invalidates the whole
        // result instead of returning data from an obsolete authorization.
        _scopeManager.GetActive(scopeGeneration);
        return Array.AsReadOnly(hits);
    }

    private static MessageSearchHit ToHit(CanonicalMessage message) =>
        new(
            message.MessageId,
            message.GroupId,
            message.GroupDisplayName,
            message.SenderDisplayName,
            message.ServerTimestampUtc,
            message.VisibleText.Length <= 500
                ? message.VisibleText
                : message.VisibleText[..500]);
}
