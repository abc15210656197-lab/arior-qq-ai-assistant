using QqAiAssistant.App.Services;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class CoverageTimelinePlannerTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 20, 0, 0, 0, TimeSpan.Zero);
    private static ArchiveTimelineReceipt Done(string key, double start, double end, double observed = 1) =>
        new(key, Start.AddHours(start), Start.AddHours(end), ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None, Start.AddDays(observed));
    private static CoverageTimelineSnapshot Snapshot(ArchiveTimelineReceipt[]? receipts = null,
        ArchiveTimelineBucket[]? buckets = null, CoverageTimelineActivity[]? activities = null, int count = 2) =>
        new(new("10000", Start, Start.AddHours(4), 4,
            Enumerable.Range(1, count).Select(index => new ArchiveTimelineConversation(index.ToString(), "合成会话" + index)).ToArray(),
            buckets ?? [], receipts ?? []), activities ?? []);

    [Fact]
    public void UnknownTimeIsNeverInferredFromMinMaxOrAnEmptyResponse()
    {
        Assert.All(CoverageTimelinePlanner.Build(Snapshot()), item => Assert.Equal(CoverageTimelineState.Unknown, item.State));
    }
    [Fact]
    public void HitsOnlyMarkTheirActualBucketAndDoNotProveCoverage()
    {
        var result = CoverageTimelinePlanner.Build(Snapshot(buckets: [new("1", 0, 2, 0), new("1", 3, 1, 0)]));
        Assert.Equal(CoverageTimelineState.Archived, result[0].State);
        Assert.Equal(CoverageTimelineState.Unknown, result[1].State);
        Assert.Equal(CoverageTimelineState.Unknown, result[2].State);
        Assert.Equal(CoverageTimelineState.Archived, result[3].State);
    }
    [Fact]
    public void GreenRequiresEverySelectedConversationForTheWholeSegment()
    {
        var partial = CoverageTimelinePlanner.Build(Snapshot([Done("1", 0, 4)]));
        Assert.All(partial, item => { Assert.NotEqual(CoverageTimelineState.RequestFinished, item.State); Assert.Equal(1, item.Finished); });
        Assert.All(CoverageTimelinePlanner.Build(Snapshot([Done("1", 0, 4), Done("2", 0, 4)])),
            item => Assert.Equal(CoverageTimelineState.RequestFinished, item.State));
    }
    [Fact]
    public void AdjacentReceiptsCanCoverButAGapCannot()
    {
        var result = CoverageTimelinePlanner.Build(Snapshot([Done("1", 0, 0.5), Done("1", 0.5, 2), Done("1", 2.2, 4)], count: 1));
        Assert.Equal(CoverageTimelineState.RequestFinished, result[0].State);
        Assert.Equal(CoverageTimelineState.RequestFinished, result[1].State);
        Assert.NotEqual(CoverageTimelineState.RequestFinished, result[2].State);
    }
    [Theory]
    [InlineData(ArchiveTimelineReceiptState.Failed)]
    [InlineData(ArchiveTimelineReceiptState.Paused)]
    public void FinishedCoverageKeepsItsColorAndReportsLaterFailureOrPause(ArchiveTimelineReceiptState state)
    {
        var failed = new ArchiveTimelineReceipt("1", Start, Start.AddHours(1), state, ArchiveTimelineReason.CursorRepeated, Start.AddDays(2));
        var snapshot = Snapshot([Done("1", 0, 4), failed], count: 1);
        var result = CoverageTimelinePlanner.Build(snapshot);
        Assert.All(result, segment => Assert.Equal(CoverageTimelineState.RequestFinished, segment.State));
        Assert.Contains("后续核对提示", Assert.Single(result[0].Conversations).Reason);
        Assert.Contains("同一位置", Assert.Single(result[0].Conversations).Reason);
        Assert.DoesNotContain("后续核对提示", Assert.Single(result[1].Conversations).Reason);
        var recovered = snapshot with { Archive = snapshot.Archive with { Receipts = [.. snapshot.Archive.Receipts, Done("1", 0, 1, 3)] } };
        var completed = CoverageTimelinePlanner.Build(recovered)[0];
        Assert.Equal(CoverageTimelineState.RequestFinished, completed.State);
        Assert.DoesNotContain("后续核对提示", Assert.Single(completed.Conversations).Reason);
    }
    [Fact]
    public void StartupCheckShowsLoadingOnlyWhereDurableCompletionIsMissing()
    {
        var pending = new CoverageTimelineActivity("1", Start, Start.AddHours(2), IsActive: false, IsPending: true);
        var result = CoverageTimelinePlanner.Build(Snapshot([Done("1", 0, 1), Done("1", 2, 4)], activities: [pending], count: 1));
        Assert.Equal(CoverageTimelineState.RequestFinished, result[0].State);
        Assert.Equal(CoverageTimelineState.Loading, result[1].State);
        Assert.Equal(CoverageTimelineState.RequestFinished, result[2].State);
        Assert.Equal(CoverageTimelineSegment.LoadingColor, result[1].Color);

        // An older failure does not show through either, and live work there reads as synchronizing.
        var failed = new ArchiveTimelineReceipt("1", Start, Start.AddHours(1), ArchiveTimelineReceiptState.Failed,
            ArchiveTimelineReason.CursorRepeated, Start.AddDays(-1));
        Assert.Equal(CoverageTimelineState.Loading,
            CoverageTimelinePlanner.Build(Snapshot([failed], activities: [pending], count: 1))[0].State);
        var running = new CoverageTimelineActivity("1", Start, Start.AddHours(1), IsActive: true);
        Assert.Equal(CoverageTimelineState.Synchronizing,
            CoverageTimelinePlanner.Build(Snapshot([], activities: [pending, running], count: 1))[0].State);

        // One loading conversation keeps the aggregate from turning green.
        var mixed = CoverageTimelinePlanner.Build(Snapshot([Done("1", 0, 4), Done("2", 1, 4)],
            activities: [pending with { ScopeKey = "2" }]));
        Assert.Equal(CoverageTimelineState.Loading, mixed[0].State);
        Assert.Equal(CoverageTimelineState.RequestFinished, mixed[1].State);
        var fullyCovered = CoverageTimelinePlanner.Build(Snapshot([Done("1", 0, 4)], activities: [pending, running], count: 1));
        Assert.All(fullyCovered, segment => Assert.Equal(CoverageTimelineState.RequestFinished, segment.State));
    }

    [Fact]
    public void ActiveWorkOnlyMarksUncoveredBucketsInItsCapturedTime()
    {
        var snapshot = Snapshot([Done("1", 0, 1)], [new("1", 2, 1, 1)],
            [new("1", Start, Start.AddHours(2), true)], 1);
        var result = CoverageTimelinePlanner.Build(snapshot);
        Assert.Equal(CoverageTimelineState.RequestFinished, result[0].State);
        Assert.Equal(CoverageTimelineState.Synchronizing, result[1].State);
        Assert.NotEqual(result[0].Color, result[1].Color);
        Assert.Equal(CoverageTimelineState.NeedsContinuation, result[2].State);
        Assert.Equal(CoverageTimelineState.Unknown, result[3].State);
    }
    [Theory]
    [InlineData(ArchiveTimelineReceiptState.Failed, CoverageTimelineState.Failed, CoverageTimelineState.Failed)]
    [InlineData(ArchiveTimelineReceiptState.Paused, CoverageTimelineState.Synchronizing, CoverageTimelineState.NeedsContinuation)]
    public void RetryingAnUnresolvedIntervalFollowsFailedOverSynchronizingOverYellowPriority(
        ArchiveTimelineReceiptState receiptState, CoverageTimelineState activeExpected, CoverageTimelineState settledExpected)
    {
        var receipt = new ArchiveTimelineReceipt("1", Start, Start.AddHours(1), receiptState,
            ArchiveTimelineReason.SourceApiRejected, Start.AddDays(2));
        var activeSnapshot = Snapshot([Done("1", 1, 4), receipt], activities:
            [new("1", Start, Start.AddHours(1), true), new("2", Start, Start.AddHours(1), true)]);
        var activeSegment = CoverageTimelinePlanner.Build(activeSnapshot)[0];
        Assert.Equal(activeExpected, activeSegment.State);
        Assert.Equal(activeExpected, activeSegment.Conversations[0].State);
        Assert.NotEqual("#348163", activeSegment.Color);

        var settledSnapshot = Snapshot([Done("1", 1, 4), receipt]);
        var settledSegment = CoverageTimelinePlanner.Build(settledSnapshot)[0];
        Assert.Equal(settledExpected, settledSegment.Conversations[0].State);
        Assert.Equal(settledExpected, settledSegment.State);
    }
    [Fact]
    public void ActiveRetryOverridesYellowConflictWhileRunningAndRevertsWhenFinished()
    {
        var active = Snapshot([Done("1", 0, 2)], [new("1", 2, 1, 1)],
            [new("1", Start, Start.AddHours(4), true)], 1);
        var activeSegments = CoverageTimelinePlanner.Build(active);
        Assert.Equal(CoverageTimelineState.RequestFinished, activeSegments[0].State);
        Assert.Equal(1, activeSegments[0].Finished);
        Assert.Equal(CoverageTimelineState.Synchronizing, activeSegments[2].State);

        var settled = active with { Activities = [] };
        Assert.Equal(CoverageTimelineState.NeedsContinuation, CoverageTimelinePlanner.Build(settled)[2].State);
        var covered = active with { Archive = active.Archive with { Receipts = [Done("1", 0, 4)] } };
        var green = CoverageTimelinePlanner.Build(covered)[2];
        Assert.Equal(CoverageTimelineState.RequestFinished, green.State);
        Assert.Equal(1, Assert.Single(green.Conversations).Conflicts);
        Assert.Contains("同 ID 内容冲突", Assert.Single(green.Conversations).Reason);
    }
    [Fact]
    public void SynchronizingOverridesNeedsContinuationInSingleAndAggregatedBars()
    {
        var pausedChat1 = new ArchiveTimelineReceipt("1", Start.AddHours(3), Start.AddHours(4),
            ArchiveTimelineReceiptState.Paused, ArchiveTimelineReason.Incomplete, Start.AddDays(2));
        var pausedChat2 = new ArchiveTimelineReceipt("2", Start.AddHours(3), Start.AddHours(4),
            ArchiveTimelineReceiptState.Paused, ArchiveTimelineReason.Incomplete, Start.AddDays(2));
        var snapshot = Snapshot(
            [Done("1", 0, 3), pausedChat1, Done("2", 0, 3), pausedChat2],
            activities: [new("1", Start, Start.AddHours(4), IsActive: true)],
            count: 2);
        var segments = CoverageTimelinePlanner.Build(snapshot);

        // Both chats stay green until hour 3. Only chat 1's unfinished hour is actively syncing.
        Assert.All(segments.Take(3), segment => Assert.Equal(CoverageTimelineState.RequestFinished, segment.State));
        Assert.Equal(CoverageTimelineState.Synchronizing, segments[3].Conversations[0].State);
        // Chat 2 is yellow at hour 3..4, yet the aggregated category bar shows purple (Synchronizing > NeedsContinuation).
        Assert.Equal(CoverageTimelineState.NeedsContinuation, segments[3].Conversations[1].State);
        Assert.Equal(CoverageTimelineState.Synchronizing, segments[3].State);
    }
    [Fact]
    public void UnverifiedInProgressAndCompletedIntervalsHaveDistinctColors()
    {
        var snapshot = Snapshot(activities: [new("1", Start, Start.AddHours(1), true)], count: 1);
        var result = CoverageTimelinePlanner.Build(snapshot);
        Assert.Equal(CoverageTimelineState.Synchronizing, result[0].State);
        Assert.Equal(CoverageTimelineState.Unknown, result[1].State);
        var completed = CoverageTimelinePlanner.Build(Snapshot([Done("1", 0, 4)], count: 1));
        Assert.Equal(CoverageTimelineState.RequestFinished, completed[0].State);
        Assert.Equal(3, new[] { result[0].Color, result[1].Color, completed[0].Color }.Distinct().Count());
    }
    [Fact]
    public void EscapedMetadataAndUnboundedBucketsAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => CoverageTimelinePlanner.Build(Snapshot(buckets: [new("other", 0, 1, 0)])));
        var snapshot = Snapshot();
        Assert.Throws<ArgumentException>(() => CoverageTimelinePlanner.Build(snapshot with { Archive = snapshot.Archive with { BucketCount = EncryptedMessageArchive.MaximumTimelineBuckets + 1 } }));
    }
}
