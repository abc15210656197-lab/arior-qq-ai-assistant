using System.Text.Json;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class EncryptedMessageArchive
{
    private void InitializeGroupMentionLookup() =>
        _connection.Execute("CREATE INDEX IF NOT EXISTS message_scope_sender ON messages(group_id, sender_id, sent_ticks, id)");

    public bool IsCurrentGroup(ConversationRef conversation)
    {
        if (conversation.Kind != ConversationKind.Group) return false;
        lock (_sync)
        {
            ThrowIfDisposed();
            return ReadBoundAccount() == conversation.AccountId &&
                _connection.Query("SELECT 1 FROM conversations WHERE scope_key=? AND account_id=? AND kind=? AND is_current=1",
                    conversation.ScopeKey, conversation.AccountId, (int)ConversationKind.Group).Count == 1;
        }
    }

    /// <summary>Enriches a source already read from the bound account using only earlier sender names from its own group.</summary>
    public CanonicalMessage ResolveAcademicMentionDisplayNames(string accountId, CanonicalMessage message,
        DateTimeOffset? authorizedFromUtc = null)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            return ResolveMentionDisplayNamesLocked([message], authorizedFromUtc?.UtcTicks)[0];
        }
    }

    private IReadOnlyList<CanonicalMessage> ResolveMentionDisplayNamesLocked(IReadOnlyList<CanonicalMessage> messages,
        long? earliestTicks = null, CancellationToken token = default)
    {
        var pending = messages.Where(message => message.Conversation?.Kind == ConversationKind.Group &&
                message.Elements.Any(element => TryReadMentionTarget(element, out _))).ToArray();
        if (pending.Length == 0 || ReadBoundAccount() is not { } accountId) return messages;

        var lookups = pending.Where(message => message.Conversation!.AccountId == accountId)
            .SelectMany(message => message.Elements.Select(element => TryReadMentionTarget(element, out var target)
                ? new MentionLookup(message.GroupId, target, message.ServerTimestampUtc.UtcTicks) : null))
            .OfType<MentionLookup>().Distinct().ToArray();
        if (lookups.Length == 0) return messages;

        var names = new Dictionary<MentionLookup, string>();
        foreach (var batch in lookups.Chunk(128))
        {
            token.ThrowIfCancellationRequested();
            // Query just the sender label for each mentioned QQ number. The scope and as-of time
            // are part of the indexed lookup; no member list or message body is returned.
            var rows = _connection.Query("""
                WITH lookup AS (
                    SELECT key, json_extract(value, '$.GroupId') AS group_id,
                        json_extract(value, '$.TargetId') AS target_id, json_extract(value, '$.SentTicks') AS ticks
                    FROM json_each(?)
                )
                SELECT lookup.key, json_extract(member.payload, '$.SenderDisplayName')
                FROM lookup
                JOIN messages member ON member.id = (
                    SELECT source.id FROM messages source
                    WHERE source.group_id=lookup.group_id AND source.sender_id=lookup.target_id
                        AND source.sent_ticks>=? AND source.sent_ticks<=lookup.ticks
                        AND CASE WHEN json_valid(source.payload) THEN
                            json_extract(source.payload, '$.Conversation.AccountId')=?
                            AND json_extract(source.payload, '$.Conversation.Kind')=0
                            AND json_extract(source.payload, '$.SenderId')=lookup.target_id
                            AND json_extract(source.payload, '$.GroupId')=lookup.group_id
                            AND json_type(source.payload, '$.SenderDisplayName')='text'
                            AND json_extract(source.payload, '$.SenderDisplayName')<>lookup.target_id
                            END
                    ORDER BY source.sent_ticks DESC, source.id DESC LIMIT 1
                )
                """, JsonSerializer.Serialize(batch), earliestTicks ?? DateTimeOffset.MinValue.UtcTicks, accountId);
            foreach (var row in rows)
                if (row[1] is { } name) names.Add(batch[checked((int)ParseLong(row[0]!))], name);
        }
        if (names.Count == 0) return messages;

        var projected = new CanonicalMessage[messages.Count];
        for (var index = 0; index < messages.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var message = messages[index];
            projected[index] = message;
            if (message.Conversation is not { Kind: ConversationKind.Group } group || group.AccountId != accountId) continue;
            MessageElement[]? elements = null;
            foreach (var element in message.Elements)
            {
                if (!TryReadMentionTarget(element, out var target) ||
                    !names.TryGetValue(new(message.GroupId, target, message.ServerTimestampUtc.UtcTicks), out var name)) continue;
                var resolved = element.WithQqMentionDisplayName(name);
                if (ReferenceEquals(resolved, element)) continue;
                (elements ??= message.Elements.ToArray())[element.Position] = resolved;
            }
            if (elements is not null)
                projected[index] = new CanonicalMessage(message.Identity, message.GroupId, message.GroupDisplayName,
                    message.SenderId, message.SenderDisplayName, message.ServerTimestampUtc, message.FirstObservedAtUtc,
                    message.LastObservedAtUtc, elements, message.Conversation);
        }
        return Array.AsReadOnly(projected);
    }

    private static bool TryReadMentionTarget(MessageElement element, out string target) =>
        QqMention.TryGetTargetId(element, out target) && target != QqMention.All &&
        element.QqMentionDisplayName is null;

    private sealed record MentionLookup(string GroupId, string TargetId, long SentTicks);
}
