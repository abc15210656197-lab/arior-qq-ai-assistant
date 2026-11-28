using QqAiAssistant.App.Services;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

public sealed class StartupHistoryReusePolicyTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 20, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FinishedHistoryIsIntersectedWithScopeAndPreviousSweepMinusFiveMinutes()
    {
        var scope = Scope();
        var cutoff = StartupHistoryReusePolicy.Cutoff(Start.AddHours(3), Start.AddHours(4));
        var timeline = Timeline(scope, [Receipt("1", -1, 5)]);

        var missing = StartupHistoryReusePolicy.Missing(scope, cutoff, timeline);

        Assert.Equal(Start.AddHours(3).AddMinutes(-5), cutoff);
        AssertMissing(missing, new ArchiveRequestedInterval("1", Start.AddHours(3).AddMinutes(-5), Start.AddHours(4)));
    }

    [Fact]
    public void QuestionPreflightStillReopensNewFailuresWhilePreservingConflictWarningSemantics()
    {
        var scope = Scope();
        var timeline = Timeline(scope, [Receipt("1", 0, 4, observedDays: 1),
            Receipt("1", 1, 2, ArchiveTimelineReceiptState.Failed, observedDays: 2)], [new("1", 0, 1, 1)]);
        var missing = StartupHistoryReusePolicy.Missing(scope, scope.EndUtcExclusive, timeline, recheckConflicts: false);
        AssertMissing(missing, Interval("1", 1, 2));
    }

    [Fact]
    public void FinishedReceiptBeyondTheCutoffDoesNotRemoveTheRecentTail()
    {
        var scope = Scope();
        var cutoff = Start.AddHours(2);

        var missing = StartupHistoryReusePolicy.Missing(scope, cutoff,
            Timeline(scope, [Receipt("1", 2, 4)]));

        AssertMissing(missing, Interval("1", 0, 4));
    }

    [Fact]
    public void UnknownGapsBetweenFinishedReceiptsRemainMissing()
    {
        var scope = Scope();
        var timeline = Timeline(scope, [Receipt("1", 0, 1), Receipt("1", 2, 3)]);

        var missing = StartupHistoryReusePolicy.Missing(scope, Start.AddHours(4), timeline);

        AssertMissing(missing, Interval("1", 1, 2), Interval("1", 3, 4));
    }

    [Fact]
    public void ArchivedCountsAndAnAttemptedRequestDoNotProveFinishedHistory()
    {
        var scope = Scope();
        var timeline = Timeline(scope, [Receipt("1", 0, 4, ArchiveTimelineReceiptState.Attempted)],
            [new("1", 0, 500, 0), new("1", 3, 700, 0)]);

        var missing = StartupHistoryReusePolicy.Missing(scope, Start.AddHours(4), timeline);

        AssertMissing(missing, Interval("1", 0, 4));
    }

    [Theory]
    [InlineData(ArchiveTimelineReceiptState.Failed)]
    [InlineData(ArchiveTimelineReceiptState.Paused)]
    public void NewerFailureOrPauseReopensOnlyItsOverlapWithFinishedHistory(ArchiveTimelineReceiptState state)
    {
        var scope = Scope();
        var timeline = Timeline(scope,
            [Receipt("1", 0, 4, observedDays: 1), Receipt("1", 0.5, 1.5, state, observedDays: 2)]);

        var missing = StartupHistoryReusePolicy.Missing(scope, Start.AddHours(4), timeline);

        AssertMissing(missing, Interval("1", 0.5, 1.5));
    }

    [Theory]
    [InlineData(ArchiveTimelineReceiptState.Failed)]
    [InlineData(ArchiveTimelineReceiptState.Paused)]
    public void OlderFailureOrPauseDoesNotBlockNewerFinishedHistory(ArchiveTimelineReceiptState state)
    {
        var scope = Scope();
        var timeline = Timeline(scope,
            [Receipt("1", 0, 4, observedDays: 2), Receipt("1", 0.5, 1.5, state, observedDays: 1)]);

        var missing = StartupHistoryReusePolicy.Missing(scope, Start.AddHours(4), timeline);

        Assert.Empty(missing);
    }

    [Theory]
    [InlineData(1d, 1d)]
    [InlineData(null, 2d)]
    [InlineData(1d, null)]
    [InlineData(null, null)]
    public void EqualOrUnknownObservationOrderCannotHideAFailure(double? finishedObservedDays, double? failedObservedDays)
    {
        var scope = Scope();
        var timeline = Timeline(scope,
            [Receipt("1", 0, 4, observedDays: finishedObservedDays),
                Receipt("1", 1, 2, ArchiveTimelineReceiptState.Failed, failedObservedDays)]);

        var missing = StartupHistoryReusePolicy.Missing(scope, Start.AddHours(4), timeline);

        AssertMissing(missing, Interval("1", 1, 2));
    }

    [Fact]
    public void ConflictReopensItsTimeBucketButNotOtherTimesOrConversations()
    {
        var scope = Scope("1", "2");
        var timeline = Timeline(scope, [Receipt("1", 0, 4), Receipt("2", 0, 4)],
            [new("1", 2, 1, 1), new("2", 2, 1, 0)]);

        var missing = StartupHistoryReusePolicy.Missing(scope, Start.AddHours(4), timeline);

        AssertMissing(missing, Interval("1", 2, 3));
    }

    [Fact]
    public void ScopeTimestampMismatchIsRejectedRatherThanReusingMetadata()
    {
        var scope = Scope();
        var timeline = Timeline(scope, [Receipt("1", 0, 4)]);

        Assert.Throws<ArgumentException>(() => StartupHistoryReusePolicy.Missing(scope, Start.AddHours(4),
            timeline with { StartUtc = Start.AddMinutes(-1) }));
        Assert.Throws<ArgumentException>(() => StartupHistoryReusePolicy.Missing(scope, Start.AddHours(4),
            timeline with { EndUtc = Start.AddHours(4).AddMinutes(1) }));
    }

    [Fact]
    public void ScopeConversationMismatchIsRejectedRatherThanReusingMetadata()
    {
        var scope = Scope("1", "2");
        var timeline = Timeline(scope, [Receipt("1", 0, 4), Receipt("2", 0, 4)]);

        Assert.Throws<ArgumentException>(() => StartupHistoryReusePolicy.Missing(scope, Start.AddHours(4),
            timeline with { Conversations = [new("1", "合成会话1")] }));
        Assert.Throws<ArgumentException>(() => StartupHistoryReusePolicy.Missing(scope, Start.AddHours(4),
            timeline with { Conversations = [new("1", "合成会话1"), new("2", "合成会话2"), new("3", "合成会话3")] }));
    }

    [Fact]
    public void ConversationOrderDoesNotChangeAnOtherwiseExactScope()
    {
        var scope = Scope("1", "2");
        var timeline = Timeline(scope, [Receipt("1", 0, 4), Receipt("2", 0, 4)]) with
        {
            Conversations = [new("2", "合成会话2"), new("1", "合成会话1")]
        };

        Assert.Empty(StartupHistoryReusePolicy.Missing(scope, Start.AddHours(4), timeline));
    }

    [Fact]
    public void AClockRollbackDisablesAllFinishedHistoryReuse()
    {
        var scope = Scope();
        var cutoff = StartupHistoryReusePolicy.Cutoff(Start.AddHours(5), Start.AddHours(4));

        Assert.Null(cutoff);
        AssertMissing(StartupHistoryReusePolicy.Missing(scope, cutoff, Timeline(scope, [Receipt("1", 0, 4)])),
            Interval("1", 0, 4));
    }

    [Fact]
    public void FirstStartupHasNoCutoffAndRechecksTheWholeScope()
    {
        var scope = Scope();
        var cutoff = StartupHistoryReusePolicy.Cutoff(null, Start.AddHours(4));

        Assert.Null(cutoff);
        AssertMissing(StartupHistoryReusePolicy.Missing(scope, cutoff, Timeline(scope, [Receipt("1", 0, 4)])),
            Interval("1", 0, 4));
    }

    [Fact]
    public void MinimumTimestampCannotUnderflowTheSafetyOverlap()
    {
        Assert.Null(StartupHistoryReusePolicy.Cutoff(DateTimeOffset.MinValue, Start));
        Assert.Null(StartupHistoryReusePolicy.Cutoff(DateTimeOffset.MinValue.AddMinutes(5), Start));
        Assert.Equal(DateTimeOffset.MinValue.AddTicks(1),
            StartupHistoryReusePolicy.Cutoff(DateTimeOffset.MinValue.AddMinutes(5).AddTicks(1), Start));
    }

    [Fact]
    public void StartupReusesAllGreenHistoryIncludingTheRecentFiveMinutes()
    {
        var scope = Scope();
        var finishedEnd = scope.EndUtcExclusive.AddMinutes(-1);
        var timeline = Timeline(scope, [new("1", Start, finishedEnd,
            ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None, Start.AddDays(1))]);

        AssertMissing(StartupHistoryReusePolicy.MissingForStartup(scope, timeline),
            new ArchiveRequestedInterval("1", finishedEnd, scope.EndUtcExclusive));
        Assert.Empty(StartupHistoryReusePolicy.PlanStartup(scope,
            Timeline(scope, [Receipt("1", 0, 4)]), []));
    }

    [Theory]
    [InlineData(ArchiveTimelineReceiptState.Failed, ArchiveTimelineReason.SourceApiRejected)]
    [InlineData(ArchiveTimelineReceiptState.Paused, ArchiveTimelineReason.CursorRepeated)]
    public void StartupDoesNotPromoteFailedOrRepeatedCursorRangesToGreen(
        ArchiveTimelineReceiptState state, ArchiveTimelineReason reason)
    {
        var scope = Scope();
        var blocked = new ArchiveTimelineReceipt("1", Start.AddHours(1), Start.AddHours(2), state, reason, Start.AddDays(2));
        var timeline = Timeline(scope, [Receipt("1", 0, 4), blocked], [new("1", 3, 100, 1)]);

        AssertMissing(StartupHistoryReusePolicy.PlanStartup(scope, timeline, []), Interval("1", 1, 2));
    }

    [Fact]
    public void StartupKeepsRecordedConflictBucketsWhileExplicitPlanningStillRechecksThem()
    {
        var scope = Scope();
        var timeline = Timeline(scope, [Receipt("1", 0, 4)], [new("1", 2, 100, 1)]);

        Assert.Empty(StartupHistoryReusePolicy.PlanStartup(scope, timeline, []));
        AssertMissing(StartupHistoryReusePolicy.Missing(scope, scope.EndUtcExclusive, timeline), Interval("1", 2, 3));
    }

    [Fact]
    public void LaterStartupEndKeepsTheOldExactWindowAndChecksTheNewTailSeparately()
    {
        var scope = Scope();
        var old = new ArchiveResumableHistoryWindow("1", Start, Start.AddHours(2));
        var plan = StartupHistoryReusePolicy.PlanStartup(scope, Timeline(scope, []), [old]);

        AssertMissing(plan, Interval("1", 2, 4), Interval("1", 0, 2));
        AssertPartition(plan, [Interval("1", 0, 4)]);
    }

    [Fact]
    public void ACheckpointCrossingGreenIsNotReusedOrExpandedOverThatGreenRange()
    {
        var scope = Scope();
        var timeline = Timeline(scope, [Receipt("1", 1, 2)]);
        var old = new ArchiveResumableHistoryWindow("1", Start, Start.AddHours(3));

        var plan = StartupHistoryReusePolicy.PlanStartup(scope, timeline, [old]);

        AssertMissing(plan, Interval("1", 2, 4), Interval("1", 0, 1));
        AssertPartition(plan, StartupHistoryReusePolicy.MissingForStartup(scope, timeline));
    }

    [Fact]
    public void OverlappingCandidatesCannotDuplicateAnyNonGreenTimeAndAdjacentBoundariesAreExact()
    {
        var scope = Scope("1", "2");
        var timeline = Timeline(scope, [Receipt("1", 1, 2), Receipt("2", 2, 4)]);
        var plan = StartupHistoryReusePolicy.PlanStartup(scope, timeline,
            [new("1", Start.AddHours(2), Start.AddHours(3)),
                new("1", Start.AddHours(2.5), Start.AddHours(3.5)),
                new("1", Start, Start.AddHours(1)), new("2", Start, Start.AddHours(2))]);

        Assert.Contains(Interval("1", 2.5, 3.5), plan);
        Assert.DoesNotContain(Interval("1", 2, 3), plan);
        AssertPartition(plan, StartupHistoryReusePolicy.MissingForStartup(scope, timeline));
    }

    [Fact]
    public void BoundedCandidatesStillLeaveAnUnoptimizedRemainderToBeRequested()
    {
        var scope = Scope();
        var checkpoints = Enumerable.Range(0, EncryptedMessageArchive.MaximumResumableHistoryWindows)
            .Select(index => new ArchiveResumableHistoryWindow("1", Start.AddSeconds(index), Start.AddSeconds(index + 1))).ToArray();

        var plan = StartupHistoryReusePolicy.PlanStartup(scope, Timeline(scope, []), checkpoints);

        Assert.Equal(checkpoints.Length + 1, plan.Count);
        Assert.Contains(new ArchiveRequestedInterval("1", Start.AddSeconds(checkpoints.Length), scope.EndUtcExclusive), plan);
        AssertPartition(plan, [Interval("1", 0, 4)]);
    }

    [Fact]
    public void StartupContinuationMetadataMustBeBoundedAndInsideTheExactScope()
    {
        var scope = Scope();
        var timeline = Timeline(scope, []);
        foreach (var invalid in new ArchiveResumableHistoryWindow[]
        {
            new("2", Start, Start.AddHours(1)), new("1", Start.AddTicks(-1), Start.AddHours(1)),
            new("1", Start, Start.AddHours(4).AddTicks(1)), new("1", Start, Start)
        })
            Assert.Throws<ArgumentException>(() => StartupHistoryReusePolicy.PlanStartup(scope, timeline, [invalid]));
        Assert.Throws<ArgumentException>(() => StartupHistoryReusePolicy.PlanStartup(scope, timeline,
            Enumerable.Repeat(new ArchiveResumableHistoryWindow("1", Start, Start.AddHours(1)),
                EncryptedMessageArchive.MaximumResumableHistoryWindows + 1).ToArray()));
    }

    [Fact]
    public void ManualGapFillKeepsGreenAfterFullRecheckFailedAndResumesTheExactOlderGap()
    {
        var scope = Scope();
        var timeline = Timeline(scope, [
            Receipt("1", 0, 1), Receipt("1", 0, 4, ArchiveTimelineReceiptState.Failed, observedDays: 2)]);
        var saved = new ArchiveResumableHistoryWindow("1", Start.AddHours(1), Start.AddHours(3));

        var gaps = StartupHistoryReusePolicy.PlanManualGapFill(scope, timeline, [saved]);

        AssertMissing(gaps, Interval("1", 3, 4), Interval("1", 1, 3));
        AssertPartition(gaps, [Interval("1", 1, 4)]);
    }

    [Fact]
    public void ManualGapFillMakesNoSourcePlanWhenFinishedReceiptsCoverTheSelection()
    {
        var scope = Scope();
        var timeline = Timeline(scope, [
            Receipt("1", 0, 2), Receipt("1", 2, 4), Receipt("1", 1, 3, ArchiveTimelineReceiptState.Paused)]);
        Assert.Empty(StartupHistoryReusePolicy.PlanManualGapFill(scope, timeline, [
            new("1", Start.AddHours(1), Start.AddHours(3))]));
    }

    private static void AssertPartition(IReadOnlyList<ArchiveRequestedInterval> plan,
        IReadOnlyList<ArchiveRequestedInterval> missing)
    {
        foreach (var key in plan.Select(item => item.ScopeKey).Concat(missing.Select(item => item.ScopeKey)).Distinct())
        {
            var actual = plan.Where(item => item.ScopeKey == key).OrderBy(item => item.StartUtc).ToArray();
            Assert.All(actual, item => Assert.True(item.StartUtc < item.EndUtc));
            for (var index = 1; index < actual.Length; index++)
                Assert.True(actual[index - 1].EndUtc <= actual[index].StartUtc);
            var boundaries = actual.Concat(missing.Where(item => item.ScopeKey == key))
                .SelectMany(item => new[] { item.StartUtc, item.EndUtc }).Distinct().Order().ToArray();
            foreach (var boundary in boundaries)
                Assert.Equal(missing.Any(item => item.ScopeKey == key && item.StartUtc <= boundary && boundary < item.EndUtc),
                    actual.Any(item => item.StartUtc <= boundary && boundary < item.EndUtc));
        }
    }

    private static QueryScope Scope(params string[] keys) =>
        new(keys.Length == 0 ? new[] { "1" } : keys, Start, Start.AddHours(4));

    private static ArchiveCoverageTimeline Timeline(QueryScope scope, ArchiveTimelineReceipt[] receipts,
        ArchiveTimelineBucket[]? buckets = null) =>
        new("10000", scope.StartUtcInclusive, scope.EndUtcExclusive, 4,
            scope.GroupIds.Select(key => new ArchiveTimelineConversation(key, "合成会话" + key)).ToArray(),
            buckets ?? [], receipts);

    private static ArchiveTimelineReceipt Receipt(string key, double startHours, double endHours,
        ArchiveTimelineReceiptState state = ArchiveTimelineReceiptState.Finished, double? observedDays = 1) =>
        new(key, Start.AddHours(startHours), Start.AddHours(endHours), state,
            state == ArchiveTimelineReceiptState.Finished ? ArchiveTimelineReason.None : ArchiveTimelineReason.SourceUnavailable,
            observedDays is { } days ? Start.AddDays(days) : null);

    private static ArchiveRequestedInterval Interval(string key, double startHours, double endHours) =>
        new(key, Start.AddHours(startHours), Start.AddHours(endHours));

    private static void AssertMissing(IReadOnlyList<ArchiveRequestedInterval> actual, params ArchiveRequestedInterval[] expected) =>
        Assert.Equal<ArchiveRequestedInterval>(expected, actual);
}
