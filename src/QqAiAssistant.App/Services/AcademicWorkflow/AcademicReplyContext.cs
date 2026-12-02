using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>Resolve kernel reply handles only inside the supplied academic context authorization.</summary>
internal static class AcademicReplyContext
{
    internal static IReadOnlyList<CanonicalMessage> ShareRecoverySources(CanonicalMessage anchor, string groupName,
        IReadOnlyList<CanonicalMessage> candidates, QueryScope scope, IAcademicReplyArchive archive, Action check)
    {
        check();
        if (!scope.AllowContext || scope.GroupIds.Count != 1 || !scope.Contains(anchor.GroupId, anchor.ServerTimestampUtc) ||
            anchor.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) || anchor.Conversation?.Kind == ConversationKind.Private)
            return [];

        bool InScope(CanonicalMessage message) => message.GroupId == anchor.GroupId &&
            message.Conversation == anchor.Conversation && scope.Contains(message.GroupId, message.ServerTimestampUtc);

        // Unparsed cards have no text to rank. Resolve the reply before selecting material so a unique
        // scoped native handle can contribute its exact card even when the card is outside the nearby page.
        var replied = anchor.Elements.Any(element => element.Kind == MessageElementKind.ReplyReference)
            ? archive.ReadAcademicReplyTargets(scope, anchor)
                .Where(message => InScope(message) && message.ServerTimestampUtc <= anchor.ServerTimestampUtc)
            : [];
        check();
        var nearby = AcademicNoticeContextSelector.UnparsedMaterialCarriers(anchor, groupName,
            candidates.Where(InScope).ToArray());
        return replied.Concat(nearby)
            .Where(message => message.MessageId != anchor.MessageId && LiveDesktopSession.HasUnparsedAcademicShare(message))
            .DistinctBy(message => message.MessageId, StringComparer.Ordinal).Take(3)
            .Concat(LiveDesktopSession.HasUnparsedAcademicShare(anchor) ? [anchor] : [])
            .ToArray();
    }

    internal static IReadOnlyList<AcademicNotice> Select(CanonicalMessage anchor, string groupName,
        IReadOnlyList<CanonicalMessage> candidates, QueryScope scope, IMessageQueryStore store,
        int availableCharacters, Action check, AcademicContextWindow? window = null)
    {
        check();
        if (!scope.AllowContext || !scope.Contains(anchor.GroupId, anchor.ServerTimestampUtc)) return [];
        var messages = candidates.Append(anchor).Where(message =>
                scope.Contains(message.GroupId, message.ServerTimestampUtc) && message.GroupId == anchor.GroupId &&
                message.Conversation == anchor.Conversation)
            .DistinctBy(message => message.MessageId, StringComparer.Ordinal)
            .ToDictionary(message => message.MessageId, StringComparer.Ordinal);
        var replies = ScopedReplyEvidence.Resolve(messages, scope, store, check).ToDictionary();
        if (availableCharacters > 0 && store is IAcademicReplyArchive archive)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            IReadOnlyList<CanonicalMessage> level = [anchor];
            for (var depth = 0; depth < 2 && level.Count > 0; depth++)
            {
                var next = new List<CanonicalMessage>();
                foreach (var message in level)
                {
                    if (!visited.Add(message.MessageId) || !message.Elements.Any(e => e.Kind == MessageElementKind.ReplyReference)) continue;
                    check();
                    var targets = archive.ReadAcademicReplyTargets(scope, message);
                    check();
                    var previous = targets.Where(row => row.MessageId != message.MessageId && row.Conversation == anchor.Conversation &&
                        row.GroupId == anchor.GroupId && scope.Contains(row.GroupId, row.ServerTimestampUtc) &&
                        row.ServerTimestampUtc <= message.ServerTimestampUtc).ToArray();
                    // A short native handle may look unique among neighbors and collide elsewhere in scope.
                    replies[message.MessageId] = previous.Select(row => row.MessageId).ToArray();
                    foreach (var row in previous)
                    {
                        // Rechecks may already have recovered a URL for this exact archived
                        // source. Keep that richer in-memory copy when resolving its parent.
                        messages.TryAdd(row.MessageId, row);
                        next.Add(messages[row.MessageId]);
                    }
                }
                level = next;
            }
        }
        check();
        return AcademicNoticeContextSelector.Select(anchor, groupName, messages.Values.ToArray(),
            availableCharacters, replies, window);
    }
}
