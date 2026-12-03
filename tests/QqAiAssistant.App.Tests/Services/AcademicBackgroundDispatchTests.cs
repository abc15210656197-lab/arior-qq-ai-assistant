using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicBackgroundDispatchTests
{
    private static readonly AiRequest Request = new("test", "test", []);

    [Fact]
    public async Task CancelledQueuedWorkSpendsNoAttempt()
    {
        var calls = new RecordingClient();
        var foreground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var background = new BackgroundLocalAiClient(calls, foreground.Task.WaitAsync);
        using var stop = new CancellationTokenSource();
        var attempts = 0;
        stop.Cancel();
        var pending = BackgroundLocalAiClient.RunAlongsideChatAsync(background,
            () => background.CompleteAsync(Request, stop.Token), beforeFirstDispatch: () => attempts++);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, attempts);
        Assert.Equal(0, calls.Count);
    }

    [Fact]
    public async Task QueuedWorkPassesActiveChatAndClaimsOnlyOnceAcrossContextLookups()
    {
        var calls = new RecordingClient();
        var foreground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var waits = 0;
        var background = new BackgroundLocalAiClient(calls, token =>
        {
            waits++;
            return foreground.Task.WaitAsync(token);
        });
        var pending = BackgroundLocalAiClient.RunAlongsideChatAsync(background, async () =>
        {
            await background.CompleteAsync(Request);
            return await background.CompleteAsync(Request);
        }, beforeFirstDispatch: () => attempts++);
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(foreground.Task.IsCompleted);
        Assert.Equal(1, attempts);
        Assert.Equal(0, waits);
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public async Task RejectedClaimPreventsEveryCallInTheOperation()
    {
        var calls = new RecordingClient();
        var background = new BackgroundLocalAiClient(calls, _ => Task.CompletedTask);
        var attempts = 0;
        var rejection = new InvalidOperationException("The sealed batch could not be claimed.");

        await BackgroundLocalAiClient.RunAlongsideChatAsync(background, async () =>
        {
            for (var call = 0; call < 2; call++)
                Assert.Same(rejection, await Assert.ThrowsAsync<InvalidOperationException>(() => background.CompleteAsync(Request)));
            return true;
        }, beforeFirstDispatch: () =>
        {
            attempts++;
            throw rejection;
        });

        Assert.Equal(1, attempts);
        Assert.Equal(0, calls.Count);
    }

    [Fact]
    public async Task OrdinaryBackgroundCallStillHonorsForegroundWaitAndCancellation()
    {
        var calls = new RecordingClient();
        var foreground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var background = new BackgroundLocalAiClient(calls, foreground.Task.WaitAsync);
        using var stop = new CancellationTokenSource();
        var pending = background.CompleteAsync(Request, stop.Token);

        Assert.False(pending.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, calls.Count);

        foreground.SetResult();
        await background.CompleteAsync(Request);
        Assert.Equal(1, calls.Count);
    }

    private sealed class RecordingClient : ILocalAiClient
    {
        public int Count { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Count++;
            return Task.FromResult(new AiCompletion("[]", AiCompletionStatus.Completed, "stop"));
        }
    }
}
