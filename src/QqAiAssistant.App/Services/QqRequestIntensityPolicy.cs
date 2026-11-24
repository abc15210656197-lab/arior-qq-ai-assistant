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
    TimeSpan RetryCircuitCooldown)
{
    public string SpacingLabel => $"{ServerRequestSpacing.TotalSeconds:0.#} 秒";

    public string BackoffLabel => $"{Math.Max(1, (int)Math.Round(SourceBackoffDuration.TotalMinutes))} 分钟";

    public string DetailedSummary =>
        $"请求间隔 {SpacingLabel}/次 · 启动每会话 {StartupPagesPerConversation} 页（额外共享池 {StartupExtraPages} 页） · 连续失败歇 {BackoffLabel}";

    public string CompactSummary =>
        $"{Label} · 间隔 {SpacingLabel} · 歇 {BackoffLabel}";
}

public static class QqRequestIntensityPolicy
{
    public const int MinimumLevel = 1;
    public const int DefaultLevel = 3;
    public const int MaximumLevel = 5;

    private static readonly QqRequestIntensityProfile[] Profiles =
    [
        new(1, "极低（最稳）", TimeSpan.FromSeconds(3.0), 2, 20, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)),
        new(2, "偏低（保守）", TimeSpan.FromSeconds(2.2), 2, 30, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(6)),
        new(3, "均衡（默认）", TimeSpan.FromSeconds(1.5), 3, 40, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(3)),
        new(4, "较高（快速）", TimeSpan.FromSeconds(0.8), 5, 80, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2)),
        new(5, "最高（极速）", TimeSpan.FromSeconds(0.4), 8, 140, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1))
    ];

    public static QqRequestIntensityProfile Default => Profiles[DefaultLevel - MinimumLevel];

    public static int ClampLevel(int level) => Math.Clamp(level, MinimumLevel, MaximumLevel);

    public static QqRequestIntensityProfile ForLevel(int level) =>
        Profiles[ClampLevel(level) - MinimumLevel];
}
