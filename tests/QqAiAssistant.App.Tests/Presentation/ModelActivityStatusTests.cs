using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelActivityStatusTests
{
    [Fact]
    public void Status_matches_snapshot_for_idle_concurrent_streams_and_completed_calls()
    {
        var hub = new ModelActivityHub();
        Assert.Equal(default(ModelActivityStatus), AssertStatusMatchesSnapshot(hub));

        using var first = BeginCall(hub);
        using var second = BeginCall(hub);
        first.ReportProgress(new AiStreamingProgress(0, "") { ReasoningDelta = "分析原始材料" });
        second.ReportProgress(new AiStreamingProgress(6, "输出结果"));
        Assert.Equal(2, AssertStatusMatchesSnapshot(hub).ActiveCallCount);

        first.CompleteCancelled();
        Assert.Equal(1, AssertStatusMatchesSnapshot(hub).ActiveCallCount);
        second.CompleteSucceeded(new AiCompletion("完成", AiCompletionStatus.Completed, "stop"));
        Assert.Equal(default(ModelActivityStatus), AssertStatusMatchesSnapshot(hub));
        Assert.Equal(2, hub.GetSnapshot().RecentCalls.Count);
    }

    [Fact]
    public void Status_matches_snapshot_at_cooldown_expiry_and_with_no_retry_time()
    {
        var clock = new TestClock();
        var hub = new ModelActivityHub(clock);
        var retryAt = clock.Now.AddMinutes(10);
        hub.ObserveProviderCooldown(retryAt, "额度暂时受限", provider: TokenAuditProvider.CodexCli);

        using var active = BeginCall(hub);
        Assert.Equal(new ModelActivityStatus(1, true, retryAt, "额度暂时受限", true), AssertStatusMatchesSnapshot(hub));
        active.CompleteCancelled();
        clock.Now = retryAt.AddTicks(-1);
        Assert.Equal(new ModelActivityStatus(0, true, retryAt, "额度暂时受限", true), AssertStatusMatchesSnapshot(hub));
        clock.Now = retryAt;
        Assert.Equal(default(ModelActivityStatus), AssertStatusMatchesSnapshot(hub));

        using var limited = BeginCall(hub);
        limited.CompleteFailed(new LocalAiException("rate_limited", "请求频率受限"));
        clock.Now = clock.Now.AddDays(1);
        Assert.Equal(new ModelActivityStatus(0, true, null, "请求频率受限", false), AssertStatusMatchesSnapshot(hub));

        using var recovery = BeginCall(hub);
        recovery.CompleteSucceeded(new AiCompletion("完成", AiCompletionStatus.Completed, "stop"));
        Assert.Equal(default(ModelActivityStatus), AssertStatusMatchesSnapshot(hub));
    }

    private static ModelActivityLease BeginCall(ModelActivityHub hub) =>
        hub.BeginCall(TokenAuditProvider.CodexCli,
            new AiRequest("gpt-6.1-terra", "测试", [new AiEvidence("m1", "内容", "测试群")]),
            "gpt-6.1-terra", null, 400, 200, 100, null, false, true, CancellationToken.None, out _);

    private static ModelActivityStatus AssertStatusMatchesSnapshot(ModelActivityHub hub)
    {
        var status = hub.GetStatus();
        var snapshot = hub.GetSnapshot();
        Assert.Equal(new ModelActivityStatus(snapshot.ActiveCallCount, snapshot.IsRateLimited,
            snapshot.RateLimitRetryAtUtc, snapshot.RateLimitMessage, snapshot.IsAccountQuotaLimited), status);
        return status;
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(1);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
