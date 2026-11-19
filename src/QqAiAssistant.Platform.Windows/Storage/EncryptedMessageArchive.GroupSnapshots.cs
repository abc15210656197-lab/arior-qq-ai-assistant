using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class EncryptedMessageArchive : IGroupMessageSnapshotStore
{
    public const int MaximumGroupSnapshotPageMessages = 512;
    public const int MaximumGroupSnapshotPagePayloadBytes = 8 * 1024 * 1024;

    public GroupMessageReadSnapshot CreateGroupReadSnapshot(string accountId, QueryScope scope,
        CancellationToken cancellationToken = default)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.GroupIds.Count != 1 || scope.GroupIds.Single().StartsWith("qqdm:", StringComparison.Ordinal))
            throw new ArgumentException("A group snapshot requires exactly one authorized group, never a private conversation.", nameof(scope));
        cancellationToken.ThrowIfCancellationRequested();
        var groupId = scope.GroupIds.Single();
        var arguments = new object?[] { groupId, scope.StartUtcInclusive.UtcTicks, scope.EndUtcExclusive.UtcTicks };
        long plannedBytes;
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            // Reserve room for ordinary ingestion between this estimate and the write gate.
            // The second estimate still rejects an unexpectedly large concurrent backfill.
            plannedBytes = checked(GroupSnapshotWriteEstimate(arguments) + 1024 * 1024);
        }

        return Write(plannedBytes, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                RequireBoundAccount(accountId);
                cancellationToken.ThrowIfCancellationRequested();
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    // Freeze membership, rather than only max(rowid): SQLite may reuse a deleted
                    // high rowid for a later backfill. No newly inserted message can join this set.
                    if (GroupSnapshotWriteEstimate(arguments) > plannedBytes)
                        throw new InvalidOperationException("归档在建立快照前发生变化，请重新建立快照。");
                    InitializeGroupSnapshotStorage();
                    var summary = _connection.Query("""
                        SELECT count(*),min(sent_ticks),max(sent_ticks) FROM messages
                        WHERE group_id=? AND sent_ticks>=? AND sent_ticks<?
                        """, arguments)[0];
                    var count = ParseLong(summary[0]!);
                    var snapshot = new GroupMessageReadSnapshot(Guid.NewGuid().ToString("N"), accountId, groupId,
                        scope.StartUtcInclusive, scope.EndUtcExclusive, DateTimeOffset.UtcNow, count,
                        GroupSnapshotTime(summary[1]), GroupSnapshotTime(summary[2]), count);
                    _connection.Execute("""
                        INSERT INTO group_message_read_snapshots
                        (snapshot_id,account_id,group_id,start_ticks,end_ticks,created_ticks,total_messages,earliest_ticks,latest_ticks)
                        VALUES(?,?,?,?,?,?,?,?,?)
                        """, snapshot.SnapshotId, accountId, groupId, snapshot.StartUtc.UtcTicks, snapshot.EndUtc.UtcTicks,
                        snapshot.CreatedAtUtc.UtcTicks, count, snapshot.EarliestAtUtc?.UtcTicks, snapshot.LatestAtUtc?.UtcTicks);
                    _connection.Execute("""
                        INSERT INTO group_message_read_snapshot_entries(snapshot_id,sequence,message_id,sent_ticks,content_hash)
                        SELECT ?,row_number() OVER (ORDER BY sent_ticks,id),id,sent_ticks,content_hash FROM messages
                        WHERE group_id=? AND sent_ticks>=? AND sent_ticks<?
                        """, snapshot.SnapshotId, groupId, snapshot.StartUtc.UtcTicks, snapshot.EndUtc.UtcTicks);
                    if (_connection.Changes != count) throw new GroupMessageSnapshotChangedException();
                    cancellationToken.ThrowIfCancellationRequested();
                    _connection.Execute("COMMIT");
                    return snapshot;
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
        });
    }

    public GroupMessageReadSnapshot GetGroupReadSnapshot(string accountId, QueryScope authorizedScope, string snapshotId,
        CancellationToken cancellationToken = default)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        ArgumentNullException.ThrowIfNull(authorizedScope);
        ValidateGroupSnapshotId(snapshotId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            cancellationToken.ThrowIfCancellationRequested();
            return ReadGroupSnapshotMetadata(accountId, authorizedScope, snapshotId);
        }
    }

    public GroupMessageSnapshotPage ReadGroupSnapshotPage(string accountId, QueryScope authorizedScope, string snapshotId,
        long afterSequence = 0, int maximumMessages = 256, int maximumPayloadBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        ArgumentNullException.ThrowIfNull(authorizedScope);
        ValidateGroupSnapshotId(snapshotId);
        if (afterSequence < 0) throw new ArgumentOutOfRangeException(nameof(afterSequence));
        if (maximumMessages is < 1 or > MaximumGroupSnapshotPageMessages)
            throw new ArgumentOutOfRangeException(nameof(maximumMessages));
        if (maximumPayloadBytes is < 1 or > MaximumGroupSnapshotPagePayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumPayloadBytes));
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            cancellationToken.ThrowIfCancellationRequested();
            _connection.Execute("BEGIN");
            try
            {
                var snapshot = ReadGroupSnapshotMetadata(accountId, authorizedScope, snapshotId);
                if (afterSequence > snapshot.UpperSequence)
                    throw new ArgumentOutOfRangeException(nameof(afterSequence));
                var page = ReadGroupSnapshotPageCore(snapshot, authorizedScope, afterSequence,
                    maximumMessages, maximumPayloadBytes, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                _connection.Execute("COMMIT");
                return page;
            }
            catch { _connection.Execute("ROLLBACK"); throw; }
        }
    }

    private GroupMessageSnapshotPage ReadGroupSnapshotPageCore(GroupMessageReadSnapshot snapshot, QueryScope scope,
        long afterSequence, int maximumMessages, int maximumPayloadBytes, CancellationToken token, bool context = false)
    {
        if (afterSequence == snapshot.UpperSequence) return new([], afterSequence, true, 0);
        var entries = context ? "group_message_read_snapshot_context" : "group_message_read_snapshot_entries";
        // Inspect bounded metadata before loading source text. A missing member is an error,
        // not a shorter page: JOIN filtering must never quietly skip a deleted original.
        var metadata = _connection.Query($"""
            SELECT e.sequence,e.message_id,e.sent_ticks,e.content_hash,
                   m.group_id,m.sent_ticks,m.content_hash,length(CAST(m.payload AS BLOB)),m.sender_id
            FROM {entries} e LEFT JOIN messages m ON m.id=e.message_id
            WHERE e.snapshot_id=? AND e.sequence>? ORDER BY e.sequence LIMIT ?
            """, snapshot.SnapshotId, afterSequence, maximumMessages);
        if (metadata.Count != Math.Min(maximumMessages, snapshot.UpperSequence - afterSequence))
            throw new GroupMessageSnapshotChangedException();
        long bytes = 0;
        var selected = new List<string?[]>(metadata.Count);
        foreach (var row in metadata)
        {
            token.ThrowIfCancellationRequested();
            var expectedSequence = afterSequence + selected.Count + 1;
            if (ParseLong(row[0]!) != expectedSequence || row[1] is null || row[4] != snapshot.GroupId ||
                row[2] != row[5] || row[3] != row[6] || row[7] is null || row[8] is null ||
                !scope.Contains(row[4]!, new DateTimeOffset(ParseLong(row[2]!), TimeSpan.Zero)))
                throw new GroupMessageSnapshotChangedException();
            var payloadBytes = ParseLong(row[7]!);
            if (payloadBytes <= 0 || payloadBytes > MaximumFullReadPayloadBytes)
                throw new GroupMessageSnapshotReadLimitException();
            if (selected.Count != 0 && bytes + payloadBytes > maximumPayloadBytes) break;
            // An oversized first message remains whole. The caller may split its content for
            // the model; returning zero rows here would permanently stall its continuation.
            selected.Add(row);
            bytes += payloadBytes;
        }
        var nextSequence = afterSequence + selected.Count;
        var payloads = _connection.Query($"""
            SELECT e.sequence,m.id,m.payload FROM {entries} e
            JOIN messages m ON m.id=e.message_id
            WHERE e.snapshot_id=? AND e.sequence>? AND e.sequence<=?
              AND m.group_id=? AND m.sent_ticks>=? AND m.sent_ticks<?
            ORDER BY e.sequence
            """, snapshot.SnapshotId, afterSequence, nextSequence, snapshot.GroupId,
            snapshot.StartUtc.UtcTicks, snapshot.EndUtc.UtcTicks);
        if (payloads.Count != selected.Count) throw new GroupMessageSnapshotChangedException();
        var messages = new List<CanonicalMessage>(payloads.Count);
        for (var index = 0; index < payloads.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var row = payloads[index];
            var expected = selected[index];
            if (row[0] != expected[0] || row[1] != expected[1] || row[2] is null)
                throw new GroupMessageSnapshotChangedException();
            CanonicalMessage message;
            try { message = StoredMessageCodec.Decode(row[2]!); }
            catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
            { throw new GroupMessageSnapshotChangedException(); }
            if (message.MessageId != expected[1] || message.GroupId != snapshot.GroupId ||
                message.ServerTimestampUtc.UtcTicks != ParseLong(expected[2]!) || message.SenderId != expected[8] ||
                !scope.Contains(message.GroupId, message.ServerTimestampUtc) ||
                message.Conversation is { } conversation &&
                    (conversation.Kind != ConversationKind.Group || conversation.AccountId != snapshot.AccountId))
                throw new GroupMessageSnapshotChangedException();
            messages.Add(message);
        }
        return new(messages.AsReadOnly(), nextSequence, nextSequence == snapshot.UpperSequence, bytes);
    }

    private GroupMessageReadSnapshot ReadGroupSnapshotMetadata(string accountId, QueryScope authorizedScope, string snapshotId)
    {
        if (_connection.Query("SELECT 1 FROM sqlite_master WHERE type='table' AND name='group_message_read_snapshots'").Count == 0)
            throw new KeyNotFoundException("归档读取快照不存在，请重新建立快照。");
        var row = _connection.Query("""
            SELECT group_id,start_ticks,end_ticks,created_ticks,total_messages,earliest_ticks,latest_ticks
            FROM group_message_read_snapshots WHERE snapshot_id=? AND account_id=?
            """, snapshotId, accountId).SingleOrDefault();
        if (row is null) throw new KeyNotFoundException("归档读取快照不存在或不属于当前账号。");
        var groupId = row[0]!;
        var start = new DateTimeOffset(ParseLong(row[1]!), TimeSpan.Zero);
        var end = new DateTimeOffset(ParseLong(row[2]!), TimeSpan.Zero);
        var created = new DateTimeOffset(ParseLong(row[3]!), TimeSpan.Zero);
        var count = ParseLong(row[4]!);
        var earliest = GroupSnapshotTime(row[5]);
        var latest = GroupSnapshotTime(row[6]);
        if (groupId.StartsWith("qqdm:", StringComparison.Ordinal) || count < 0 || created == default ||
            (count == 0 ? earliest is not null || latest is not null :
                earliest is null || latest is null || earliest < start || latest >= end || earliest > latest))
            throw new GroupMessageSnapshotChangedException();
        // Do not intersect silently: a narrower authorization cannot produce a falsely complete
        // result for the old snapshot. The caller must obtain a newly authorized snapshot.
        var snapshotScope = new QueryScope([groupId], start, end);
        if (!snapshotScope.IsCoverageSubsetOf(authorizedScope))
            throw new UnauthorizedAccessException("当前授权不再覆盖这份归档快照，已停止读取。");
        return ReadGroupSnapshotDeltaMetadata(new(snapshotId, accountId, groupId, start, end, created, count, earliest, latest, count));
    }

    private long GroupSnapshotWriteEstimate(object?[] arguments)
    {
        var row = _connection.Query("""
            SELECT coalesce(sum(length(CAST(id AS BLOB))+length(CAST(content_hash AS BLOB))+128),0)
            FROM messages WHERE group_id=? AND sent_ticks>=? AND sent_ticks<?
            """, arguments)[0];
        return checked(ParseLong(row[0]!) * 4L + 1024 * 1024);
    }

    private void InitializeGroupSnapshotStorage()
    {
        _connection.Execute("""
            CREATE TABLE IF NOT EXISTS group_message_read_snapshots(
                snapshot_id TEXT PRIMARY KEY,account_id TEXT NOT NULL,group_id TEXT NOT NULL,
                start_ticks INTEGER NOT NULL,end_ticks INTEGER NOT NULL,created_ticks INTEGER NOT NULL,
                total_messages INTEGER NOT NULL,earliest_ticks INTEGER,latest_ticks INTEGER)
            """);
        _connection.Execute("""
            CREATE TABLE IF NOT EXISTS group_message_read_snapshot_entries(
                snapshot_id TEXT NOT NULL REFERENCES group_message_read_snapshots(snapshot_id) ON DELETE CASCADE,
                sequence INTEGER NOT NULL,message_id TEXT NOT NULL,sent_ticks INTEGER NOT NULL,content_hash TEXT NOT NULL,
                PRIMARY KEY(snapshot_id,sequence),UNIQUE(snapshot_id,message_id))
            """);
    }

    private static DateTimeOffset? GroupSnapshotTime(string? ticks) => ticks is null ? null : new(ParseLong(ticks), TimeSpan.Zero);

    private static void ValidateGroupSnapshotId(string snapshotId)
    {
        if (!Guid.TryParseExact(snapshotId, "N", out _))
            throw new ArgumentException("Invalid group snapshot continuation identifier.", nameof(snapshotId));
    }
}
