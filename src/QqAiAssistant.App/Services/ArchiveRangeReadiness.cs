using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed record ArchiveRequestedInterval(string ScopeKey, DateTimeOffset StartUtc, DateTimeOffset EndUtc);
public sealed record ArchiveSyncIssue(string ScopeKey, HistoryFailureCode ErrorCode, bool IsCoolingDown = false);
public sealed record ArchiveRangeReadiness(bool RequestsFinished, IReadOnlyList<ArchiveSyncIssue> Issues)
{
    public IReadOnlyList<ArchiveSyncIssue> Warnings { get; init; } = Array.Empty<ArchiveSyncIssue>();
    /// <summary>Startup window only: its conversation still had no archived message when this request ended.</summary>
    public bool HasNoArchivedMessages { get; init; }
    /// <summary>The whole window lies in the future, so no source request was sent.</summary>
    public bool NothingRequested { get; init; }
    public bool AlreadyCovered { get; init; }
    public bool BackgroundBusy { get; init; }
    /// <summary>The caller's inactivity wait expired, not a QQ request failure for each conversation.</summary>
    public bool ProgressWaitExpired { get; init; }
    /// <summary>True when question preflight reused a fresh receipt under gap-free live reception instead of re-paging QQ.</summary>
    public bool ReusedRecentSync { get; init; }
    public static ArchiveRangeReadiness Ready { get; } = new(true, []) { Warnings = Array.Empty<ArchiveSyncIssue>() };
    public static ArchiveRangeReadiness NothingToRequest { get; } = new(true, []) { NothingRequested = true };
}

/// <summary>Successful source-request receipts, not a claim that QQ retains complete history.</summary>
public interface IArchiveReadinessSession
{
    Task<ArchiveRangeReadiness> EnsureArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
        DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken);
}

public interface IQuestionArchiveReadinessSession : IArchiveReadinessSession
{
    Task<ArchiveRangeReadiness> EnsureQuestionArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
        DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken,
        bool retryFromCheckpoint = false);
}
public interface IHistoryRetrySession
{
    Task ResetHistoryRetryAsync(IReadOnlyList<string> conversationIds, CancellationToken cancellationToken);
}

public static class ArchiveRangeReadinessPlanner
{
    public const string FinishedRequestKind = "napcat-source-request-finished-v1";
    public const string FinishedRequestStatus = "来源请求已翻至起点或来源末尾；不代表QQ历史完整。";
    /// <summary>Maximum age of a finished sync receipt that may be reused under healthy, gap-free realtime reception.</summary>
    internal static readonly TimeSpan QuestionFreshReuseWindow = TimeSpan.FromSeconds(90);
    /// <summary>Safety overlap into an already-finished recent prefix when narrowing question preflight to a delta tail refresh.</summary>
    internal static readonly TimeSpan QuestionTailRefreshOverlap = TimeSpan.FromMinutes(5);

    internal static DateTimeOffset QuestionFreshStart(DateTimeOffset start, DateTimeOffset end) =>
        end - start > TimeSpan.FromHours(24) ? end.AddHours(-24) : start;

    internal sealed record QuestionFreshRefreshPlan(
        IReadOnlyList<string> ScopeKeysToRefresh,
        IReadOnlyDictionary<string, DateTimeOffset> ReusedCoveredEndUtc)
    {
        /// <summary>
        /// Per-conversation narrowed refresh start when the prefix of <c>recentScope</c> is already
        /// contiguously covered by valid Finished receipts with zero newer failures/pauses.
        /// Always keeps a 5-minute safety overlap into the finished prefix and stays inside [recentStart, end).
        /// </summary>
        public IReadOnlyDictionary<string, DateTimeOffset> TailRefreshStartUtc { get; init; } =
            new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Decides per conversation whether a question preflight can skip re-paging the recent 24h window
    /// or narrow the refresh to only the uncovered tail plus a 5-minute overlap.
    /// Fail-closed: full 0-page reuse requires healthy gap-free realtime reception and a Finished receipt
    /// within <paramref name="reuseWindow"/>; delta tail narrowing requires a contiguous Finished prefix
    /// starting at <c>recentScope.StartUtcInclusive</c> with zero newer Failed/Paused receipts.
    /// </summary>
    internal static QuestionFreshRefreshPlan PlanFreshQuestionRefresh(
        QueryScope recentScope,
        DateTimeOffset nowUtc,
        ArchiveCoverageTimeline timeline,
        bool realtimeReceivingWithoutGap,
        TimeSpan? reuseWindow = null)
    {
        ArgumentNullException.ThrowIfNull(recentScope);
        ArgumentNullException.ThrowIfNull(timeline);
        var orderedKeys = recentScope.GroupIds.Order(StringComparer.Ordinal).ToArray();
        var window = reuseWindow ?? QuestionFreshReuseWindow;
        if (orderedKeys.Length == 0)
            return new(orderedKeys, new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal));

        var allMissing = StartupHistoryReusePolicy.Missing(recentScope, recentScope.EndUtcExclusive, timeline, recheckConflicts: false)
            .ToLookup(gap => gap.ScopeKey, StringComparer.Ordinal);
        var receiptsByKey = timeline.Receipts.ToLookup(receipt => receipt.ScopeKey, StringComparer.Ordinal);
        var clockSkewAllowance = TimeSpan.FromSeconds(5);
        var minCoveredEnd = window > TimeSpan.Zero ? recentScope.EndUtcExclusive - window : DateTimeOffset.MaxValue;

        var toRefresh = new List<string>();
        var reused = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var tailStarts = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var key in orderedKeys)
        {
            var keyReceipts = receiptsByKey[key];
            if (realtimeReceivingWithoutGap && window > TimeSpan.Zero)
            {
                DateTimeOffset? freshestObserved = null;
                DateTimeOffset? coveredEnd = null;
                foreach (var receipt in keyReceipts)
                {
                    if (receipt.State != ArchiveTimelineReceiptState.Finished || receipt.ObservedUtc is not { } observed)
                        continue;
                    if (observed > nowUtc + clockSkewAllowance || nowUtc - observed > window)
                        continue;
                    if (receipt.EndUtc < minCoveredEnd)
                        continue;
                    var clampedEnd = receipt.EndUtc > recentScope.EndUtcExclusive ? recentScope.EndUtcExclusive : receipt.EndUtc;
                    if (clampedEnd <= recentScope.StartUtcInclusive)
                        continue;
                    if (freshestObserved is null || observed > freshestObserved.Value)
                        freshestObserved = observed;
                    if (coveredEnd is null || clampedEnd > coveredEnd.Value)
                        coveredEnd = clampedEnd;
                }
                if (freshestObserved is { } freshObserved && coveredEnd is { } freshEnd)
                {
                    var hasNewerReuseFailure = keyReceipts.Any(receipt =>
                        receipt.State is ArchiveTimelineReceiptState.Failed or ArchiveTimelineReceiptState.Paused &&
                        receipt.EndUtc > recentScope.StartUtcInclusive && receipt.StartUtc < recentScope.EndUtcExclusive &&
                        (!receipt.ObservedUtc.HasValue || receipt.ObservedUtc.Value >= freshObserved));
                    if (!hasNewerReuseFailure && !allMissing[key].Any(gap => gap.StartUtc < freshEnd))
                    {
                        reused[key] = freshEnd;
                        continue;
                    }
                }
            }

            toRefresh.Add(key);

            // Delta tail refresh: if [recentStart, firstGapStart) is already contiguously covered by valid
            // Finished receipts with no newer failure/pause in this window, refresh only [firstGapStart - 5m, end)
            // instead of re-walking up to 24 hours of already-archived QQ history.
            DateTimeOffset? latestFinishedObserved = null;
            foreach (var receipt in keyReceipts)
            {
                if (receipt.State != ArchiveTimelineReceiptState.Finished || receipt.ObservedUtc is not { } observed)
                    continue;
                if (receipt.EndUtc <= recentScope.StartUtcInclusive || receipt.StartUtc >= recentScope.EndUtcExclusive)
                    continue;
                if (latestFinishedObserved is null || observed > latestFinishedObserved.Value)
                    latestFinishedObserved = observed;
            }
            if (latestFinishedObserved is not { } lastFinished)
                continue;
            var hasNewerFailure = keyReceipts.Any(receipt =>
                receipt.State is ArchiveTimelineReceiptState.Failed or ArchiveTimelineReceiptState.Paused &&
                receipt.EndUtc > recentScope.StartUtcInclusive && receipt.StartUtc < recentScope.EndUtcExclusive &&
                (!receipt.ObservedUtc.HasValue || receipt.ObservedUtc.Value >= lastFinished));
            if (hasNewerFailure)
                continue;

            var firstGapStart = recentScope.EndUtcExclusive;
            foreach (var gap in allMissing[key])
            {
                if (gap.StartUtc < firstGapStart) firstGapStart = gap.StartUtc;
            }
            if (firstGapStart <= recentScope.StartUtcInclusive)
                continue;

            var narrowed = firstGapStart - QuestionTailRefreshOverlap;
            if (narrowed < recentScope.StartUtcInclusive) narrowed = recentScope.StartUtcInclusive;
            // Round down to whole minute so groups synced near the same time share a single refresh batch.
            var floored = new DateTimeOffset(narrowed.UtcTicks - (narrowed.UtcTicks % TimeSpan.TicksPerMinute), TimeSpan.Zero);
            if (floored < recentScope.StartUtcInclusive) floored = recentScope.StartUtcInclusive;
            if (floored > recentScope.StartUtcInclusive && floored < recentScope.EndUtcExclusive)
                tailStarts[key] = floored;
        }
        return new(toRefresh, reused) { TailRefreshStartUtc = tailStarts };
    }

    public static IReadOnlyList<ArchiveRequestedInterval> MissingIntervals(QueryScope scope,
        IEnumerable<ArchiveRequestedInterval> finishedRequests) => MissingIntervalsCore(scope, finishedRequests, null);

    // Internal synthetic operation-count seam. No message/credential data or timing assertions.
    internal static IReadOnlyList<ArchiveRequestedInterval> MissingIntervalsCore(QueryScope scope,
        IEnumerable<ArchiveRequestedInterval> finishedRequests, Action<long, long>? observeWork)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(finishedRequests);
        long receiptChecks = 0;
        long relevantVisits = 0;
        var receipts = finishedRequests.Where(item =>
        {
            receiptChecks++;
            return item.EndUtc > item.StartUtc && scope.GroupIds.Contains(item.ScopeKey) &&
                item.EndUtc > scope.StartUtcInclusive && item.StartUtc < scope.EndUtcExclusive;
        }).ToLookup(item => item.ScopeKey, StringComparer.Ordinal);
        var missing = new List<ArchiveRequestedInterval>();
        foreach (var key in scope.GroupIds.Order(StringComparer.Ordinal))
        {
            var next = scope.StartUtcInclusive;
            foreach (var receipt in receipts[key].OrderBy(item => item.StartUtc))
            {
                relevantVisits++;
                var start = receipt.StartUtc < scope.StartUtcInclusive ? scope.StartUtcInclusive : receipt.StartUtc;
                var end = receipt.EndUtc > scope.EndUtcExclusive ? scope.EndUtcExclusive : receipt.EndUtc;
                if (start > next) missing.Add(new(key, next, start));
                if (end > next) next = end;
            }
            if (next < scope.EndUtcExclusive) missing.Add(new(key, next, scope.EndUtcExclusive));
        }
        observeWork?.Invoke(receiptChecks, relevantVisits);
        return missing;
    }
}
