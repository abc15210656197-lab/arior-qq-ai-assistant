using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Services;

/// <summary>
/// Resolves recorded reply handles only against the already selected messages. SnowLuma's API handle
/// is not its archive identity; recover the handle from a proven local observation, not from text,
/// a numeric guess, or an extra QQ lookup. Ambiguous handles and other conversations never link.
/// </summary>
internal static class ScopedReplyEvidence
{
    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> Resolve(
        IReadOnlyDictionary<string, CanonicalMessage> messages, QueryScope scope,
        IMessageQueryStore store, Action check)
    {
        var unresolvedGroups = messages.Values.Where(message => message.Elements.Any(element =>
                element.Kind == MessageElementKind.ReplyReference &&
                !element.Attributes.ContainsKey("message_id") && element.Attributes.ContainsKey("native_id")))
            .Select(message => message.GroupId).ToHashSet(StringComparer.Ordinal);
        var nativeIds = new Dictionary<(string Group, ConversationRef? Conversation, string Native), HashSet<string>>();
        var snowLumaSources = new HashSet<string>(StringComparer.Ordinal);
        if (store is IScopedNativeMessageReferenceStore nativeStore && unresolvedGroups.Count != 0)
        {
            foreach (var message in messages.Values)
            {
                check();
                if (!unresolvedGroups.Contains(message.GroupId)) continue;
                var reference = nativeStore.ReadScopedNativeMessageReference(scope, message.MessageId, snowLuma: true);
                check();
                if (!SourceNativeIdentity.TryParseSnowLuma(reference, out var nativeId, out _)) continue;
                snowLumaSources.Add(message.MessageId);
                var key = (message.GroupId, message.Conversation, nativeId);
                if (!nativeIds.TryGetValue(key, out var matches)) nativeIds[key] = matches = new(StringComparer.Ordinal);
                matches.Add(message.MessageId);
            }
        }
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var message in messages.Values)
        {
            check();
            var replies = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in message.Elements.Where(element => element.Kind == MessageElementKind.ReplyReference))
            {
                string? targetId = null;
                if (element.Attributes.TryGetValue("message_id", out var canonical)) targetId = canonical;
                else if (snowLumaSources.Contains(message.MessageId) &&
                    element.Attributes.TryGetValue("native_id", out var native) &&
                    nativeIds.TryGetValue((message.GroupId, message.Conversation, native), out var matches) && matches.Count == 1)
                    targetId = matches.Single();
                if (targetId is null || targetId == message.MessageId || !messages.TryGetValue(targetId, out var target) ||
                    target.GroupId != message.GroupId || target.Conversation != message.Conversation ||
                    target.ServerTimestampUtc > message.ServerTimestampUtc) continue;
                replies.Add(targetId);
            }
            if (replies.Count != 0) result.Add(message.MessageId, replies.Order(StringComparer.Ordinal).ToArray());
        }
        return result;
    }
}
