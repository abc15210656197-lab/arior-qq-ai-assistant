using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class StartupSkipRequestTests
{
    [Fact]
    public async Task SkipReleasesOnlyTheForegroundWaitAndLeavesTheConnectionRunning()
    {
        using var lifetime = new CancellationTokenSource();
        using var skip = new StartupSkipRequest();
        var connection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = connection.Task.WaitAsync(lifetime.Token);
        var splash = backend.WaitAsync(skip.ForegroundCancellation);
        Assert.False(skip.IsRequested);
        Assert.True(skip.Request());
        Assert.True(skip.IsRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => splash);
        Assert.False(backend.IsCompleted);
        Assert.False(lifetime.IsCancellationRequested);
        Assert.False(skip.Request());
        connection.SetResult();
        await backend;
    }

    [Fact]
    public async Task SkipChosenBeforeLocalPreparationDoesNotBlockLaterBackgroundConnection()
    {
        using var skip = new StartupSkipRequest();
        skip.Request();
        using var lifetime = new CancellationTokenSource();
        var backend = Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.WaitAsync(skip.ForegroundCancellation));
        Assert.False(backend.IsCompleted);
        lifetime.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend);
    }
}
