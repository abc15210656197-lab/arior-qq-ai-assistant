using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicMediaOcrCacheTests
{
    [Fact]
    public async Task QueuedOcrIsNonblockingDeduplicatedAndDoesNotKeepTheOriginal()
    {
        var cache = new AcademicMediaOcrCache();
        using var cancellation = new CancellationTokenSource();
        var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Schedule(Guid _, Func<CancellationToken, Task> work) => Task.Run(async () =>
        {
            await begin.Task;
            await work(default);
        });

        var first = new byte[] { 5, 3, 2 };
        var second = new byte[] { 8, 5, 1 };
        var duplicate = new byte[] { 5, 3, 2 };
        var started = cache.TryStart("first", first, default, Schedule, (data, token) =>
        {
            Assert.Same(first, data);
            cache.Remember("first", 1, "校园活动", token);
            return Task.CompletedTask;
        }, out var firstOwnsBytes);
        var canceled = cache.TryStart("second", second, cancellation.Token, Schedule, (_, token) =>
        {
            cache.Remember("second", 1, "不应写入", token);
            return Task.CompletedTask;
        }, out var secondOwnsBytes);
        Assert.NotNull(started);
        Assert.NotNull(canceled);
        Assert.True(firstOwnsBytes);
        Assert.True(secondOwnsBytes);
        Assert.False(started.IsCompleted);
        Assert.Null(cache.TryRead("first", 1));
        Assert.Same(started, cache.TryStart("first", duplicate, default, Schedule, (_, _) =>
            throw new InvalidOperationException("The same original should share the existing OCR job."), out var duplicateOwnsBytes));
        Assert.False(duplicateOwnsBytes);
        Assert.Same(started, cache.FindPending("first"));
        Assert.Null(cache.TryStart("third", new byte[] { 1 }, default, Schedule, (_, _) => Task.CompletedTask, out _));
        cancellation.Cancel();
        begin.SetResult();
        await Task.WhenAll(started, canceled).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("校园活动", cache.TryRead("first", 1));
        Assert.Null(cache.FindPending("first"));
        Assert.Null(cache.TryRead("first", 2));
        Assert.Null(cache.TryRead("second", 1));
        Assert.All(first.Concat(second), value => Assert.Equal((byte)0, value));
        Assert.Equal(new byte[] { 5, 3, 2 }, duplicate);
    }

    [Fact]
    public async Task NativeOrCachedProofSkipsWaitingAndUnavailableOCRUsesRequiredReaderOnce()
    {
        var work = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string actual = "夜间观测时间为11月14日19:00。";
        var fallbackCalls = 0;
        var pending = new AcademicMediaProof(() => null, work.Task, _ =>
        {
            fallbackCalls++;
            return Task.FromResult<string?>(actual);
        }, _ => { });

        var native = AcademicMediaProof.ResolveAsync([pending], actual, [actual], default);
        Assert.True(native.IsCompletedSuccessfully);
        Assert.Null(await native);
        Assert.Equal(0, fallbackCalls);

        var missing = AcademicMediaProof.ResolveAsync([pending], "资料请参考随附页面。", [actual], default);
        Assert.False(missing.IsCompleted);
        work.SetResult();
        Assert.Contains(actual, await missing.WaitAsync(TimeSpan.FromSeconds(5)), StringComparison.Ordinal);
        Assert.Equal(1, fallbackCalls);
    }

    [Fact]
    public async Task CancelingOneWaiterLeavesExistingOcrInFlightAndARealFailureAllowsRequiredReread()
    {
        using var canceled = new CancellationTokenSource();
        var shared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string quote = "活动时间为11月14日19:00。";
        var rereads = 0;
        var proof = new AcademicMediaProof(() => null, shared.Task, _ =>
        {
            rereads++;
            return Task.FromResult<string?>(quote);
        }, _ => { });
        var first = AcademicMediaProof.ResolveAsync([proof], AcademicMediaText.VisualOnlyStatus, [quote], canceled.Token);
        var second = AcademicMediaProof.ResolveAsync([proof], AcademicMediaText.VisualOnlyStatus, [quote], default);
        Assert.False(second.IsCompleted);

        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(shared.Task.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(0, rereads);

        shared.SetException(new InvalidOperationException("Synthetic OCR failure"));
        Assert.Equal(quote, await second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, rereads);
    }
}
