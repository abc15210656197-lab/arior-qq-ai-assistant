using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class PreferenceSaveQueueTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task DrainWaitsForInFlightAndMergedWritesIncludingNewWorkWhileDraining()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var written = new List<(string Account, Change Fields)>();
        var queue = new PreferenceSaveQueue<Change>(
            (current, next) => new(next.Name ?? current.Name, next.Enabled ?? current.Enabled),
            (account, fields) =>
            {
                if (written.Count == 0)
                {
                    entered.SetResult();
                    if (!release.Wait(Timeout)) throw new TimeoutException();
                }
                written.Add((account, fields));
            });

        var first = queue.Enqueue("account-a", new("first"));
        try
        {
            await entered.Task.WaitAsync(Timeout);
            var drain = queue.DrainAsync();
            var superseded = queue.Enqueue("account-a", new("second"));
            var independentField = queue.Enqueue("account-a", new(Enabled: false));
            var latest = queue.Enqueue("account-a", new("latest"));
            var otherAccount = queue.Enqueue("account-b", new(Enabled: true));

            Assert.False(drain.IsCompleted);
            Assert.False(latest.IsCompleted);
            Assert.Same(superseded, independentField);
            Assert.Same(latest, independentField);
            Assert.True(queue.TryReadLatest("account-a", out var queued));
            Assert.Equal(new Change("latest", false), queued);

            release.Set();
            await drain.WaitAsync(Timeout);
            Assert.True(first.IsCompletedSuccessfully);
            Assert.True(latest.IsCompletedSuccessfully);
            Assert.True(otherAccount.IsCompletedSuccessfully);
            Assert.Equal(new (string, Change)[]
            {
                ("account-a", new("first")),
                ("account-a", new("latest", false)),
                ("account-b", new(Enabled: true))
            }, written);
        }
        finally
        {
            release.Set();
            await queue.DrainAsync().WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task FailedBatchReportsTheErrorAndDoesNotStopLaterWrites()
    {
        var attempts = 0;
        var saved = new List<string>();
        var queue = new PreferenceSaveQueue<string>((_, next) => next, (_, value) =>
        {
            if (++attempts == 1) throw new IOException("write failed");
            saved.Add(value);
        });

        var initial = queue.Enqueue("prefs", "failed");
        await Assert.ThrowsAsync<IOException>(() => initial.WaitAsync(Timeout));
        var retry = queue.Enqueue("prefs", "retry");
        await queue.DrainAsync().WaitAsync(Timeout);

        Assert.True(retry.IsCompletedSuccessfully);
        Assert.Equal("retry", Assert.Single(saved));
    }

    private sealed record Change(string? Name = null, bool? Enabled = null);
}
