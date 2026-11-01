using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class DeferredLoginPresentationTests
{
    [Fact]
    public async Task RestoredLoginSucceedsWithoutPresentingAPlaceholderWindow()
    {
        var presentation = new DeferredLoginPresentation();
        var session = new Session();
        var coordinator = new RefreshableLoginCoordinator<Session>(_ => Task.FromResult(session),
            (_, _, _) => Task.CompletedTask);
        var result = await coordinator.RunAsync(presentation.ObserveAttempt, default);
        presentation.Finish();
        Assert.Same(session, result);
        Assert.False(presentation.HasBeenShown);
        Assert.False(presentation.TryPresentQr(1, true));
        await result.DisposeAsync();
    }

    [Fact]
    public async Task RefreshInvalidatesTheOldQrBeforeTheNextAttemptCanBePresented()
    {
        var presentation = new DeferredLoginPresentation();
        using var lifetime = new CancellationTokenSource();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Session();
        var second = new Session();
        var creations = 0;
        var coordinator = new RefreshableLoginCoordinator<Session>(
            _ => Task.FromResult(++creations == 1 ? first : second), async (session, _, token) =>
            {
                (ReferenceEquals(session, first) ? firstStarted : secondStarted).TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
        var running = coordinator.RunAsync(presentation.ObserveAttempt, lifetime.Token);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(presentation.HasBeenShown);
        Assert.True(coordinator.TryRequestRefresh());
        Assert.False(presentation.TryPresentQr(1, coordinator.IsCurrentAttempt(1)));
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, first.Disposals);
        Assert.False(presentation.TryPresentQr(1, true));
        Assert.True(presentation.TryPresentQr(2, coordinator.IsCurrentAttempt(2)));
        Assert.True(presentation.HasBeenShown);
        Assert.False(presentation.TryPresentQr(2, true));
        lifetime.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        presentation.Finish();
        Assert.Equal(1, second.Disposals);
        Assert.False(presentation.TryPresentQr(3, true));
    }

    [Fact]
    public async Task FailedPreparationReportsToTheOwnerInsteadOfOpeningAnEmptyPrompt()
    {
        var presentation = new DeferredLoginPresentation();
        using var lifetime = new CancellationTokenSource();
        var ownerFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new RefreshableLoginCoordinator<Session>(
            _ => throw new InvalidOperationException("synthetic private details"), (_, _, _) => Task.CompletedTask);
        var running = coordinator.RunAsync(state =>
        {
            presentation.ObserveAttempt(state);
            if (!presentation.ShouldReportHiddenFailure(state)) return;
            ownerFailure.TrySetResult();
            lifetime.Cancel();
        }, lifetime.Token);
        await ownerFailure.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.False(presentation.HasBeenShown);
        presentation.Finish();
        Assert.False(presentation.TryPresentQr(1, true));
    }

    [Fact]
    public void AShownPromptKeepsItsExplicitRefreshWorkflowAfterAnAttemptFails()
    {
        var presentation = new DeferredLoginPresentation();
        presentation.ObserveAttempt(new(1, LoginAttemptPhase.Waiting));
        Assert.True(presentation.TryPresentQr(1, true));
        Assert.False(presentation.ShouldReportHiddenFailure(new(1, LoginAttemptPhase.RetryableFailure)));
        presentation.ObserveAttempt(new(2, LoginAttemptPhase.Waiting));
        Assert.False(presentation.ShouldReportHiddenFailure(new(1, LoginAttemptPhase.RetryableFailure)));
    }

    private sealed class Session : IAsyncDisposable
    {
        public int Disposals { get; private set; }
        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }
}
