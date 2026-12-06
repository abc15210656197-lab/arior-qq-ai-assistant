using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicQuietWindowTenMinuteTests
{
    private static readonly DateTimeOffset Arrived = new(2026, 11, 28, 4, 24, 0, TimeSpan.Zero);
    private static AcademicSource Source(string id, string group = "10002") => new(id, group, "合成群" + group, Arrived.AddDays(-1));

    [Fact]
    public void SingleMessageUsesExactlyTenMinutesWithoutReadingOrClassifyingItsText()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        Assert.Equal(10, store.ReadLearningSnapshot().Settings.OfficialGroupQuietWindowMinutes);
        store.Enable(["10002"], Arrived.AddHours(-1));
        store.EnqueueBatch([Source("single")], receivedAtUtc: Arrived);
        Assert.Empty(Due(store, Arrived.AddMinutes(10).AddTicks(-1), out var deadline));
        Assert.Equal(Arrived.AddMinutes(10), deadline);
        Assert.Single(Due(store, Arrived.AddMinutes(10), out deadline));
        Assert.Null(deadline);
    }

    [Fact]
    public void NewMessageRestartsOnlyItsGroupsQuietPeriodFromTheLastLocalArrival()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002", "10003"], Arrived.AddHours(-1));
        store.EnqueueBatch([Source("a1"), Source("b1", "10003")], receivedAtUtc: Arrived);
        store.EnqueueBatch([Source("a2")], receivedAtUtc: Arrived.AddMinutes(9));
        var atTen = Due(store, Arrived.AddMinutes(10), out var deadline);
        Assert.Equal("b1", Assert.Single(atTen).Source.MessageId);
        Assert.Equal(Arrived.AddMinutes(19), deadline);
        Assert.Equal(3, Due(store, Arrived.AddMinutes(19), out _).Count);
    }

    [Fact]
    public void ExistingPersistedQueueRecalculatesWhenTheSettingChangesFromFifteenToTen()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002"], Arrived.AddHours(-1));
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietWindow, 15);
        store.EnqueueBatch([Source("saved")], receivedAtUtc: Arrived);
        Assert.Empty(Due(store, Arrived.AddMinutes(6), out var oldDeadline));
        Assert.Equal(Arrived.AddMinutes(15), oldDeadline);
        store = fixture.Open();
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietWindow, 10);
        store = fixture.Open();
        Assert.Empty(Due(store, Arrived.AddMinutes(6), out var deadline));
        Assert.Equal(Arrived.AddMinutes(10), deadline);
        Assert.Equal(Arrived, Assert.Single(store.GetDueJobs(Arrived.AddHours(1), 12)).ReceivedAtUtc);
        Assert.Single(Due(store, Arrived.AddMinutes(10), out _));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(15)]
    [InlineData(30)]
    public void ExplicitCustomQuietWindowSurvivesRestartAndDoesNotChangeOtherIntervals(int quiet)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietWindow, quiet);
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietMaxAge, 30);
        store.SaveLearningInterval(AcademicLearningInterval.OfficialSummary, 5);
        store.SaveLearningInterval(AcademicLearningInterval.CommunitySummary, 60);
        var saved = fixture.Open().ReadLearningSnapshot().Settings;
        Assert.Equal(quiet, saved.OfficialGroupQuietWindowMinutes);
        Assert.Equal(30, saved.OfficialGroupMaxAgeMinutes);
        Assert.Equal(5, saved.OfficialSummaryDelayMinutes);
        Assert.Equal(60, saved.CommunitySummaryIntervalMinutes);
    }

    [Fact]
    public void ExistingMaxAgeCapAndExplicitFlushStillWork()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002"], Arrived.AddHours(-1));
        store.EnqueueBatch([Source("one")], receivedAtUtc: Arrived);
        store.EnqueueBatch([Source("two")], receivedAtUtc: Arrived.AddMinutes(9));
        store.EnqueueBatch([Source("three")], receivedAtUtc: Arrived.AddMinutes(18));
        Assert.Empty(Due(store, Arrived.AddMinutes(19), out var deadline));
        Assert.Equal(Arrived.AddMinutes(20), deadline);
        Assert.Equal(3, Due(store, Arrived.AddMinutes(20), out _).Count);
        Assert.Equal(3, store.GetDueJobsWithQuietWindow(Arrived.AddMinutes(18), 12, null,
            TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20), bypassQuietWindow: true, out _, out _, out _).Count);
    }

    [Fact]
    public void LateWakeAndReopenPreserveBatchBoundaryAtTheExactLocalDeadline()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002", "10003"], Arrived.AddHours(-1));
        store.EnqueueBatch([Source("first"), Source("other", "10003")], receivedAtUtc: Arrived);
        store.EnqueueBatch([Source("before")], receivedAtUtc: Arrived.AddMinutes(9));
        store.EnqueueBatch([Source("boundary")], receivedAtUtc: Arrived.AddMinutes(19));
        var queue = Advance(store, Arrived.AddMinutes(20).ToOffset(TimeSpan.FromHours(8)));
        Assert.Equal(4, queue.DueJobs.Count);
        Assert.Equal(new[] { "first", "first", "first", "other" }, queue.DueJobs.Select(job => job.QuietBatchId));
        Assert.Empty(queue.QuietJobs);
        Assert.Null(queue.NextQuietWakeUtc);

        // Once group 10002's sealed batch starts, later arrivals wait in the next quiet window.
        var started = store.BeginOfficialAttempts(
            queue.DueJobs.Where(job => job.Source.GroupId == "10002").ToArray(),
            Arrived.AddMinutes(20));
        Assert.Equal(3, started.Length);
        store.EnqueueBatch([Source("after-start")], receivedAtUtc: Arrived.AddMinutes(20).AddSeconds(30));

        store = fixture.Open();
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietWindow, 15);
        var reopened = Advance(store, Arrived.AddMinutes(21));
        Assert.Equal("other", Assert.Single(reopened.DueJobs, job => job.Attempts == 0).QuietBatchId);
        Assert.Equal(3, reopened.DueJobs.Count(job => job.Source.GroupId == "10002" && job.QuietBatchId == "first" && job.Attempts == 1));
        Assert.Equal("after-start", Assert.Single(reopened.QuietJobs).Source.MessageId);
        Assert.Equal(Arrived.AddMinutes(35).AddSeconds(30), reopened.NextQuietWakeUtc);
    }

    [Fact]
    public void SealedWaitingBatchAbsorbsLaterMessagesFromSameGroupBeforeDispatch()
    {
        var groups = new HashSet<string>(["10002", "10003"], StringComparer.Ordinal);
        using (var fixture = new Fixture())
        {
            var store = fixture.Open();
            store.Enable(["10002"], Arrived.AddHours(-1));
            store.ObserveAcademicServiceHold(Arrived.AddMinutes(30));
            store.EnqueueBatch([Source("m1"), Source("m2")], receivedAtUtc: Arrived);

            var sealedInitial = Advance(store, Arrived.AddMinutes(10));
            Assert.Empty(sealedInitial.QuietGroups);
            Assert.Equal(2, Assert.Single(sealedInitial.SealedGroups).MessageCount);

            // Four more arrivals while the sealed batch is still waiting must merge into the same batch.
            store.EnqueueBatch([Source("m3"), Source("m4"), Source("m5"), Source("m6")], receivedAtUtc: Arrived.AddMinutes(12));
            var absorbed = Advance(store, Arrived.AddMinutes(12));
            Assert.Empty(absorbed.QuietGroups);
            Assert.Empty(absorbed.QuietJobs);
            var sealedGroup = Assert.Single(absorbed.SealedGroups);
            Assert.Equal(6, sealedGroup.MessageCount);

            var released = store.AdvanceOfficialQuietWindow(Arrived.AddMinutes(30), AcademicNoticeExtractor.MaximumBatchSize, groups, false);
            Assert.Equal(6, released.DueJobs.Count);
            Assert.All(released.DueJobs, job => Assert.Equal("m1", job.QuietBatchId));
            var dispatched = AcademicWorkflowController.SelectOfficialDispatch(released.DueJobs, quietWindowEnabled: true, _ => true);
            Assert.Equal(6, dispatched.Count);
        }

        // Single-pass evaluation with an already-due pair plus fresh arrivals must also coalesce into one batch.
        using (var fixture = new Fixture())
        {
            var store = fixture.Open();
            store.Enable(["10002"], Arrived.AddHours(-2));
            store.EnqueueBatch([Source("old1"), Source("old2")], receivedAtUtc: Arrived.AddMinutes(-20));
            store.EnqueueBatch([Source("new1"), Source("new2"), Source("new3"), Source("new4")], receivedAtUtc: Arrived);

            var queue = Advance(store, Arrived);
            Assert.Empty(queue.QuietGroups);
            Assert.Equal(6, Assert.Single(queue.SealedGroups).MessageCount);
            Assert.Equal(6, queue.DueJobs.Count);
            Assert.All(queue.DueJobs, job => Assert.Equal("old1", job.QuietBatchId));
        }
    }

    [Fact]
    public void InFlightBatchIsUntouchedAndLaterMessagesEnterNextQuietBatch()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002"], Arrived.AddHours(-1));
        store.EnqueueBatch([Source("first"), Source("second")], receivedAtUtc: Arrived);
        var sealedQueue = Advance(store, Arrived.AddMinutes(10));
        var started = store.BeginOfficialAttempts(sealedQueue.DueJobs, Arrived.AddMinutes(10));
        Assert.Equal(2, started.Length);

        store.EnqueueBatch([Source("next1"), Source("next2")], receivedAtUtc: Arrived.AddMinutes(11));
        var afterArrival = Advance(store, Arrived.AddMinutes(12));
        Assert.Empty(afterArrival.SealedGroups);
        Assert.Empty(afterArrival.DueJobs);
        var waiting = Assert.Single(afterArrival.QuietGroups);
        Assert.Equal(2, waiting.MessageCount);
        Assert.Equal(Arrived.AddMinutes(21), waiting.ReadyAtUtc);

        // Even if the in-flight batch fails and enters retry, later messages remain in their own batch.
        store.FinishOfficialAttempts(started, Arrived.AddMinutes(12), notBefore: Arrived.AddMinutes(15));
        var nextSealed = Advance(store, Arrived.AddMinutes(21));
        Assert.Equal(2, Assert.Single(nextSealed.SealedGroups).MessageCount);
        var allReady = nextSealed.DueJobs;
        Assert.Equal(4, allReady.Count);
        Assert.Equal(new string?[] { "next1", "next1", "first", "first" },
            allReady.OrderBy(job => job.Attempts).ThenBy(job => job.Source.MessageId, StringComparer.Ordinal)
                .Select(job => job.QuietBatchId).ToArray());
        var firstDispatched = AcademicWorkflowController.SelectOfficialDispatch(allReady, quietWindowEnabled: true, _ => true);
        Assert.Single(firstDispatched);
        Assert.Equal(1, firstDispatched[0].Attempts);
    }

    [Fact]
    public void SealedWaitingBatchSplitsOnlyWhenExceedingMaximumBatchSize()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var groups = new HashSet<string>(["10002"], StringComparer.Ordinal);
        store.Enable(["10002"], Arrived.AddHours(-1));
        store.ObserveAcademicServiceHold(Arrived.AddMinutes(40));

        AcademicSource OrderedSource(int number, DateTimeOffset? sentAtUtc = null) =>
            new($"m{number:D2}", "10002", "合成群10002", sentAtUtc ?? Arrived.AddHours(-2).AddMinutes(number));

        store.EnqueueBatch([OrderedSource(1), OrderedSource(2)], receivedAtUtc: Arrived);
        var firstSeal = store.AdvanceOfficialQuietWindow(Arrived.AddMinutes(10), AcademicNoticeExtractor.MaximumBatchSize, groups, false);
        Assert.Equal(2, Assert.Single(firstSeal.SealedGroups).MessageCount);

        // Add 22 more arrivals (24 total > MaximumBatchSize 20): first 18 absorb into m01, 4 later arrivals overflow into QuietGroups.
        var firstFill = Enumerable.Range(3, 18).Select(i => OrderedSource(i)).ToArray();
        var overflowItems = Enumerable.Range(21, 4).Select(i => OrderedSource(i, Arrived.AddHours(-4).AddMinutes(i))).ToArray();
        store.EnqueueBatch(firstFill, receivedAtUtc: Arrived.AddMinutes(12));
        store.EnqueueBatch(overflowItems, receivedAtUtc: Arrived.AddMinutes(12).AddSeconds(1));
        var overflow = store.AdvanceOfficialQuietWindow(Arrived.AddMinutes(12).AddSeconds(1), AcademicNoticeExtractor.MaximumBatchSize, groups, false);
        Assert.Equal(AcademicNoticeExtractor.MaximumBatchSize, Assert.Single(overflow.SealedGroups).MessageCount);
        var quiet = Assert.Single(overflow.QuietGroups);
        Assert.Equal(4, quiet.MessageCount);
        Assert.Equal(Arrived.AddMinutes(22).AddSeconds(1), quiet.ReadyAtUtc);

        // Once the overflow batch seals and the hold lifts, Batch 1 (20 items) still dispatches first as one full batch,
        // even though Batch 2 carries earlier SentAtUtc timestamps.
        var lifted = store.AdvanceOfficialQuietWindow(Arrived.AddMinutes(40), AcademicNoticeExtractor.MaximumBatchSize, groups, false);
        Assert.Equal(AcademicNoticeExtractor.MaximumBatchSize, lifted.DueJobs.Count);
        Assert.All(lifted.DueJobs, job => Assert.Equal("m01", job.QuietBatchId));

        var batch1Started = store.BeginOfficialAttempts(lifted.DueJobs, Arrived.AddMinutes(40));
        Assert.Equal(AcademicNoticeExtractor.MaximumBatchSize, batch1Started.Length);

        // New arrival m25 absorbs into the unstarted 4-item Batch 2 instead of starting a 3rd batch.
        store.EnqueueBatch([OrderedSource(25)], receivedAtUtc: Arrived.AddMinutes(41));
        var batch2 = store.AdvanceOfficialQuietWindow(Arrived.AddMinutes(41), AcademicNoticeExtractor.MaximumBatchSize, groups, false);
        Assert.Empty(batch2.QuietGroups);
        Assert.Equal(5, Assert.Single(batch2.SealedGroups).MessageCount);
        Assert.Equal(5, batch2.DueJobs.Count);
        Assert.All(batch2.DueJobs, job => Assert.Equal("m21", job.QuietBatchId));
    }

    [Fact]
    public void ServiceHoldSealsLocallyAndDoesNotConsumeOrRestartAttempts()
    {
        using var fixture = new Fixture();
        var now = DateTimeOffset.UtcNow;
        var store = fixture.Open();
        var arrived = now.AddMinutes(-10);
        var holdUntil = now.AddMinutes(5);
        store.Enable(["10002"], arrived.AddHours(-1));
        store.EnqueueBatch([Source("held")], receivedAtUtc: arrived);
        var preDeadline = Advance(store, now.AddTicks(-1));
        Assert.Single(preDeadline.QuietGroups);
        store.ObserveAcademicServiceHold(holdUntil);

        var held = Advance(store, now);
        Assert.Empty(held.QuietGroups);
        Assert.Empty(held.DueJobs);
        Assert.Equal(1, Assert.Single(held.SealedGroups).MessageCount);
        var eligible = Assert.Single(Advance(store, holdUntil).DueJobs);
        Assert.Equal(0, eligible.Attempts);
        var claimed = Assert.Single(store.BeginOfficialAttempts([eligible], holdUntil));
        Assert.Empty(store.BeginOfficialAttempts([eligible], holdUntil));
        Assert.Empty(Advance(store, holdUntil).SealedGroups);

        var retryAt = holdUntil.AddMinutes(2);
        store.FinishOfficialAttempts([claimed], holdUntil, retryAt);
        var retry = Advance(store, retryAt.AddTicks(-1));
        Assert.Equal(1, retry.RetryWaitingCount);
        Assert.Equal(retryAt, retry.NextRetryUtc);
        Assert.Empty(retry.DueJobs);
        Assert.Empty(retry.QuietGroups);
        Assert.Empty(retry.SealedGroups);
        var readyRetry = Assert.Single(Advance(store, retryAt).DueJobs);
        Assert.Equal(1, readyRetry.Attempts);
        Assert.Equal(eligible.QuietBatchId, readyRetry.QuietBatchId);
    }

    [Fact]
    public void ManualFlushIsPrioritizedForItsFirstDispatchAndResumesNormalOrderOnRetry()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002", "10003"], Arrived.AddHours(-1));
        store.EnqueueBatch([Source("earlier")], receivedAtUtc: Arrived);
        store.EnqueueBatch([Source("manual", "10003")], receivedAtUtc: Arrived.AddMinutes(9));
        var now = Arrived.AddMinutes(10);
        var groups = new HashSet<string>(["10002", "10003"], StringComparer.Ordinal);
        var flush = store.AdvanceOfficialQuietWindow(now, 12, groups, false, manualFlushTimesUtc: [now]);
        Assert.Equal(new[] { "manual", "earlier" }, flush.DueJobs.Select(job => job.Source.MessageId));
        var manual = flush.DueJobs[0];
        Assert.True(manual.IsFirstManualQuietDispatch);
        var attempt = Assert.Single(store.BeginOfficialAttempts([manual], now));
        store.FinishOfficialAttempts([attempt], now);
        var afterRetry = Advance(store, now.AddSeconds(10));
        Assert.Equal(new[] { "earlier", "manual" }, afterRetry.DueJobs.Select(job => job.Source.MessageId));
        Assert.False(afterRetry.DueJobs[1].IsFirstManualQuietDispatch);
    }

    private static AcademicOfficialQueue Advance(AcademicWorkflowStore store, DateTimeOffset now) =>
        store.AdvanceOfficialQuietWindow(now, 12, new HashSet<string>(["10002", "10003"], StringComparer.Ordinal), false);

    private static IReadOnlyList<AcademicJob> Due(AcademicWorkflowStore store, DateTimeOffset now, out DateTimeOffset? deadline)
    {
        var settings = store.ReadLearningSnapshot().Settings;
        return store.GetDueJobsWithQuietWindow(now, 12, null, TimeSpan.FromMinutes(settings.OfficialGroupQuietWindowMinutes),
            TimeSpan.FromMinutes(settings.OfficialGroupMaxAgeMinutes), false, out deadline, out _, out _);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "quiet-ten-" + Guid.NewGuid().ToString("N") + ".db");
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private EncryptedMessageArchive? _archive;
        internal AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new(_archive, "10001");
        }
        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
