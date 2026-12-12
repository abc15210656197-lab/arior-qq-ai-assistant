using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.Platform.Windows.Storage;

/// <summary>
/// Conservative merge of SnowLuma intake with messages archived through NapCat. The two kernels
/// give the same QQ message different native references, so a new SnowLuma identity is mapped
/// to one existing NapCat message only when the match is unique on both sides: same conversation,
/// sender, second and per-element kind/text (reply ids differ by kernel and are ignored). Several
/// identical messages in one second are never merged; each side keeps its own copy.
/// </summary>
public sealed partial class EncryptedMessageArchive
{
    private const int MaximumMergeCandidates = 64;

    private void InitializeSourceAliases()
    {
        // Additive: one SnowLuma identity may claim at most one older message, and vice versa.
        _connection.Execute("CREATE TABLE IF NOT EXISTS source_message_aliases(alias_id TEXT PRIMARY KEY, " +
            "message_id TEXT NOT NULL UNIQUE REFERENCES messages(id))");
    }

    internal static string MergeKey(CanonicalMessage message) => string.Join('\u001f', message.Elements.Select(element =>
        (int)element.Kind + "\u001e" + (element.Kind == MessageElementKind.ReplyReference ? string.Empty : element.Text)));

    private static (string Group, string Sender, long Ticks, string Key) MergeSlot(CanonicalMessage message) =>
        (message.GroupId, message.SenderId, message.ServerTimestampUtc.UtcTicks, MergeKey(message));

    /// <summary>Keep the original page's ambiguity across per-message retries after a transaction rollback.</summary>
    public sealed class HistoryPageMergeContext
    {
        private readonly HashSet<(string, string, long, string)> _ambiguous;

        public HistoryPageMergeContext(IReadOnlyList<SourceMessageEnvelope> page)
        {
            ArgumentNullException.ThrowIfNull(page);
            if (page.Count > 500) throw new ArgumentException("A history page cannot exceed 500 messages.", nameof(page));
            _ambiguous = page.Where(envelope => SourceNativeIdentity.IsSnowLuma(envelope.Observation.SourceType))
                .GroupBy(envelope => MergeSlot(envelope.Message)).Where(group => group.Count() > 1)
                .Select(group => group.Key).ToHashSet();
        }

        internal bool IsAmbiguous((string, string, long, string) slot) => _ambiguous.Contains(slot);
    }

    // A recorded alias proves the identity mapping only. Check each observation again,
    // allowing the kernels to use different reply references and media handles.
    private static bool HasSameMergedContent(CanonicalMessage stored, CanonicalMessage incoming)
    {
        if (stored.SenderId != incoming.SenderId || stored.ServerTimestampUtc != incoming.ServerTimestampUtc ||
            stored.Elements.Count != incoming.Elements.Count) return false;
        for (var i = 0; i < stored.Elements.Count; i++)
        {
            var first = stored.Elements[i];
            var second = incoming.Elements[i];
            if (first.Position != second.Position || first.Kind != second.Kind ||
                (first.Kind != MessageElementKind.ReplyReference && first.Text != second.Text &&
                 !IsUnnamedFilePlaceholderPair(first, second))) return false;
        }
        return true;
    }

    /// <summary>
    /// The archived message an incoming SnowLuma identity belongs to, or null when it is new
    /// (or already stored under its own identity). Must run inside the ingest transaction.
    /// </summary>
    private CanonicalMessage? ResolveSnowLumaTargetLocked(CanonicalMessage incoming,
        HistoryPageMergeContext mergeContext)
    {
        if (_connection.Query("SELECT 1 FROM messages WHERE id=?", incoming.MessageId).Count != 0) return null;
        var alias = _connection.Query("SELECT message_id FROM source_message_aliases WHERE alias_id=?", incoming.MessageId);
        if (alias.Count != 0)
        {
            var aliased = _connection.Query("SELECT payload FROM messages WHERE id=?", alias[0][0]);
            return aliased.Count == 0 ? null : StoredMessageCodec.Decode(aliased[0][0]!);
        }
        var slot = MergeSlot(incoming);
        if (mergeContext.IsAmbiguous(slot)) return null;
        var rows = _connection.Query("SELECT id, payload FROM messages WHERE group_id=? AND sent_ticks=? AND sender_id=? LIMIT ?",
            incoming.GroupId, incoming.ServerTimestampUtc.UtcTicks, incoming.SenderId, MaximumMergeCandidates + 1);
        if (rows.Count > MaximumMergeCandidates) return null;
        CanonicalMessage? candidate = null;
        var napCatMatches = 0;
        foreach (var row in rows)
        {
            var stored = StoredMessageCodec.Decode(row[1]!);
            if (MergeKey(stored) != slot.Key || stored.Conversation != incoming.Conversation &&
                stored.Conversation is not null && incoming.Conversation is not null) continue;
            // A message already observed or claimed by SnowLuma is another copy of the same text.
            if (_connection.Query("SELECT 1 FROM observations WHERE message_id=? AND source IN (?,?) LIMIT 1", row[0],
                    (int)MessageSourceType.SnowLumaRealtime, (int)MessageSourceType.SnowLumaBackfill).Count != 0 ||
                _connection.Query("SELECT 1 FROM source_message_aliases WHERE message_id=?", row[0]).Count != 0)
                return null;
            napCatMatches++;
            candidate = stored;
        }
        if (napCatMatches != 1 || candidate is null) return null;
        _connection.Execute("INSERT INTO source_message_aliases VALUES(?,?)", incoming.MessageId, candidate.MessageId);
        return candidate;
    }

    /// <summary>The archive message a kernel identity resolves to through a recorded merge, if any.</summary>
    private string? ReadAliasTargetLocked(string aliasId)
    {
        var rows = _connection.Query("SELECT message_id FROM source_message_aliases WHERE alias_id=?", aliasId);
        return rows.Count == 0 ? null : rows[0][0];
    }

    /// <summary>True when the observation's native reference proves this archive message (directly or merged).</summary>
    private bool ObservationProvesMessageLocked(MessageSourceType source, CanonicalMessage message, string? externalId)
    {
        var isGroup = message.Conversation?.Kind != ConversationKind.Private;
        var derived = SourceNativeIdentity.TryCreate(source, message.GroupId, externalId, isGroup);
        if (derived is null) return false;
        if (derived.MessageId == message.MessageId) return true;
        return SourceNativeIdentity.IsSnowLuma(source) && ReadAliasTargetLocked(derived.MessageId) == message.MessageId;
    }

    private static SourceMessageEnvelope RebindToArchived(SourceMessageEnvelope envelope, CanonicalMessage archived)
    {
        var message = envelope.Message;
        var observation = envelope.Observation;
        var rebound = new CanonicalMessage(archived.Identity, message.GroupId, message.GroupDisplayName, message.SenderId,
            message.SenderDisplayName, message.ServerTimestampUtc, message.FirstObservedAtUtc, message.LastObservedAtUtc,
            message.Elements, message.Conversation);
        var reboundObservation = new MessageObservation(observation.ObservationId, archived.MessageId, observation.SourceType,
            observation.BatchId, observation.ExternalId, observation.RawPayloadSha256, observation.SchemaVersion,
            observation.ParserVersion, observation.SourceTimestamp, observation.ParserWarnings, observation.ObservedAtUtc);
        return new SourceMessageEnvelope(rebound, reboundObservation);
    }
}
