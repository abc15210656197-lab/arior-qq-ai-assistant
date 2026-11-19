using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class TimelineChangeThrottleTests
{
    private static readonly TimeSpan Urgent = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Progress = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task APageProgressBurstRaisesOnceAtOnceAndOnceAfterTheProgressInterval()
    {
        using var lifetime = new CancellationTokenSource();
        var test = new Harness(lifetime);
        test.Throttle.Request(urgent: false);
        Assert.Equal(1, test.Dispatcher.Pending);
        test.Dispatcher.Drain();
        Assert.Equal(1, test.Raises);
        // Three hints per QQ page (status, page observer, startup relay) over many pages.
        for (var page = 0; page < 300; page++) test.Throttle.Request(urgent: false);
        Assert.Equal(0, test.Dispatcher.Pending);
        Assert.Equal(1, test.Clock.PendingDelays);
        test.Clock.Advance(Progress - TimeSpan.FromMilliseconds(1));
        await Task.Delay(20);
        Assert.Equal(0, test.Dispatcher.Pending);
        test.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await EventuallyAsync(() => test.Dispatcher.Pending == 1);
        test.Dispatcher.Drain();
        Assert.Equal(2, test.Raises);
        Assert.Equal(0, test.Clock.PendingDelays);
        Assert.Equal(1, test.Dispatcher.MaximumPending);
    }

    [Fact]
    public async Task AnUrgentHintIsNotHeldBehindAPendingProgressTimerAndCoversIt()
    {
        using var lifetime = new CancellationTokenSource();
        var test = new Harness(lifetime);
        test.Throttle.Request(urgent: false);
        test.Dispatcher.Drain();
        test.Throttle.Request(urgent: false);
        Assert.Equal(1, test.Clock.PendingDelays);
        test.Clock.Advance(TimeSpan.FromMilliseconds(300));
        test.Throttle.Request(urgent: true);
        Assert.Equal(1, test.Dispatcher.Pending);
        test.Dispatcher.Drain();
        Assert.Equal(2, test.Raises);
        // The progress timer finds nothing left to announce.
        test.Clock.Advance(Progress);
        await EventuallyAsync(() => test.Clock.PendingDelays == 0);
        await Task.Delay(20);
        Assert.Equal(0, test.Dispatcher.Pending);
        Assert.Equal(2, test.Raises);
    }

    [Fact]
    public async Task AProgressTimerOvertakenByAnUrgentRaiseDoesNotShortenTheNextProgressSpacing()
    {
        using var lifetime = new CancellationTokenSource();
        var test = new Harness(lifetime);
        test.Throttle.Request(urgent: false);
        test.Dispatcher.Drain();
        test.Throttle.Request(urgent: false);
        test.Clock.Advance(TimeSpan.FromMilliseconds(300));
        test.Throttle.Request(urgent: true);
        test.Dispatcher.Drain();
        Assert.Equal(2, test.Raises);
        // Spaced from the urgent raise at 300 ms, not from the earlier timer due at 2 s.
        test.Throttle.Request(urgent: false);
        test.Clock.Advance(TimeSpan.FromMilliseconds(1700));
        await Task.Delay(20);
        Assert.Equal(0, test.Dispatcher.Pending);
        test.Clock.Advance(TimeSpan.FromMilliseconds(300));
        await EventuallyAsync(() => test.Dispatcher.Pending == 1);
        test.Dispatcher.Drain();
        Assert.Equal(3, test.Raises);
    }

    [Fact]
    public async Task UrgentHintsAreSpacedByTheShortIntervalWithATrailingRaise()
    {
        using var lifetime = new CancellationTokenSource();
        var test = new Harness(lifetime);
        test.Throttle.Request(urgent: true);
        test.Dispatcher.Drain();
        test.Clock.Advance(TimeSpan.FromMilliseconds(100));
        test.Throttle.Request(urgent: true);
        Assert.Equal(0, test.Dispatcher.Pending);
        test.Clock.Advance(TimeSpan.FromMilliseconds(149));
        await Task.Delay(20);
        Assert.Equal(0, test.Dispatcher.Pending);
        test.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await EventuallyAsync(() => test.Dispatcher.Pending == 1);
        test.Dispatcher.Drain();
        Assert.Equal(2, test.Raises);
    }

    [Fact]
    public void HintsWhileARaiseIsQueuedAreCoveredByThatRaise()
    {
        using var lifetime = new CancellationTokenSource();
        var test = new Harness(lifetime);
        test.Throttle.Request(urgent: true);
        for (var index = 0; index < 5; index++) { test.Throttle.Request(urgent: true); test.Throttle.Request(urgent: false); }
        Assert.Equal(1, test.Dispatcher.Pending);
        Assert.Equal(0, test.Clock.PendingDelays);
        test.Dispatcher.Drain();
        Assert.Equal(1, test.Raises);
        Assert.Equal(0, test.Clock.PendingDelays);
    }

    [Fact]
    public async Task LifetimeCancellationSuppressesQueuedTrailingAndLaterRaises()
    {
        using var lifetime = new CancellationTokenSource();
        var test = new Harness(lifetime);
        test.Throttle.Request(urgent: true);
        test.Dispatcher.Drain();
        test.Throttle.Request(urgent: false);
        Assert.Equal(1, test.Clock.PendingDelays);
        lifetime.Cancel();
        await EventuallyAsync(() => test.Clock.PendingDelays == 0);
        test.Clock.Advance(TimeSpan.FromDays(1));
        test.Throttle.Request(urgent: true);
        await Task.Delay(20);
        test.Dispatcher.Drain();
        Assert.Equal(1, test.Raises);
    }

    [Fact]
    public void OnlyTheStartupRunStartAndEndRepaintTheTimelineAtOnce()
    {
        Assert.False(LiveDesktopSession.IsStartupTimelineProgress(new(StartupIncrementalSyncPhase.WaitingReception, 3)));
        Assert.True(LiveDesktopSession.IsStartupTimelineProgress(new(StartupIncrementalSyncPhase.CheckingMessages, 3, 1, 40, 2)
            { ActiveConversationOrdinal = 2 }));
        // A window conclusion is reported with no active conversation; it is spaced too.
        Assert.True(LiveDesktopSession.IsStartupTimelineProgress(new(StartupIncrementalSyncPhase.CheckingMessages, 3, 2, 40, 2)));
        Assert.False(LiveDesktopSession.IsStartupTimelineProgress(new(StartupIncrementalSyncPhase.Completed, 3, 3)));
        Assert.False(LiveDesktopSession.IsStartupTimelineProgress(new(StartupIncrementalSyncPhase.Failed, 3, 1)));
        Assert.False(LiveDesktopSession.IsStartupTimelineProgress(new(StartupIncrementalSyncPhase.TimedOut, 3, 1)));
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(1, timeout.Token);
    }

    private sealed class Harness
    {
        private int _raises;
        public Harness(CancellationTokenSource lifetime) =>
            Throttle = new(Dispatcher.Post, () => Interlocked.Increment(ref _raises), lifetime.Token, Urgent, Progress,
                () => Clock.Now, Clock.DelayAsync);
        public TimelineChangeThrottle Throttle { get; }
        public QueueDispatcher Dispatcher { get; } = new();
        public ManualClock Clock { get; } = new();
        public int Raises => Volatile.Read(ref _raises);
    }

    private sealed class QueueDispatcher
    {
        private readonly Lock _sync = new();
        private readonly Queue<Action> _pending = new();
        private int _maximumPending;
        public int Pending { get { lock (_sync) return _pending.Count; } }
        public int MaximumPending { get { lock (_sync) return _maximumPending; } }
        public void Post(Action action)
        {
            lock (_sync)
            {
                _pending.Enqueue(action);
                _maximumPending = Math.Max(_maximumPending, _pending.Count);
            }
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

    private sealed class ManualClock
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
