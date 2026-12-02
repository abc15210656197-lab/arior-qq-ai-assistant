using System.Collections.Concurrent;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class CatalogPublishCoalescerTests
{
    [Fact]
    public async Task ConnectReceivesTheSameSnapshotAsSubscribersWithoutASecondRead()
    {
        using var lifetime = new CancellationTokenSource();
        var dispatcher = new Dispatcher();
        var shown = new ConcurrentQueue<int>();
        var reads = 0;
        var publisher = Create(() => Interlocked.Increment(ref reads), dispatcher, shown.Enqueue, lifetime, new Clock());
        var returned = await publisher.RequestSnapshotAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        dispatcher.Drain();
        Assert.Equal(returned, Assert.Single(shown));
        Assert.Equal(1, reads);
        lifetime.Cancel();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task BoundaryRequestsHaveOneTailInsteadOfAnOldTimerPublishingAgainAt501Milliseconds()
    {
        using var lifetime = new CancellationTokenSource();
        var clock = new Clock();
        var dispatcher = new Dispatcher();
        var reads = 0;
        var source = 1;
        var shown = new ConcurrentQueue<int>();
        var publisher = Create(() => { Interlocked.Increment(ref reads); return Volatile.Read(ref source); }, dispatcher, shown.Enqueue, lifetime, clock);
        publisher.Request();
        await EventuallyAsync(() => dispatcher.Pending == 1);
        dispatcher.Drain();
        source = 2;
        publisher.Request();
        await EventuallyAsync(() => clock.PendingDelays == 1);
        clock.Advance(TimeSpan.FromMilliseconds(499));
        source = 3;
        publisher.Request();
        Assert.Equal(1, Volatile.Read(ref reads));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await EventuallyAsync(() => Volatile.Read(ref reads) == 2);
        clock.Advance(TimeSpan.FromMilliseconds(501));
        await EventuallyAsync(() => { dispatcher.Drain(); return shown.TryPeek(out _) && shown.Last() == 3; });
        Assert.Equal(2, Volatile.Read(ref reads));
        Assert.Equal(1, dispatcher.MaximumPending);
        lifetime.Cancel();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task ASnapshotSlowerThanTheIntervalIsFollowedByTwiceItsDurationIdleNotABackToBackRead()
    {
        using var lifetime = new CancellationTokenSource();
        var clock = new Clock();
        var dispatcher = new Dispatcher();
        var reads = 0;
        var shown = new ConcurrentQueue<int>();
        // Each read takes 800 ms of synthetic time, longer than the 500 ms interval. The archive
        // lock it holds must stay free for at least twice as long before the next read.
        var publisher = Create(() => { clock.Advance(TimeSpan.FromMilliseconds(800)); return Interlocked.Increment(ref reads); },
            dispatcher, shown.Enqueue, lifetime, clock);
        publisher.Request();
        await EventuallyAsync(() => Volatile.Read(ref reads) == 1);
        publisher.Request();
        await EventuallyAsync(() => clock.PendingDelays == 1);
        clock.Advance(TimeSpan.FromMilliseconds(1599));
        await Task.Delay(20);
        Assert.Equal(1, Volatile.Read(ref reads));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await EventuallyAsync(() => Volatile.Read(ref reads) == 2);
        lifetime.Cancel();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task AVerySlowSnapshotIsFollowedByAtMostTheBoundedAdaptiveInterval()
    {
        using var lifetime = new CancellationTokenSource();
        var clock = new Clock();
        var dispatcher = new Dispatcher();
        var reads = 0;
        var shown = new ConcurrentQueue<int>();
        // 10 s reads would ask for 20 s idle; counts may not lag more than the bound.
        var publisher = Create(() => { clock.Advance(TimeSpan.FromSeconds(10)); return Interlocked.Increment(ref reads); },
            dispatcher, shown.Enqueue, lifetime, clock);
        publisher.Request();
        await EventuallyAsync(() => Volatile.Read(ref reads) == 1);
        publisher.Request();
        await EventuallyAsync(() => clock.PendingDelays == 1);
        clock.Advance(CatalogPublishCoalescer<int>.MaximumAdaptiveInterval - TimeSpan.FromMilliseconds(1));
        await Task.Delay(20);
        Assert.Equal(1, Volatile.Read(ref reads));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await EventuallyAsync(() => Volatile.Read(ref reads) == 2);
        lifetime.Cancel();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task TenThousandConcurrentRequestsKeepOnePumpOneReaderAndOneQueuedUiUpdate()
    {
        using var lifetime = new CancellationTokenSource();
        var clock = new Clock();
        var dispatcher = new Dispatcher();
        var reads = 0;
        var active = 0;
        var maximumActive = 0;
        var source = 0;
        var lastRead = 0;
        var shown = new ConcurrentQueue<int>();
        var publisher = Create(() =>
        {
            var concurrent = Interlocked.Increment(ref active);
            Maximum(ref maximumActive, concurrent);
            Interlocked.Increment(ref reads);
            var value = Volatile.Read(ref source);
            Volatile.Write(ref lastRead, value);
            Interlocked.Decrement(ref active);
            return value;
        }, dispatcher, shown.Enqueue, lifetime, clock);
        Parallel.For(0, 10_000, _ => { Interlocked.Increment(ref source); publisher.Request(); });
        var pump = publisher.Completion;
        await EventuallyAsync(() => Volatile.Read(ref reads) >= 1 && dispatcher.Pending == 1);
        await EventuallyAsync(() => Volatile.Read(ref lastRead) == 10_000 || clock.PendingDelays == 1);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await EventuallyAsync(() => Volatile.Read(ref lastRead) == 10_000);
        await EventuallyAsync(() => { dispatcher.Drain(); return !shown.IsEmpty && shown.Last() == 10_000; });
        Assert.Equal(10_000, Volatile.Read(ref source));
        Assert.InRange(Volatile.Read(ref reads), 1, 2);
        Assert.Equal(1, Volatile.Read(ref maximumActive));
        Assert.Equal(1, dispatcher.MaximumPending);
        Assert.Same(pump, publisher.Completion);
        lifetime.Cancel();
        await pump.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task UpdateDuringSnapshotReadRetainsATrailingReadAndTheFinalSnapshot()
    {
        using var lifetime = new CancellationTokenSource();
        using var releaseRead = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new Clock();
        var dispatcher = new Dispatcher();
        var source = 1;
        var reads = 0;
        var shown = new ConcurrentQueue<int>();
        var publisher = Create(() =>
        {
            var value = Volatile.Read(ref source);
            if (Interlocked.Increment(ref reads) == 1)
            { entered.TrySetResult(true); Assert.True(releaseRead.Wait(TimeSpan.FromSeconds(3))); }
            return value;
        }, dispatcher, shown.Enqueue, lifetime, clock);
        publisher.Request();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        source = 2;
        publisher.Request();
        releaseRead.Set();
        await EventuallyAsync(() => clock.PendingDelays == 1);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await EventuallyAsync(() => { dispatcher.Drain(); return !shown.IsEmpty && shown.Last() == 2; });
        Assert.Equal(2, Volatile.Read(ref reads));
        lifetime.Cancel();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task UpdateDuringUiConsumptionIsQueuedOnceAfterTheRunningHandler()
    {
        using var lifetime = new CancellationTokenSource();
        using var releaseUi = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new Clock();
        var dispatcher = new Dispatcher();
        var source = 1;
        var reads = 0;
        var shown = new ConcurrentQueue<int>();
        var publisher = Create(() => { Interlocked.Increment(ref reads); return Volatile.Read(ref source); }, dispatcher, value =>
        {
            shown.Enqueue(value);
            if (value == 1) { entered.TrySetResult(true); Assert.True(releaseUi.Wait(TimeSpan.FromSeconds(3))); }
        }, lifetime, clock);
        publisher.Request();
        await EventuallyAsync(() => dispatcher.Pending == 1);
        var firstDrain = Task.Run(dispatcher.DrainOne);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        source = 2;
        publisher.Request();
        await EventuallyAsync(() => clock.PendingDelays == 1);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await EventuallyAsync(() => Volatile.Read(ref reads) == 2);
        releaseUi.Set();
        await firstDrain.WaitAsync(TimeSpan.FromSeconds(3));
        await EventuallyAsync(() => { dispatcher.Drain(); return shown.Last() == 2; });
        Assert.Equal(1, dispatcher.MaximumPending);
        lifetime.Cancel();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task TransientSnapshotFailureRetriesAtTheBoundedIntervalAndDoesNotFaultThePump()
    {
        using var lifetime = new CancellationTokenSource();
        var clock = new Clock();
        var dispatcher = new Dispatcher();
        var reads = 0;
        var errors = 0;
        var shown = new ConcurrentQueue<int>();
        var publisher = Create(() => Interlocked.Increment(ref reads) == 1
            ? throw new IOException("synthetic read failure") : 9, dispatcher, shown.Enqueue, lifetime, clock,
            () => Interlocked.Increment(ref errors));
        publisher.Request();
        await EventuallyAsync(() => Volatile.Read(ref errors) == 1 && clock.PendingDelays == 1);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await EventuallyAsync(() => { dispatcher.Drain(); return !shown.IsEmpty && shown.Last() == 9; });
        Assert.Equal(2, Volatile.Read(ref reads));
        lifetime.Cancel();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(publisher.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task TransientDispatchFailureKeepsTheLatestStateAndRetriesWithoutAnExtraIncomingMessage()
    {
        using var lifetime = new CancellationTokenSource();
        var clock = new Clock();
        var dispatcher = new Dispatcher { FailNext = true };
        var errors = 0;
        var shown = new ConcurrentQueue<int>();
        var publisher = Create(() => 42, dispatcher, shown.Enqueue, lifetime, clock, () => Interlocked.Increment(ref errors));
        publisher.Request();
        await EventuallyAsync(() => Volatile.Read(ref errors) == 1 && clock.PendingDelays == 1);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await EventuallyAsync(() => { dispatcher.Drain(); return !shown.IsEmpty && shown.Last() == 42; });
        Assert.Equal(1, dispatcher.MaximumPending);
        lifetime.Cancel();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task LifetimeCancellationStopsThePumpAndSuppressesAlreadyQueuedUiWork()
    {
        using var lifetime = new CancellationTokenSource();
        var clock = new Clock();
        var dispatcher = new Dispatcher();
        var reads = 0;
        var shown = new ConcurrentQueue<int>();
        var publisher = Create(() => Interlocked.Increment(ref reads), dispatcher, shown.Enqueue, lifetime, clock);
        publisher.Request();
        await EventuallyAsync(() => dispatcher.Pending == 1);
        publisher.Request();
        await EventuallyAsync(() => clock.PendingDelays == 1);
        lifetime.Cancel();
        await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        dispatcher.Drain();
        publisher.Request();
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Empty(shown);
        Assert.Equal(1, Volatile.Read(ref reads));
        Assert.True(publisher.Completion.IsCompletedSuccessfully);
    }

    private static CatalogPublishCoalescer<int> Create(Func<int> read, Dispatcher dispatcher, Action<int> publish,
        CancellationTokenSource lifetime, Clock clock, Action? reportError = null) =>
        new(read, dispatcher.Post, publish, reportError ?? (() => { }), lifetime.Token,
            clock: () => clock.Now, delay: clock.DelayAsync);

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(1, timeout.Token);
    }

    private static void Maximum(ref int current, int candidate)
    {
        int previous;
        do { previous = Volatile.Read(ref current); if (previous >= candidate) return; }
        while (Interlocked.CompareExchange(ref current, candidate, previous) != previous);
    }

    private sealed class Dispatcher
    {
        private readonly Lock _sync = new();
        private readonly Queue<Action> _pending = new();
        private int _maximumPending;
        public bool FailNext { get; init; }
        private int _posts;
        public int Pending { get { lock (_sync) return _pending.Count; } }
        public int MaximumPending { get { lock (_sync) return _maximumPending; } }
        public void Post(Action action)
        {
            if (Interlocked.Increment(ref _posts) == 1 && FailNext) throw new InvalidOperationException("synthetic dispatch failure");
            lock (_sync)
            {
                _pending.Enqueue(action);
                _maximumPending = Math.Max(_maximumPending, _pending.Count);
            }
        }
        public void DrainOne()
        {
            Action? action;
            lock (_sync) action = _pending.TryDequeue(out var pending) ? pending : null;
            action?.Invoke();
        }
        public void Drain()
        {
            while (true)
            {
                Action? action;
                lock (_sync) action = _pending.TryDequeue(out var pending) ? pending : null;
                if (action is null) return;
                action();
            }
        }
    }

    private sealed class Clock
    {
        private readonly Lock _sync = new();
        private TimeSpan _now;
        private readonly List<(TimeSpan Due, TaskCompletionSource<bool> Completion)> _waiters = [];
        public TimeSpan Now { get { lock (_sync) return _now; } }
        public int PendingDelays { get { lock (_sync) return _waiters.Count(item => !item.Completion.Task.IsCompleted); } }
        public async Task DelayAsync(TimeSpan duration, CancellationToken token)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sync) _waiters.Add((_now + duration, completion));
            using var cancellation = token.Register(() => completion.TrySetCanceled(token));
            await completion.Task.ConfigureAwait(false);
        }
        public void Advance(TimeSpan duration)
        {
            TaskCompletionSource<bool>[] due;
            lock (_sync)
            {
                _now += duration;
                due = _waiters.Where(item => item.Due <= _now).Select(item => item.Completion).ToArray();
                _waiters.RemoveAll(item => item.Due <= _now || item.Completion.Task.IsCompleted);
            }
            foreach (var completion in due) completion.TrySetResult(true);
        }
    }
}
