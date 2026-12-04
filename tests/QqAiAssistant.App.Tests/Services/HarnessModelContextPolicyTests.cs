using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HarnessModelContextPolicyTests
{
    [Theory]
    [InlineData("qwen", "qwen3.8-max")]
    [InlineData("qwen", "qwen3.8-flash")]
    [InlineData("codex", "gpt-6.1-sol")]
    [InlineData("codex", "gpt-6.1-terra")]
    [InlineData("codex", "gpt-6-astra")]
    [InlineData("codex", "gpt-6-sol")]
    [InlineData("codex", "gpt-6-luna")]
    public void EngineConfigUsesTheSelectedModelsWindowIndependentlyOfTheQuestionBudget(string provider, string model)
    {
        var config = new HarnessRuntimeConfiguration(provider, model, "low", 8192,
            new Uri("http://127.0.0.1:19090/v1"), new string('x', 32),
            new Uri("http://127.0.0.1:19091/materials"), new string('y', 32), false, new string('A', 64));
        using var json = JsonDocument.Parse(HarnessRuntimeHost.BuildConfiguration(config));
        Assert.Equal(HarnessModelContextPolicy.Window(provider, model), json.RootElement.GetProperty("provider").GetProperty(provider)
            .GetProperty("models").GetProperty(model).GetProperty("limit").GetProperty("context").GetInt32());
        Assert.Equal(0, new HarnessQuestionOptions(Guid.NewGuid(), model).TokenLimit);
        Assert.Equal(5_000_000, new AiQuestionBudgetSettings().TokenLimit);
    }

    [Fact]
    public void UnknownModelsAreNotAdvertisedAsVerifiedMillionTokenModels()
    {
        Assert.Equal(131_072, HarnessModelContextPolicy.Window("codex", "unknown-model"));
        Assert.Equal(131_072, HarnessModelContextPolicy.Window("codex", "qwen3.8-max"));
        Assert.Equal(131_072, HarnessModelContextPolicy.Window("qwen", "qwen3.8-flash-latest"));
        Assert.False(new FullReadPreparationPreview(10, 1, 1, 1_200_000, 8192, false, 0, 8192).MayExceedBudget);
    }
}
