using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AiQuestionBudgetPreferencesTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(5_000)]
    [InlineData(1_000_000)]
    [InlineData(10_000_000)]
    public void BudgetPreferenceCodecPreservesTheAllowedLimit(long limit)
    {
        var encoded = AiQuestionBudgetPreferences.EncodeTokenLimit(limit);
        Assert.Equal(limit, AiQuestionBudgetPreferences.ParseTokenLimit(encoded));
        using var document = JsonDocument.Parse(encoded);
        Assert.Equal(2, document.RootElement.EnumerateObject().Count());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"schema\":\"qq-ai-client-preferences/v1\",\"tokenLimit\":1000000}")]
    [InlineData("{\"schema\":\"qq-ai-question-budget/v1\",\"tokenLimit\":0}")]
    [InlineData("{\"schema\":\"qq-ai-question-budget/v1\",\"tokenLimit\":4999}")]
    [InlineData("{\"schema\":\"qq-ai-question-budget/v1\",\"tokenLimit\":10000001}")]
    [InlineData("{\"schema\":\"qq-ai-question-budget/v1\",\"tokenLimit\":1000000.5}")]
    [InlineData("{\"schema\":\"qq-ai-question-budget/v1\",\"tokenLimit\":\"1000000\"}")]
    [InlineData("{\"schema\":\"qq-ai-question-budget/v1\",\"tokenLimit\":1000000,\"autoReceive\":false}")]
    [InlineData("{\"schema\":\"qq-ai-question-budget/v1\",\"tokenLimit\":1000000,\"tokenLimit\":5000}")]
    [InlineData("{\"schema\":\"qq-ai-question-budget/v1\",\"unknown\":1000000}")]
    public void InvalidOrForeignPreferencesCannotDisableOrWidenProtection(string json) =>
        Assert.Throws<InvalidDataException>(() => AiQuestionBudgetPreferences.ParseTokenLimit(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void EmptyOversizedAndMalformedPreferencesAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => AiQuestionBudgetPreferences.ParseTokenLimit(Array.Empty<byte>()));
        Assert.Throws<InvalidDataException>(() => AiQuestionBudgetPreferences.ParseTokenLimit(new byte[513]));
        Assert.ThrowsAny<JsonException>(() => AiQuestionBudgetPreferences.ParseTokenLimit(Encoding.UTF8.GetBytes("{")));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4_999)]
    [InlineData(10_000_001)]
    public void InvalidLimitsCannotBeEncodedAsSavedPreferences(long limit) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => AiQuestionBudgetPreferences.EncodeTokenLimit(limit));

    [Fact]
    public void OldContextPreferenceUsesDefaultSafetyLimit()
    {
        var legacy = Encoding.UTF8.GetBytes("{\"schema\":\"qq-ai-question-budget/v1\",\"tokenLimit\":1000000}");
        Assert.Equal(5_000_000, new AiQuestionBudgetPreferences().TokenLimit);
        Assert.Equal(5_000_000, AiQuestionBudgetPreferences.ParseTokenLimit(legacy));
    }
}
