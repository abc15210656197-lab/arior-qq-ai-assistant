using System.Windows.Controls;
using System.Windows.Interop;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelActivityProviderCooldownTests
{
    [Fact]
    public void Successful_call_recovers_only_its_own_provider_when_both_reported_limits()
    {
        var clock = new CooldownClock();
        var hub = new ModelActivityHub(clock);
        var codexRetry = clock.Now.AddHours(1);
        using var codex = BeginCall(hub, TokenAuditProvider.CodexCli);
        using var qwen = BeginCall(hub, TokenAuditProvider.QwenApi);
        codex.CompleteFailed(new LocalAiException("rate_limited", "Codex 额度")
            { RetryAtUtc = codexRetry, IsAccountQuota = true });
        qwen.CompleteFailed(new LocalAiException("rate_limited", "API 频率"));
        Assert.Equal(new ModelActivityStatus(0, true, null, "API 频率", false), hub.GetStatus());

        using var qwenRecovery = BeginCall(hub, TokenAuditProvider.QwenApi);
        qwenRecovery.CompleteSucceeded(new AiCompletion("完成", AiCompletionStatus.Completed, "stop"));
        Assert.Equal(new ModelActivityStatus(0, true, codexRetry, "Codex 额度", true), hub.GetStatus());
        var snapshot = hub.GetSnapshot();
        Assert.True(snapshot.IsRateLimited);
        Assert.True(snapshot.IsAccountQuotaLimited);
        Assert.Equal(codexRetry, snapshot.RateLimitRetryAtUtc);
        Assert.Equal("Codex 额度", snapshot.RateLimitMessage);

        using var codexRecovery = BeginCall(hub, TokenAuditProvider.CodexCli);
        codexRecovery.CompleteSucceeded(new AiCompletion("完成", AiCompletionStatus.Completed, "stop"));
        Assert.Equal(default(ModelActivityStatus), hub.GetStatus());
    }

    [Fact]
    public void Observations_do_not_reuse_expired_quota_flags_or_cross_provider_deadlines()
    {
        var clock = new CooldownClock();
        var hub = new ModelActivityHub(clock);
        var until = clock.Now.AddMinutes(1);
        hub.ObserveProviderCooldown(until, "额度", provider: TokenAuditProvider.CodexCli);
        clock.Now = until;
        hub.ObserveProviderCooldown(until.AddMinutes(10), "频率", false, TokenAuditProvider.CodexCli);
        Assert.Equal(new ModelActivityStatus(0, true, until.AddMinutes(10), "频率", false), hub.GetStatus());

        hub.ObserveProviderCooldown(until.AddMinutes(2), "API 额度", true, TokenAuditProvider.QwenApi);
        Assert.Equal(new ModelActivityStatus(0, true, until.AddMinutes(2), "API 额度", true), hub.GetStatus());
        clock.Now = until.AddMinutes(2);
        Assert.Equal(new ModelActivityStatus(0, true, until.AddMinutes(10), "频率", false), hub.GetStatus());
        hub.ObserveProviderCooldown(until.AddMinutes(20), "后台额度");
        hub.ClearRateLimitNotice();
        Assert.Equal(default(ModelActivityStatus), hub.GetStatus());
        Assert.False(hub.GetSnapshot().IsRateLimited);
    }

    internal sealed class CooldownClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static ModelActivityLease BeginCall(ModelActivityHub hub, TokenAuditProvider provider) =>
        hub.BeginCall(provider, new AiRequest("synthetic", "测试", []), "synthetic", null,
            400, 200, 100, null, false, false, CancellationToken.None, out _);
}

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void ModelMonitor_expiry_reveals_another_provider_without_a_new_hub_event() => host.Run(() =>
    {
        var clock = new ModelActivityProviderCooldownTests.CooldownClock();
        var hub = new ModelActivityHub(clock);
        hub.ObserveProviderCooldown(clock.Now.AddMinutes(10), "额度", true, TokenAuditProvider.CodexCli);
        hub.ObserveProviderCooldown(clock.Now.AddMinutes(1), "频率", false, TokenAuditProvider.QwenApi);
        var monitor = new ModelMonitorView { UtcNowOverride = () => clock.Now };
        using var window = new HwndSource(new HwndSourceParameters("Monitor provider limits", 1500, 900)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        window.RootVisual = monitor;
        try
        {
            Assert.True(PumpMonitorMotionUntil(() => monitor.IsLoaded && monitor.IsVisible));
            monitor.Configure(hub, null, null);
            var header = Assert.IsType<TextBlock>(monitor.FindName("HeaderSummaryText"));
            Assert.Equal("频率受限", header.Text);
            clock.Now = clock.Now.AddMinutes(1);
            monitor.RefreshForTest();
            Assert.Equal("额度受限", header.Text);
            clock.Now = clock.Now.AddMinutes(9);
            monitor.RefreshForTest();
            Assert.Equal("空闲", header.Text);
        }
        finally
        {
            monitor.Detach();
            window.RootVisual = null;
        }
    });
}
