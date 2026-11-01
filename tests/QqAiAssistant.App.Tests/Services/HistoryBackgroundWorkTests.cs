using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HistoryBackgroundWorkTests
{
    [Fact]
    public async Task WorkerDoesNotCaptureCallerUiContextBeforeOrAfterTheFirstAwait()
    {
        var previous = SynchronizationContext.Current;
        Task<bool> worker;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            worker = HistoryBackgroundWork.RunAsync(async () =>
            {
                var before = SynchronizationContext.Current;
                await Task.Delay(1);
                return before is null && SynchronizationContext.Current is null;
            }, default);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Assert.True(await worker);
    }
    [Fact]
    public async Task CancelledOperationCannotBeginMoreArchiveWork()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HistoryBackgroundWork.RunAsync(
            () => { calls++; return Task.CompletedTask; }, cancel.Token));
        Assert.Equal(0, calls);
    }
}
