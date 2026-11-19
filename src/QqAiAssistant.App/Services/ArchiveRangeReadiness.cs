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
    public bool BackgroundBusy { get; init; }
    /// <summary>The caller's inactivity wait expired, not a QQ request failure for each conversation.</summary>
    public bool ProgressWaitExpired { get; init; }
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

    internal static DateTimeOffset QuestionFreshStart(DateTimeOffset start, DateTimeOffset end) =>
        end - start > TimeSpan.FromHours(24) ? end.AddHours(-24) : start;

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
