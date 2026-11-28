using QqAiAssistant.App.Services;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class CoverageTimelineBoundaryTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 10, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FailuresAndActivityTouchingOnlyAnExcludedBoundaryDoNotLeakIntoTheSelection()
    {
        var end = Start.AddHours(1);
        var before = Failure(Start.AddMinutes(-1), Start);
        var after = Failure(end, end.AddMinutes(1));
        var snapshot = Snapshot(end, 1, [before, after],
            [new("1", Start.AddMinutes(-1), Start, true), new("1", end, end.AddMinutes(1), true)]);
        var outsideOnly = Assert.Single(CoverageTimelinePlanner.Build(snapshot));
        Assert.Equal(CoverageTimelineState.Unknown, outsideOnly.State);
        Assert.Equal(0, outsideOnly.Failed);

        var inside = Failure(Start, Start.AddTicks(1));
        var includedStart = Assert.Single(CoverageTimelinePlanner.Build(snapshot with
        {
            Archive = snapshot.Archive with { Receipts = [before, after, inside] }
        }));
        Assert.Equal(CoverageTimelineState.Failed, includedStart.State);
        Assert.Equal(1, includedStart.Failed);
        Assert.Contains("QQ 来源拒绝", Assert.Single(includedStart.Conversations).Reason);
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(143L)]
    [InlineData(144L)]
    [InlineData(145L)]
    [InlineData(997L)]
    [InlineData(600000001L)]
    [InlineData(864000000001L)]
    public void DenseBucketsFormAnExactPositiveHalfOpenPartitionForNonDivisibleSpans(long ticks)
    {
        var end = Start.AddTicks(ticks);
        var segments = CoverageTimelinePlanner.Build(Snapshot(end, CoverageTimelinePlanner.DisplayBucketCount));
        Assert.InRange(segments.Count, 1, CoverageTimelinePlanner.DisplayBucketCount);
        Assert.Equal(Start, segments[0].StartUtc);
        Assert.Equal(end, segments[^1].EndUtc);
        long total = 0;
        for (var index = 0; index < segments.Count; index++)
        {
            var item = segments[index];
            Assert.True(item.StartUtc < item.EndUtc);
            Assert.InRange(item.StartUtc, Start, end);
            Assert.InRange(item.EndUtc, Start, end);
            if (index > 0) Assert.Equal(segments[index - 1].EndUtc, item.StartUtc);
            total += item.EndUtc.UtcTicks - item.StartUtc.UtcTicks;
            Assert.Equal(CoverageTimelineState.Unknown, item.State);
            Assert.Equal(0, item.Finished);
        }
        Assert.Equal(ticks, total);
    }

    [Fact]
    public void OneUncoveredTickCannotBeHiddenByAdjacentCompletedReceipts()
    {
        var end = Start.AddTicks(137);
        var split = Start.AddTicks(68);
        var completed = Snapshot(end, 144,
            [Done(Start, split, 1), Done(split, end, 1)]);
        Assert.All(CoverageTimelinePlanner.Build(completed), item =>
            Assert.Equal(CoverageTimelineState.RequestFinished, item.State));

        var gapped = completed with
        {
            Archive = completed.Archive with { Receipts = [Done(Start, split, 1), Done(split.AddTicks(1), end, 1)] }
        };
        var result = CoverageTimelinePlanner.Build(gapped);
        var missing = Assert.Single(result, item => item.State != CoverageTimelineState.RequestFinished);
        Assert.Equal(split, missing.StartUtc);
        Assert.Equal(split.AddTicks(1), missing.EndUtc);
        Assert.Equal(CoverageTimelineState.Unknown, missing.State);
    }

    [Fact]
    public void APartialNewSuccessCannotEraseTheRemainderOfANewerFailure()
    {
        var end = Start.AddHours(1);
        var middle = Start.AddMinutes(30);
        var failed = Failure(Start, end, observedDays: 2);
        var partial = Snapshot(end, 1,
            [failed, Done(Start, middle, 3)]);
        Assert.Equal(CoverageTimelineState.Failed, Assert.Single(CoverageTimelinePlanner.Build(partial)).State);

        var stillGapped = partial with
        {
            Archive = partial.Archive with { Receipts = [.. partial.Archive.Receipts, Done(middle.AddTicks(1), end, 3)] }
        };
        Assert.Equal(CoverageTimelineState.Failed, Assert.Single(CoverageTimelinePlanner.Build(stillGapped)).State);

        var recovered = partial with
        {
            Archive = partial.Archive with { Receipts = [.. partial.Archive.Receipts, Done(middle, end, 3)] }
        };
        var finished = Assert.Single(CoverageTimelinePlanner.Build(recovered));
        Assert.Equal(CoverageTimelineState.RequestFinished, finished.State);
        Assert.Equal(0, finished.Failed);
        Assert.Contains("不是 QQ 历史完整", Assert.Single(finished.Conversations).Reason);
    }

    [Fact]
    public void AFailureWithUnknownObservationTimeIsNotClearedByAnUnorderedTransientSuccess()
    {
        var end = Start.AddHours(1);
        var failure = Failure(Start, end) with { ObservedUtc = null };
        var snapshot = Snapshot(end, 1, [failure],
            [new("1", Start, end, false, ArchiveTimelineReceiptState.Finished, ObservedUtc: Start.AddDays(3))]);
        Assert.Equal(CoverageTimelineState.Failed, Assert.Single(CoverageTimelinePlanner.Build(snapshot)).State);
    }

    [Fact]
    public void RetryingOneFailedConversationCannotHideItsFailureAmongManySuccessfulConversations()
    {
        var end = Start.AddHours(1);
        var conversations = Enumerable.Range(1, 40)
            .Select(index => new ArchiveTimelineConversation(index.ToString(), "合成会话 " + index)).ToArray();
        var receipts = conversations.Where(item => item.ScopeKey != "17")
            .Select(item => Done(Start, end, 1) with { ScopeKey = item.ScopeKey }).ToList();
        receipts.Add(Failure(Start, end, 2) with { ScopeKey = "17" });
        var snapshot = new CoverageTimelineSnapshot(new ArchiveCoverageTimeline("10000", Start, end, 144,
            conversations, [], receipts), [new("17", Start, end, true)]);
        var actual = CoverageTimelinePlanner.Build(snapshot);
        Assert.All(actual, item =>
        {
            Assert.Equal(CoverageTimelineState.Failed, item.State);
            Assert.Equal(39, item.Finished);
            Assert.Equal(1, item.Pending);
            Assert.Equal(1, item.Failed);
            Assert.Contains("已核对 39/40", item.Summary);
            Assert.Contains("失败 1", item.Summary);
            Assert.NotEqual("#348163", item.Color);
        });
        var reversed = snapshot with
        {
            Archive = snapshot.Archive with { Conversations = conversations.Reverse().ToArray(), Receipts = receipts.AsEnumerable().Reverse().ToArray() }
        };
        Assert.Equal(actual.Select(item => (item.StartUtc, item.EndUtc, item.State, item.Summary)),
            CoverageTimelinePlanner.Build(reversed).Select(item => (item.StartUtc, item.EndUtc, item.State, item.Summary)));
    }

    [Theory]
    [InlineData(ArchiveTimelineReason.SourceTimeout, "超时")]
    [InlineData(ArchiveTimelineReason.CursorRepeated, "同一位置")]
    [InlineData(ArchiveTimelineReason.SourceUnavailable, "QQ 未连接")]
    [InlineData(ArchiveTimelineReason.SourceNoHistoryAnchor, "翻页起点")]
    [InlineData(ArchiveTimelineReason.StorageDenied, "D 盘")]
    [InlineData(ArchiveTimelineReason.ContentConflict, "内容冲突")]
    public void FailureReasonsRemainReadableAndDoNotImplyLostArchiveOrCompleteHistory(ArchiveTimelineReason reason, string text)
    {
        var end = Start.AddHours(1);
        var snapshot = Snapshot(end, 1, [Failure(Start, end) with { Reason = reason }]);
        var segment = Assert.Single(CoverageTimelinePlanner.Build(snapshot));
        Assert.Equal(CoverageTimelineState.Failed, segment.State);
        Assert.Contains(text, Assert.Single(segment.Conversations).Reason);
        Assert.DoesNotContain("历史完整", segment.Summary);
        Assert.Equal(0, segment.Finished);
    }

    [Theory]
    [InlineData(ArchiveTimelineReason.SourceNoHistoryAnchor, "自动补查")]
    [InlineData(ArchiveTimelineReason.SourceEmptyConversation, "尚无消息")]
    public void ASourceLimitIsNotShownAsAFailureOrAResumableRequest(ArchiveTimelineReason reason, string text)
    {
        var end = Start.AddHours(1);
        // The same run writes an attempt row and then the limit outcome.
        var attempt = new ArchiveTimelineReceipt("1", Start, end, ArchiveTimelineReceiptState.Attempted, ArchiveTimelineReason.None, Start.AddDays(2));
        var limited = new ArchiveTimelineReceipt("1", Start, end, ArchiveTimelineReceiptState.Paused, reason, Start.AddDays(2).AddSeconds(1));
        var unknown = Assert.Single(CoverageTimelinePlanner.Build(Snapshot(end, 1, [attempt, limited])));
        Assert.Equal(CoverageTimelineState.Unknown, unknown.State);
        Assert.Contains(text, Assert.Single(unknown.Conversations).Reason);

        var plain = Snapshot(end, 1, [attempt, limited]);
        var withArchive = Assert.Single(CoverageTimelinePlanner.Build(plain with { Archive = plain.Archive with { Buckets = [new("1", 0, 3, 0)] } }));
        Assert.Equal(CoverageTimelineState.Archived, withArchive.State);
        Assert.Contains(text, Assert.Single(withArchive.Conversations).Reason);

        // A real pause, or a later attempt that did not stop at the limit, still asks for continuation.
        var paused = limited with { Reason = ArchiveTimelineReason.Incomplete };
        Assert.Equal(CoverageTimelineState.NeedsContinuation, Assert.Single(CoverageTimelinePlanner.Build(Snapshot(end, 1, [attempt, paused]))).State);
        var laterAttempt = attempt with { ObservedUtc = Start.AddDays(3) };
        Assert.Equal(CoverageTimelineState.NeedsContinuation, Assert.Single(CoverageTimelinePlanner.Build(Snapshot(end, 1, [limited, laterAttempt]))).State);
        // A finished check afterwards turns it green.
        Assert.Equal(CoverageTimelineState.RequestFinished, Assert.Single(CoverageTimelinePlanner.Build(Snapshot(end, 1, [attempt, limited, Done(Start, end, 4)]))).State);
    }

    private static ArchiveTimelineReceipt Done(DateTimeOffset start, DateTimeOffset end, int observedDays) =>
        new("1", start, end, ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None, Start.AddDays(observedDays));
    private static ArchiveTimelineReceipt Failure(DateTimeOffset start, DateTimeOffset end, int observedDays = 2) =>
        new("1", start, end, ArchiveTimelineReceiptState.Failed, ArchiveTimelineReason.SourceApiRejected, Start.AddDays(observedDays));
    private static CoverageTimelineSnapshot Snapshot(DateTimeOffset end, int buckets,
        IReadOnlyList<ArchiveTimelineReceipt>? receipts = null, IReadOnlyList<CoverageTimelineActivity>? activities = null) =>
        new(new ArchiveCoverageTimeline("10000", Start, end, buckets, [new("1", "合成会话")], [], receipts ?? []), activities ?? []);
}
