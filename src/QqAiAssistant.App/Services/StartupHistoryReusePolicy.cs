using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

/// <summary>Receipt-based reuse; startup retains every reliable green interval, including recent history.</summary>
internal static class StartupHistoryReusePolicy
{
    internal static DateTimeOffset? Cutoff(DateTimeOffset? previousStart, DateTimeOffset currentStart) =>
        previousStart is { } previous && previous <= currentStart && previous > DateTimeOffset.MinValue.AddMinutes(5)
            ? previous.AddMinutes(-5) : null;

    // A restart does not invalidate a successful source request. Only unknown or
    // newer failed/paused intervals need another startup request. Recorded
    // conflicts keep their marker and stay manually recheckable (user-approved
    // 2026-10-25): QQ cannot seek by time, so rechecking them walked 100+ pages
    // from newest at every startup and re-reported the same conflict.
    internal static IReadOnlyList<ArchiveRequestedInterval> MissingForStartup(QueryScope scope,
        ArchiveCoverageTimeline timeline) => Missing(scope, scope.EndUtcExclusive, timeline, recheckConflicts: false);

    /// <summary>
    /// Keep an old incomplete window's exact checkpoint identity. A later end
    /// time is a separate request, never an excuse to apply its older cursor to
    /// the enlarged window and miss the newly arrived tail.
    /// </summary>
    internal static IReadOnlyList<ArchiveRequestedInterval> PlanStartup(QueryScope scope,
        ArchiveCoverageTimeline timeline, IReadOnlyList<ArchiveResumableHistoryWindow> checkpoints) =>
        PlanResumableGaps(scope, MissingForStartup(scope, timeline), checkpoints);

    internal static IReadOnlyList<ArchiveRequestedInterval> PlanManualGapFill(QueryScope scope,
        ArchiveCoverageTimeline timeline, IReadOnlyList<ArchiveResumableHistoryWindow> checkpoints) =>
        PlanResumableGaps(scope, MissingForStartup(scope,
            timeline with { Receipts = timeline.Receipts.Where(item => item.State == ArchiveTimelineReceiptState.Finished).ToArray() }),
            checkpoints);

    private static IReadOnlyList<ArchiveRequestedInterval> PlanResumableGaps(QueryScope scope,
        IReadOnlyList<ArchiveRequestedInterval> missing, IReadOnlyList<ArchiveResumableHistoryWindow> checkpoints)
    {
        ArgumentNullException.ThrowIfNull(checkpoints);
        if (checkpoints.Count > EncryptedMessageArchive.MaximumResumableHistoryWindows ||
            checkpoints.Any(item => !scope.GroupIds.Contains(item.ScopeKey) ||
                item.StartUtc < scope.StartUtcInclusive || item.EndUtc > scope.EndUtcExclusive || item.EndUtc <= item.StartUtc))
            throw new ArgumentException("Startup continuation metadata escaped the exact scope.", nameof(checkpoints));
        var remaining = missing.ToList();
        var plan = new List<ArchiveRequestedInterval>();
        foreach (var checkpoint in checkpoints.OrderByDescending(item => item.EndUtc).ThenBy(item => item.StartUtc))
        {
            var index = remaining.FindIndex(gap => gap.ScopeKey == checkpoint.ScopeKey &&
                checkpoint.StartUtc >= gap.StartUtc && checkpoint.EndUtc <= gap.EndUtc);
            // A checkpoint touching a green interval cannot be resumed as that
            // old window. Leave the uncovered pieces to the normal gap path.
            if (index < 0) continue;
            var gap = remaining[index];
            remaining.RemoveAt(index);
            if (gap.StartUtc < checkpoint.StartUtc) remaining.Add(gap with { EndUtc = checkpoint.StartUtc });
            if (checkpoint.EndUtc < gap.EndUtc) remaining.Add(gap with { StartUtc = checkpoint.EndUtc });
            plan.Add(new(checkpoint.ScopeKey, checkpoint.StartUtc, checkpoint.EndUtc));
        }
        plan.AddRange(remaining);
        // Get current messages before potentially lengthy old-history resumes.
        return plan.OrderByDescending(item => item.EndUtc).ThenBy(item => item.ScopeKey, StringComparer.Ordinal)
            .ThenBy(item => item.StartUtc).ToArray();
    }

    internal static IReadOnlyList<ArchiveRequestedInterval> Missing(QueryScope scope, DateTimeOffset? cutoff,
        ArchiveCoverageTimeline timeline, bool recheckConflicts = true)
    {
        if (timeline.StartUtc != scope.StartUtcInclusive || timeline.EndUtc != scope.EndUtcExclusive ||
            timeline.BucketCount is < 1 or > EncryptedMessageArchive.MaximumTimelineBuckets ||
            !timeline.Conversations.Select(item => item.ScopeKey).ToHashSet(StringComparer.Ordinal).SetEquals(scope.GroupIds))
            throw new ArgumentException("The reuse metadata must match the exact startup scope.", nameof(timeline));
        var safe = new List<ArchiveRequestedInterval>();
        if (cutoff is not { } boundary) return ArchiveRangeReadinessPlanner.MissingIntervals(scope, safe);
        var conflicts = timeline.Buckets.Where(item => recheckConflicts && item.Conflicts > 0)
            .ToLookup(item => item.ScopeKey, StringComparer.Ordinal);
        var step = Math.Max(1, (timeline.EndUtc.UtcTicks - timeline.StartUtc.UtcTicks + timeline.BucketCount - 1) / timeline.BucketCount);
        foreach (var receipt in timeline.Receipts.Where(item => item.State == ArchiveTimelineReceiptState.Finished))
        {
            var end = receipt.EndUtc < boundary ? receipt.EndUtc : boundary;
            if (end <= receipt.StartUtc) continue;
            var pieces = new List<ArchiveRequestedInterval> { new(receipt.ScopeKey, receipt.StartUtc, end) };
            foreach (var conflict in conflicts[receipt.ScopeKey])
            {
                if (conflict.Index < 0 || conflict.Index >= timeline.BucketCount)
                    throw new ArgumentException("Invalid conflict bucket.", nameof(timeline));
                var startTicks = Math.Min(timeline.EndUtc.UtcTicks, timeline.StartUtc.UtcTicks + conflict.Index * step);
                var conflictStart = new DateTimeOffset(startTicks, TimeSpan.Zero);
                var conflictEnd = new DateTimeOffset(Math.Min(timeline.EndUtc.UtcTicks, startTicks + step), TimeSpan.Zero);
                pieces = pieces.SelectMany(piece => Subtract(piece, conflictStart, conflictEnd)).ToList();
            }
            foreach (var blocked in timeline.Receipts.Where(item => item.ScopeKey == receipt.ScopeKey &&
                (item.State is ArchiveTimelineReceiptState.Failed or ArchiveTimelineReceiptState.Paused) &&
                (!item.ObservedUtc.HasValue || !receipt.ObservedUtc.HasValue || item.ObservedUtc >= receipt.ObservedUtc)))
            {
                pieces = pieces.SelectMany(piece => Subtract(piece, blocked.StartUtc, blocked.EndUtc)).ToList();
            }
            safe.AddRange(pieces);
        }
        return ArchiveRangeReadinessPlanner.MissingIntervals(scope, safe);
    }

    private static IEnumerable<ArchiveRequestedInterval> Subtract(ArchiveRequestedInterval piece, DateTimeOffset start, DateTimeOffset end)
    {
        if (end <= piece.StartUtc || start >= piece.EndUtc) { yield return piece; yield break; }
        if (start > piece.StartUtc) yield return piece with { EndUtc = start };
        if (end < piece.EndUtc) yield return piece with { StartUtc = end };
    }
}
