using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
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
