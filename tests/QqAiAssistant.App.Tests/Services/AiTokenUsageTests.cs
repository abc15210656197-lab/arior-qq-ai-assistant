using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AiTokenUsageTests
{
    [Fact]
    public void ReadsOnlyActualProviderCounts()
    {
        using var json = JsonDocument.Parse("""{"usage":{"prompt_tokens":120,"completion_tokens":35,"total_tokens":155}}""");
        Assert.Equal(new AiTokenUsage(120, 35, 155), AiTokenUsage.ReadOptional(json.RootElement));
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"usage\":null}", false)]
    [InlineData("{\"usage\":null,\"usage\":null}", true)]
    [InlineData("{\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":2}}", true)]
    [InlineData("{\"usage\":{\"prompt_tokens\":-1,\"completion_tokens\":2,\"total_tokens\":1}}", true)]
    [InlineData("{\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":2,\"total_tokens\":4}}", true)]
    [InlineData("{\"usage\":{\"prompt_tokens\":1,\"prompt_tokens\":1,\"completion_tokens\":2,\"total_tokens\":3}}", true)]
    [InlineData("{\"usage\":{\"prompt_tokens\":\"1\",\"completion_tokens\":2,\"total_tokens\":3}}", true)]
    public void MissingAndMalformedUsageRemainDistinct(string value, bool malformed)
    {
        using var json = JsonDocument.Parse(value);
        Assert.Null(AiTokenUsage.ReadOptional(json.RootElement, out var invalid));
        Assert.Equal(malformed, invalid);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(80)]
    [InlineData(120)]
    public void CacheHitTokensAreAReportedSubsetOfInputNotAnExtraCharge(long cached)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            usage = new { prompt_tokens = 120, completion_tokens = 35, total_tokens = 155,
                prompt_tokens_details = new { cached_tokens = cached } }
        }));
        var usage = Assert.IsType<AiTokenUsage>(AiTokenUsage.ReadOptional(json.RootElement));
        Assert.Equal(120, usage.InputTokens);
        Assert.Equal(155, usage.TotalTokens);
        Assert.Equal(cached, usage.CachedInputTokens);
        Assert.Equal(1, usage.CachedInputReportedRequests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"prompt_tokens_details\":null}")]
    [InlineData("{\"prompt_tokens_details\":{}}")]
    [InlineData("{\"prompt_tokens_details\":{\"cached_tokens\":-1}}")]
    [InlineData("{\"prompt_tokens_details\":{\"cached_tokens\":121}}")]
    [InlineData("{\"prompt_tokens_details\":{\"cached_tokens\":\"80\"}}")]
    [InlineData("{\"prompt_tokens_details\":{\"cached_tokens\":80,\"cached_tokens\":80}}")]
    [InlineData("{\"prompt_tokens_details\":{},\"prompt_tokens_details\":{\"cached_tokens\":80}}")]
    public void UnreportedOrInvalidCacheDetailsStayUnknownWithoutDiscardingValidTotals(string extra)
    {
        using var extension = JsonDocument.Parse(extra);
        var fields = string.Join(",", extension.RootElement.EnumerateObject().Select(property => property.ToString()));
        using var json = JsonDocument.Parse("{\"usage\":{\"prompt_tokens\":120,\"completion_tokens\":35,\"total_tokens\":155" +
            (fields.Length == 0 ? "" : "," + fields) + "}}");
        var usage = Assert.IsType<AiTokenUsage>(AiTokenUsage.ReadOptional(json.RootElement));
        Assert.Equal(155, usage.TotalTokens);
        Assert.Null(usage.CachedInputTokens);
        Assert.Equal(0, usage.CachedInputReportedRequests);
    }

    [Fact]
    public void CachedUsageAggregatesOnlyReportedSubtotalsAndRetainsCoverage()
    {
        var accumulator = new AiTokenUsageAccumulator();
        accumulator.Add(new(100, 10, 110) { CachedInputTokens = 80, CachedInputReportedRequests = 1 });
        accumulator.Add(new(60, 5, 65));
        accumulator.Add(null);
        accumulator.Add(new(40, 5, 45) { CachedInputTokens = 0, CachedInputReportedRequests = 1 });
        var usage = Assert.IsType<AiTokenUsage>(accumulator.Usage);
        Assert.Equal(200, usage.InputTokens);
        Assert.Equal(220, usage.TotalTokens);
        Assert.Equal(80, usage.CachedInputTokens);
        Assert.Equal(2, usage.CachedInputReportedRequests);
        Assert.Equal(3, accumulator.ReportedRequests);
        var missing = new AiTokenUsageAccumulator();
        missing.Add(new(10, 0, 10));
        Assert.Null(missing.Usage!.CachedInputTokens);
        Assert.Equal(0, missing.Usage.CachedInputReportedRequests);
    }

    [Fact]
    public void LegacySerializedUsageWithoutCacheFieldsRemainsReadableAndUnknown()
    {
        var usage = JsonSerializer.Deserialize<AiTokenUsage>(
            "{\"inputTokens\":120,\"outputTokens\":35,\"totalTokens\":155}",
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.Equal(new AiTokenUsage(120, 35, 155), usage);
        Assert.Null(usage!.CachedInputTokens);
        Assert.Equal(0, usage.CachedInputReportedRequests);
    }

    [Fact]
    public void AccumulatesReportedRequestsAndKeepsUnknownPartial()
    {
        var usage = new AiTokenUsageAccumulator();
        Assert.Null(usage.Usage);
        usage.Add(new(10, 3, 13));
        usage.Add(null);
        usage.Add(new(20, 4, 24));
        Assert.Equal(new AiTokenUsage(30, 7, 37), usage.Usage);
        Assert.Equal(2, usage.ReportedRequests);
        var turn = new ChatTurnViewModel("question", "answer", "", "", "model")
        {
            CompletedAtUtc = DateTimeOffset.Parse("2026-10-21T01:02:03Z"), Elapsed = TimeSpan.FromSeconds(4),
            TokenUsage = usage.Usage, ModelRequests = 3, UsageReportedRequests = 2
        };
        Assert.Contains("09:02:03", turn.CompletionSummary);
        Assert.Contains("2/3", turn.CompletionSummary);
        Assert.Contains("37 token", turn.CompletionSummary);
        Assert.Contains("3 次请求累计", turn.CompletionSummary);
    }
}
