using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Services;

public sealed class QqRequestIntensityTests
{
    [Fact]
    public void DefaultProfileUsesThreeMinuteBackoffAndMonotonicIntensityLevels()
    {
        var balanced = QqRequestIntensityPolicy.Default;
        Assert.Equal(3, balanced.Level);
        Assert.Equal(TimeSpan.FromSeconds(1.5), balanced.ServerRequestSpacing);
        Assert.Equal(TimeSpan.FromMinutes(3), balanced.SourceBackoffDuration);
        Assert.Equal(TimeSpan.FromMinutes(3), balanced.RetryCircuitCooldown);
        Assert.Equal(TimeSpan.FromMinutes(3), LiveDesktopSession.SourceBackoffDuration);

        // Increasing intensity strictly speeds up requests and expands startup page budgets.
        for (var level = QqRequestIntensityPolicy.MinimumLevel; level < QqRequestIntensityPolicy.MaximumLevel; level++)
        {
            var lower = QqRequestIntensityPolicy.ForLevel(level);
            var higher = QqRequestIntensityPolicy.ForLevel(level + 1);
            Assert.True(higher.ServerRequestSpacing < lower.ServerRequestSpacing);
            Assert.True(higher.StartupPagesPerConversation >= lower.StartupPagesPerConversation);
            Assert.True(higher.StartupExtraPages > lower.StartupExtraPages);
            Assert.True(higher.SourceBackoffDuration < lower.SourceBackoffDuration);
            Assert.True(higher.RetryCircuitCooldown < lower.RetryCircuitCooldown);
        }

        Assert.Equal(1, QqRequestIntensityPolicy.ForLevel(-5).Level);
        Assert.Equal(6, QqRequestIntensityPolicy.ForLevel(99).Level);

        // Level 6 is unlimited full-speed: 0s spacing, unlimited startup pages, 15s backoff/cooldown, with risk warning.
        var fullSpeed = QqRequestIntensityPolicy.ForLevel(6);
        Assert.Equal(TimeSpan.Zero, fullSpeed.ServerRequestSpacing);
        Assert.True(fullSpeed.UnlimitedStartupPages);
        Assert.Equal(TimeSpan.FromSeconds(15), fullSpeed.SourceBackoffDuration);
        Assert.Equal(TimeSpan.FromSeconds(15), fullSpeed.RetryCircuitCooldown);
        Assert.NotEmpty(fullSpeed.RiskWarning);
        Assert.Equal(string.Empty, QqRequestIntensityPolicy.ForLevel(5).RiskWarning);
        var unlimitedBudget = fullSpeed.CreateStartupPageBudget();
        for (var i = 0; i < 50; i++) Assert.True(unlimitedBudget.TryTake("group-any"));
    }

    [Fact]
    public void ViewModelSliderClampsPersistsAppliesLiveAndUpdatesSummaries()
    {
        var now = DateTimeOffset.Parse("2026-11-24T12:00:00Z");
        var timeRange = new TimeRangeViewModel(now.AddDays(-30), now.AddDays(1), now.AddDays(-7), now, allowSampleFallback: false);
        using var vm = new MainWindowViewModel(new LocalMessageQueryService(new EmptyStore()), [], timeRange);
        var saved = new List<int>();
        var applied = new List<int>();

        vm.ConfigureQqRequestIntensity(3, saved.Add, applied.Add);
        Assert.Equal(3, vm.QqRequestIntensityLevel);
        Assert.Equal([3], applied);
        Assert.Empty(saved);
        Assert.Contains("3 分钟", vm.QqRequestIntensitySummary);
        Assert.Equal(string.Empty, vm.QqRequestIntensityRiskWarning);

        vm.QqRequestIntensityLevel = 6;
        Assert.Equal(6, vm.QqRequestIntensityLevel);
        Assert.Equal([6], saved);
        Assert.Equal([3, 6], applied);
        Assert.Contains("0 秒", vm.QqRequestIntensitySummary);
        Assert.Contains("启动不限页数", vm.QqRequestIntensitySummary);
        Assert.Contains("15 秒", vm.QqRequestIntensityCompactSummary);
        Assert.NotEmpty(vm.QqRequestIntensityRiskWarning);
        Assert.Equal(string.Empty, vm.QqRequestIntensityStatus);

        // Out-of-range assignment clamps cleanly.
        vm.QqRequestIntensityLevel = 0;
        Assert.Equal(1, vm.QqRequestIntensityLevel);
        Assert.Equal([6, 1], saved);
        Assert.Contains("3 秒", vm.QqRequestIntensitySummary);
        Assert.Contains("5 分钟", vm.QqRequestIntensitySummary);
        Assert.Equal(string.Empty, vm.QqRequestIntensityRiskWarning);
    }

    [Fact]
    public void ViewModelKeepsLiveUpdateAndSurfacesWarningWhenSaveFails()
    {
        var now = DateTimeOffset.Parse("2026-11-24T12:00:00Z");
        var timeRange = new TimeRangeViewModel(now.AddDays(-30), now.AddDays(1), now.AddDays(-7), now, allowSampleFallback: false);
        using var vm = new MainWindowViewModel(new LocalMessageQueryService(new EmptyStore()), [], timeRange);
        var applied = new List<int>();

        vm.ConfigureQqRequestIntensity(3, _ => throw new System.IO.IOException("disk read-only"), applied.Add);
        vm.QqRequestIntensityLevel = 4;

        Assert.Equal(4, vm.QqRequestIntensityLevel);
        Assert.Equal([3, 4], applied);
        Assert.Contains("已立即生效", vm.QqRequestIntensityStatus);
    }

    private sealed class EmptyStore : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => [];
    }
}
