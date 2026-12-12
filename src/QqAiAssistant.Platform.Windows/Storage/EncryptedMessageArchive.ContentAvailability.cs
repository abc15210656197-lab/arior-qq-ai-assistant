using System.Collections.Frozen;
using System.Globalization;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class EncryptedMessageArchive
{
    private void InitializeContentAvailability()
    {
        // Additive metadata only. Existing message payloads, IDs and hashes are never migrated.
        _connection.Execute("CREATE INDEX IF NOT EXISTS observation_message_source ON observations(message_id,source)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS unavailable_source_content(observation_id TEXT PRIMARY KEY REFERENCES observations(id), message_id TEXT NOT NULL REFERENCES messages(id), observed_ticks INTEGER NOT NULL)");
        _connection.Execute("CREATE INDEX IF NOT EXISTS unavailable_source_message ON unavailable_source_content(message_id)");
        // Conflict metadata deliberately contains no alternate message body or exception text.
        _connection.Execute("CREATE TABLE IF NOT EXISTS history_content_conflicts(observation_id TEXT NOT NULL, message_id TEXT NOT NULL, group_id TEXT NOT NULL, sent_ticks INTEGER NOT NULL, observed_ticks INTEGER NOT NULL, PRIMARY KEY(observation_id,message_id))");
        _connection.Execute("CREATE INDEX IF NOT EXISTS history_conflict_scope ON history_content_conflicts(group_id,sent_ticks)");
    }

    private bool CanRetainUnavailableHistoryObservation(CanonicalMessage stored, SourceMessageEnvelope envelope)
    {
        var message = envelope.Message;
        var observation = envelope.Observation;
        if (!SourceNativeIdentity.IsOneBot(observation.SourceType) || !SourceNativeIdentity.IsBackfill(observation.SourceType) ||
            observation.SchemaVersion != (SourceNativeIdentity.IsSnowLuma(observation.SourceType) ? "onebot11-snowluma/v1" : "onebot11-napcat/v1") ||
            observation.ParserVersion != "qqai-onebot/v1" ||
            !IsExactEmptySourcePlaceholder(message) || IsExactEmptySourcePlaceholder(stored) ||
            message.Identity.Kind != MessageIdentityKind.StableNative || stored.Identity.Kind != MessageIdentityKind.StableNative ||
            stored.Identity != message.Identity || stored.GroupId != message.GroupId || stored.SenderId != message.SenderId ||
            stored.ServerTimestampUtc != message.ServerTimestampUtc || stored.Conversation is null || message.Conversation is null ||
            stored.Conversation != message.Conversation || message.Conversation.AccountId != ReadBoundAccount() ||
            message.FirstObservedAtUtc != observation.ObservedAtUtc || message.LastObservedAtUtc != observation.ObservedAtUtc)
            return false;
        if (observation.ParserWarnings.Count != 1 ||
            observation.ParserWarnings[0].Code != ParserWarningCode.UnknownElementOmitted ||
            observation.ParserWarnings[0].FieldPath != "message" || observation.ParserWarnings[0].OccurrenceCount != 1)
            return false;
        var externalId = observation.ExternalId;
        if (externalId is null || externalId.Length is < 1 or > 128 ||
            externalId.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.' or ':')) ||
            !ObservationProvesMessageLocked(observation.SourceType, message, externalId))
            return false;
        var sourceTime = observation.SourceTimestamp;
        if (sourceTime.Kind != SourceTimestampKind.UnixSeconds || sourceTime.TimeZoneStatus != SourceTimeZoneStatus.Absent ||
            sourceTime.OriginalUtcOffsetMinutes is not null || sourceTime.FractionalSecondDigits != 0 ||
            sourceTime.UtcInstant != message.ServerTimestampUtc ||
            sourceTime.NormalizedSourceValue != message.ServerTimestampUtc.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))
            return false;
        return _connection.Query("SELECT 1 FROM observations WHERE message_id=? AND source IN (?,?,?,?) LIMIT 1", stored.MessageId,
            (int)MessageSourceType.NapCatRealtime, (int)MessageSourceType.NapCatBackfill,
            (int)MessageSourceType.SnowLumaRealtime, (int)MessageSourceType.SnowLumaBackfill).Count != 0;
    }

    private static bool IsExactEmptySourcePlaceholder(CanonicalMessage message) =>
        message.Elements.Count == 1 && message.Elements[0].Position == 0 &&
        message.Elements[0].Kind == MessageElementKind.Unknown && message.Elements[0].Text == "[空消息]" &&
        message.Elements[0].Attributes.Count == 0;

    /// <summary>Historical source-unavailable flags remain explicit even if another observation later succeeds.</summary>
    public IReadOnlySet<string> GetMessagesWithUnavailableSourceContent(QueryScope scope, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        token.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfDisposed();
            token.ThrowIfCancellationRequested();
            var conversationIds = scope.GroupIds.Order(StringComparer.Ordinal).ToArray();
            var placeholders = string.Join(',', conversationIds.Select(_ => '?'));
            var parameters = conversationIds.Cast<object?>().ToList();
            parameters.Add(scope.StartUtcInclusive.UtcTicks);
            parameters.Add(scope.EndUtcExclusive.UtcTicks);
            var rows = _connection.Query($"SELECT id FROM messages WHERE group_id IN ({placeholders}) AND sent_ticks>=? AND sent_ticks<? " +
                "AND (EXISTS(SELECT 1 FROM unavailable_source_content WHERE message_id=messages.id) " +
                "OR EXISTS(SELECT 1 FROM history_content_conflicts WHERE message_id=messages.id))", parameters.ToArray());
            token.ThrowIfCancellationRequested();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                ids.Add(row[0]!);
            }
            var result = ids.ToFrozenSet(StringComparer.Ordinal);
            token.ThrowIfCancellationRequested();
            return result;
        }
    }

    /// <summary>Records only a text-free marker when a history version conflicts with a stored message.</summary>
    public void RecordHistoryContentConflict(SourceMessageEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var message = envelope.Message;
        var observation = envelope.Observation;
        if (!SourceNativeIdentity.IsOneBot(observation.SourceType) || !SourceNativeIdentity.IsBackfill(observation.SourceType) ||
            message.Identity.Kind != MessageIdentityKind.StableNative ||
            observation.MessageId != message.MessageId || string.IsNullOrWhiteSpace(observation.ObservationId))
            throw new ArgumentException("Only a stable native history observation can be marked as conflicting.", nameof(envelope));

        Write(1024 * 1024, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                EnsureMessageAccount(message);
                _connection.Execute("BEGIN IMMEDIATE");
                bool changed;
                try
                {
                    // The failed transaction rolls back before this callback receives the original
                    // SnowLuma identity. Only a previously committed alias can identify its stored row.
                    var alias = SourceNativeIdentity.IsSnowLuma(observation.SourceType)
                        ? ReadAliasTargetLocked(message.MessageId) : null;
                    var rows = _connection.Query("SELECT payload FROM messages WHERE id=?", alias ?? message.MessageId);
                    if (rows.Count != 1) throw new MessageIdentityConflictException("The conflicting history message is not in the archive.");
                    var stored = StoredMessageCodec.Decode(rows[0][0]!);
                    if (alias is not null)
                    {
                        if (stored.MessageId != alias ||
                            SourceNativeIdentity.TryCreate(observation.SourceType, message.GroupId, observation.ExternalId,
                                message.Conversation?.Kind != ConversationKind.Private) != message.Identity)
                            throw new MessageIdentityConflictException("The history alias does not match the source observation.");
                        message = RebindToArchived(envelope, stored).Message;
                    }
                    if (!HasCompatibleIdentity(stored, message) || stored.SenderId != message.SenderId ||
                        stored.ServerTimestampUtc != message.ServerTimestampUtc)
                        throw new MessageIdentityConflictException("The conflict cannot be safely linked to the archived message.");
                    _connection.Execute("INSERT INTO history_content_conflicts VALUES(?,?,?,?,?) ON CONFLICT(observation_id,message_id) DO NOTHING",
                        observation.ObservationId, message.MessageId, message.GroupId, message.ServerTimestampUtc.UtcTicks,
                        observation.ObservedAtUtc.UtcTicks);
                    changed = _connection.Changes != 0;
                    _connection.Execute("COMMIT");
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
                if (changed) SelectionArchiveMaterialChangedLocked([message.GroupId]);
                return true;
            }
        }, StorageWriteKind.HistoryBackfill);
    }

    public IReadOnlyDictionary<string, int> GetHistoryContentConflictCounts(QueryScope scope,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        token.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfDisposed();
            token.ThrowIfCancellationRequested();
            var ids = scope.GroupIds.Order(StringComparer.Ordinal).ToArray();
            var placeholders = string.Join(',', ids.Select(_ => '?'));
            var parameters = ids.Cast<object?>().ToList();
            parameters.Add(scope.StartUtcInclusive.UtcTicks);
            parameters.Add(scope.EndUtcExclusive.UtcTicks);
            var rows = _connection.Query($"SELECT group_id,COUNT(DISTINCT message_id) FROM history_content_conflicts " +
                $"WHERE group_id IN ({placeholders}) AND sent_ticks>=? AND sent_ticks<? GROUP BY group_id", parameters.ToArray());
            token.ThrowIfCancellationRequested();
            return rows.ToDictionary(row => row[0]!, row => int.Parse(row[1]!, CultureInfo.InvariantCulture), StringComparer.Ordinal);
        }
    }
}
