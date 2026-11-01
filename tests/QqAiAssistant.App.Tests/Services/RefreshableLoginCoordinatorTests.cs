using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class RefreshableLoginCoordinatorTests
{
    [Fact]
    public async Task SuccessfulSessionIsTransferredWithoutDisposalAndCannotBeRefreshedOrRunAgain()
    {
        var session = new Session();
        var coordinator = new RefreshableLoginCoordinator<Session>(_ => Task.FromResult(session), (_, _, _) => Task.CompletedTask);
        Assert.False(coordinator.TryRequestRefresh());
        var result = await coordinator.RunAsync(_ => { }, CancellationToken.None);
        Assert.Same(session, result);
        Assert.Equal(0, session.Disposals);
        Assert.Equal(LoginAttemptPhase.Succeeded, coordinator.CurrentState.Phase);
        Assert.False(coordinator.IsCurrentAttempt(1));
        Assert.False(coordinator.TryRequestRefresh());
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync(_ => { }, CancellationToken.None));
        await result.DisposeAsync();
        Assert.Equal(1, session.Disposals);
    }

    [Fact]
    public async Task RefreshWaitsForOldLoginAndCleanupBeforeCreatingAnotherSession()
    {
        using var lifetime = new CancellationTokenSource();
        var oldLogin = Signal();
        var oldCleanup = Signal();
        var nextLogin = Signal();
        var first = new Session(() => oldCleanup.Task);
        var second = new Session();
        var creations = 0;
        var statuses = new Statuses();
        var coordinator = new RefreshableLoginCoordinator<Session>(
            _ => Task.FromResult(Interlocked.Increment(ref creations) == 1 ? first : second),
            (session, _, _) => ReferenceEquals(session, first) ? oldLogin.Task : nextLogin.Task);
        var run = coordinator.RunAsync(statuses.Report, lifetime.Token);
        await statuses.WaitForAsync(LoginAttemptPhase.Waiting, 1);
        Assert.True(coordinator.IsCurrentAttempt(1));
        Assert.True(coordinator.TryRequestRefresh());
        Assert.False(coordinator.TryRequestRefresh());
        Assert.False(coordinator.IsCurrentAttempt(1));
        Assert.Equal(LoginAttemptPhase.Refreshing, coordinator.CurrentState.Phase);
        Assert.Equal(1, creations);
        oldLogin.SetResult(true); // A cancellation-ignoring late success must not escape.
        await first.DisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, creations);
        Assert.False(run.IsCompleted);
        oldCleanup.SetResult(true);
        await statuses.WaitForAsync(LoginAttemptPhase.Waiting, 2);
        Assert.Equal(2, creations);
        Assert.False(coordinator.IsCurrentAttempt(1));
        Assert.True(coordinator.IsCurrentAttempt(2));
        nextLogin.SetResult(true);
        Assert.Same(second, await run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, first.Disposals);
        Assert.Equal(0, second.Disposals);
    }

    [Fact]
    public async Task CommittedSuccessWinsAgainstARefreshInTheSuccessCallback()
    {
        var session = new Session();
        RefreshableLoginCoordinator<Session>? coordinator = null;
        bool? refreshAccepted = null;
        coordinator = new(_ => Task.FromResult(session), (_, _, _) => Task.CompletedTask);
        var result = await coordinator.RunAsync(state =>
        {
            if (state.Phase == LoginAttemptPhase.Succeeded) refreshAccepted = coordinator.TryRequestRefresh();
        }, CancellationToken.None);
        Assert.False(refreshAccepted);
        Assert.Same(session, result);
        Assert.Equal(0, session.Disposals);
    }

    [Fact]
    public async Task PreparingRejectsRefreshAndCancelledLateCreationIsDisposedWithoutLoggingIn()
    {
        using var lifetime = new CancellationTokenSource();
        var creation = new TaskCompletionSource<Session>(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = new Session();
        var loginCalls = 0;
        var statuses = new Statuses();
        var coordinator = new RefreshableLoginCoordinator<Session>(_ => creation.Task,
            (_, _, _) => { Interlocked.Increment(ref loginCalls); return Task.CompletedTask; });
        var run = coordinator.RunAsync(statuses.Report, lifetime.Token);
        await statuses.WaitForAsync(LoginAttemptPhase.Preparing, 1);
        Assert.False(coordinator.TryRequestRefresh());
        lifetime.Cancel();
        creation.SetResult(created);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, created.Disposals);
        Assert.Equal(0, loginCalls);
        Assert.Equal(LoginAttemptPhase.Cancelled, coordinator.CurrentState.Phase);
    }

    [Fact]
    public async Task LifetimeCancellationDuringWaitingDisposesTheOnlySession()
    {
        using var lifetime = new CancellationTokenSource();
        var session = new Session();
        var statuses = new Statuses();
        var creations = 0;
        var coordinator = new RefreshableLoginCoordinator<Session>(
            _ => { Interlocked.Increment(ref creations); return Task.FromResult(session); },
            (_, _, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        var run = coordinator.RunAsync(statuses.Report, lifetime.Token);
        await statuses.WaitForAsync(LoginAttemptPhase.Waiting, 1);
        lifetime.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, session.Disposals);
        Assert.Equal(1, creations);
        Assert.False(coordinator.TryRequestRefresh());
        Assert.False(coordinator.IsCurrentAttempt(1));
    }

    [Fact]
    public async Task ClosingDuringRefreshPreventsAnotherCreationAfterCleanup()
    {
        using var lifetime = new CancellationTokenSource();
        var oldCleanup = Signal();
        var first = new Session(() => oldCleanup.Task);
        var statuses = new Statuses();
        var creations = 0;
        var coordinator = new RefreshableLoginCoordinator<Session>(
            _ => { Interlocked.Increment(ref creations); return Task.FromResult(first); },
            (_, _, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        var run = coordinator.RunAsync(statuses.Report, lifetime.Token);
        await statuses.WaitForAsync(LoginAttemptPhase.Waiting, 1);
        Assert.True(coordinator.TryRequestRefresh());
        await first.DisposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        lifetime.Cancel();
        oldCleanup.SetResult(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, creations);
        Assert.Equal(1, first.Disposals);
        Assert.Equal(LoginAttemptPhase.Cancelled, coordinator.CurrentState.Phase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureOrInternalTimeoutWaitsForAnExplicitRefresh(bool internalTimeout)
    {
        using var lifetime = new CancellationTokenSource();
        var first = new Session();
        var second = new Session();
        var creations = 0;
        var nextLogin = Signal();
        var statuses = new Statuses();
        Exception failure = internalTimeout ? new OperationCanceledException() : new InvalidDataException("synthetic");
        var coordinator = new RefreshableLoginCoordinator<Session>(
            _ => Task.FromResult(Interlocked.Increment(ref creations) == 1 ? first : second),
            (session, _, _) => ReferenceEquals(session, first) ? Task.FromException(failure) : nextLogin.Task);
        var run = coordinator.RunAsync(statuses.Report, lifetime.Token);
        var stopped = await statuses.WaitForAsync(LoginAttemptPhase.RetryableFailure, 1);
        Assert.Same(failure, stopped.Error);
        Assert.Equal(1, creations);
        Assert.Equal(1, first.Disposals);
        Assert.False(run.IsCompleted);
        Assert.False(coordinator.IsCurrentAttempt(1));
        Assert.True(coordinator.TryRequestRefresh());
        await statuses.WaitForAsync(LoginAttemptPhase.Waiting, 2);
        nextLogin.SetResult(true);
        Assert.Same(second, await run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(2, creations);
    }

    [Fact]
    public async Task FactoryFailureCanBeManuallyRetriedWithoutDisposingAnUncreatedSession()
    {
        using var lifetime = new CancellationTokenSource();
        var session = new Session();
        var creations = 0;
        var statuses = new Statuses();
        var coordinator = new RefreshableLoginCoordinator<Session>(
            _ => Interlocked.Increment(ref creations) == 1 ? Task.FromException<Session>(new IOException("synthetic")) : Task.FromResult(session),
            (_, _, _) => Task.CompletedTask);
        var run = coordinator.RunAsync(statuses.Report, lifetime.Token);
        await statuses.WaitForAsync(LoginAttemptPhase.RetryableFailure, 1);
        Assert.Equal(1, creations);
        Assert.True(coordinator.TryRequestRefresh());
        Assert.Same(session, await run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, session.Disposals);
        Assert.Equal(2, creations);
    }

    [Fact]
    public async Task CleanupFailureStopsTheCoordinatorAndCannotStartAnotherSession()
    {
        var cleanupError = new IOException("synthetic cleanup");
        var session = new Session(() => Task.FromException(cleanupError));
        var creations = 0;
        var coordinator = new RefreshableLoginCoordinator<Session>(
            _ => { Interlocked.Increment(ref creations); return Task.FromResult(session); },
            (_, _, _) => Task.FromException(new InvalidDataException("synthetic login")));
        var error = await Assert.ThrowsAsync<LoginAttemptCleanupException>(() => coordinator.RunAsync(_ => { }, CancellationToken.None));
        Assert.Same(cleanupError, error.InnerException);
        Assert.Same(error, coordinator.CurrentState.Error);
        Assert.Equal(LoginAttemptPhase.CleanupFailed, coordinator.CurrentState.Phase);
        Assert.False(coordinator.TryRequestRefresh());
        Assert.Equal(1, creations);
        Assert.Equal(1, session.Disposals);
    }

    [Fact]
    public async Task AnAttemptThatAlreadyFailedToDisposeStillBlocksRefreshWhenDisposalFailsAgain()
    {
        var session = new Session(() => Task.FromException(new IOException("synthetic retained cleanup error")));
        var creations = 0;
        var coordinator = new RefreshableLoginCoordinator<Session>(
            _ => { Interlocked.Increment(ref creations); return Task.FromResult(session); },
            async (attempt, _, _) => await attempt.DisposeAsync());
        await Assert.ThrowsAsync<LoginAttemptCleanupException>(() => coordinator.RunAsync(_ => { }, CancellationToken.None));
        Assert.Equal(2, session.Disposals);
        Assert.Equal(1, creations);
        Assert.Equal(LoginAttemptPhase.CleanupFailed, coordinator.CurrentState.Phase);
        Assert.False(coordinator.TryRequestRefresh());
    }

    [Fact]
    public async Task CancellationShapedCleanupFailureIsNotReportedAsOrdinaryCancellation()
    {
        using var lifetime = new CancellationTokenSource();
        var statuses = new Statuses();
        var session = new Session(() => Task.FromException(new OperationCanceledException()));
        var coordinator = new RefreshableLoginCoordinator<Session>(_ => Task.FromResult(session),
            (_, _, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        var run = coordinator.RunAsync(statuses.Report, lifetime.Token);
        await statuses.WaitForAsync(LoginAttemptPhase.Waiting, 1);
        lifetime.Cancel();
        await Assert.ThrowsAsync<LoginAttemptCleanupException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(LoginAttemptPhase.CleanupFailed, coordinator.CurrentState.Phase);
    }

    [Fact]
    public async Task CancelledBeforeRunDoesNotCallFactory()
    {
        using var lifetime = new CancellationTokenSource();
        lifetime.Cancel();
        var creations = 0;
        var coordinator = new RefreshableLoginCoordinator<Session>(
            _ => { Interlocked.Increment(ref creations); return Task.FromResult(new Session()); },
            (_, _, _) => Task.CompletedTask);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.RunAsync(_ => { }, lifetime.Token));
        Assert.Equal(0, creations);
        Assert.Equal(LoginAttemptPhase.Cancelled, coordinator.CurrentState.Phase);
        Assert.False(coordinator.TryRequestRefresh());
    }

    [Fact]
    public async Task CancellationBeforeALateFactoryErrorTakesPriorityOverRetryableFailure()
    {
        using var lifetime = new CancellationTokenSource();
        var creation = new TaskCompletionSource<Session>(TaskCreationOptions.RunContinuationsAsynchronously);
        var statuses = new Statuses();
        var coordinator = new RefreshableLoginCoordinator<Session>(_ => creation.Task, (_, _, _) => Task.CompletedTask);
        var run = coordinator.RunAsync(statuses.Report, lifetime.Token);
        await statuses.WaitForAsync(LoginAttemptPhase.Preparing, 1);
        lifetime.Cancel();
        creation.SetException(new IOException("synthetic late factory error"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(LoginAttemptPhase.Cancelled, coordinator.CurrentState.Phase);
    }

    [Fact]
    public async Task CancellationWhileWaitingForManualRetryDoesNotCreateAnotherSession()
    {
        using var lifetime = new CancellationTokenSource();
        var session = new Session();
        var statuses = new Statuses();
        var creations = 0;
        var coordinator = new RefreshableLoginCoordinator<Session>(
            _ => { Interlocked.Increment(ref creations); return Task.FromResult(session); },
            (_, _, _) => Task.FromException(new IOException("synthetic")));
        var run = coordinator.RunAsync(statuses.Report, lifetime.Token);
        await statuses.WaitForAsync(LoginAttemptPhase.RetryableFailure, 1);
        lifetime.Cancel();
        Assert.False(coordinator.TryRequestRefresh());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, creations);
        Assert.Equal(1, session.Disposals);
    }

    [Fact]
    public async Task OneHundredConcurrentRefreshClicksAcceptOnlyOneRequest()
    {
        using var lifetime = new CancellationTokenSource();
        var release = Signal();
        var session = new Session();
        var creations = 0;
        var accepted = 0;
        var statuses = new Statuses();
        var coordinator = new RefreshableLoginCoordinator<Session>(
            _ => { Interlocked.Increment(ref creations); return Task.FromResult(session); }, (_, _, _) => release.Task);
        var run = coordinator.RunAsync(statuses.Report, lifetime.Token);
        await statuses.WaitForAsync(LoginAttemptPhase.Waiting, 1);
        Parallel.For(0, 100, _ => { if (coordinator.TryRequestRefresh()) Interlocked.Increment(ref accepted); });
        Assert.Equal(1, accepted);
        lifetime.Cancel();
        release.SetResult(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, creations);
        Assert.Equal(1, session.Disposals);
    }

    [Fact]
    public async Task ThrowingStatusObserverDoesNotChangeSessionOwnership()
    {
        var session = new Session();
        var coordinator = new RefreshableLoginCoordinator<Session>(_ => Task.FromResult(session), (_, _, _) => Task.CompletedTask);
        var result = await coordinator.RunAsync(_ => throw new InvalidOperationException("synthetic closed UI"), CancellationToken.None);
        Assert.Same(session, result);
        Assert.Equal(0, session.Disposals);
        Assert.Equal(LoginAttemptPhase.Succeeded, coordinator.CurrentState.Phase);
    }

    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Session(Func<Task>? dispose = null) : IAsyncDisposable
    {
        private int _disposals;
        public int Disposals => Volatile.Read(ref _disposals);
        public TaskCompletionSource<bool> DisposalStarted { get; } = Signal();
        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposals);
            DisposalStarted.TrySetResult(true);
            if (dispose is not null) await dispose();
        }
    }

    private sealed class Statuses
    {
        private readonly Lock _sync = new();
        private readonly List<LoginAttemptState> _states = [];
        private TaskCompletionSource<bool> _changed = Signal();
        public void Report(LoginAttemptState state)
        {
            TaskCompletionSource<bool> changed;
            lock (_sync)
            {
                _states.Add(state);
                changed = _changed;
                _changed = Signal();
            }
            changed.TrySetResult(true);
        }
        public async Task<LoginAttemptState> WaitForAsync(LoginAttemptPhase phase, long generation)
        {
            while (true)
            {
                Task changed;
                lock (_sync)
                {
                    var found = _states.FirstOrDefault(state => state.Phase == phase && state.Generation == generation);
                    if (found is not null) return found;
                    changed = _changed.Task;
                }
                await changed.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
    }
}
