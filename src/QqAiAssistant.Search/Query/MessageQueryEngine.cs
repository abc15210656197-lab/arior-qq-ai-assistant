using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Search.Query;

/// <summary>
/// Stateless query logic shared by locally selected scopes and explicitly
/// authorized active scopes.
/// </summary>
public static class MessageQueryEngine
{
    public static IReadOnlyList<MessageSearchHit> Search(
        IEnumerable<CanonicalMessage> messages,
        QueryScope scope,
        string query,
        int maximumResults = 20)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(scope);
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

        var hits = messages
            .Where(message => scope.Contains(
                message.GroupId,
                message.ServerTimestampUtc))
            .Where(message =>
                message.VisibleText.Contains(
                    normalizedQuery,
                    StringComparison.OrdinalIgnoreCase))
            .OrderBy(message => message.ServerTimestampUtc)
            .ThenBy(message => message.MessageId, StringComparer.Ordinal)
            .Take(maximumResults)
            .Select(ToHit)
            .ToArray();

        return Array.AsReadOnly(hits);
    }

    private static MessageSearchHit ToHit(CanonicalMessage message) =>
        new(
            message.MessageId,
            message.GroupId,
            message.GroupDisplayName,
            message.SenderDisplayName,
            message.ServerTimestampUtc,
            message.VisibleText);
}
