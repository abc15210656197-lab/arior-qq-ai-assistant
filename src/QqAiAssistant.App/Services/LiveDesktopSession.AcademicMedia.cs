using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    private const int AcademicLookupPageSize = 32;

    /// <summary>
    /// Archived messages of the anchor's group on one side of it, nearest first: before it back to
    /// <paramref name="startUtc"/>, or after it up to <paramref name="endUtc"/>. Both bounds are the caller's
    /// authorized interval already narrowed to the rule group's lookup limit; at most <paramref name="maximum"/> rows.
    /// </summary>
    internal IReadOnlyList<CanonicalMessage> ReadAcademicLookupWindow(string accountId, CanonicalMessage anchor,
        DateTimeOffset startUtc, DateTimeOffset endUtc, bool later, int maximum, CancellationToken token,
        CanonicalMessage? resumeAfter = null, IReadOnlySet<string>? excludedMessageIds = null)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        token.ThrowIfCancellationRequested();
        if (maximum <= 0 || !string.Equals(_archive.BoundAccountId, accountId, StringComparison.Ordinal) ||
            anchor.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) ||
            anchor.Conversation is { } conversation && (conversation.Kind != ConversationKind.Group || conversation.AccountId != accountId) ||
            (later ? endUtc <= anchor.ServerTimestampUtc : startUtc > anchor.ServerTimestampUtc)) return [];
        var scope = later
            ? new QueryScope([anchor.GroupId], anchor.ServerTimestampUtc, endUtc, allowContext: true)
            : new QueryScope([anchor.GroupId], startUtc, anchor.ServerTimestampUtc.AddTicks(1), allowContext: true);
        var result = new List<CanonicalMessage>();
        var cursor = resumeAfter ?? anchor;
        if (resumeAfter is not null &&
            (!scope.Contains(cursor.GroupId, cursor.ServerTimestampUtc) || cursor.GroupId != anchor.GroupId ||
             cursor.Conversation is { } cursorConversation &&
                (cursorConversation.AccountId != accountId || cursorConversation.Kind != ConversationKind.Group) ||
             !(later ? Follows(cursor, anchor) : Follows(anchor, cursor)))) return [];
        while (result.Count < maximum)
        {
            token.ThrowIfCancellationRequested();
            var current = cursor;
            var rows = _archive.ReadAcademicNeighbors(accountId, scope, current, AcademicLookupPageSize, token)
                .Where(message => later ? Follows(message, current) : Follows(current, message))
                .OrderBy(message => message.ServerTimestampUtc).ThenBy(message => message.MessageId, StringComparer.Ordinal).ToArray();
            if (rows.Length == 0) break;
            foreach (var message in later ? rows : Enumerable.Reverse(rows))
            {
                if (excludedMessageIds?.Contains(message.MessageId) == true ||
                    string.IsNullOrWhiteSpace(AcademicNoticeContextSelector.PlainText(message))) continue;
                result.Add(message);
                if (result.Count == maximum) break;
            }
            cursor = later ? rows[^1] : rows[0];
            if (rows.Length < AcademicLookupPageSize) break;
        }
        token.ThrowIfCancellationRequested();
        if (!string.Equals(_archive.BoundAccountId, accountId, StringComparison.Ordinal)) return [];
        return result.Where(message => message.GroupId == anchor.GroupId && scope.Contains(message.GroupId, message.ServerTimestampUtc) &&
            (message.Conversation is null || message.Conversation.Kind == ConversationKind.Group && message.Conversation.AccountId == accountId))
            .ToArray();

        // Archive order: by send time, then by message ID for equal times.
        static bool Follows(CanonicalMessage message, CanonicalMessage reference) =>
            message.ServerTimestampUtc > reference.ServerTimestampUtc || message.ServerTimestampUtc == reference.ServerTimestampUtc &&
            StringComparer.Ordinal.Compare(message.MessageId, reference.MessageId) > 0;
    }
}
