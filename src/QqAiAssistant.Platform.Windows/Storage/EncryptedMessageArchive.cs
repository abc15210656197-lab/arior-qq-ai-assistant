using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ArchiveCounts(long Messages, long Observations);
public sealed record ArchiveGroup(string GroupId, string DisplayName, long Messages, DateTimeOffset FirstMessageUtc, DateTimeOffset LastMessageUtc);
public sealed record ArchiveRangeSummary(long Messages, DateTimeOffset? FirstMessageUtc, DateTimeOffset? LastMessageUtc);

/// <summary>Durable full-page encrypted archive. The public factory requires a verified D-drive write capability.</summary>
public sealed partial class EncryptedMessageArchive : IOptimizedMessageQueryStore, IBoundedMessageQueryStore, IFullScopeMessageQueryStore,
    IMessageContentAvailabilityStore, IScopedNativeMessageReferenceStore, IAcademicReplyArchive, IScopedMessageLookupStore, IDisposable
{
    public const int MaximumFullReadMessages = 100_000;
    public const long MaximumFullReadPayloadBytes = 64L * 1024 * 1024;
    private readonly Lock _sync = new();
    private readonly EncryptedSqliteConnection _connection;
    private readonly VerifiedRuntimeLayout? _runtime;
    private bool _disposed;

    private EncryptedMessageArchive(EncryptedSqliteConnection connection, VerifiedRuntimeLayout? runtime)
    {
        _connection = connection;
        _runtime = runtime;
        connection.Execute("CREATE TABLE IF NOT EXISTS archive_version(version INTEGER NOT NULL)");
        if (connection.Query("SELECT version FROM archive_version").Count == 0) connection.Execute("INSERT INTO archive_version VALUES(1)");
        var versions = connection.Query("SELECT version FROM archive_version");
        if (versions.Count != 1 || versions[0][0] != "1") throw new InvalidDataException("Unsupported archive schema version.");
        connection.Execute("CREATE TABLE IF NOT EXISTS messages(id TEXT PRIMARY KEY, group_id TEXT NOT NULL, sender_id TEXT NOT NULL, sent_ticks INTEGER NOT NULL, payload TEXT NOT NULL, search_text TEXT NOT NULL, content_hash TEXT NOT NULL)");
        connection.Execute("CREATE INDEX IF NOT EXISTS message_scope ON messages(group_id, sent_ticks, id)");
        connection.Execute("CREATE TABLE IF NOT EXISTS observations(id TEXT PRIMARY KEY, message_id TEXT NOT NULL REFERENCES messages(id), source INTEGER NOT NULL, batch_id TEXT NOT NULL, payload TEXT NOT NULL)");
        connection.Execute("CREATE INDEX IF NOT EXISTS observation_message ON observations(message_id)");
        connection.Execute("CREATE TABLE IF NOT EXISTS app_state(name TEXT PRIMARY KEY, payload TEXT NOT NULL)");
        connection.Execute("CREATE TABLE IF NOT EXISTS coverage(id TEXT PRIMARY KEY, group_id TEXT NOT NULL, start_ticks INTEGER NOT NULL, end_ticks INTEGER NOT NULL, kind TEXT NOT NULL, status TEXT NOT NULL)");
        // Earlier archives have no measurement timestamp. Preserve unknown as NULL rather than inventing a time.
        if (!connection.Query("PRAGMA table_info(coverage)").Any(row => row[1] == "observed_ticks"))
            connection.Execute("ALTER TABLE coverage ADD COLUMN observed_ticks INTEGER");
        InitializeConversations();
        InitializeContentAvailability();
        InitializeSourceAliases();
        InitializeGroupMentionLookup();
        InitializeAcademicReplyIndex();
        InitializeChatHistory();
        InitializeAttachments();
        InitializeQqAttachmentDownloads();
        InitializeStorageManagement();
        connection.Execute("CREATE TABLE IF NOT EXISTS academic_realtime_receipts(message_id TEXT PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE)");
    }

    public static EncryptedMessageArchive Open(VerifiedRuntimeLayout runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        new ManagedRuntimeFileSystem(runtime).CreateApplicationDirectories();
        return runtime.WriteGate.Execute(StorageWriteKind.Database, 1024 * 1024, () =>
        {
            var databasePath = Path.Combine(runtime.Database, "messages.db");
            var keyPath = Path.Combine(runtime.State, "archive-key.dpapi");
            ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, databasePath);
            ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, keyPath);
            byte[]? key = null;
            try
            {
                if (File.Exists(keyPath))
                {
                    var protectedKey = File.ReadAllBytes(keyPath);
                    if (protectedKey.Length is < 32 or > 4096) throw new CryptographicException("The local archive key file is invalid.");
                    key = WindowsProtectedSecret.Unprotect(protectedKey);
                }
                else
                {
                    if (File.Exists(databasePath)) throw new CryptographicException("The archive exists but its protected key is missing.");
                    key = RandomNumberGenerator.GetBytes(32);
                    var protectedKey = WindowsProtectedSecret.Protect(key);
                    using var stream = new FileStream(keyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
                    stream.Write(protectedKey);
                    stream.Flush(true);
                }
                return CreateArchive(databasePath, key, runtime);
            }
            finally { if (key is not null) CryptographicOperations.ZeroMemory(key); }
        });
    }

    internal static EncryptedMessageArchive OpenForTests(string path, byte[] key)
    {
        var layout = FixedRuntimeLayout.CreateProduction();
        ManagedPathGuard.ValidateExistingPathChain(layout, path);
        return CreateArchive(path, key, null);
    }

    private static EncryptedMessageArchive CreateArchive(string path, byte[] key, VerifiedRuntimeLayout? runtime)
    {
        var connection = new EncryptedSqliteConnection(path, key);
        try { return new EncryptedMessageArchive(connection, runtime); }
        catch { connection.Dispose(); throw; }
    }

    public IngestionReport Ingest(IReadOnlyList<SourceMessageEnvelope> envelopes) =>
        IngestCore(envelopes, StorageWriteKind.Database);

    public IngestionReport IngestAcademicRealtime(SourceMessageEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (!SourceNativeIdentity.IsOneBot(envelope.Observation.SourceType) ||
            SourceNativeIdentity.IsBackfill(envelope.Observation.SourceType) ||
            envelope.Message.Conversation?.Kind == ConversationKind.Private)
            throw new ArgumentException("Academic receipts require authenticated group realtime messages.", nameof(envelope));
        return IngestCore([envelope], StorageWriteKind.Database, retainAcademicReceipt: true);
    }

    /// <summary>Optional history writes pause below the existing 5 GiB safety threshold.</summary>
    public IngestionReport IngestHistory(IReadOnlyList<SourceMessageEnvelope> envelopes) =>
        IngestHistory(envelopes, null);

    /// <summary>Retain selected new group messages for the academic worker in the same transaction.</summary>
    public IngestionReport IngestHistory(IReadOnlyList<SourceMessageEnvelope> envelopes,
        IReadOnlySet<string>? academicMessageIds) => IngestHistory(envelopes, academicMessageIds, null);

    public IngestionReport IngestHistory(IReadOnlyList<SourceMessageEnvelope> envelopes,
        IReadOnlySet<string>? academicMessageIds, HistoryPageMergeContext? retryContext)
    {
        ArgumentNullException.ThrowIfNull(envelopes);
        if (retryContext is not null && envelopes.Count != 1)
            throw new ArgumentException("A page retry must contain one message.", nameof(envelopes));
        if (envelopes.Any(envelope => !SourceNativeIdentity.IsOneBot(envelope.Observation.SourceType) ||
                !SourceNativeIdentity.IsBackfill(envelope.Observation.SourceType)))
            throw new ArgumentException("History ingestion accepts only authenticated history source envelopes.", nameof(envelopes));
        var retained = academicMessageIds?.ToHashSet(StringComparer.Ordinal);
        if (retained is not null && (retained.Except(envelopes.Select(envelope => envelope.Message.MessageId)).Any() ||
            envelopes.Any(envelope => retained.Contains(envelope.Message.MessageId) &&
                (envelope.Message.Conversation?.Kind == ConversationKind.Private ||
                    envelope.Message.GroupId.StartsWith("qqdm:", StringComparison.Ordinal)))))
            throw new ArgumentException("Academic history receipts require group messages in the current page.", nameof(academicMessageIds));
        return IngestCore(envelopes, StorageWriteKind.HistoryBackfill, academicMessageIds: retained, retryContext: retryContext);
    }

    private IngestionReport IngestCore(IReadOnlyList<SourceMessageEnvelope> envelopes, StorageWriteKind writeKind,
        bool retainAcademicReceipt = false, IReadOnlySet<string>? academicMessageIds = null,
        HistoryPageMergeContext? retryContext = null)
    {
        ArgumentNullException.ThrowIfNull(envelopes);
        if (envelopes.Count > 500) throw new ArgumentException("An ingest transaction cannot exceed 500 messages.", nameof(envelopes));
        if (envelopes.Any(envelope => envelope.Observation.SourceType == MessageSourceType.Fixture))
            throw new ArgumentException("The real archive does not accept demonstration data.", nameof(envelopes));
        var serialized = envelopes.Select(envelope => (Envelope: envelope, Message: StoredMessageCodec.Encode(envelope.Message), Observation: JsonSerializer.Serialize(envelope.Observation))).ToArray();
        var plannedBytes = checked(serialized.Sum(value => Encoding.UTF8.GetByteCount(value.Message) + Encoding.UTF8.GetByteCount(value.Observation)) * 3L + 1024 * 1024);
        return Write(plannedBytes, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                _connection.Execute("BEGIN IMMEDIATE");
                var newMessages = 0;
                var existingMessages = 0;
                var newObservations = 0;
                var existingObservations = 0;
                var retainedUnavailableObservations = 0;
                var skippedByManualRetention = 0;
                var changedMaterialGroups = new HashSet<string>(StringComparer.Ordinal);
                try
                {
                    var account = ReadBoundAccount();
                    var retentionCutoffs = ReadManualRetentionCutoffsLocked(serialized.Select(item => item.Envelope.Message.GroupId));
                    var conversations = new Dictionary<string, (CanonicalMessage FirstMessage, long LastActivityTicks)>(StringComparer.Ordinal);
                    var mergeContext = retryContext ?? new HistoryPageMergeContext(envelopes);
                    foreach (var entry in serialized)
                    {
                        var envelope = entry.Envelope;
                        var messagePayload = entry.Message;
                        var observationPayload = entry.Observation;
                        var rebound = false;
                        EnsureMessageAccount(envelope.Message, account);
                        if (retentionCutoffs.TryGetValue(envelope.Message.GroupId, out var cutoff) &&
                            envelope.Message.ServerTimestampUtc.UtcTicks < cutoff)
                        { skippedByManualRetention++; continue; }
                        if (SourceNativeIdentity.IsSnowLuma(envelope.Observation.SourceType) &&
                            ResolveSnowLumaTargetLocked(envelope.Message, mergeContext) is { } archived)
                        {
                            // The same QQ message reached the archive earlier through NapCat. Keep its
                            // identity and original content; record this observation against it.
                            envelope = RebindToArchived(envelope, archived);
                            messagePayload = StoredMessageCodec.Encode(envelope.Message);
                            observationPayload = JsonSerializer.Serialize(envelope.Observation);
                            rebound = true;
                        }
                        var message = envelope.Message;
                        var attachmentSource = message;
                        var observation = envelope.Observation;
                        var contentHash = ContentHash(message);
                        var retainedUnavailable = false;
                        var previous = _connection.Query("SELECT content_hash, payload FROM messages WHERE id=?", message.MessageId);
                        if (previous.Count == 0)
                        {
                            _connection.Execute("INSERT INTO messages VALUES(?,?,?,?,?,?,?)", message.MessageId, message.GroupId, message.SenderId,
                                message.ServerTimestampUtc.UtcTicks, messagePayload, message.VisibleText.ToUpperInvariant(), contentHash);
                            changedMaterialGroups.Add(message.GroupId);
                            if (retainAcademicReceipt || academicMessageIds?.Contains(entry.Envelope.Message.MessageId) == true)
                                _connection.Execute("INSERT INTO academic_realtime_receipts VALUES(?)", message.MessageId);
                            newMessages++;
                        }
                        else
                        {
                            var old = StoredMessageCodec.Decode(previous[0][1]!);
                            attachmentSource = old;
                            // Older archives hashed temporary Image/File URLs as original content.
                            // Compare their decoded core on a hash mismatch without rewriting the
                            // stored hash or replacing the original payload with a later observation.
                            if (!HasCompatibleIdentity(old, message) ||
                                (rebound ? !HasSameMergedContent(old, message) :
                                    previous[0][0] != contentHash && !HasSameOriginalContent(old, message)))
                            {
                                retainedUnavailable = CanRetainUnavailableHistoryObservation(old, envelope);
                                if (!retainedUnavailable)
                                    throw new MessageIdentityConflictException("A stored message ID has different original content.");
                            }
                            if (!retainedUnavailable)
                            {
                                var merged = new CanonicalMessage(old.Identity, old.GroupId, old.GroupDisplayName, old.SenderId, old.SenderDisplayName,
                                    old.ServerTimestampUtc, old.FirstObservedAtUtc <= message.FirstObservedAtUtc ? old.FirstObservedAtUtc : message.FirstObservedAtUtc,
                                    old.LastObservedAtUtc >= message.LastObservedAtUtc ? old.LastObservedAtUtc : message.LastObservedAtUtc, old.Elements,
                                    message.Conversation ?? old.Conversation);
                                var mergedPayload = StoredMessageCodec.Encode(merged);
                                if (mergedPayload != previous[0][1])
                                {
                                    _connection.Execute("UPDATE messages SET payload=? WHERE id=?", mergedPayload, message.MessageId);
                                    changedMaterialGroups.Add(message.GroupId);
                                }
                            }
                            existingMessages++;
                        }
                        if (message.Conversation is not null && !retainedUnavailable)
                        {
                            // First observation names new conversations. Later messages only advance activity.
                            var ticks = message.ServerTimestampUtc.UtcTicks;
                            conversations[message.GroupId] = conversations.TryGetValue(message.GroupId, out var pending)
                                ? (pending.FirstMessage, Math.Max(pending.LastActivityTicks, ticks))
                                : (message, ticks);
                            if (SourceNativeIdentity.IsOneBot(observation.SourceType))
                                QueueQqAttachmentDownloadsLocked(attachmentSource,
                                    realtime: !SourceNativeIdentity.IsBackfill(observation.SourceType));
                        }
                        var priorObservation = _connection.Query("SELECT payload FROM observations WHERE id=?", observation.ObservationId);
                        if (priorObservation.Count != 0)
                        {
                            if (priorObservation[0][0] != observationPayload) throw new MessageIdentityConflictException("A stored observation ID has different content.");
                            existingObservations++;
                        }
                        else
                        {
                            _connection.Execute("INSERT INTO observations VALUES(?,?,?,?,?)", observation.ObservationId, message.MessageId,
                                (int)observation.SourceType, observation.BatchId, observationPayload);
                            newObservations++;
                        }
                        if (retainedUnavailable)
                        {
                            _connection.Execute("INSERT INTO unavailable_source_content VALUES(?,?,?) ON CONFLICT(observation_id) DO NOTHING",
                                observation.ObservationId, message.MessageId, observation.ObservedAtUtc.UtcTicks);
                            if (_connection.Changes != 0)
                            {
                                retainedUnavailableObservations++;
                                changedMaterialGroups.Add(message.GroupId);
                            }
                        }
                    }
                    foreach (var conversation in conversations.Values)
                        UpsertMessageConversation(conversation.FirstMessage, conversation.LastActivityTicks);
                    _connection.Execute("COMMIT");
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
                SelectionArchiveMaterialChangedLocked(changedMaterialGroups);
                return new IngestionReport(newMessages, existingMessages, newObservations, existingObservations)
                { RetainedUnavailableObservations = retainedUnavailableObservations, SkippedByManualRetention = skippedByManualRetention };
            }
        }, writeKind);
    }

    public IReadOnlyList<CanonicalMessage> SnapshotMessages()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            return DecodeRows(_connection.Query("SELECT payload FROM messages ORDER BY sent_ticks,id"));
        }
    }

    public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => ReadScoped(scope, null, null);

    /// <summary>Count and byte guard run under the same lock before decoding any scoped source payload.</summary>
    public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            var groupIds = scope.GroupIds.Order(StringComparer.Ordinal).ToArray();
            var placeholders = string.Join(',', groupIds.Select(_ => '?'));
            var where = $"group_id IN ({placeholders}) AND sent_ticks>=? AND sent_ticks<?";
            var parameters = groupIds.Cast<object?>().ToList();
            parameters.Add(scope.StartUtcInclusive.UtcTicks);
            parameters.Add(scope.EndUtcExclusive.UtcTicks);
            var summary = _connection.Query(
                $"SELECT count(*),coalesce(sum(length(CAST(payload AS BLOB))),0) FROM messages WHERE {where}",
                parameters.ToArray())[0];
            cancellationToken.ThrowIfCancellationRequested();
            if (ParseLong(summary[0]!) > MaximumFullReadMessages ||
                ParseLong(summary[1]!) > MaximumFullReadPayloadBytes)
                throw new FullScopeReadLimitException();
            var rows = _connection.Query($"SELECT payload FROM messages WHERE {where} ORDER BY sent_ticks,id",
                parameters.ToArray());
            cancellationToken.ThrowIfCancellationRequested();
            var messages = new List<CanonicalMessage>(rows.Count);
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var message = StoredMessageCodec.Decode(row[0]!);
                if (!scope.Contains(message.GroupId, message.ServerTimestampUtc))
                    throw new InvalidDataException("Archive payload does not match its indexed query scope.");
                messages.Add(message);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return ResolveMentionDisplayNamesLocked(messages.AsReadOnly(), scope.StartUtcInclusive.UtcTicks, cancellationToken);
        }
    }

    public IReadOnlyList<CanonicalMessage> ReadMessages(QueryScope scope, int maximumResults)
    {
        if (maximumResults is < 1 or > 1001) throw new ArgumentOutOfRangeException(nameof(maximumResults));
        return ReadScoped(scope, null, maximumResults);
    }

    public IReadOnlyList<CanonicalMessage> SearchCandidates(QueryScope scope, string query, int maximumResults)
        => SearchCandidates(scope, query, maximumResults, null);

    public IReadOnlyList<CanonicalMessage> SearchCandidates(QueryScope scope, string query, int maximumResults,
        IReadOnlySet<string>? excludedMessageIds) =>
        ReadScoped(scope, NormalizeSearchQuery(query, maximumResults), maximumResults, excludedMessageIds);

    /// <summary>Newest first, with an ascending message ID tie-breaker. Resume after the last candidate examined.</summary>
    public IReadOnlyList<CanonicalMessage> SearchRecentCandidates(QueryScope scope, string query, int maximumResults,
        IReadOnlySet<string> excludedMessageIds, CanonicalMessage? resumeAfter) =>
        ReadScoped(scope, NormalizeSearchQuery(query, maximumResults), maximumResults, excludedMessageIds,
            newestFirst: true, resumeAfter: resumeAfter);

    private static string NormalizeSearchQuery(string query, int maximumResults)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        if (query.Trim().Length > 200) throw new ArgumentException("Search query is too long.", nameof(query));
        if (maximumResults is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(maximumResults));
        return query.Trim().ToUpperInvariant();
    }

    private IReadOnlyList<CanonicalMessage> ReadScoped(QueryScope scope, string? query, int? limit,
        IReadOnlySet<string>? excludedMessageIds = null, bool newestFirst = false, CanonicalMessage? resumeAfter = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        lock (_sync)
        {
            ThrowIfDisposed();
            var groupIds = scope.GroupIds.Order(StringComparer.Ordinal).ToArray();
            var groupPlaceholders = string.Join(',', groupIds.Select(_ => '?'));
            var sql = $"SELECT payload FROM messages WHERE group_id IN ({groupPlaceholders}) AND sent_ticks>=? AND sent_ticks<?";
            var parameters = groupIds.Cast<object?>().ToList();
            parameters.Add(scope.StartUtcInclusive.UtcTicks);
            parameters.Add(scope.EndUtcExclusive.UtcTicks);
            if (query is not null) { sql += " AND instr(search_text,?)>0"; parameters.Add(query); }
            if (excludedMessageIds is { Count: > 0 })
            {
                sql += $" AND id NOT IN ({string.Join(',', excludedMessageIds.Select(_ => '?'))})";
                parameters.AddRange(excludedMessageIds);
            }
            if (newestFirst && resumeAfter is not null)
            {
                var ticks = resumeAfter.ServerTimestampUtc.UtcTicks;
                sql += " AND sent_ticks<=? AND (sent_ticks<? OR id>?)";
                parameters.AddRange([ticks, ticks, resumeAfter.MessageId]);
            }
            sql += newestFirst ? " ORDER BY sent_ticks DESC,id" : " ORDER BY sent_ticks,id";
            if (limit.HasValue) { sql += " LIMIT ?"; parameters.Add(limit.Value); }
            return DecodeRows(_connection.Query(sql, parameters.ToArray()));
        }
    }

    public ArchiveCounts Count()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            return new ArchiveCounts(ParseLong(_connection.Query("SELECT count(*) FROM messages")[0][0]!), ParseLong(_connection.Query("SELECT count(*) FROM observations")[0][0]!));
        }
    }

    /// <summary>Local metadata only: counts and timestamp bounds, never message payloads.</summary>
    public ArchiveRangeSummary GetRangeSummary(QueryScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        lock (_sync)
        {
            ThrowIfDisposed();
            var groupIds = scope.GroupIds.Order(StringComparer.Ordinal).ToArray();
            var placeholders = string.Join(',', groupIds.Select(_ => '?'));
            var parameters = groupIds.Cast<object?>().ToList();
            parameters.Add(scope.StartUtcInclusive.UtcTicks);
            parameters.Add(scope.EndUtcExclusive.UtcTicks);
            var row = _connection.Query(
                $"SELECT count(*),min(sent_ticks),max(sent_ticks) FROM messages WHERE group_id IN ({placeholders}) AND sent_ticks>=? AND sent_ticks<?",
                parameters.ToArray())[0];
            return DecodeRangeSummary(row);
        }
    }

    /// <summary>
    /// Local UI metadata for explicitly selected groups across their archived
    /// dates. This does not read source text, authorize AI, or change any scope.
    /// </summary>
    public ArchiveRangeSummary GetSelectedGroupRangeSummary(IReadOnlyCollection<string> groupIds)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        if (groupIds.Count is < 1 or > ConversationLimits.MaximumSelected)
            throw new ArgumentException("Choose a bounded set of conversations for local archive metadata.", nameof(groupIds));
        // Reuse the established bounded opaque-ID normalization rules only.
        // These sentinel dates are deliberately not applied to the metadata SQL.
        var validated = new QueryScope(groupIds, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddTicks(1));
        lock (_sync)
        {
            ThrowIfDisposed();
            var selectedIds = validated.GroupIds.Order(StringComparer.Ordinal).ToArray();
            var placeholders = string.Join(',', selectedIds.Select(_ => '?'));
            var row = _connection.Query(
                $"SELECT count(*),min(sent_ticks),max(sent_ticks) FROM messages WHERE group_id IN ({placeholders})",
                selectedIds.Cast<object?>().ToArray())[0];
            return DecodeRangeSummary(row);
        }
    }

    private static ArchiveRangeSummary DecodeRangeSummary(string?[] row) => new(
        ParseLong(row[0]!),
        row[1] is null ? null : new DateTimeOffset(ParseLong(row[1]!), TimeSpan.Zero),
        row[2] is null ? null : new DateTimeOffset(ParseLong(row[2]!), TimeSpan.Zero));

    /// <summary>First archived timestamp for each conversation with messages, including private conversations.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset> ReadEarliestMessageTimes()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            return _connection.Query("SELECT group_id,min(sent_ticks) FROM messages INDEXED BY message_scope GROUP BY group_id")
                .ToDictionary(row => row[0]!, row => new DateTimeOffset(ParseLong(row[1]!), TimeSpan.Zero), StringComparer.Ordinal);
        }
    }

    public IReadOnlyList<ArchiveGroup> GetGroups()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            return _connection.Query("SELECT group_id,count(*),min(sent_ticks),max(sent_ticks) FROM messages WHERE group_id NOT LIKE 'qqdm:%' GROUP BY group_id")
                .Select(row => new ArchiveGroup(row[0]!, StoredMessageCodec.Decode(_connection.Query("SELECT payload FROM messages WHERE group_id=? ORDER BY sent_ticks DESC LIMIT 1", row[0]!)[0][0]!).GroupDisplayName,
                    ParseLong(row[1]!), new DateTimeOffset(ParseLong(row[2]!), TimeSpan.Zero), new DateTimeOffset(ParseLong(row[3]!), TimeSpan.Zero))).ToArray();
        }
    }

    public string? GetState(string name)
    {
        lock (_sync) { ThrowIfDisposed(); return _connection.Query("SELECT payload FROM app_state WHERE name=?", name).FirstOrDefault()?[0]; }
    }

    public void SetState(string name, string payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 100 || payload.Length > 1024 * 1024) throw new ArgumentException("State is too large.");
        Write(Encoding.UTF8.GetByteCount(payload) * 3L + 65536, () =>
        {
            lock (_sync) { ThrowIfDisposed(); _connection.Execute("INSERT INTO app_state VALUES(?,?) ON CONFLICT(name) DO UPDATE SET payload=excluded.payload", name, payload); return true; }
        });
    }

    public void RecordCoverage(string groupId, DateTimeOffset start, DateTimeOffset end, string kind, string status, DateTimeOffset? observedAt = null)
    {
        if (end <= start) throw new ArgumentException("Coverage end must be after its start.");
        Write(65536, () =>
        {
            lock (_sync) { ThrowIfDisposed(); _connection.Execute("INSERT INTO coverage(id,group_id,start_ticks,end_ticks,kind,status,observed_ticks) VALUES(?,?,?,?,?,?,?)", Guid.NewGuid().ToString("N"), groupId, start.UtcTicks, end.UtcTicks, kind, status, (observedAt ?? DateTimeOffset.UtcNow).UtcTicks); return true; }
        });
    }

    public IReadOnlyList<(string GroupId, DateTimeOffset StartUtc, DateTimeOffset EndUtc, string Kind, string Status, DateTimeOffset? ObservedAtUtc)> GetCoverage()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            return _connection.Query("SELECT group_id,start_ticks,end_ticks,kind,status,observed_ticks FROM coverage ORDER BY start_ticks")
                .Select(row => (row[0]!, new DateTimeOffset(ParseLong(row[1]!), TimeSpan.Zero), new DateTimeOffset(ParseLong(row[2]!), TimeSpan.Zero), row[3]!, row[4]!, row[5] is null ? (DateTimeOffset?)null : new DateTimeOffset(ParseLong(row[5]!), TimeSpan.Zero))).ToArray();
        }
    }

    private T Write<T>(long bytes, Func<T> action, StorageWriteKind writeKind = StorageWriteKind.Database) => _runtime is null ? action() : _runtime.WriteGate.Execute(writeKind, bytes, () =>
    {
        ManagedPathGuard.ValidateExistingPathChain(_runtime.Layout, _runtime.Database);
        return action();
    });
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
    private static long ParseLong(string value) => long.Parse(value, CultureInfo.InvariantCulture);
    private static IReadOnlyList<CanonicalMessage> DecodeRows(IReadOnlyList<string?[]> rows) => rows.Select(row => StoredMessageCodec.Decode(row[0]!)).ToArray();
    private static string ContentHash(CanonicalMessage message) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        message.MessageId, message.GroupId, message.SenderId, message.ServerTimestampUtc,
        Elements = message.Elements.Select(element => new { element.Position, element.Kind, element.Text, Attributes = OriginalAttributes(element).ToArray() })
    })));

    private static IEnumerable<KeyValuePair<string, string>> OriginalAttributes(MessageElement element) =>
        element.Attributes.Where(pair =>
            !((element.Kind is MessageElementKind.Image or MessageElementKind.File) && pair.Key == "url"))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal);

    private static bool HasCompatibleIdentity(CanonicalMessage left, CanonicalMessage right) =>
        left.Identity == right.Identity && left.GroupId == right.GroupId &&
        // Legacy group payloads may acquire verified account metadata. A known
        // account-qualified conversation can never be changed to another one.
        (left.Conversation is null || right.Conversation is null || left.Conversation == right.Conversation);

    private static bool HasSameOriginalContent(CanonicalMessage left, CanonicalMessage right)
    {
        if (!HasCompatibleIdentity(left, right) || left.SenderId != right.SenderId ||
            left.ServerTimestampUtc != right.ServerTimestampUtc || left.Elements.Count != right.Elements.Count)
            return false;
        for (var index = 0; index < left.Elements.Count; index++)
        {
            var first = left.Elements[index];
            var second = right.Elements[index];
            if (first.Position != second.Position || first.Kind != second.Kind ||
                (first.Text != second.Text && !IsUnnamedFilePlaceholderPair(first, second)) ||
                !OriginalAttributes(first).SequenceEqual(OriginalAttributes(second)))
                return false;
        }
        return true;
    }

    // Before NapCat's file-name field was read, every file element was stored as this
    // placeholder. A later read with the real name is the same source message, not a
    // content conflict; the archived original stays unchanged.
    private const string UnnamedFileText = "[文件 未命名文件]";
    private static bool IsUnnamedFilePlaceholderPair(MessageElement first, MessageElement second) =>
        first.Kind == MessageElementKind.File && second.Kind == MessageElementKind.File &&
        (first.Text == UnnamedFileText || second.Text == UnnamedFileText) &&
        first.Text.StartsWith("[文件 ", StringComparison.Ordinal) && second.Text.StartsWith("[文件 ", StringComparison.Ordinal);

    public void Dispose()
    {
        lock (_sync) { if (_disposed) return; _disposed = true; _connection.Dispose(); }
    }
}
