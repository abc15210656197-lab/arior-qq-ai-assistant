using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    public void NewMessageSharesOfficialBufferAcrossAllGroupsUntilCooldownAndQuietSettlePass()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002", "10003"], Arrived.AddHours(-1));
        store.EnqueueBatch([Source("a1")], receivedAtUtc: Arrived);
        store.EnqueueBatch([Source("b1", "10003")], receivedAtUtc: Arrived.AddMinutes(9).AddSeconds(30));

        // Cooldown (10m) elapses at +10m, but last message (group 10003) is only 30s old (< 60s settle),
        // so BOTH official groups keep waiting together until +10m30s.
        var atTen = Due(store, Arrived.AddMinutes(10), out var deadline, out var bufferAtTen);
        Assert.Empty(atTen);
        Assert.Equal(Arrived.AddMinutes(10).AddSeconds(30), deadline);
        Assert.NotNull(bufferAtTen);
        Assert.Equal(2, bufferAtTen!.MessageCount);
        Assert.Equal(2, bufferAtTen.GroupCount);
        Assert.Equal(Arrived, bufferAtTen.FirstMessageAtUtc);
        Assert.Equal(Arrived.AddMinutes(9).AddSeconds(30), bufferAtTen.LastMessageAtUtc);
        Assert.Equal(Arrived.AddMinutes(10), bufferAtTen.EarliestPackAtUtc);
        Assert.Equal(Arrived.AddMinutes(20), bufferAtTen.LatestPackAtUtc);
        Assert.Equal(Arrived.AddMinutes(10).AddSeconds(30), bufferAtTen.ExpectedPackAtUtc);
        Assert.Equal(60, bufferAtTen.QuietSettleSeconds);

        // Another arrival from group 10002 at +10m15s extends quiet settle for ALL official groups until +11m15s.
        store.EnqueueBatch([Source("a2")], receivedAtUtc: Arrived.AddMinutes(10).AddSeconds(15));
        Assert.Empty(Due(store, Arrived.AddMinutes(10).AddSeconds(30), out deadline, out var extended));
        Assert.Equal(Arrived.AddMinutes(11).AddSeconds(15), deadline);
        Assert.Equal(3, extended!.MessageCount);
        Assert.Equal(2, extended.GroupCount);

        var packed = Due(store, Arrived.AddMinutes(11).AddSeconds(15), out deadline, out var cleared);
        Assert.Equal(3, packed.Count);
        Assert.Null(deadline);
        Assert.Null(cleared);
    }

    [Fact]
    public void CustomQuietSettleIntervalsWaitAcrossGroupsAndRespectDefaultCooldown()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002", "10003"], Arrived.AddHours(-1));
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietWindow, 5);
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietSettle, 120);
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietMaxAge, 15);
        store = fixture.Open();
        Assert.Equal(120, store.ReadLearningSnapshot().Settings.OfficialQuietSettleSeconds);

        store.EnqueueBatch([Source("a1")], receivedAtUtc: Arrived);
        store.EnqueueBatch([Source("b1", "10003")], receivedAtUtc: Arrived.AddMinutes(4));

        // Cooldown ends at +5m, settle requires 120s quiet -> expected at +6m.
        Assert.Empty(Due(store, Arrived.AddMinutes(5), out var deadline));
        Assert.Equal(Arrived.AddMinutes(6), deadline);
        Assert.Empty(Due(store, Arrived.AddMinutes(5).AddSeconds(59), out _));

        var due = Due(store, Arrived.AddMinutes(6), out deadline);
        Assert.Equal(2, due.Count);
        Assert.Null(deadline);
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
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietSettle, 30);
        store.SaveLearningInterval(AcademicLearningInterval.CommunitySummary, 60);
        var saved = fixture.Open().ReadLearningSnapshot().Settings;
        Assert.Equal(quiet, saved.OfficialGroupQuietWindowMinutes);
        Assert.Equal(30, saved.OfficialQuietSettleSeconds);
        Assert.Equal(30, saved.OfficialGroupMaxAgeMinutes);
        Assert.Equal(60, saved.CommunitySummaryIntervalMinutes);
    }

    [Fact]
    public void LegacyAndUnknownOfficialCadenceValuesFallBackToValidDefaults()
    {
        var legacyTenTwenty = new AcademicLearningSettings
        {
            OfficialGroupQuietWindowMinutes = 10,
            OfficialGroupMaxAgeMinutes = 20
        }.NormalizeOfficialCadence();
        Assert.Equal(10, legacyTenTwenty.OfficialGroupQuietWindowMinutes);
        Assert.Equal(60, legacyTenTwenty.OfficialQuietSettleSeconds);
        Assert.Equal(20, legacyTenTwenty.OfficialGroupMaxAgeMinutes);

        var legacyThreeTen = new AcademicLearningSettings
        {
            OfficialGroupQuietWindowMinutes = 3,
            OfficialQuietSettleSeconds = 45,
            OfficialGroupMaxAgeMinutes = 99
        }.NormalizeOfficialCadence();
        Assert.Equal(10, legacyThreeTen.OfficialGroupQuietWindowMinutes);
        Assert.Equal(60, legacyThreeTen.OfficialQuietSettleSeconds);
        Assert.Equal(20, legacyThreeTen.OfficialGroupMaxAgeMinutes);

        var maxBelowCooldown = new AcademicLearningSettings
        {
            OfficialGroupQuietWindowMinutes = 20,
            OfficialQuietSettleSeconds = 180,
            OfficialGroupMaxAgeMinutes = 10
        }.NormalizeOfficialCadence();
        Assert.Equal(20, maxBelowCooldown.OfficialGroupQuietWindowMinutes);
        Assert.Equal(180, maxBelowCooldown.OfficialQuietSettleSeconds);
        Assert.Equal(20, maxBelowCooldown.OfficialGroupMaxAgeMinutes);

        // Unified max-span raise rule: both load normalization and interval editing pick the first choice >= cooldown,
        // and unknown max-span values fall back to default 20 min before raising if cooldown > 20.
        var normalized15From10 = new AcademicLearningSettings
        {
            OfficialGroupQuietWindowMinutes = 15,
            OfficialQuietSettleSeconds = 60,
            OfficialGroupMaxAgeMinutes = 10
        }.NormalizeOfficialCadence();
        var edited15From10 = new AcademicLearningSettings
        {
            OfficialGroupQuietWindowMinutes = 5,
            OfficialQuietSettleSeconds = 60,
            OfficialGroupMaxAgeMinutes = 10
        }.WithInterval(AcademicLearningInterval.OfficialQuietWindow, 15);
        Assert.Equal(15, normalized15From10.OfficialGroupMaxAgeMinutes);
        Assert.Equal(normalized15From10.OfficialGroupMaxAgeMinutes, edited15From10.OfficialGroupMaxAgeMinutes);

        Assert.Equal(20, AcademicLearningSettings.ResolveOfficialMaxSpanMinutes(99, 15));
        Assert.Equal(30, AcademicLearningSettings.ResolveOfficialMaxSpanMinutes(99, 30));
    }

    [Fact]
    public void MaxAgeCapAndBypassQuietWindowStillWork()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002", "10003"], Arrived.AddHours(-1));
        store.EnqueueBatch([Source("one")], receivedAtUtc: Arrived);
        var count = 1;
        for (var seconds = 9 * 60 + 30; seconds <= 19 * 60 + 30; seconds += 50)
        {
            count++;
            var group = count % 2 == 0 ? "10003" : "10002";
            store.EnqueueBatch([Source($"m{count}", group)], receivedAtUtc: Arrived.AddSeconds(seconds));
        }

        // Continuous arrivals every 50s keep resetting quiet settle past +19m30s, so MaxAge (20m) force-packs at +20m.
        Assert.Empty(Due(store, Arrived.AddMinutes(19).AddSeconds(50), out var deadline));
        Assert.Equal(Arrived.AddMinutes(20), deadline);
        Assert.Equal(count, store.GetDueJobsWithQuietWindow(Arrived.AddMinutes(20), 20, null,
            TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(20),
            false, out _, out _, out _, out _, out _).Count);
        Assert.Equal(count, store.GetDueJobsWithQuietWindow(Arrived.AddMinutes(19).AddSeconds(30), 20, null,
            TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20), bypassQuietWindow: true, out _, out _, out _).Count);
    }

    [Fact]
    public void LateWakeAndReopenPreserveBatchBoundaryAtTheExactLocalDeadline()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002", "10003"], Arrived.AddHours(-1));
        store.EnqueueBatch([Source("first"), Source("other", "10003")], receivedAtUtc: Arrived);
        store.EnqueueBatch([Source("before")], receivedAtUtc: Arrived.AddMinutes(9).AddSeconds(30));
        store.EnqueueBatch([Source("boundary")], receivedAtUtc: Arrived.AddMinutes(10).AddSeconds(20));
        var queue = Advance(store, Arrived.AddMinutes(11).AddSeconds(20).ToOffset(TimeSpan.FromHours(8)));
        Assert.Equal(4, queue.DueJobs.Count);
        Assert.Equal(new[] { "first", "first", "first", "first" }, queue.DueJobs.Select(job => job.QuietBatchId));
        Assert.Empty(queue.QuietJobs);
        Assert.Null(queue.NextQuietWakeUtc);

        // Once group 10002's sealed batch members start, later arrivals wait in a fresh buffer.
        var started = store.BeginOfficialAttempts(
            queue.DueJobs.Where(job => job.Source.GroupId == "10002").ToArray(),
            Arrived.AddMinutes(11).AddSeconds(20));
        Assert.Equal(3, started.Length);
        store.EnqueueBatch([Source("after-start")], receivedAtUtc: Arrived.AddMinutes(11).AddSeconds(50));

        store = fixture.Open();
        store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietWindow, 15);
        var reopened = Advance(store, Arrived.AddMinutes(12));
        Assert.Equal("first", Assert.Single(reopened.DueJobs, job => job.Attempts == 0).QuietBatchId);
        Assert.Equal(3, reopened.DueJobs.Count(job => job.Source.GroupId == "10002" && job.QuietBatchId == "first" && job.Attempts == 1));
        Assert.Equal("after-start", Assert.Single(reopened.QuietJobs).Source.MessageId);
        Assert.Equal(Arrived.AddMinutes(26).AddSeconds(50), reopened.NextQuietWakeUtc);
    }

    [Fact]
    public void PackedBufferResetsTimerForSubsequentArrivalsIntoNewBuffer()
    {
        var groups = new HashSet<string>(["10002", "10003"], StringComparer.Ordinal);
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002", "10003"], Arrived.AddHours(-1));
        store.ObserveAcademicServiceHold(Arrived.AddMinutes(30));
        store.EnqueueBatch([Source("m1"), Source("m2", "10003")], receivedAtUtc: Arrived);

        var sealedInitial = Advance(store, Arrived.AddMinutes(10));
        Assert.Empty(sealedInitial.QuietGroups);
        Assert.Null(sealedInitial.OfficialBuffer);
        Assert.Equal(2, sealedInitial.SealedGroups.Sum(g => g.MessageCount));
        Assert.NotNull(sealedInitial.OfficialSealed);
        Assert.Equal(2, sealedInitial.OfficialSealed!.MessageCount);
        Assert.Equal(2, sealedInitial.OfficialSealed.GroupCount);
        Assert.Equal(Arrived.AddMinutes(10), sealedInitial.OfficialSealed.SealedAtUtc);
        Assert.Equal(AcademicOfficialSealReason.QuietSettled, sealedInitial.OfficialSealed.Reason);
        Assert.Equal(60, sealedInitial.OfficialSealed.QuietSettleSeconds);

        // New arrivals after the shared buffer was packed enter a fresh buffer and restart timing.
        store.EnqueueBatch([Source("m3"), Source("m4", "10003"), Source("m5"), Source("m6")], receivedAtUtc: Arrived.AddMinutes(12));
        var newBufferState = Advance(store, Arrived.AddMinutes(12));
        Assert.Equal(2, newBufferState.SealedGroups.Sum(g => g.MessageCount));
        Assert.Equal(4, newBufferState.QuietJobs.Count);
        Assert.NotNull(newBufferState.OfficialBuffer);
        Assert.Equal(4, newBufferState.OfficialBuffer!.MessageCount);
        Assert.Equal(2, newBufferState.OfficialBuffer.GroupCount);
        Assert.Equal(Arrived.AddMinutes(22), newBufferState.OfficialBuffer.EarliestPackAtUtc);
        Assert.Equal(Arrived.AddMinutes(22), newBufferState.NextQuietWakeUtc);

        // Before the second buffer packs (e.g. at +18m), only batch 1 (m1, m2) is due when hold lifts at +30m? Wait: at +30m BOTH are due.
        // Test at +21m with hold lifted at +21m: only batch 1 dispatches while m3..m6 stay waiting in the second buffer.
        store.ObserveAcademicServiceHold(Arrived.AddMinutes(21));
        var at21 = store.AdvanceOfficialQuietWindow(Arrived.AddMinutes(21), AcademicNoticeExtractor.MaximumBatchSize, groups, false);
        Assert.Equal(2, at21.DueJobs.Count);
        Assert.All(at21.DueJobs, job => Assert.Equal("m1", job.QuietBatchId));
        Assert.Equal(4, at21.QuietJobs.Count);

        var at22 = store.AdvanceOfficialQuietWindow(Arrived.AddMinutes(22), AcademicNoticeExtractor.MaximumBatchSize, groups, false);
        Assert.Equal(6, at22.DueJobs.Count);
        Assert.Equal(2, at22.DueJobs.Count(job => job.QuietBatchId == "m1"));
        Assert.Equal(4, at22.DueJobs.Count(job => job.QuietBatchId == "m3"));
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
        var firstDispatched = AcademicWorkflowController.SelectOfficialDispatch(allReady, _ => true);
        Assert.Single(firstDispatched);
        Assert.Equal(1, firstDispatched[0].Attempts);
    }

    [Fact]
    public void PackedBufferOverMaximumBatchSizeDefersOverflowWithoutReorderingSameGroup()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var groups = new HashSet<string>(["10002", "10003"], StringComparer.Ordinal);
        store.Enable(["10002", "10003"], Arrived.AddHours(-1));

        AcademicSource OrderedSource(string prefix, string group, int number, DateTimeOffset sentAtUtc) =>
            new($"{prefix}{number:D2}", group, "合成群" + group, sentAtUtc);

        // 12 messages in group 10002 followed chronologically by 12 messages in group 10003 (24 total > max 20).
        var groupOne = Enumerable.Range(1, 12)
            .Select(i => OrderedSource("a", "10002", i, Arrived.AddHours(-2).AddMinutes(i))).ToArray();
        var groupTwo = Enumerable.Range(1, 12)
            .Select(i => OrderedSource("b", "10003", i, Arrived.AddHours(-1).AddMinutes(i))).ToArray();
        store.EnqueueBatch([.. groupOne, .. groupTwo], receivedAtUtc: Arrived);

        var packed = store.AdvanceOfficialQuietWindow(Arrived.AddMinutes(10), AcademicNoticeExtractor.MaximumBatchSize, groups, false);
        Assert.Equal(AcademicNoticeExtractor.MaximumBatchSize, packed.DueJobs.Count);
        var dispatch1 = AcademicWorkflowController.SelectOfficialDispatch(packed.DueJobs, _ => true);
        Assert.Equal(20, dispatch1.Count);
        Assert.Equal(
            [.. Enumerable.Range(1, 12).Select(i => $"a{i:D2}"), .. Enumerable.Range(1, 8).Select(i => $"b{i:D2}")],
            dispatch1.Select(j => j.Source.MessageId).ToArray());

        var started1 = store.BeginOfficialAttempts(dispatch1, Arrived.AddMinutes(10));
        Assert.Equal(20, started1.Length);

        var remaining = store.AdvanceOfficialQuietWindow(Arrived.AddMinutes(10), AcademicNoticeExtractor.MaximumBatchSize, groups, false);
        var dispatch2 = AcademicWorkflowController.SelectOfficialDispatch(remaining.DueJobs, _ => true);
        Assert.Equal(4, dispatch2.Count);
        Assert.Equal(["b09", "b10", "b11", "b12"], dispatch2.Select(j => j.Source.MessageId).ToArray());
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
        var groups = new HashSet<string>(["10002", "10003"], StringComparer.Ordinal);
        store.Enable(["10002", "10003"], Arrived.AddHours(-1));
        store.ObserveAcademicServiceHold(Arrived.AddMinutes(20));

        // First buffer packs naturally at +10m during service hold.
        store.EnqueueBatch([Source("earlier")], receivedAtUtc: Arrived);
        Advance(store, Arrived.AddMinutes(10));

        // Second buffer receives a message at +12m and is manually flushed at +15m.
        store.EnqueueBatch([Source("manual", "10003")], receivedAtUtc: Arrived.AddMinutes(12));
        var flushed = store.AdvanceOfficialQuietWindow(Arrived.AddMinutes(15), 12, groups, false, manualFlushTimesUtc: [Arrived.AddMinutes(15)]);
        Assert.Equal(2, flushed.SealedGroups.Count);
        Assert.Equal(AcademicOfficialSealReason.ManualFlush, flushed.OfficialSealed?.Reason);
        Assert.Equal(Arrived.AddMinutes(15), flushed.OfficialSealed?.SealedAtUtc);

        var now = Arrived.AddMinutes(20);
        var released = store.AdvanceOfficialQuietWindow(now, 12, groups, false);
        Assert.Equal(new[] { "manual", "earlier" }, released.DueJobs.Select(job => job.Source.MessageId));
        var manual = released.DueJobs[0];
        Assert.True(manual.IsFirstManualQuietDispatch);
        var attempt = Assert.Single(store.BeginOfficialAttempts([manual], now));
        store.FinishOfficialAttempts([attempt], now);
        var afterRetry = Advance(store, now.AddSeconds(10));
        Assert.Equal(new[] { "earlier", "manual" }, afterRetry.DueJobs.Select(job => job.Source.MessageId));
        Assert.False(afterRetry.DueJobs[1].IsFirstManualQuietDispatch);
    }

    [Fact]
    public void ReopeningPersistedLegacyAndUnknownCadenceSettingsFallsBackWithoutThrowing()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        Assert.Equal(10, store.ReadLearningSnapshot().Settings.OfficialGroupQuietWindowMinutes);
        store.SaveLearningInterval(AcademicLearningInterval.CommunitySummary, 60);

        // Case 1: Revision 0 with legacy 3 / 10 defaults migrates to 10 / 60 / 20 on reopen.
        fixture.MutateState(root =>
        {
            root["Learning"] = new JsonObject
            {
                ["SettingsRevision"] = 0,
                ["Settings"] = JsonSerializer.SerializeToNode(new AcademicLearningSettings
                {
                    OfficialGroupQuietWindowMinutes = 3,
                    OfficialGroupMaxAgeMinutes = 10
                })
            };
        });
        var rev0 = fixture.Open().ReadLearningSnapshot().Settings;
        Assert.Equal(10, rev0.OfficialGroupQuietWindowMinutes);
        Assert.Equal(60, rev0.OfficialQuietSettleSeconds);
        Assert.Equal(20, rev0.OfficialGroupMaxAgeMinutes);

        // Case 2: Revision 1 with 10 / 20 (missing OfficialQuietSettleSeconds) populates 60s default.
        fixture.MutateState(root =>
        {
            var settingsNode = JsonSerializer.SerializeToNode(new AcademicLearningSettings
            {
                OfficialGroupQuietWindowMinutes = 10,
                OfficialGroupMaxAgeMinutes = 20
            })!.AsObject();
            settingsNode.Remove("OfficialQuietSettleSeconds");
            root["Learning"] = new JsonObject
            {
                ["SettingsRevision"] = 1,
                ["Settings"] = settingsNode
            };
        });
        var rev1 = fixture.Open().ReadLearningSnapshot().Settings;
        Assert.Equal(10, rev1.OfficialGroupQuietWindowMinutes);
        Assert.Equal(60, rev1.OfficialQuietSettleSeconds);
        Assert.Equal(20, rev1.OfficialGroupMaxAgeMinutes);

        // Case 3: Unknown / out-of-range values fall back safely without throwing InvalidDataException.
        fixture.MutateState(root =>
        {
            root["Learning"] = new JsonObject
            {
                ["SettingsRevision"] = 2,
                ["Settings"] = JsonSerializer.SerializeToNode(new AcademicLearningSettings
                {
                    OfficialGroupQuietWindowMinutes = 7,
                    OfficialQuietSettleSeconds = 45,
                    OfficialGroupMaxAgeMinutes = 99,
                    CommunitySummaryIntervalMinutes = 60
                })
            };
        });
        var unknown = fixture.Open().ReadLearningSnapshot().Settings;
        Assert.Equal(10, unknown.OfficialGroupQuietWindowMinutes);
        Assert.Equal(60, unknown.OfficialQuietSettleSeconds);
        Assert.Equal(20, unknown.OfficialGroupMaxAgeMinutes);
        Assert.Equal(60, unknown.CommunitySummaryIntervalMinutes);

        // Case 4: Archives containing removed legacy fields (OfficialSummaryDelayMinutes / OfficialCadence)
        // deserialize cleanly without throwing or losing other settings, and raise MaxSpan consistently.
        fixture.MutateState(root =>
        {
            var settingsNode = JsonSerializer.SerializeToNode(new AcademicLearningSettings
            {
                OfficialGroupQuietWindowMinutes = 15,
                OfficialQuietSettleSeconds = 120,
                OfficialGroupMaxAgeMinutes = 10,
                CommunitySummaryIntervalMinutes = 360
            })!.AsObject();
            settingsNode["OfficialSummaryDelayMinutes"] = 9999;
            settingsNode["Advanced"]!["OfficialCadence"] = "Both";
            settingsNode["Advanced"]!["BatchRerun"] = "AddOnly";
            root["Learning"] = new JsonObject
            {
                ["SettingsRevision"] = 1,
                ["Settings"] = settingsNode
            };
        });
        var withRemovedFields = fixture.Open().ReadLearningSnapshot().Settings;
        Assert.Equal(15, withRemovedFields.OfficialGroupQuietWindowMinutes);
        Assert.Equal(120, withRemovedFields.OfficialQuietSettleSeconds);
        Assert.Equal(15, withRemovedFields.OfficialGroupMaxAgeMinutes);
        Assert.Equal(360, withRemovedFields.CommunitySummaryIntervalMinutes);
        Assert.Equal(AcademicBatchRerun.AddOnly, withRemovedFields.Advanced.BatchRerun);
    }

    [Fact]
    public void OfficialSealedRecordsMaxSpanReachedAndBypassRefreshReasons()
    {
        var groups = new HashSet<string>(["10002", "10003"], StringComparer.Ordinal);
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable(["10002", "10003"], Arrived.AddHours(-1));

        // Continuous chatter every 50s inside 60s settle keeps the same buffer open until 20m max span -> MaxSpanReached.
        var sentCount = 1;
        store.EnqueueBatch([Source("c0")], receivedAtUtc: Arrived);
        for (var offset = TimeSpan.FromMinutes(9.5); offset <= TimeSpan.FromMinutes(19.5); offset += TimeSpan.FromSeconds(50))
        {
            store.EnqueueBatch([Source($"c{sentCount}", sentCount % 2 == 0 ? "10002" : "10003")], receivedAtUtc: Arrived + offset);
            sentCount++;
        }
        var maxSpanSealed = store.AdvanceOfficialQuietWindow(Arrived.AddMinutes(20), AcademicNoticeExtractor.MaximumBatchSize, groups, false);
        Assert.Equal(AcademicOfficialSealReason.MaxSpanReached, maxSpanSealed.OfficialSealed?.Reason);
        Assert.Equal(Arrived.AddMinutes(20), maxSpanSealed.OfficialSealed?.SealedAtUtc);
        var started = store.BeginOfficialAttempts(maxSpanSealed.DueJobs, Arrived.AddMinutes(20));
        Assert.Equal(sentCount, started.Length);

        // Full refresh before cooldown seals via BypassRefresh.
        store.EnqueueBatch([Source("b1")], receivedAtUtc: Arrived.AddMinutes(21));
        var bypassSealed = store.AdvanceOfficialQuietWindow(Arrived.AddMinutes(22), 12, groups, bypassQuietWindow: true);
        Assert.Equal(AcademicOfficialSealReason.BypassRefresh, bypassSealed.OfficialSealed?.Reason);
        Assert.Equal(Arrived.AddMinutes(22), bypassSealed.OfficialSealed?.SealedAtUtc);
    }

    private static AcademicOfficialQueue Advance(AcademicWorkflowStore store, DateTimeOffset now) =>
        store.AdvanceOfficialQuietWindow(now, 12, new HashSet<string>(["10002", "10003"], StringComparer.Ordinal), false);

    private static IReadOnlyList<AcademicJob> Due(AcademicWorkflowStore store, DateTimeOffset now, out DateTimeOffset? deadline) =>
        Due(store, now, out deadline, out _);

    private static IReadOnlyList<AcademicJob> Due(
        AcademicWorkflowStore store,
        DateTimeOffset now,
        out DateTimeOffset? deadline,
        out AcademicOfficialBufferState? bufferState)
    {
        var settings = store.ReadLearningSnapshot().Settings;
        return store.GetDueJobsWithQuietWindow(
            now,
            12,
            null,
            TimeSpan.FromMinutes(settings.OfficialGroupQuietWindowMinutes),
            TimeSpan.FromSeconds(settings.OfficialQuietSettleSeconds),
            TimeSpan.FromMinutes(settings.OfficialGroupMaxAgeMinutes),
            false,
            out deadline,
            out _,
            out _,
            out _,
            out bufferState);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "quiet-ten-" + Guid.NewGuid().ToString("N") + ".db");
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private EncryptedMessageArchive? _archive;
        internal AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new(_archive, "10001");
        }
        internal void MutateState(Action<JsonObject> mutate)
        {
            var payload = _archive!.ReadAcademicWorkflowState("10001").State!;
            var root = JsonNode.Parse(payload)!.AsObject();
            mutate(root);
            _archive.Dispose();
            _archive = null;
            using var connection = new EncryptedSqliteConnection(_path, _key);
            connection.Execute("UPDATE app_state SET payload=? WHERE name=?", root.ToJsonString(), "academic-workflow/v1:10001");
        }
        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
