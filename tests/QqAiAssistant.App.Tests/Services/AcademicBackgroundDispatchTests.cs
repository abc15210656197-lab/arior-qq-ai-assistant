using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicBackgroundDispatchTests
{
    private static readonly AiRequest Request = new("test", "test", []);

    [Fact]
    public async Task CancellingWhileForegroundChatIsRunningSpendsNoAttempt()
    {
        var calls = new RecordingClient();
        var foreground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var background = new BackgroundLocalAiClient(calls, foreground.Task.WaitAsync);
        using var stop = new CancellationTokenSource();
        var attempts = 0;
        var pending = BackgroundLocalAiClient.OnDispatchAsync(background, () => attempts++,
            () => background.CompleteAsync(Request, stop.Token));
        Assert.Equal(0, attempts);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, attempts);
        Assert.Equal(0, calls.Count);
    }

    [Fact]
    public async Task DispatchAfterForegroundFinishesClaimsOnlyOnceAcrossContextLookups()
    {
        var calls = new RecordingClient();
        var foreground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var background = new BackgroundLocalAiClient(calls, foreground.Task.WaitAsync);
        var attempts = 0;
        var waits = 0;
        var pending = BackgroundLocalAiClient.OnDispatchAsync(background, () => attempts++, async () =>
        {
            await background.CompleteAsync(Request);
            return await background.CompleteAsync(Request);
        }, onWaitingForChat: () => waits++);
        Assert.Equal(0, attempts);
        Assert.Equal(1, waits);
        foreground.SetResult();
        await pending;
        Assert.Equal(1, attempts);
        Assert.Equal(1, waits);
        Assert.Equal(2, calls.Count);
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
