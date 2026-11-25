namespace QqAiAssistant.App.Services;

/// <summary>
/// Controls how aggressively the desktop session queries QQ servers during history backfill and startup sync:
/// per-request pacing, startup page budgets, consecutive-failure global backoff, and per-conversation retry cooldown.
/// </summary>
public sealed record QqRequestIntensityProfile(
    int Level,
    string Label,
    TimeSpan ServerRequestSpacing,
    int StartupPagesPerConversation,
    int StartupExtraPages,
    TimeSpan SourceBackoffDuration,
    TimeSpan RetryCircuitCooldown,
    bool UnlimitedStartupPages = false,
    string RiskWarning = "")
{
    public string SpacingLabel => ServerRequestSpacing <= TimeSpan.Zero
        ? "无间隔"
        : $"{ServerRequestSpacing.TotalSeconds:0.#} 秒";

    public string BackoffLabel => SourceBackoffDuration.TotalSeconds < 60
        ? $"{Math.Max(1, (int)Math.Round(SourceBackoffDuration.TotalSeconds))} 秒"
        : $"{Math.Max(1, (int)Math.Round(SourceBackoffDuration.TotalMinutes))} 分钟";

    public string StartupBudgetLabel => UnlimitedStartupPages
        ? "启动不限页数"
        : $"启动每会话 {StartupPagesPerConversation} 页（额外共享池 {StartupExtraPages} 页）";

    public string DetailedSummary =>
        $"请求间隔 {(ServerRequestSpacing <= TimeSpan.Zero ? "0 秒（无额外等待）" : $"{SpacingLabel}/次")} · {StartupBudgetLabel} · 连续失败歇 {BackoffLabel}";

    public string CompactSummary => UnlimitedStartupPages
        ? $"{Label} · 无间隔 · 不限页 · 歇 {BackoffLabel}"
        : $"{Label} · 间隔 {SpacingLabel} · 歇 {BackoffLabel}";

    internal HistoryPageBudget CreateStartupPageBudget() => UnlimitedStartupPages
        ? HistoryPageBudget.WithoutPageLimit()
        : new HistoryPageBudget(StartupExtraPages, StartupPagesPerConversation);
}

public static class QqRequestIntensityPolicy
{
    public const int MinimumLevel = 1;
    public const int DefaultLevel = 3;
    public const int MaximumLevel = 6;

    private static readonly QqRequestIntensityProfile[] Profiles =
    [
        new(1, "极低（最稳）", TimeSpan.FromSeconds(3.0), 2, 20, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)),
        new(2, "偏低（保守）", TimeSpan.FromSeconds(2.2), 2, 30, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(6)),
        new(3, "均衡（默认）", TimeSpan.FromSeconds(1.5), 3, 40, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(3)),
        new(4, "较高（快速）", TimeSpan.FromSeconds(0.8), 5, 80, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2)),
        new(5, "最高（极速）", TimeSpan.FromSeconds(0.4), 8, 140, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)),
        new(6, "无限制（全速）", TimeSpan.Zero, int.MaxValue, int.MaxValue, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15),
            UnlimitedStartupPages: true,
            RiskWarning: "全速档无间隔连续翻页且启动不限页数，可能增加 QQ 服务端临时限流风险；如频繁超时可随时调低。")
    ];

    public static QqRequestIntensityProfile Default => Profiles[DefaultLevel - MinimumLevel];

    public static int ClampLevel(int level) => Math.Clamp(level, MinimumLevel, MaximumLevel);

    public static QqRequestIntensityProfile ForLevel(int level) =>
        Profiles[ClampLevel(level) - MinimumLevel];
}
