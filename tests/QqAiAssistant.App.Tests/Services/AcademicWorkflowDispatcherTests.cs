using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicWorkflowDispatcherTests
{
    [Fact]
    public async Task IgnoringAnItemReturnsToTheCallerWhileTheWorkflowLockIsHeld()
    {
        var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
        await using var controller = new AcademicWorkflowController(session, null!, _ => Task.CompletedTask);
        var gateField = typeof(AcademicWorkflowController).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic);
        var gate = Assert.IsType<Lock>(gateField?.GetValue(controller));

        var operation = RequestIgnoreWhileLocked(controller, gate);

        // With no account bound, the worker must reject the change after it acquires the lock.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await operation.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task IdleProcessPassDoesNotRaiseChangedUnlessRefreshCompleted()
    {
        const string account = "10001";
        var dbPath = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-controller-idle-" + Guid.NewGuid().ToString("N") + ".db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
            archive.BindAccount(account);
            var store = new AcademicWorkflowStore(archive, account);
            store.Enable(["g1"], DateTimeOffset.UtcNow.AddHours(-1));
            store.SeedPreview([], store.Snapshot(includeTimetableItems: false).AuthorizationVersion);
            store.ConfirmPreview();

            var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(session, archive);
            await using var controller = new AcademicWorkflowController(session, null!, _ => Task.CompletedTask,
                readWorkspaceMemory: () => null, deferBackgroundWorkers: true);
            controller.SetContext(account, [new AcademicDrawerGroup("g1", "合成课程群")]);

            var changed = 0;
            controller.Changed += () => Interlocked.Increment(ref changed);
            var processAsync = typeof(AcademicWorkflowController).GetMethod("ProcessAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            // First pass initializes archive reconciliation checkpoint if needed; subsequent idle passes must emit zero Changed events.
            _ = await (Task<bool>)processAsync.Invoke(controller, [CancellationToken.None])!;
            Volatile.Write(ref changed, 0);
            Assert.False(await (Task<bool>)processAsync.Invoke(controller, [CancellationToken.None])!);
            Assert.False(await (Task<bool>)processAsync.Invoke(controller, [CancellationToken.None])!);
            Assert.Equal(0, Volatile.Read(ref changed));

            // Completing an explicit refresh must still emit Changed so the drawer clears IsRefreshing and shows the notice.
            typeof(AcademicWorkflowController).GetField("_refreshRequested", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(controller, true);
            Assert.False(await (Task<bool>)processAsync.Invoke(controller, [CancellationToken.None])!);
            Assert.Equal(1, Volatile.Read(ref changed));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
                if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix);
        }
    }

    [Fact]
    public async Task QuietTimerSealsOtherGroupsWhileOfficialWorkerWaitsForModelReadiness()
    {
        const string account = "10001";
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualClock(now);
        var dbPath = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-controller-timer-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
            archive.BindAccount(account);
            var groups = new AcademicDrawerGroup[] { new("g1", "合成群一"), new("g2", "合成群二"), new("g3", "合成群三") };
            var store = new AcademicWorkflowStore(archive, account);
            store.Enable(groups.Select(group => group.Id).ToArray(), now.AddHours(-1));
            store.SeedPreview([], store.Snapshot(includeTimetableItems: false).AuthorizationVersion);
            store.ConfirmPreview();
            store.EnqueueBatch([new("first", "g1", "合成群一", now.AddMinutes(-16))], receivedAtUtc: now.AddMinutes(-16));
            store.EnqueueBatch([new("second", "g2", "合成群二", now.AddMinutes(-5)),
                new("third", "g3", "合成群三", now.AddMinutes(-5))], receivedAtUtc: now.AddMinutes(-5));

            var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
            var model = new GatedModel();
            await using var controller = new AcademicWorkflowController(session, model, _ => Task.CompletedTask,
                deferBackgroundWorkers: true, clock: clock);
            controller.SetContext(account, groups);
            var process = typeof(AcademicWorkflowController).GetMethod("ProcessAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var task = Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token]));
            await model.Requested.Task.WaitAsync(stop.Token);
            Assert.Equal(2, controller.GetScheduleSnapshot().ProcessingLiveState!.QuietWaitingGroups.Count);

            clock.Fire(now.AddMinutes(5));
            var live = controller.GetScheduleSnapshot().ProcessingLiveState!;
            Assert.Empty(live.QuietWaitingGroups);
            Assert.Equal(3, live.SealedWaitingGroups.Sum(group => group.MessageCount));
            Assert.False(task.IsCompleted);
            model.Models.SetResult([]);
            Assert.False(await task.WaitAsync(stop.Token));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(dbPath + suffix);
        }
    }

    [Fact]
    public async Task EachManualFlushSealsOnlyMessagesAlreadyReceivedEvenDuringServiceHold()
    {
        const string account = "10001";
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualClock(now);
        var dbPath = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-controller-manual-flush-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
            archive.BindAccount(account);
            var store = new AcademicWorkflowStore(archive, account);
            store.Enable(["g1"], now.AddHours(-1));
            store.ObserveAcademicServiceHold(now.AddMinutes(30));
            store.EnqueueBatch([new("first", "g1", "合成群", now.AddMinutes(-1))],
                receivedAtUtc: now.AddMinutes(-1));

            var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
            await using var controller = new AcademicWorkflowController(session, null!, _ => Task.CompletedTask,
                deferBackgroundWorkers: true, clock: clock);
            controller.SetContext(account, [new("g1", "合成群")]);
            var storeField = typeof(AcademicWorkflowController).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!;
            store = Assert.IsType<AcademicWorkflowStore>(storeField.GetValue(controller));

            await controller.FlushQuietWindowAsync();
            store.EnqueueBatch([new("second", "g1", "合成群", now.AddMinutes(1))],
                receivedAtUtc: now.AddMinutes(1));
            clock.Advance(now.AddMinutes(2));
            await controller.FlushQuietWindowAsync();
            store.EnqueueBatch([new("third", "g1", "合成群", now.AddMinutes(3))],
                receivedAtUtc: now.AddMinutes(3));

            // Both clicks were registered before the timer ran. A check during the hold must
            // seal the first two as separate batches and leave the third on its natural deadline.
            clock.Fire(now.AddMinutes(4));
            var live = controller.GetScheduleSnapshot().ProcessingLiveState!;
            Assert.Equal(2, Assert.Single(live.SealedWaitingGroups).MessageCount);
            Assert.Equal(now.AddMinutes(13), Assert.Single(live.QuietWaitingGroups).ReadyAtUtc);
            clock.Fire(now.AddMinutes(5));
            Assert.Equal(2, Assert.Single(controller.GetScheduleSnapshot().ProcessingLiveState!.SealedWaitingGroups).MessageCount);
            var jobs = store.GetDueJobs(now.AddMinutes(30), 12);
            Assert.Collection(jobs,
                first =>
                {
                    Assert.Equal("first", first.QuietBatchId);
                    Assert.True(first.ManuallyFlushedQuietBatch);
                },
                second =>
                {
                    Assert.Equal("second", second.QuietBatchId);
                    Assert.True(second.ManuallyFlushedQuietBatch);
                },
                third =>
                {
                    Assert.Null(third.QuietBatchId);
                    Assert.False(third.ManuallyFlushedQuietBatch);
                });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(dbPath + suffix);
        }
    }

    [Fact]
    public void SameQuietCheckCombinesDueGroupsButLeavesLaterUnauthorizedAndRetryJobsSeparate()
    {
        const string account = "10001";
        var now = DateTimeOffset.UtcNow;
        var dbPath = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-controller-shared-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
            archive.BindAccount(account);
            var store = new AcademicWorkflowStore(archive, account);
            var allGroups = new HashSet<string>(["g1", "g2", "g3", "g4"], StringComparer.Ordinal);
            store.Enable(allGroups.ToArray(), now.AddHours(-1));
            store.EnqueueBatch([new("first", "g1", "群一", now), new("hidden", "g4", "群四", now)], receivedAtUtc: now);
            store.EnqueueBatch([new("second", "g2", "群二", now.AddMinutes(4))], receivedAtUtc: now.AddMinutes(4));
            var visible = new HashSet<string>(["g1", "g2", "g3"], StringComparer.Ordinal);

            // A callback just before cooldown ends cannot send either group; shared buffer waits until +10m.
            var prior = store.AdvanceOfficialQuietWindow(now.AddMinutes(10).AddTicks(-1), 20, visible, false);
            Assert.Empty(prior.DueJobs);
            Assert.NotNull(prior.OfficialBuffer);
            Assert.Equal(2, prior.OfficialBuffer!.GroupCount);

            var dueAt = now.AddMinutes(10);
            var queue = store.AdvanceOfficialQuietWindow(dueAt, 20, visible, false);
            Assert.Null(queue.OfficialBuffer);
            Assert.Equal(new[] { "first", "first" }, queue.DueJobs.Select(job => job.QuietBatchId));

            // Arrivals after the buffer packed enter a fresh buffer and stay separate from the first batch.
            store.EnqueueBatch([new("later", "g3", "群三", dueAt.AddMinutes(25))], receivedAtUtc: dueAt.AddMinutes(25));

            var again = store.AdvanceOfficialQuietWindow(dueAt.AddMinutes(25), 20, visible, false);
            Assert.Single(again.QuietGroups);
            var shared = AcademicWorkflowController.SelectOfficialDispatch(again.DueJobs, _ => true);
            Assert.Equal(new[] { "first", "second" }, shared.Select(job => job.Source.MessageId));
            Assert.Equal("first", Assert.Single(AcademicWorkflowController.SelectOfficialDispatch(again.DueJobs,
                source => source.GroupId != "g2")).Source.MessageId);
            // Authorization has to match for every member before one shared request may be sent.
            Assert.Empty(store.BeginOfficialAttempts([shared[0], shared[1] with { AuthorizationVersion = 0 }], dueAt));

            var started = store.BeginOfficialAttempts(shared, dueAt);
            Assert.Equal(2, started.Length);
            store.FinishOfficialAttempts(started, dueAt);
            var afterDelay = dueAt.AddMinutes(30);
            var recovered = store.AdvanceOfficialQuietWindow(afterDelay, 20, visible, false);
            var retry = Assert.Single(AcademicWorkflowController.SelectOfficialDispatch(recovered.DueJobs, _ => true));
            Assert.Equal("first", retry.Source.MessageId);
            Assert.Equal(1, retry.Attempts);

            store.Enable(["g1", "g3"], afterDelay);
            Assert.Empty(store.BeginOfficialAttempts(recovered.DueJobs, afterDelay));
            var allowedAfterRevocation = store.AdvanceOfficialQuietWindow(afterDelay, 20, visible, false);
            Assert.All(allowedAfterRevocation.DueJobs, job => Assert.NotEqual("g2", job.Source.GroupId));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(dbPath + suffix);
        }
    }

    [Fact]
    public async Task CombinedOfficialRequestKeepsOriginalGroupsAndRejectsForeignEvidence()
    {
        var now = DateTimeOffset.UnixEpoch;
        var first = new AcademicNotice(new("first", "g1", "物理课", now), "请补交实验报告。");
        var second = new AcademicNotice(new("second", "g2", "数学课", now), "请补交微积分作业。");
        var model = new CrossGroupModel();
        var result = await new AcademicNoticeExtractor(model).ExtractAsync([first, second],
            acceptPartialResults: true, useQueueForRepair: true, allowMultipleOfficialGroups: true);
        Assert.Equal("请补交实验报告。", Assert.Single(result["first"]).Evidence);
        Assert.True(AcademicExtractionResult.FailedNotices(result).ContainsKey("second"));
        var request = Assert.Single(model.Requests);
        Assert.True(AcademicExtractionWire.IsValid(request, request.Evidence, request.AcademicExistingItems));
        var captured = AiRequestPolicy.ValidateAndCapture(request, _ => true, code => new LocalAiException(code, code));
        using var content = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(captured));
        var groups = content.RootElement.GetProperty("group_by_notice");
        Assert.Equal("物理课", groups.GetProperty("m1").GetProperty("group_name").GetString());
        Assert.Equal("数学课", groups.GetProperty("m2").GetProperty("group_name").GetString());

        var foreignContext = request.Evidence[1] with { MessageId = "m3", AcademicContextFor = "m1" };
        Assert.False(AcademicExtractionWire.IsValid(request, [.. request.Evidence, foreignContext], request.AcademicExistingItems));
    }

    [Fact]
    public async Task StartupBackfillPaginationDoesNotSplitSameGroupAcrossPages()
    {
        const string account = "10001";
        const string groupId = "20001";
        const string groupName = "合成课程群";
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var process = typeof(AcademicWorkflowController).GetMethod("ProcessAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var archiveHistory = typeof(LiveDesktopSession).GetMethod("ArchiveHistoryMessages", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Case A: default 10-minute cooldown + pre-existing unstarted sealed batch + 2 startup backfill pages
        // coalesce inside the shared deferred buffer without creating extra small batches even past MaxAge.
        {
            var now = DateTimeOffset.UtcNow;
            var clock = new ManualClock(now);
            var dbPath = NewTempDbPath("startup-backfill-quiet");
            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
                archive.BindAccount(account);
                var old1 = BackfillEnvelope(account, groupId, groupName, "old-1", "旧通知一：本周交作业。", now.AddMinutes(-30), now.AddMinutes(-15), MessageSourceType.NapCatRealtime);
                var old2 = BackfillEnvelope(account, groupId, groupName, "old-2", "旧通知二：下周小测。", now.AddMinutes(-29), now.AddMinutes(-15), MessageSourceType.NapCatRealtime);
                archive.Ingest([old1, old2]);

                var seedStore = new AcademicWorkflowStore(archive, account);
                seedStore.Enable([groupId], now.AddDays(-3));
                seedStore.SeedPreview([], seedStore.Snapshot(includeTimetableItems: false).AuthorizationVersion);
                seedStore.ConfirmPreview();
                seedStore.EnqueueBatch([
                    new AcademicSource(old1.Message.MessageId, groupId, groupName, old1.Message.ServerTimestampUtc),
                    new AcademicSource(old2.Message.MessageId, groupId, groupName, old2.Message.ServerTimestampUtc)
                ], receivedAtUtc: now.AddMinutes(-15));
                var preSealed = seedStore.AdvanceOfficialQuietWindow(now.AddMinutes(-5), AcademicNoticeExtractor.MaximumBatchSize,
                    new HashSet<string>([groupId], StringComparer.Ordinal), false);
                Assert.Equal(2, preSealed.DueJobs.Count);

                var session = CreateUninitializedSession(archive);
                var model = new RecordingExtractModel();
                await using var controller = new AcademicWorkflowController(session, model, _ => Task.CompletedTask,
                    readWorkspaceMemory: () => null, deferBackgroundWorkers: true, clock: clock);
                controller.SetContext(account, [new AcademicDrawerGroup(groupId, groupName)]);

                session.BeginStartupBackfillRun();
                session.BeginStartupBackfillGroup(groupId);
                var page1 = Enumerable.Range(1, 3).Select(i => BackfillEnvelope(account, groupId, groupName,
                    $"p1-{i}", $"补查第一页第{i}条通知。", now.AddMinutes(-12 + i), now, MessageSourceType.NapCatBackfill)).ToArray();
                archiveHistory.Invoke(session, [page1]);
                clock.Fire(now);

                var liveAfterPage1 = controller.GetScheduleSnapshot().ProcessingLiveState!;
                Assert.Empty(liveAfterPage1.SealedWaitingGroups);
                Assert.Equal(5, liveAfterPage1.OfficialBuffer?.MessageCount);
                Assert.True(liveAfterPage1.OfficialBuffer?.IsDeferred);
                Assert.False(await Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token])).WaitAsync(stop.Token));
                Assert.Empty(model.DispatchedBatches);

                // Even advancing past MaxAge while page2 is still being backfilled keeps the buffer deferred.
                clock.Fire(now.AddMinutes(10));
                var page2 = Enumerable.Range(1, 4).Select(i => BackfillEnvelope(account, groupId, groupName,
                    $"p2-{i}", $"补查第二页第{i}条早期通知。", now.AddMinutes(-60 + i), now.AddMinutes(10).AddSeconds(1), MessageSourceType.NapCatBackfill)).ToArray();
                archiveHistory.Invoke(session, [page2]);
                clock.Fire(now.AddMinutes(10).AddSeconds(1));

                var liveAfterPage2 = controller.GetScheduleSnapshot().ProcessingLiveState!;
                Assert.Empty(liveAfterPage2.SealedWaitingGroups);
                Assert.Equal(9, liveAfterPage2.OfficialBuffer?.MessageCount);
                Assert.Empty(model.DispatchedBatches);

                session.EndStartupBackfillGroup(groupId);
                session.EndStartupBackfillRun();
                clock.Fire(now.AddMinutes(10).AddSeconds(2));
                Assert.True(await Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token])).WaitAsync(stop.Token));
                var dispatched = Assert.Single(model.DispatchedBatches);
                Assert.Equal(9, dispatched.Count);
            }
            finally { DeleteTempDb(dbPath, key); }
        }

        // Case A2: Fast multi-page backfill finishes within 2s (before cooldown), enters one shared buffer, and waits settle together into 1 batch.
        {
            var now = DateTimeOffset.UtcNow;
            var clock = new ManualClock(now);
            var dbPath = NewTempDbPath("startup-backfill-fast");
            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
                archive.BindAccount(account);
                var seedStore = new AcademicWorkflowStore(archive, account);
                seedStore.Enable([groupId], now.AddDays(-3));
                seedStore.SeedPreview([], seedStore.Snapshot(includeTimetableItems: false).AuthorizationVersion);
                seedStore.ConfirmPreview();

                var session = CreateUninitializedSession(archive);
                var model = new RecordingExtractModel();
                await using var controller = new AcademicWorkflowController(session, model, _ => Task.CompletedTask,
                    readWorkspaceMemory: () => null, deferBackgroundWorkers: true, clock: clock);
                controller.SetContext(account, [new AcademicDrawerGroup(groupId, groupName)]);

                session.BeginStartupBackfillRun();
                session.BeginStartupBackfillGroup(groupId);
                archiveHistory.Invoke(session, [Enumerable.Range(1, 3).Select(i => BackfillEnvelope(account, groupId, groupName,
                    $"f1-{i}", $"快速第一页第{i}条。", now.AddMinutes(-30 + i), now, MessageSourceType.NapCatBackfill)).ToArray()]);
                clock.Fire(now);
                archiveHistory.Invoke(session, [Enumerable.Range(1, 2).Select(i => BackfillEnvelope(account, groupId, groupName,
                    $"f2-{i}", $"快速第二页第{i}条。", now.AddMinutes(-50 + i), now.AddSeconds(2), MessageSourceType.NapCatBackfill)).ToArray()]);
                session.EndStartupBackfillGroup(groupId);
                session.EndStartupBackfillRun();
                clock.Fire(now.AddSeconds(2));

                Assert.False(await Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token])).WaitAsync(stop.Token));
                Assert.Equal(5, controller.GetScheduleSnapshot().ProcessingLiveState!.OfficialBuffer?.MessageCount);
                Assert.Empty(model.DispatchedBatches);

                clock.Fire(now.AddMinutes(10));
                Assert.True(await Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token])).WaitAsync(stop.Token));
                Assert.Equal(5, Assert.Single(model.DispatchedBatches).Count);
            }
            finally { DeleteTempDb(dbPath, key); }
        }

        // Case B: Multi-group startup backfill run holds both groups in the shared buffer until backfill completes.
        {
            const string secondGroupId = "20003";
            const string secondGroupName = "合成实验群";
            var now = DateTimeOffset.UtcNow;
            var clock = new ManualClock(now);
            var dbPath = NewTempDbPath("startup-backfill-multigroup");
            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
                archive.BindAccount(account);
                var seedStore = new AcademicWorkflowStore(archive, account);
                seedStore.Enable([groupId, secondGroupId], now.AddDays(-3));
                seedStore.SeedPreview([], seedStore.Snapshot(includeTimetableItems: false).AuthorizationVersion);
                seedStore.ConfirmPreview();
                seedStore.SaveLearningInterval(AcademicLearningInterval.OfficialQuietWindow, 5);

                var session = CreateUninitializedSession(archive);
                var model = new RecordingExtractModel();
                await using var controller = new AcademicWorkflowController(session, model, _ => Task.CompletedTask,
                    readWorkspaceMemory: () => null, deferBackgroundWorkers: true, clock: clock);
                controller.SetContext(account, [
                    new AcademicDrawerGroup(groupId, groupName),
                    new AcademicDrawerGroup(secondGroupId, secondGroupName)
                ]);

                session.BeginStartupBackfillRun();
                session.BeginStartupBackfillGroup(groupId);
                var page1 = Enumerable.Range(1, 3).Select(i => BackfillEnvelope(account, groupId, groupName,
                    $"z1-{i}", $"群一第{i}条。", now.AddMinutes(-20 + i), now, MessageSourceType.NapCatBackfill)).ToArray();
                archiveHistory.Invoke(session, [page1]);
                session.EndStartupBackfillGroup(groupId);
                Assert.False(await Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token])).WaitAsync(stop.Token));
                Assert.Empty(model.DispatchedBatches);

                // Even after groupId finishes and 20 minutes elapse, whole-run flag keeps buffer unified for secondGroupId.
                clock.Fire(now.AddMinutes(21));
                session.BeginStartupBackfillGroup(secondGroupId);
                var page2 = Enumerable.Range(1, 4).Select(i => BackfillEnvelope(account, secondGroupId, secondGroupName,
                    $"z2-{i}", $"群二第{i}条。", now.AddMinutes(-50 + i), now.AddMinutes(21).AddSeconds(1), MessageSourceType.NapCatBackfill)).ToArray();
                archiveHistory.Invoke(session, [page2]);
                session.EndStartupBackfillGroup(secondGroupId);
                Assert.False(await Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token])).WaitAsync(stop.Token));
                Assert.Empty(model.DispatchedBatches);

                session.EndStartupBackfillRun();
                Assert.True(await Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token])).WaitAsync(stop.Token));
                var dispatched = Assert.Single(model.DispatchedBatches);
                Assert.Equal(7, dispatched.Count);
            }
            finally { DeleteTempDb(dbPath, key); }
        }

        // Case C: ArchiveRefresh 2-page scan (256 + 4 = 260 messages) does not split across the page boundary.
        {
            var now = DateTimeOffset.UtcNow;
            var clock = new ManualClock(now);
            var dbPath = NewTempDbPath("archive-refresh-paging");
            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
                archive.BindAccount(account);
                var all = Enumerable.Range(1, 260).Select(i => BackfillEnvelope(account, groupId, groupName,
                    $"ar-{i:D3}", $"第{i:D3}条归档补扫消息，请完成实验{i:D3}。", now.AddHours(-2).AddSeconds(i), now.AddHours(-2),
                    MessageSourceType.NapCatRealtime)).ToArray();
                archive.Ingest(all);

                var seedStore = new AcademicWorkflowStore(archive, account);
                seedStore.Enable([groupId], now.AddDays(-1));
                seedStore.SeedPreview([], seedStore.Snapshot(includeTimetableItems: false).AuthorizationVersion);
                seedStore.ConfirmPreview();
                seedStore.EnsureArchiveReconciliation(seedStore.Snapshot(includeTimetableItems: false).AuthorizationVersion, now);

                var session = CreateUninitializedSession(archive);
                var model = new RecordingExtractModel();
                await using var controller = new AcademicWorkflowController(session, model, _ => Task.CompletedTask,
                    readWorkspaceMemory: () => null, deferBackgroundWorkers: true, clock: clock);
                controller.SetContext(account, [new AcademicDrawerGroup(groupId, groupName)]);

                // First ProcessAsync scans Page 1 (256 messages, complete = false) and must defer model dispatch.
                Assert.True(await Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token])).WaitAsync(stop.Token));
                Assert.Empty(model.DispatchedBatches);

                // Subsequent passes complete Page 2 (4 messages) and drain all 260 messages as 13 full batches of 20.
                while (await Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token])).WaitAsync(stop.Token)) { }
                Assert.Equal(13, model.DispatchedBatches.Count);
                Assert.All(model.DispatchedBatches, batch => Assert.Equal(AcademicNoticeExtractor.MaximumBatchSize, batch.Count));
            }
            finally { DeleteTempDb(dbPath, key); }
        }
    }

    [Fact]
    public async Task NewMessagesDuringInFlightModelPrepEnterFreshBufferInsteadOfMerging()
    {
        const string account = "10001";
        const string groupId = "20002";
        const string groupName = "合成课程群";
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualClock(now);
        var dbPath = NewTempDbPath("prepare-model-fresh-buffer");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
            archive.BindAccount(account);
            var messages = Enumerable.Range(1, 6).Select(i => BackfillEnvelope(account, groupId, groupName,
                $"pm-{i}", $"第{i}条课业通知：请核对提交。", now.AddMinutes(-30 + i), now.AddMinutes(-12),
                MessageSourceType.NapCatRealtime)).ToArray();
            archive.Ingest(messages.Take(2).ToArray());

            var seedStore = new AcademicWorkflowStore(archive, account);
            seedStore.Enable([groupId], now.AddDays(-1));
            seedStore.SeedPreview([], seedStore.Snapshot(includeTimetableItems: false).AuthorizationVersion);
            seedStore.ConfirmPreview();
            seedStore.EnqueueBatch(messages.Take(2).Select(m => new AcademicSource(m.Message.MessageId, groupId, groupName,
                m.Message.ServerTimestampUtc)).ToArray(), receivedAtUtc: now.AddMinutes(-12));

            var session = CreateUninitializedSession(archive);
            var model = new GatedExtractModel();
            await using var controller = new AcademicWorkflowController(session, model, _ => Task.CompletedTask,
                readWorkspaceMemory: () => null, deferBackgroundWorkers: true, clock: clock);
            controller.SetContext(account, [new AcademicDrawerGroup(groupId, groupName)]);

            var storeField = typeof(AcademicWorkflowController).GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var store = Assert.IsType<AcademicWorkflowStore>(storeField.GetValue(controller));
            var process = typeof(AcademicWorkflowController).GetMethod("ProcessAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var firstPass = Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token]));
            await model.ModelsRequested.Task.WaitAsync(stop.Token);

            // While PrepareModelAsync is in flight for packed pm-1..pm-2, pm-3..pm-6 arrive into a fresh buffer.
            archive.Ingest(messages.Skip(2).ToArray());
            store.EnqueueBatch(messages.Skip(2).Select(m => new AcademicSource(m.Message.MessageId, groupId, groupName,
                m.Message.ServerTimestampUtc)).ToArray(), receivedAtUtc: now);
            clock.Fire(now);

            model.Models.SetResult(CodexCliAiClient.SupportedModelIds.Select(id => new AiModel(id)).ToArray());
            Assert.True(await firstPass.WaitAsync(stop.Token));
            Assert.Equal(2, Assert.Single(model.DispatchedBatches).Count);

            // Immediately after batch 1 dispatches, pm-3..pm-6 wait for a fresh 10-minute cooldown.
            Assert.False(await Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token])).WaitAsync(stop.Token));
            var buffer = controller.GetScheduleSnapshot().ProcessingLiveState!.OfficialBuffer;
            Assert.NotNull(buffer);
            Assert.Equal(4, buffer!.MessageCount);
            Assert.Equal(now.AddMinutes(10), buffer.EarliestPackAtUtc);

            clock.Fire(now.AddMinutes(10));
            Assert.True(await Assert.IsAssignableFrom<Task<bool>>(process.Invoke(controller, [stop.Token])).WaitAsync(stop.Token));
            Assert.Equal(2, model.DispatchedBatches.Count);
            Assert.Equal(4, model.DispatchedBatches[1].Count);
        }
        finally { DeleteTempDb(dbPath, key); }
    }

    [Fact]
    public async Task OfficialDispatchCharacterBudgetOverflowDefersExcessInStrictGroupOrder()
    {
        const string account = "10001";
        const string g1 = "20011";
        const string g2 = "20012";
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualClock(now);
        var dbPath = NewTempDbPath("official-budget-order");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
            archive.BindAccount(account);
            var longText = new string('课', AcademicNoticeExtractor.MaximumBatchCharacters / 3);
            var env1 = BackfillEnvelope(account, g1, "合成甲群", "ob-1", "[1]" + longText, now.AddMinutes(-20), now.AddMinutes(-12), MessageSourceType.NapCatRealtime);
            var env2 = BackfillEnvelope(account, g1, "合成甲群", "ob-2", "[2]" + longText, now.AddMinutes(-19), now.AddMinutes(-12), MessageSourceType.NapCatRealtime);
            var env3 = BackfillEnvelope(account, g2, "合成乙群", "ob-3", "[3]" + longText, now.AddMinutes(-18), now.AddMinutes(-12), MessageSourceType.NapCatRealtime);
            var env4 = BackfillEnvelope(account, g2, "合成乙群", "ob-4", "[4]乙群后续短通知。", now.AddMinutes(-17), now.AddMinutes(-12), MessageSourceType.NapCatRealtime);
            archive.Ingest([env1, env2, env3, env4]);

            var seedStore = new AcademicWorkflowStore(archive, account);
            seedStore.Enable([g1, g2], now.AddDays(-1));
            seedStore.SeedPreview([], seedStore.Snapshot(includeTimetableItems: false).AuthorizationVersion);
            seedStore.ConfirmPreview();
            seedStore.EnqueueBatch([
                new AcademicSource(env1.Message.MessageId, g1, "合成甲群", env1.Message.ServerTimestampUtc),
                new AcademicSource(env2.Message.MessageId, g1, "合成甲群", env2.Message.ServerTimestampUtc),
                new AcademicSource(env3.Message.MessageId, g2, "合成乙群", env3.Message.ServerTimestampUtc),
                new AcademicSource(env4.Message.MessageId, g2, "合成乙群", env4.Message.ServerTimestampUtc)
            ], receivedAtUtc: now.AddMinutes(-12));

            var session = CreateUninitializedSession(archive);
            var model = new RecordingExtractModel();
            await using var controller = new AcademicWorkflowController(session, model, _ => Task.CompletedTask,
                readWorkspaceMemory: () => null, deferBackgroundWorkers: true, clock: clock);
            controller.SetContext(account, [
                new AcademicDrawerGroup(g1, "合成甲群"),
                new AcademicDrawerGroup(g2, "合成乙群")
            ]);

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (await Assert.IsAssignableFrom<Task<bool>>(typeof(AcademicWorkflowController)
                .GetMethod("ProcessAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(controller, [stop.Token])!).WaitAsync(stop.Token)) { }

            Assert.True(model.DispatchedBatches.Count >= 2);
            var flattened = model.DispatchedTexts.SelectMany(batch => batch).ToArray();
            Assert.Equal(4, flattened.Length);
            Assert.StartsWith("[1]", flattened[0], StringComparison.Ordinal);
            Assert.StartsWith("[2]", flattened[1], StringComparison.Ordinal);
            Assert.StartsWith("[3]", flattened[2], StringComparison.Ordinal);
            Assert.StartsWith("[4]", flattened[3], StringComparison.Ordinal);
        }
        finally { DeleteTempDb(dbPath, key); }
    }

    [Fact]
    public void CommunityPeriodicScheduleIgnoresOfficialSharedBufferAndQuietSettle()
    {
        const string account = "10001";
        const string officialGroup = "20021";
        const string communityGroup = "20022";
        var now = DateTimeOffset.UtcNow;
        var dbPath = NewTempDbPath("community-independent-period");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
            archive.BindAccount(account);
            var store = new AcademicWorkflowStore(archive, account);
            store.Enable([officialGroup], now.AddHours(-2));
            store.SaveLearningInterval(AcademicLearningInterval.CommunitySummary, 30);
            store.SetCommunityScope([communityGroup], now.AddMinutes(-30));
            var schedule = store.ReadCommunitySchedule(now);
            Assert.NotNull(schedule.Cursor);
            Assert.Equal(30, schedule.IntervalMinutes);

            // Official shared buffer is actively receiving messages (< 1m quiet settle) and waiting.
            store.EnqueueBatch([new AcademicSource("off-1", officialGroup, "合成官方群", now.AddMinutes(-1))], receivedAtUtc: now.AddSeconds(-10));
            var officialQueue = store.AdvanceOfficialQuietWindow(now, 20, new HashSet<string>([officialGroup], StringComparer.Ordinal), false);
            Assert.NotNull(officialQueue.OfficialBuffer);
            Assert.Empty(officialQueue.DueJobs);

            // Meanwhile Community fixed-period check cuts cleanly at the 30-minute boundary without quiet waiting.
            Assert.Null(AcademicWorkflowController.CommunityReadStart(schedule.Cursor!.Value, schedule.Cursor.Value.AddMinutes(29), schedule.IntervalMinutes, schedule.LastStarted));
            Assert.Equal(schedule.Cursor, AcademicWorkflowController.CommunityReadStart(schedule.Cursor.Value, schedule.Cursor.Value.AddMinutes(30), schedule.IntervalMinutes, schedule.LastStarted));
        }
        finally { DeleteTempDb(dbPath, key); }
    }

    [Fact]
    public async Task StartupBackfillExceptionAndCancellationAlwaysClearHoldAndTriggerImmediateReevaluation()
    {
        const string account = "10001";
        const string groupId = "20031";
        const string groupName = "合成补查保障群";

        // Part 1: Failure, cancellation, and unhandled exception during startup backfill ALWAYS clear the hold flags.
        {
            var dbPath = NewTempDbPath("startup-backfill-finally");
            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
                archive.BindAccount(account);
                var session = CreateUninitializedSession(archive);
                typeof(LiveDesktopSession).GetField("_timelineChangesLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(session, typeof(Lock).GetConstructor(Type.EmptyTypes)!.Invoke(null));
                typeof(LiveDesktopSession).GetField("_lifetime", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(session, new CancellationTokenSource());

                var descriptor = new ConversationDescriptor(new ConversationRef(account, ConversationKind.Group, groupId), groupName, isCurrent: true);
                var scopeKey = descriptor.Identity.ScopeKey;
                var catalog = new[] { new DesktopGroup(scopeKey, groupName, descriptor, LastMessageUtc: DateTimeOffset.UtcNow) };

                // 1a. Unhandled exception out of SyncAsync (e.g. from IProgress callback) clears IsStartupBackfillRunning.
                var ledgerEx = StartupIncrementalSyncLedger.Capture(account, catalog, DateTimeOffset.UtcNow);
                var coordinatorEx = new StartupIncrementalSyncCoordinator(ledgerEx, () => true, (w, _) =>
                {
                    session.BeginStartupBackfillGroup(w.ScopeKey);
                    try { throw new InvalidOperationException("synthetic refresh failure"); }
                    finally { session.EndStartupBackfillGroup(w.ScopeKey); }
                });
                coordinatorEx.ObserveStatus(new DesktopSessionStatus(true, "", "", ReceptionHealth: new(ReceptionHealthState.Receiving)));
                typeof(LiveDesktopSession).GetField("_startupPreparation", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(session, coordinatorEx);

                var syncResult = await session.SyncStartupIncrementAsync(null, CancellationToken.None);
                Assert.False(syncResult.RequestsFinished);
                Assert.False(session.IsStartupBackfillRunning);
                Assert.Empty(session.GetActiveStartupBackfillGroups());

                // 1b. Cancellation during active backfill window clears both run flag and active group set.
                using var cancelSource = new CancellationTokenSource();
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var ledgerCancel = StartupIncrementalSyncLedger.Capture(account, catalog, DateTimeOffset.UtcNow);
                var coordinatorCancel = new StartupIncrementalSyncCoordinator(ledgerCancel, () => true, async (w, ct) =>
                {
                    session.BeginStartupBackfillGroup(w.ScopeKey);
                    try
                    {
                        entered.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ct);
                        return new ArchiveRangeReadiness(true, []);
                    }
                    finally { session.EndStartupBackfillGroup(w.ScopeKey); }
                });
                coordinatorCancel.ObserveStatus(new DesktopSessionStatus(true, "", "", ReceptionHealth: new(ReceptionHealthState.Receiving)));
                typeof(LiveDesktopSession).GetField("_startupPreparation", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(session, coordinatorCancel);

                var task = session.SyncStartupIncrementAsync(null, cancelSource.Token);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(session.IsStartupBackfillRunning);
                Assert.Contains(scopeKey, session.GetActiveStartupBackfillGroups());
                cancelSource.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
                Assert.False(session.IsStartupBackfillRunning);
                Assert.Empty(session.GetActiveStartupBackfillGroups());

                // 1c. RefreshStartupWindowAsync with pre-cancelled token clears its group hold in finally.
                var refreshMethod = typeof(LiveDesktopSession).GetMethod("RefreshStartupWindowAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                using var preCancelled = new CancellationTokenSource();
                preCancelled.Cancel();
                var window = new StartupConversationWindow(scopeKey, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, false, false);
                var refreshTask = (Task<ArchiveRangeReadiness>)refreshMethod.Invoke(session, [window, preCancelled.Token])!;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refreshTask);
                Assert.False(session.IsStartupBackfillRunning);
                Assert.Empty(session.GetActiveStartupBackfillGroups());
            }
            finally { DeleteTempDb(dbPath, key); }
        }

        // Part 2: Ending startup backfill immediately re-evaluates and dispatches overdue messages without waiting for the 15s worker loop,
        // and immediately clears OfficialBuffer.IsDeferred for messages still in cooldown.
        {
            var now = DateTimeOffset.UtcNow;
            var dbPath = NewTempDbPath("startup-backfill-immediate-wake");
            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                using var archive = EncryptedMessageArchive.OpenForTests(dbPath, key);
                archive.BindAccount(account);
                var old = BackfillEnvelope(account, groupId, groupName, "imm-1", "通知：实验课时间调整。", now.AddMinutes(-25), now.AddMinutes(-15), MessageSourceType.NapCatRealtime);
                archive.Ingest([old]);

                var seedStore = new AcademicWorkflowStore(archive, account);
                seedStore.Enable([groupId], now.AddDays(-2));
                seedStore.SeedPreview([], seedStore.Snapshot(includeTimetableItems: false).AuthorizationVersion);
                seedStore.ConfirmPreview();
                seedStore.EnqueueBatch([new AcademicSource(old.Message.MessageId, groupId, groupName, old.Message.ServerTimestampUtc)],
                    receivedAtUtc: now.AddMinutes(-15));

                var session = CreateUninitializedSession(archive);
                var dispatched = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
                var model = new SignallingExtractModel(dispatched);
                await using var controller = new AcademicWorkflowController(session, model, _ => Task.CompletedTask,
                    readWorkspaceMemory: () => null, deferBackgroundWorkers: false);

                session.BeginStartupBackfillRun();
                session.BeginStartupBackfillGroup(groupId);
                controller.SetContext(account, [new AcademicDrawerGroup(groupId, groupName)]);

                var deferredReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void CheckDeferred()
                {
                    if (controller.GetScheduleSnapshot().ProcessingLiveState?.OfficialBuffer?.IsDeferred == true)
                        deferredReady.TrySetResult();
                }
                controller.Changed += CheckDeferred;
                CheckDeferred();
                await deferredReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
                controller.Changed -= CheckDeferred;
                Assert.False(dispatched.Task.IsCompleted);

                // Even though expectedPackAt already passed (so NextQuietWakeUtc is null while deferred),
                // ending the backfill immediately signals the controller and dispatches well under 15s.
                session.EndStartupBackfillGroup(groupId);
                session.EndStartupBackfillRun();
                var dispatchedText = Assert.Single(await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(4)));
                Assert.Contains("通知：实验课时间调整。", dispatchedText, StringComparison.Ordinal);

                // Also verify for a fresh cooldown message (not yet due) that EndStartupBackfillRun immediately clears IsDeferred.
                var freshNow = DateTimeOffset.UtcNow;
                var freshEnv = BackfillEnvelope(account, groupId, groupName, "imm-2", "通知：新增答疑时间。", freshNow, freshNow, MessageSourceType.NapCatBackfill);
                session.BeginStartupBackfillRun();
                typeof(LiveDesktopSession).GetMethod("ArchiveHistoryMessages", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(session, [new[] { freshEnv }]);

                var secondDeferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var clearedDeferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void CheckFresh()
                {
                    var buf = controller.GetScheduleSnapshot().ProcessingLiveState?.OfficialBuffer;
                    if (buf is { IsDeferred: true, MessageCount: 1 }) secondDeferred.TrySetResult();
                    if (buf is { IsDeferred: false, MessageCount: 1 }) clearedDeferred.TrySetResult();
                }
                controller.Changed += CheckFresh;
                CheckFresh();
                await secondDeferred.Task.WaitAsync(TimeSpan.FromSeconds(4));

                session.EndStartupBackfillRun();
                await clearedDeferred.Task.WaitAsync(TimeSpan.FromSeconds(4));
                controller.Changed -= CheckFresh;
            }
            finally { DeleteTempDb(dbPath, key); }
        }
    }

    private sealed class SignallingExtractModel(TaskCompletionSource<IReadOnlyList<string>> onComplete) : RecordingExtractModel
    {
        public override async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            var result = await base.CompleteAsync(request, cancellationToken);
            onComplete.TrySetResult(DispatchedTexts[^1]);
            return result;
        }
    }

    private sealed class CrossGroupModel : ILocalAiClient
    {
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            const string reply = """
                [{"source":"m1","disposition":"actionable","items":[{"title":"实验报告","kind":"task","evidence":"请补交实验报告。","change":"create"}]},
                 {"source":"m2","disposition":"actionable","items":[{"title":"实验报告","kind":"task","evidence":"请补交实验报告。","change":"create"}]}]
                """;
            return Task.FromResult(new AiCompletion(reply, AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class GatedModel : ILocalAiClient
    {
        public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyList<AiModel>> Models { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
        {
            Requested.TrySetResult();
            return Models.Task.WaitAsync(cancellationToken);
        }

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("This test does not send model requests.");
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private TimerCallback? _callback;
        public override DateTimeOffset GetUtcNow() => now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            return new ManualTimer();
        }

        public void Fire(DateTimeOffset instant)
        {
            Advance(instant);
            _callback!(null);
        }

        public void Advance(DateTimeOffset instant) => now = instant;

        private sealed class ManualTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static Task RequestIgnoreWhileLocked(AcademicWorkflowController controller, Lock gate)
    {
        using var held = gate.EnterScope();
        var returned = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() => returned.SetResult(
            controller.SetItemDispositionAsync("synthetic-item", AcademicItemDisposition.Unrelated)));

        var operation = returned.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert.False(operation.IsCompleted);
        return operation;
    }

    private static string NewTempDbPath(string prefix) =>
        Path.Combine(Path.GetDirectoryName(typeof(AcademicWorkflowDispatcherTests).Assembly.Location)!,
            $"{prefix}-{Guid.NewGuid():N}.db");

    private static void DeleteTempDb(string dbPath, byte[] key)
    {
        CryptographicOperations.ZeroMemory(key);
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix);
    }

    private static LiveDesktopSession CreateUninitializedSession(EncryptedMessageArchive archive)
    {
        var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
        typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
        typeof(LiveDesktopSession).GetField("_catalogPublicationLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, typeof(Lock).GetConstructor(Type.EmptyTypes)!.Invoke(null));
        typeof(LiveDesktopSession).GetField("_dispatch", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, new Action<Action>(action => action()));
        var cancelledLifetime = new CancellationTokenSource();
        cancelledLifetime.Cancel();
        typeof(LiveDesktopSession).GetField("_lifetime", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, cancelledLifetime);
        return session;
    }

    private static SourceMessageEnvelope BackfillEnvelope(string account, string groupId, string groupName, string nativeId,
        string text, DateTimeOffset sentAtUtc, DateTimeOffset observedAtUtc, MessageSourceType sourceType)
    {
        var conversation = new ConversationRef(account, ConversationKind.Group, groupId);
        var identity = MessageIdentity.CreateStableNative(conversation.ScopeKey, "napcat:" + nativeId);
        var message = new CanonicalMessage(identity, conversation.ScopeKey, groupName, "30003", "合成发送者",
            sentAtUtc, observedAtUtc, observedAtUtc, [new MessageElement(0, MessageElementKind.Text, text)], conversation);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nativeId))).ToLowerInvariant();
        var observation = new MessageObservation("obs-" + identity.MessageId, identity.MessageId, sourceType,
            "synthetic-batch", nativeId, hash, "synthetic/v1", "synthetic/1",
            new SourceTimestampMetadata(sentAtUtc.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7),
            [], observedAtUtc);
        return new SourceMessageEnvelope(message, observation);
    }

    private class RecordingExtractModel : ILocalAiClient
    {
        public List<IReadOnlyList<string>> DispatchedBatches { get; } = [];
        public List<IReadOnlyList<string>> DispatchedTexts { get; } = [];

        public virtual Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>(CodexCliAiClient.SupportedModelIds.Select(id => new AiModel(id)).ToArray());

        public virtual Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            var primaryItems = request.Evidence.Where(item => item.AcademicContextFor is null).ToArray();
            var primary = primaryItems.Select(item => item.MessageId).ToArray();
            DispatchedBatches.Add(primary);
            DispatchedTexts.Add(primaryItems.Select(item => item.Text).ToArray());
            var reply = JsonSerializer.Serialize(primary.Select(id => new
            {
                source = id,
                disposition = "background",
                items = Array.Empty<object>()
            }));
            return Task.FromResult(new AiCompletion(reply, AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class GatedExtractModel : RecordingExtractModel
    {
        public TaskCompletionSource ModelsRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyList<AiModel>> Models { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
        {
            ModelsRequested.TrySetResult();
            return Models.Task.WaitAsync(cancellationToken);
        }
    }
}
