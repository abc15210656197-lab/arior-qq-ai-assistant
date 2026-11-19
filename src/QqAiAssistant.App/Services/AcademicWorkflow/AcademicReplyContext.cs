using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>Resolve kernel reply handles only inside the supplied academic context authorization.</summary>
internal static class AcademicReplyContext
{
    internal static IReadOnlyList<AcademicNotice> Select(CanonicalMessage anchor, string groupName,
        IReadOnlyList<CanonicalMessage> candidates, QueryScope scope, IMessageQueryStore store,
        int availableCharacters, Action check)
    {
        check();
        if (!scope.AllowContext || !scope.Contains(anchor.GroupId, anchor.ServerTimestampUtc)) return [];
        var messages = candidates.Append(anchor).Where(message =>
                scope.Contains(message.GroupId, message.ServerTimestampUtc) && message.GroupId == anchor.GroupId &&
                message.Conversation == anchor.Conversation)
            .DistinctBy(message => message.MessageId, StringComparer.Ordinal)
            .ToDictionary(message => message.MessageId, StringComparer.Ordinal);
        var replies = ScopedReplyEvidence.Resolve(messages, scope, store, check);
        check();
        return AcademicNoticeContextSelector.Select(anchor, groupName, messages.Values.ToArray(),
            availableCharacters, replies);
    }
}
