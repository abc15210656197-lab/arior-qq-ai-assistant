using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class CodexCliModelCatalogTests
{
    [Fact]
    public void CacheUsesEffectiveDefaultWindowAndDoesNotEnableTheAdvertisedMaximum()
    {
        var cache = Encoding.UTF8.GetBytes("""
            {"models":[
                {"slug":"gpt-6.1-terra","context_window":500000,"max_context_window":872000,"effective_context_window_percent":95},
                {"slug":"small-future","context_window":64000,"max_context_window":872000,"effective_context_window_percent":90},
                {"slug":"unknown-future","max_context_window":872000}
            ]}
            """);

        var entries = CodexCliModelCatalog.ParseModelsCacheJson(cache, out _);

        Assert.Equal(475_000, entries[0].ContextWindow);
        Assert.Equal(57_600, entries[1].ContextWindow);
        Assert.Equal(131_072, entries[2].ContextWindow);
        Assert.False(entries[2].HasReportedContextWindow);
    }

    [Fact]
    public void RpcCanReportASmallerWindowForAKnownModel()
    {
        using var rpc = JsonDocument.Parse("""
            {"data":[{"id":"gpt-6.1-terra","contextWindow":272000,"maxContextWindow":872000,"effectiveContextWindowPercent":95}]}
            """);

        var entry = Assert.Single(CodexCliModelCatalog.ParseAppServerModelListResult(rpc.RootElement));

        Assert.Equal(258_400, entry.ContextWindow);
        Assert.True(entry.HasReportedContextWindow);
    }

    [Fact]
    public void FullReadRequestsApplyTheAdvertisedLargeWindowInBothCodexTransports()
    {
        using var response = JsonDocument.Parse("""
            {"data":[{"id":"gpt-6.1-terra","contextWindow":500000,"maxContextWindow":872000,"effectiveContextWindowPercent":95}]}
            """);
        var model = Assert.Single(CodexCliModelCatalog.ParseAppServerModelListResult(response.RootElement));

        var ordinary = RequestTokenEstimator.ContextForModel(model, fullRead: false);
        Assert.Equal(new CodexRequestContext(475_000), ordinary);
        var fullRead = RequestTokenEstimator.ContextForModel(model, fullRead: true);
        Assert.Equal(new CodexRequestContext(828_400, 872_000), fullRead);
        Assert.Equal(600_000, RequestTokenEstimator.PlanningInputTokenBudgetForWindow(fullRead.EffectiveWindow));
        Assert.Equal(700_400, RequestTokenEstimator.HardInputTokenLimitForWindow(fullRead.EffectiveWindow));

        var threadStart = CodexCliAppServerPool.BuildThreadStartParameters("work", model.Id, detailedAnswer: true,
            fullRead.ConfiguredWindow);
        var config = Assert.IsType<Dictionary<string, object>>(threadStart["config"]);
        Assert.Equal(872_000, Assert.IsType<int>(config["model_context_window"]));
        Assert.Equal("high", config["model_verbosity"]);
        var exec = CodexCliAiClient.BuildTurnArguments("low", model.Id, configuredContextWindow: fullRead.ConfiguredWindow);
        var setting = Array.IndexOf(exec, "model_context_window=872000");
        Assert.True(setting > 0);
        Assert.Equal("-c", exec[setting - 1]);

        Assert.False(CodexCliAppServerPool.BuildThreadStartParameters("work", model.Id,
            detailedAnswer: false, ordinary.ConfiguredWindow).ContainsKey("config"));
        Assert.DoesNotContain(CodexCliAiClient.BuildTurnArguments("low", model.Id),
            argument => argument.StartsWith("model_context_window=", StringComparison.Ordinal));
    }

    [Fact]
    public void FullReadUsesTheSmallWindowWhenRecentRuntimeMetadataDisagreesWithDisk()
    {
        using var rpc = JsonDocument.Parse("""
            {"data":[{"id":"gpt-6.1-terra","contextWindow":64000,"effectiveContextWindowPercent":90}]}
            """);
        var live = Assert.Single(CodexCliModelCatalog.ParseAppServerModelListResult(rpc.RootElement));
        var disk = live with { ContextWindow = 475_000, MaximumContextWindow = 872_000, EffectiveContextWindowPercent = 95 };
        var merged = CodexCliModelCatalog.ApplyDiskWindowMetadata(live, disk);

        Assert.Equal(new CodexRequestContext(57_600), RequestTokenEstimator.ContextForModel(merged, fullRead: true));
        Assert.Equal(new CodexRequestContext(57_600), RequestTokenEstimator.ContextForModel(
            live with { MaximumContextWindow = 64_000 }, fullRead: true));
        Assert.Equal(new CodexRequestContext(131_072), RequestTokenEstimator.ContextForModel(
            new CodexCatalogModelInfo("unknown-small", "Unknown", "low", ["low"], 131_072,
                MaximumContextWindow: 872_000), fullRead: true));
    }

    [Theory]
    [InlineData(64_000, 36_000, 56_000)]
    [InlineData(131_072, 85_000, 114_688)]
    [InlineData(475_000, 327_000, 347_000)]
    [InlineData(828_400, 600_000, 700_400)]
    [InlineData(1_000_000, 600_000, 872_000)]
    public void PlanningTargetsSixHundredThousandOnlyWithinActualRoomForInput(
        int window, int planning, int hardLimit)
    {
        Assert.Equal(planning, RequestTokenEstimator.PlanningInputTokenBudgetForWindow(window));
        Assert.Equal(hardLimit, RequestTokenEstimator.HardInputTokenLimitForWindow(window));
    }
}
