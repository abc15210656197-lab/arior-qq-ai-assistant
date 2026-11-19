using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class EncryptedMessageArchive
{
    // Candidates for the carry-over context of an incremental read; the reader keeps the newest that fit one batch.
    public const int GroupSnapshotContextLimit = 200;

    // Follow the committed membership chain, rather than a sent-time cutoff or SQLite rowid.
    // Backfills may arrive with old timestamps, and deletion can allow rowid reuse.
    private const string GroupSnapshotAncestrySql = """
        WITH RECURSIVE lineage(snapshot_id,depth) AS MATERIALIZED (
            SELECT ?,0 UNION ALL
            SELECT d.previous_snapshot_id,lineage.depth+1
            FROM lineage JOIN group_message_snapshot_deltas d ON d.snapshot_id=lineage.snapshot_id
        ), latest_coverage AS MATERIALIZED (
            SELECT message_id,content_hash FROM (
                SELECT e.message_id,e.content_hash,row_number() OVER (PARTITION BY e.message_id ORDER BY lineage.depth) AS revision
                FROM lineage CROSS JOIN group_message_read_snapshot_entries e ON e.snapshot_id=lineage.snapshot_id
            ) WHERE revision=1
        )
        """;

    private const string SingleGroupSnapshotAncestrySql = """
        WITH latest_coverage AS (
            SELECT message_id,content_hash FROM group_message_read_snapshot_entries WHERE snapshot_id=?
        )
        """;

    private const string GroupSnapshotDeltaCandidatesSql = """
        , candidates AS (
            SELECT m.id,m.sent_ticks,m.content_hash,covered.content_hash AS previous_hash FROM messages m
            LEFT JOIN latest_coverage covered ON covered.message_id=m.id
            WHERE m.group_id=? AND m.sent_ticks>=? AND m.sent_ticks<?
        )
        """;

    public GroupMessageReadSnapshot CreateIncrementalGroupReadSnapshot(string accountId, QueryScope scope,
        string previousSnapshotId, DateTimeOffset? newMessagesSinceUtc = null, CancellationToken cancellationToken = default)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        ArgumentNullException.ThrowIfNull(scope);
        ValidateGroupSnapshotId(previousSnapshotId);
        if (!scope.AllowContext || scope.GroupIds.Count != 1 ||
            scope.GroupIds.Single().StartsWith("qqdm:", StringComparison.Ordinal))
            throw new ArgumentException("An incremental group snapshot requires one authorized group with context.", nameof(scope));
        if (newMessagesSinceUtc is { } since && (since < scope.StartUtcInclusive || since >= scope.EndUtcExclusive))
            throw new ArgumentOutOfRangeException(nameof(newMessagesSinceUtc));
        cancellationToken.ThrowIfCancellationRequested();
        var groupId = scope.GroupIds.Single();
        var lower = newMessagesSinceUtc?.UtcTicks ?? scope.StartUtcInclusive.UtcTicks;
        var arguments = new object?[] { previousSnapshotId, groupId, lower, scope.EndUtcExclusive.UtcTicks };
        long plannedBytes;
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            _ = ReadGroupSnapshotMetadata(accountId, scope, previousSnapshotId);
            plannedBytes = checked(EstimateGroupSnapshotDelta(arguments) + 1024 * 1024);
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
                    var previous = ReadGroupSnapshotMetadata(accountId, scope, previousSnapshotId);
                    InitializeGroupSnapshotDeltaStorage();
                    var snapshotId = Guid.NewGuid().ToString("N");
                    var created = DateTimeOffset.UtcNow;
                    var row = MeasureGroupSnapshotDelta(arguments, GroupSnapshotAncestrySql);
                    var count = ParseLong(row[0]!);
                    var earliest = GroupSnapshotTime(row[1]);
                    var latest = GroupSnapshotTime(row[2]);
                    var coveredMessageCount = checked(previous.CoveredMessageCount + ParseLong(row[3]!));
                    if (DeltaStorageBytes(row) > plannedBytes)
                        throw new GroupMessageSnapshotChangedException();
                    var snapshot = new GroupMessageReadSnapshot(snapshotId, accountId, groupId,
                        scope.StartUtcInclusive, scope.EndUtcExclusive, created, count, earliest, latest, count)
                    {
                        PreviousSnapshotId = previousSnapshotId,
                        NewMessagesSinceUtc = newMessagesSinceUtc?.ToUniversalTime(),
                        CoveredMessageCount = coveredMessageCount,
                        CoveredEarliestAtUtc = previous.CoveredEarliestAtUtc is not { } first || earliest is not null && earliest < first
                            ? earliest : first,
                        CoveredLatestAtUtc = previous.CoveredLatestAtUtc is not { } last || latest is not null && latest > last
                            ? latest : last
                    };
                    _connection.Execute("""
                        INSERT INTO group_message_read_snapshots
                        (snapshot_id,account_id,group_id,start_ticks,end_ticks,created_ticks,total_messages,earliest_ticks,latest_ticks)
                        VALUES(?,?,?,?,?,?,?,?,?)
                        """, snapshotId, accountId, groupId, snapshot.StartUtc.UtcTicks, snapshot.EndUtc.UtcTicks,
                        created.UtcTicks, count, earliest?.UtcTicks, latest?.UtcTicks);
                    _connection.Execute(GroupSnapshotAncestrySql + GroupSnapshotDeltaCandidatesSql + """
                        INSERT INTO group_message_read_snapshot_entries(snapshot_id,sequence,message_id,sent_ticks,content_hash)
                        SELECT ?,row_number() OVER (ORDER BY sent_ticks,id),id,sent_ticks,content_hash
                        FROM candidates WHERE previous_hash IS NOT content_hash
                        """, [..arguments, snapshotId]);
                    if (_connection.Changes != count) throw new GroupMessageSnapshotChangedException();

                    if (count > 0)
                        _connection.Execute(GroupSnapshotAncestrySql + """
                            INSERT INTO group_message_read_snapshot_context(snapshot_id,sequence,message_id,sent_ticks,content_hash)
                            SELECT ?,row_number() OVER (ORDER BY m.sent_ticks DESC,m.id DESC),m.id,m.sent_ticks,m.content_hash
                            FROM messages m
                            JOIN latest_coverage covered ON covered.message_id=m.id AND covered.content_hash=m.content_hash
                            WHERE m.group_id=? AND m.sent_ticks>=? AND m.sent_ticks<?
                            ORDER BY m.sent_ticks DESC,m.id DESC LIMIT ?
                            """, previousSnapshotId, snapshotId, groupId, scope.StartUtcInclusive.UtcTicks, previous.EndUtc.UtcTicks,
                            GroupSnapshotContextLimit);
                    var contextCount = count == 0 ? 0 : _connection.Changes;
                    _connection.Execute("""
                        INSERT INTO group_message_snapshot_deltas
                        (snapshot_id,previous_snapshot_id,new_since_ticks,covered_messages,covered_earliest_ticks,covered_latest_ticks,context_messages)
                        VALUES(?,?,?,?,?,?,?)
                        """, snapshotId, previousSnapshotId, snapshot.NewMessagesSinceUtc?.UtcTicks, coveredMessageCount,
                        snapshot.CoveredEarliestAtUtc?.UtcTicks, snapshot.CoveredLatestAtUtc?.UtcTicks, contextCount);
                    cancellationToken.ThrowIfCancellationRequested();
                    _connection.Execute("COMMIT");
                    return snapshot;
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
        });
    }

    public IReadOnlyList<CanonicalMessage> ReadGroupSnapshotContext(string accountId, QueryScope authorizedScope, string snapshotId,
        CancellationToken cancellationToken = default)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        ArgumentNullException.ThrowIfNull(authorizedScope);
        ValidateGroupSnapshotId(snapshotId);
        if (!authorizedScope.AllowContext) throw new UnauthorizedAccessException("当前范围未授权读取上下文。");
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            cancellationToken.ThrowIfCancellationRequested();
            _connection.Execute("BEGIN");
            try
            {
                var snapshot = ReadGroupSnapshotMetadata(accountId, authorizedScope, snapshotId);
                var count = snapshot.PreviousSnapshotId is null ? 0 : ParseLong(_connection.Query("""
                    SELECT context_messages FROM group_message_snapshot_deltas WHERE snapshot_id=?
                    """, snapshotId).Single()[0]!);
                if (count is < 0 or > GroupSnapshotContextLimit) throw new GroupMessageSnapshotChangedException();
                var page = ReadGroupSnapshotPageCore(snapshot with { UpperSequence = count }, authorizedScope,
                    0, GroupSnapshotContextLimit, MaximumGroupSnapshotPagePayloadBytes, cancellationToken, context: true);
                _connection.Execute("COMMIT");
                return page.Messages.Reverse().ToArray();
            }
            catch { _connection.Execute("ROLLBACK"); throw; }
        }
    }

    /// <summary>Locate the exact frozen original membership of a completed summary written before snapshot IDs were saved with summaries.</summary>
    public GroupMessageReadSnapshot? FindCompletedGroupReadSnapshot(string accountId, QueryScope exactScope, DateTimeOffset summaryUpdatedAt,
        long count, DateTimeOffset? earliest, DateTimeOffset? latest, CancellationToken cancellationToken = default,
        bool requireExactEnd = true)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        ArgumentNullException.ThrowIfNull(exactScope);
        if (count < 0 || exactScope.GroupIds.Count != 1 ||
            exactScope.GroupIds.Single().StartsWith("qqdm:", StringComparison.Ordinal))
            throw new ArgumentException("Invalid completed group summary description.", nameof(exactScope));
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            cancellationToken.ThrowIfCancellationRequested();
            if (!GroupSnapshotTableExists("group_message_read_snapshots")) return null;
            var originalOnly = GroupSnapshotTableExists("group_message_snapshot_deltas") ?
                "AND NOT EXISTS (SELECT 1 FROM group_message_snapshot_deltas d WHERE d.snapshot_id=s.snapshot_id)" : "";
            // Older summaries had no stored cutoff. Match their other metadata exactly
            // and accept only a unique snapshot within the currently authorized time scope.
            var endConstraint = requireExactEnd ? "s.end_ticks=?" : "s.end_ticks<=?";
            var rows = _connection.Query($"""
                SELECT s.snapshot_id FROM group_message_read_snapshots s
                WHERE s.account_id=? AND s.group_id=? AND s.start_ticks=? AND {endConstraint}
                  AND s.total_messages=? AND s.earliest_ticks IS ? AND s.latest_ticks IS ? AND s.created_ticks<=?
                  {originalOnly}
                ORDER BY s.created_ticks DESC LIMIT 2
                """, accountId, exactScope.GroupIds.Single(), exactScope.StartUtcInclusive.UtcTicks, exactScope.EndUtcExclusive.UtcTicks,
                count, earliest?.UtcTicks, latest?.UtcTicks, summaryUpdatedAt.UtcTicks);
            return rows.Count == 1 ? ReadGroupSnapshotMetadata(accountId, exactScope, rows[0][0]!) : null;
        }
    }

    private GroupMessageReadSnapshot ReadGroupSnapshotDeltaMetadata(GroupMessageReadSnapshot snapshot)
    {
        if (!GroupSnapshotTableExists("group_message_snapshot_deltas")) return snapshot;
        var row = _connection.Query("""
            SELECT previous_snapshot_id,new_since_ticks,covered_messages,covered_earliest_ticks,covered_latest_ticks
            FROM group_message_snapshot_deltas WHERE snapshot_id=?
            """, snapshot.SnapshotId).SingleOrDefault();
        if (row is null) return snapshot;
        var count = ParseLong(row[2]!);
        var earliest = GroupSnapshotTime(row[3]);
        var latest = GroupSnapshotTime(row[4]);
        if (count < snapshot.TotalMessages || (count == 0 ? earliest is not null || latest is not null :
            earliest is null || latest is null || earliest < snapshot.StartUtc || latest >= snapshot.EndUtc || earliest > latest))
            throw new GroupMessageSnapshotChangedException();
        return snapshot with
        {
            PreviousSnapshotId = row[0],
            NewMessagesSinceUtc = GroupSnapshotTime(row[1]),
            CoveredMessageCount = count,
            CoveredEarliestAtUtc = earliest,
            CoveredLatestAtUtc = latest
        };
    }

    private bool GroupSnapshotTableExists(string name) =>
        _connection.Query("SELECT 1 FROM sqlite_master WHERE type='table' AND name=?", name).Count != 0;

    private long EstimateGroupSnapshotDelta(object?[] arguments) => DeltaStorageBytes(MeasureGroupSnapshotDelta(arguments,
        GroupSnapshotTableExists("group_message_snapshot_deltas") ? GroupSnapshotAncestrySql : SingleGroupSnapshotAncestrySql));

    private string?[] MeasureGroupSnapshotDelta(object?[] arguments, string ancestry) =>
        _connection.Query(ancestry + GroupSnapshotDeltaCandidatesSql + """
            SELECT count(*),min(sent_ticks),max(sent_ticks),count(*) FILTER (WHERE previous_hash IS NULL),
              coalesce(sum(length(CAST(id AS BLOB))+length(CAST(content_hash AS BLOB))+128),0)
            FROM candidates WHERE previous_hash IS NOT content_hash
            """, arguments)[0];

    private static long DeltaStorageBytes(string?[] row) => checked(ParseLong(row[4]!) * 4L + 1024 * 1024);

    private void InitializeGroupSnapshotDeltaStorage()
    {
        _connection.Execute("""
            CREATE TABLE IF NOT EXISTS group_message_snapshot_deltas(
                snapshot_id TEXT PRIMARY KEY REFERENCES group_message_read_snapshots(snapshot_id) ON DELETE CASCADE,
                previous_snapshot_id TEXT NOT NULL REFERENCES group_message_read_snapshots(snapshot_id),
                new_since_ticks INTEGER,covered_messages INTEGER NOT NULL,covered_earliest_ticks INTEGER,covered_latest_ticks INTEGER,
                context_messages INTEGER NOT NULL)
            """);
        _connection.Execute("""
            CREATE TABLE IF NOT EXISTS group_message_read_snapshot_context(
                snapshot_id TEXT NOT NULL REFERENCES group_message_read_snapshots(snapshot_id) ON DELETE CASCADE,
                sequence INTEGER NOT NULL,message_id TEXT NOT NULL,sent_ticks INTEGER NOT NULL,content_hash TEXT NOT NULL,
                PRIMARY KEY(snapshot_id,sequence),UNIQUE(snapshot_id,message_id))
            """);
    }
}
