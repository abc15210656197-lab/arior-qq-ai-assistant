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
