using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Storage;

public enum ArchiveTimelineReceiptState { Finished, Attempted, Paused, Failed }
public enum ArchiveTimelineReason { None, ContentConflict, SourceUnavailable, StorageDenied, InvalidData, AccessDenied, StorageIo, StateInvalid, Unknown,
    CursorMissing, CursorRepeated, Incomplete, SourceTimeout, SourceTransport, SourceHttpRejected, SourceApiRejected, SourceUnsupported,
    SourceInvalidResponse, SourceNoHistoryAnchor, SourceEmptyConversation }
public sealed record ArchiveTimelineConversation(string ScopeKey, string DisplayName);
public sealed record ArchiveTimelineBucket(string ScopeKey, int Index, long Messages, long Conflicts);
public sealed record ArchiveTimelineReceipt(string ScopeKey, DateTimeOffset StartUtc, DateTimeOffset EndUtc,
    ArchiveTimelineReceiptState State, ArchiveTimelineReason Reason, DateTimeOffset? ObservedUtc);
public sealed record ArchiveCoverageTimeline(string AccountId, DateTimeOffset StartUtc, DateTimeOffset EndUtc,
    int BucketCount, IReadOnlyList<ArchiveTimelineConversation> Conversations,
    IReadOnlyList<ArchiveTimelineBucket> Buckets, IReadOnlyList<ArchiveTimelineReceipt> Receipts);

public sealed partial class EncryptedMessageArchive
{
    public const string TimelineOutcomeKind = "coverage-timeline-outcome-v1";
    public const int MaximumTimelineBuckets = 192;
    public const string TimelineFinishedKind = "napcat-source-request-finished-v1";
    public const string TimelineFinishedStatus = "来源请求已翻至起点或来源末尾；不代表QQ历史完整。";
    private const int MaximumTimelineReceipts = 50_000;
    private bool _timelineIndexAttempted;

    /// <summary>Bounded metadata only: no original body, sender, URL or alternate content is selected.</summary>
    public ArchiveCoverageTimeline ReadCoverageTimeline(QueryScope scope, int bucketCount = 24,
        CancellationToken token = default, bool includeMessageCounts = true)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (bucketCount is < 1 or > MaximumTimelineBuckets) throw new ArgumentOutOfRangeException(nameof(bucketCount));
        token.ThrowIfCancellationRequested();
        PrepareTimelineIndexOnce();
        lock (_sync)
        {
            ThrowIfDisposed();
            token.ThrowIfCancellationRequested();
            var account = ReadBoundAccount() ?? throw new InvalidOperationException("Timeline requires a verified archive account.");
            var ids = scope.GroupIds.Order(StringComparer.Ordinal).ToArray();
            var names = new List<ArchiveTimelineConversation>();
            var counts = new Dictionary<(string Key, int Index), (long Messages, long Conflicts)>();
            var receipts = new List<ArchiveTimelineReceipt>();
            var start = scope.StartUtcInclusive.UtcTicks;
            var end = scope.EndUtcExclusive.UtcTicks;
            var step = Math.Max(1, (end - start + bucketCount - 1) / bucketCount);
            foreach (var batch in ids.Chunk(ConversationScopeBatchSize))
            {
                token.ThrowIfCancellationRequested();
                // QueryScope has validated the key syntax. The catalog query below validates ownership.
                foreach (var id in batch) EnsurePrivateScopeBelongsToAccount(id, account);
                var slots = string.Join(',', batch.Select(_ => '?'));
                var identityParameters = batch.Cast<object?>().Append(account).ToArray();
                var catalog = _connection.Query($"SELECT scope_key,display_name FROM conversations WHERE scope_key IN ({slots}) AND account_id=?", identityParameters);
                if (catalog.Count != batch.Length) throw new InvalidOperationException("Timeline scope is not in the verified catalog.");
                names.AddRange(catalog.Select(row => new ArchiveTimelineConversation(row[0]!, row[1]!)));
                if (includeMessageCounts)
                {
                    var parameters = new List<object?> { start, step };
                    parameters.AddRange(batch); parameters.Add(start); parameters.Add(end);
                    foreach (var row in _connection.Query($"SELECT group_id,(sent_ticks-?)/?,COUNT(*) FROM messages WHERE group_id IN ({slots}) AND sent_ticks>=? AND sent_ticks<? GROUP BY group_id,(sent_ticks-?)/?",
                        parameters.Concat(new object?[] { start, step }).ToArray()))
                        counts[(row[0]!, checked((int)ParseLong(row[1]!)))] = (ParseLong(row[2]!), 0);
                    foreach (var row in _connection.Query($"SELECT group_id,(sent_ticks-?)/?,COUNT(DISTINCT message_id) FROM history_content_conflicts WHERE group_id IN ({slots}) AND sent_ticks>=? AND sent_ticks<? GROUP BY group_id,(sent_ticks-?)/?",
                        parameters.Concat(new object?[] { start, step }).ToArray()))
                    {
                        var key = (row[0]!, checked((int)ParseLong(row[1]!)));
                        counts[key] = (counts.GetValueOrDefault(key).Messages, ParseLong(row[2]!));
                    }
                }
                var coverageParameters = batch.Cast<object?>().ToList();
                coverageParameters.Add(start); coverageParameters.Add(end);
                coverageParameters.Add(TimelineFinishedKind); coverageParameters.Add(TimelineOutcomeKind);
                coverageParameters.Add("napcat-conversation-backfill"); coverageParameters.Add(MaximumTimelineReceipts + 1);
                foreach (var row in _connection.Query($"SELECT group_id,start_ticks,end_ticks,kind,status,observed_ticks FROM coverage WHERE group_id IN ({slots}) AND end_ticks>? AND start_ticks<? AND kind IN (?,?,?) ORDER BY start_ticks LIMIT ?", coverageParameters.ToArray()))
                {
                    token.ThrowIfCancellationRequested();
                    if (TryReadTimelineReceipt(row, out var receipt)) receipts.Add(receipt!);
                    if (receipts.Count > MaximumTimelineReceipts) throw new InvalidDataException("Timeline metadata exceeds its bounded display limit.");
                }
            }
            token.ThrowIfCancellationRequested();
            return new(account, scope.StartUtcInclusive, scope.EndUtcExclusive, bucketCount,
                names.AsReadOnly(), counts.Select(pair => new ArchiveTimelineBucket(pair.Key.Key, pair.Key.Index,
                    pair.Value.Messages, pair.Value.Conflicts)).ToArray(), receipts.AsReadOnly());
        }
    }

    /// <summary>Closed terminal outcome only. A running/purple state is never persisted.</summary>
    public void RecordCoverageTimelineOutcome(string scopeKey, DateTimeOffset start, DateTimeOffset end,
        ArchiveTimelineReceiptState state, ArchiveTimelineReason reason)
    {
        if (state is not (ArchiveTimelineReceiptState.Paused or ArchiveTimelineReceiptState.Failed) || !Enum.IsDefined(reason))
            throw new ArgumentException("Only a closed timeline outcome may be stored.");
        ValidateCheckpoint(scopeKey, start, end);
        lock (_sync)
        {
            ThrowIfDisposed();
            if (ReadBoundAccount() is null || _connection.Query("SELECT 1 FROM conversations WHERE scope_key=? AND account_id=?", scopeKey, ReadBoundAccount()).Count != 1)
                throw new InvalidOperationException("Timeline outcome scope is not verified.");
            EnsureScopeBelongsToAccount(scopeKey);
        }
        RecordCoverage(scopeKey, start, end, TimelineOutcomeKind, state + ":" + reason);
    }

    private void PrepareTimelineIndexOnce()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_timelineIndexAttempted) return;
            _timelineIndexAttempted = true;
        }
        // Optional performance index; a denied index write does not turn a read-only status display into a startup failure.
        try { Write(16L * 1024 * 1024, () => { lock (_sync) { ThrowIfDisposed(); _connection.Execute("CREATE INDEX IF NOT EXISTS timeline_coverage_scope ON coverage(group_id,start_ticks,end_ticks)"); return true; } }); }
        catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException) { }
    }

    private static bool TryReadTimelineReceipt(string?[] row, out ArchiveTimelineReceipt? receipt)
    {
        receipt = null;
        var start = new DateTimeOffset(ParseLong(row[1]!), TimeSpan.Zero);
        var end = new DateTimeOffset(ParseLong(row[2]!), TimeSpan.Zero);
        if (end <= start) return false;
        ArchiveTimelineReceiptState state;
        var reason = ArchiveTimelineReason.None;
        if (row[3] == TimelineFinishedKind && row[4] == TimelineFinishedStatus) state = ArchiveTimelineReceiptState.Finished;
        else if (row[3] == "napcat-conversation-backfill") state = ArchiveTimelineReceiptState.Attempted;
        else if (row[3] == TimelineOutcomeKind)
        {
            var parts = row[4]!.Split(':');
            if (parts.Length != 2 || !Enum.TryParse(parts[0], out state) || !Enum.TryParse(parts[1], out reason) ||
                state is not (ArchiveTimelineReceiptState.Paused or ArchiveTimelineReceiptState.Failed) || !Enum.IsDefined(reason)) return false;
        }
        else return false;
        receipt = new(row[0]!, start, end, state, reason, ParseTimestamp(row[5]));
        return true;
    }
}
