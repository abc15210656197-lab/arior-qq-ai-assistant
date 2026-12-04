using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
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
            store.EnqueueBatch([new("first", "g1", "合成群一", now.AddMinutes(-12))], receivedAtUtc: now.AddMinutes(-12));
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
            store.EnqueueBatch([new("first", "g1", "群一", now), new("second", "g2", "群二", now),
                new("hidden", "g4", "群四", now)], receivedAtUtc: now);
            store.EnqueueBatch([new("later", "g3", "群三", now.AddMinutes(4))], receivedAtUtc: now.AddMinutes(4));
            var visible = new HashSet<string>(["g1", "g2", "g3"], StringComparer.Ordinal);

            // A callback just before the shared deadline cannot send either group.
            var prior = store.AdvanceOfficialQuietWindow(now.AddMinutes(10).AddTicks(-1), 20, visible, false);
            Assert.Empty(prior.DueJobs);
            var dueAt = now.AddMinutes(10);
            var queue = store.AdvanceOfficialQuietWindow(dueAt, 20, visible, false);
            Assert.Equal("g3", Assert.Single(queue.QuietGroups).GroupId);
            Assert.Equal(new[] { "first", "second" }, queue.DueJobs.Select(job => job.QuietBatchId));

            var again = store.AdvanceOfficialQuietWindow(dueAt, 20, visible, false);
            var shared = AcademicWorkflowController.SelectOfficialDispatch(again.DueJobs, true, _ => true);
            Assert.Equal(new[] { "first", "second" }, shared.Select(job => job.Source.MessageId));
            Assert.Equal("first", Assert.Single(AcademicWorkflowController.SelectOfficialDispatch(again.DueJobs,
                true, source => source.GroupId != "g2")).Source.MessageId);
            // Authorization has to match for every member before one shared request may be sent.
            Assert.Empty(store.BeginOfficialAttempts([shared[0], shared[1] with { AuthorizationVersion = 0 }], dueAt));

            var started = store.BeginOfficialAttempts(shared, dueAt);
            Assert.Equal(2, started.Length);
            store.FinishOfficialAttempts(started, dueAt);
            var afterDelay = dueAt.AddMinutes(30);
            var recovered = store.AdvanceOfficialQuietWindow(afterDelay, 20, visible, false);
            var retry = Assert.Single(AcademicWorkflowController.SelectOfficialDispatch(recovered.DueJobs, true, _ => true));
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
}
