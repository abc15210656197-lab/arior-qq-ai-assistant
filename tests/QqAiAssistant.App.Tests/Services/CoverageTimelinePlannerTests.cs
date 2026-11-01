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
    [InlineData(ArchiveTimelineReceiptState.Failed, CoverageTimelineState.Failed)]
    [InlineData(ArchiveTimelineReceiptState.Paused, CoverageTimelineState.NeedsContinuation)]
    public void TerminalFailureOrPauseOverridesOldCompletion(ArchiveTimelineReceiptState state, CoverageTimelineState expected)
    {
        var failed = new ArchiveTimelineReceipt("1", Start, Start.AddHours(1), state, ArchiveTimelineReason.CursorRepeated, Start.AddDays(2));
        var snapshot = Snapshot([Done("1", 0, 4), failed], count: 1);
        Assert.Equal(expected, CoverageTimelinePlanner.Build(snapshot)[0].State);
        Assert.Equal(CoverageTimelineState.RequestFinished, CoverageTimelinePlanner.Build(snapshot)[1].State);
        var recovered = snapshot with { Archive = snapshot.Archive with { Receipts = [.. snapshot.Archive.Receipts, Done("1", 0, 1, 3)] } };
        Assert.Equal(CoverageTimelineState.RequestFinished, CoverageTimelinePlanner.Build(recovered)[0].State);
    }
    [Fact]
    public void ActiveWorkOnlyMarksItsCapturedTimeAndConflictCannotBecomeGreen()
    {
        var snapshot = Snapshot([Done("1", 0, 4)], [new("1", 2, 1, 1)],
            [new("1", Start.AddHours(1), Start.AddHours(2), true)], 1);
        var result = CoverageTimelinePlanner.Build(snapshot);
        Assert.Equal(CoverageTimelineState.RequestFinished, result[0].State);
        Assert.Equal(CoverageTimelineState.RequestFinished, result[1].State);
        Assert.Equal(CoverageTimelineState.NeedsContinuation, result[2].State);
    }
    [Theory]
    [InlineData(ArchiveTimelineReceiptState.Failed, CoverageTimelineState.Failed)]
    [InlineData(ArchiveTimelineReceiptState.Paused, CoverageTimelineState.NeedsContinuation)]
    public void RetryingAnUnresolvedIntervalDoesNotTemporarilyPaintItGreen(
        ArchiveTimelineReceiptState receiptState, CoverageTimelineState expected)
    {
        var receipt = new ArchiveTimelineReceipt("1", Start, Start.AddHours(1), receiptState,
            ArchiveTimelineReason.SourceApiRejected, Start.AddDays(2));
        var snapshot = Snapshot([Done("1", 0, 4), receipt], activities:
            [new("1", Start, Start.AddHours(1), true), new("2", Start, Start.AddHours(1), true)]);
        var segment = CoverageTimelinePlanner.Build(snapshot)[0];
        Assert.Equal(expected, segment.State);
        Assert.Equal(expected, segment.Conversations[0].State);
        Assert.NotEqual("#348163", segment.Color);
    }
    [Fact]
    public void ActiveRetryCannotHideAContentConflictOrInvalidatePreviouslyFinishedCoverage()
    {
        var snapshot = Snapshot([Done("1", 0, 4)], [new("1", 2, 1, 1)],
            [new("1", Start, Start.AddHours(4), true)], 1);
        var segments = CoverageTimelinePlanner.Build(snapshot);
        Assert.Equal(CoverageTimelineState.RequestFinished, segments[0].State);
        Assert.Equal(CoverageTimelineState.NeedsContinuation, segments[2].State);
    }
    [Fact]
    public void AnUnverifiedIntervalCanStillShowItsCurrentSynchronizationActivity()
    {
        var snapshot = Snapshot(activities: [new("1", Start, Start.AddHours(1), true)], count: 1);
        Assert.Equal(CoverageTimelineState.Synchronizing, CoverageTimelinePlanner.Build(snapshot)[0].State);
    }
    [Fact]
    public void EscapedMetadataAndUnboundedBucketsAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => CoverageTimelinePlanner.Build(Snapshot(buckets: [new("other", 0, 1, 0)])));
        var snapshot = Snapshot();
        Assert.Throws<ArgumentException>(() => CoverageTimelinePlanner.Build(snapshot with { Archive = snapshot.Archive with { BucketCount = EncryptedMessageArchive.MaximumTimelineBuckets + 1 } }));
    }
}
