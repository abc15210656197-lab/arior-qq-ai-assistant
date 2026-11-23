using QqAiAssistant.App.Services;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ArchiveRangeReadinessPlannerTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public void NoReceiptRequiresTheWholeWindowEvenWhenLocalMessagesMightExist()
    {
        var gaps = ArchiveRangeReadinessPlanner.MissingIntervals(new(["10001"], Start, Start.AddDays(1)), []);
        Assert.Equal(new ArchiveRequestedInterval("10001", Start, Start.AddDays(1)), Assert.Single(gaps));
    }

    [Fact]
    public void AdjacentOverlappingAndOutOfRangeReceiptsMergeWithoutInventingAGap()
    {
        var scope = new QueryScope(["10001"], Start, Start.AddHours(8));
        ArchiveRequestedInterval[] receipts = [new("10001", Start.AddHours(-1), Start.AddHours(2)),
            new("10001", Start.AddHours(1), Start.AddHours(4)), new("10001", Start.AddHours(4), Start.AddHours(9)),
            new("10001", Start.AddHours(10), Start.AddHours(11))];
        Assert.Empty(ArchiveRangeReadinessPlanner.MissingIntervals(scope, receipts));
    }

    [Fact]
    public void NewEndpointOnlyRequiresTheUnsynchronizedTail()
    {
        var gaps = ArchiveRangeReadinessPlanner.MissingIntervals(new(["10001"], Start, Start.AddHours(8)),
            [new("10001", Start, Start.AddHours(7))]);
        Assert.Equal(new ArchiveRequestedInterval("10001", Start.AddHours(7), Start.AddHours(8)), Assert.Single(gaps));
    }

    [Fact]
    public void MiddleGapAndLeftGapAreRetainedAndOtherConversationsDoNotFillThem()
    {
        var gaps = ArchiveRangeReadinessPlanner.MissingIntervals(new(["10001"], Start, Start.AddHours(8)),
            [new("10001", Start.AddHours(1), Start.AddHours(3)), new("10001", Start.AddHours(4), Start.AddHours(8)),
             new("10002", Start, Start.AddHours(8))]);
        Assert.Equal(new[] { new ArchiveRequestedInterval("10001", Start, Start.AddHours(1)),
            new ArchiveRequestedInterval("10001", Start.AddHours(3), Start.AddHours(4)) }, gaps);
    }

    [Fact]
    public void EmptyConversationCanBeCurrentByReceiptWithoutAnyMessageTimestamp()
    {
        Assert.Empty(ArchiveRangeReadinessPlanner.MissingIntervals(new(["10001"], Start, Start.AddHours(1)),
            [new("10001", Start, Start.AddHours(1))]));
    }

    [Fact]
    public void FreshQuestionRefreshReusesRecentlySyncedGroupUnderHealthyRealtimeAndRefreshesStaleOrGappedOnes()
    {
        var end = Start.AddHours(24);
        var now = end.AddSeconds(20);
        var scope = new QueryScope(["10001", "10002", "10003"], Start, end);
        var timeline = new ArchiveCoverageTimeline("acct", Start, end, 1,
            [new("10001", "新鲜群"), new("10002", "过期群"), new("10003", "缺口群")],
            [],
            [
                // 10001: finished 25s ago covering up to 15s before end -> eligible for reuse!
                new("10001", Start, end.AddSeconds(-15), ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None, now.AddSeconds(-25)),
                // 10002: finished 120s ago (> 90s reuse window) -> must refresh.
                new("10002", Start, end.AddSeconds(-15), ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None, now.AddSeconds(-120)),
                // 10003: recent tail finished, but missing [Start, Start+2h] -> must refresh.
                new("10003", Start.AddHours(2), end.AddSeconds(-10), ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None, now.AddSeconds(-15))
            ]);

        var plan = ArchiveRangeReadinessPlanner.PlanFreshQuestionRefresh(scope, now, timeline, realtimeReceivingWithoutGap: true);
        Assert.Equal(["10002", "10003"], plan.ScopeKeysToRefresh);
        Assert.Single(plan.ReusedCoveredEndUtc);
        Assert.Equal(end.AddSeconds(-15), plan.ReusedCoveredEndUtc["10001"]);

        // Disconnected or gapped realtime reception fails closed and refreshes every conversation.
        var unhealthy = ArchiveRangeReadinessPlanner.PlanFreshQuestionRefresh(scope, now, timeline, realtimeReceivingWithoutGap: false);
        Assert.Equal(["10001", "10002", "10003"], unhealthy.ScopeKeysToRefresh);
        Assert.Empty(unhealthy.ReusedCoveredEndUtc);
    }

    [Fact]
    public void FreshQuestionRefreshRefusesReuseWhenNewerFailureOrPauseOverlapsWindow()
    {
        var end = Start.AddHours(12);
        var now = end.AddSeconds(10);
        var scope = new QueryScope(["10001"], Start, end);
        var timeline = new ArchiveCoverageTimeline("acct", Start, end, 1,
            [new("10001", "失败群")],
            [],
            [
                new("10001", Start, end, ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None, now.AddSeconds(-20)),
                new("10001", end.AddMinutes(-5), end, ArchiveTimelineReceiptState.Failed, ArchiveTimelineReason.SourceTimeout, now.AddSeconds(-5))
            ]);

        var plan = ArchiveRangeReadinessPlanner.PlanFreshQuestionRefresh(scope, now, timeline, realtimeReceivingWithoutGap: true);
        Assert.Equal(["10001"], plan.ScopeKeysToRefresh);
        Assert.Empty(plan.ReusedCoveredEndUtc);
    }
}
