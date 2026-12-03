using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>What one harness request may carry and what the model is told about tools; no engine or provider.</summary>
public sealed class HarnessInputLimitTests
{
    [Fact]
    public void TheLimitMirrorsTheGatewayAndLeavesRoomForToolRoundsAndImages()
    {
        var options = new HarnessQuestionOptions(Guid.NewGuid(), QwenAiDefaults.ModelId, "xhigh");

        // 1,000,000 window - (65,536 answer + 65,536 thinking), as the gateway checks it.
        Assert.Equal(868_928, HarnessLocalAiClient.InputUtf8ByteLimit("qwen", options, default));
        // With media tools: 15 re-sent tool rounds of 10 KiB and four images of 32,768 tokens.
        Assert.Equal(868_928 - 15 * 10 * 1024 - 4 * 32_768,
            HarnessLocalAiClient.InputUtf8ByteLimit("qwen", options, new(true, true, true)));
        // GPT through the subscription proxy: the answer allowance only.
        Assert.Equal(HarnessModelContextPolicy.Window("codex", "gpt-6-luna") - AiQuestionBudgetSettings.DefaultMaximumOutputTokens,
            HarnessLocalAiClient.InputUtf8ByteLimit("codex",
            options with { ModelId = "gpt-6-luna", ReasoningEffort = "low" }, default));
    }

    [Fact]
    public void ASmallWindowSetsAsideAtMostAThirdForToolsSoTheLimitStaysUsable()
    {
        // A model outside the 1M list is held to 131,072; the full tool reserve (153,600) would not fit.
        var limit = HarnessLocalAiClient.InputUtf8ByteLimit("codex",
            new HarnessQuestionOptions(Guid.NewGuid(), "gpt-5.6", "low"), new(false, true, false));

        Assert.Equal(131_072 - 8192 - 131_072 / 3, limit);
        // Still room for the engine prompt, the gateway framing and tens of KiB of material.
        Assert.True(limit > HarnessLocalAiClient.EngineOverheadBytes + HarnessProviderRequestPolicy.InputFramingReserve + 32 * 1024);
    }

    [Fact]
    public void TheModelIsToldTheToolCallLimitOnlyWhenToolsAreOffered()
    {
        var withFiles = HarnessLocalAiClient.Instructions(AiEvidenceKind.Original, new(false, true, false));
        var withoutTools = HarnessLocalAiClient.Instructions(AiEvidenceKind.Original, default);

        Assert.Contains($"工具调用总共不超过约{HarnessRuntimeHost.MaximumAgentSteps - 2}次", withFiles, StringComparison.Ordinal);
        Assert.Contains("不要改写成工作进度汇报", withFiles, StringComparison.Ordinal);
        Assert.DoesNotContain("工具调用总共不超过", withoutTools, StringComparison.Ordinal);
    }
}
