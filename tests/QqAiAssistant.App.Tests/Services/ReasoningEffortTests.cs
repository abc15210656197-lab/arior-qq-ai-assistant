using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ReasoningEffortTests
{
    [Theory]
    [InlineData("gpt-6.1-sol")]
    [InlineData("gpt-6-astra")]
    public void VerifiedModelsExcludeUnsupportedOffAndMinimal(string model)
    {
        Assert.Equal(new[] { "low", "medium", "high", "xhigh", "max" }, ReasoningEffortPolicy.GetOptions(false, model).Select(x => x.Value));
        Assert.Throws<ArgumentException>(() => ReasoningEffortPolicy.Resolve(false, model, "none"));
        Assert.Throws<ArgumentException>(() => ReasoningEffortPolicy.Resolve(false, model, "minimal"));
        Assert.Equal("low", ReasoningEffortPolicy.Resolve(false, model, null));
    }

    [Theory]
    [InlineData("gpt-6-sol")]
    [InlineData("gpt-6-luna")]
    [InlineData("gpt-5.6-sol")]
    public void VerifiedOffCapableModelsExposeOff(string model) =>
        Assert.Equal("none", ReasoningEffortPolicy.Resolve(false, model, "none"));

    [Fact]
    public void UnknownModelsDoNotAcquireUnverifiedDepths()
    {
        Assert.Equal("low", Assert.Single(ReasoningEffortPolicy.GetOptions(false, "synthetic-unknown")).Value);
        Assert.Throws<ArgumentException>(() => ReasoningEffortPolicy.Resolve(false, "synthetic-unknown", "high"));
        // Another API service's model gets only the service default, which sends no reasoning field.
        var api = Assert.Single(ReasoningEffortPolicy.GetOptions(true, "synthetic-unknown"));
        Assert.Equal(("none", "默认"), (api.Value, api.Label));
        Assert.Equal("none", ReasoningEffortPolicy.Resolve(true, "synthetic-unknown", null));
        Assert.Throws<ArgumentException>(() => ReasoningEffortPolicy.Resolve(true, "synthetic-unknown", "high"));
        Assert.Empty(ReasoningEffortPolicy.GetOptions(true, "gpt-6.1-sol"));
    }

    [Theory]
    [InlineData(QwenAiDefaults.ModelId, "none")]
    [InlineData(QwenAiDefaults.FlashModelId, "low")]
    public void ApprovedQwenModelsHaveTheVerifiedFourOptionsAndTheirOwnDefaults(string model, string defaultEffort)
    {
        Assert.Equal(new[] { "none", "low", "medium", "xhigh" }, ReasoningEffortPolicy.GetOptions(true, model).Select(option => option.Value));
        Assert.Equal(defaultEffort, ReasoningEffortPolicy.Resolve(true, model, null));
        Assert.Throws<ArgumentException>(() => ReasoningEffortPolicy.Resolve(true, model, "high"));
        Assert.Throws<ArgumentException>(() => ReasoningEffortPolicy.Resolve(true, model, "max"));
    }

    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("high")]
    [InlineData("xhigh")]
    [InlineData("max")]
    public async Task SubscriptionWireCarriesSelectedDepthAndCombinedOutputLimit(string effort)
    {
        var handler = new Handler();
        using var client = new LocalAiClient(() => "synthetic-local-key", handler);
        await client.GetModelsAsync();
        await client.CompleteAsync(Request("gpt-6.1-sol", effort));
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal(effort, body.RootElement.GetProperty("reasoning_effort").GetString());
        Assert.False(body.RootElement.TryGetProperty("max_completion_tokens", out _));
        Assert.False(body.RootElement.TryGetProperty("enable_thinking", out _));
    }

    [Theory]
    [InlineData("low", 4096, false)]
    [InlineData("medium", 16384, false)]
    [InlineData("xhigh", 65536, false)]
    [InlineData("low", 4096, true)]
    [InlineData("medium", 16384, true)]
    [InlineData("xhigh", 65536, true)]
    public async Task QwenStreamingAndOrdinaryWireKeepAnswerRoomAfterThinking(string effort, int thinkingTokens, bool streaming)
    {
        var handler = new Handler();
        using var client = new QwenAiClient(() => "sk-synthetic-reasoning-test-key-not-real", handler);
        var request = Request(QwenAiDefaults.ModelId, effort);
        var result = streaming ? await client.CompleteStreamingAsync(request) : await client.CompleteAsync(request);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var root = body.RootElement;
        Assert.True(root.GetProperty("enable_thinking").GetBoolean());
        Assert.False(root.TryGetProperty("reasoning_effort", out _));
        Assert.Equal(777 + thinkingTokens, root.GetProperty("max_completion_tokens").GetInt32());
        Assert.False(root.GetProperty("preserve_thinking").GetBoolean());
        Assert.Equal(thinkingTokens, root.GetProperty("thinking_budget").GetInt32());
        Assert.False(root.TryGetProperty("max_tokens", out _));
        Assert.DoesNotContain("synthetic hidden reasoning", result.Answer);
    }

    [Fact]
    public async Task QwenOffPreservesLegacyWireAndDefault()
    {
        var handler = new Handler();
        using var client = new QwenAiClient(() => "sk-synthetic-reasoning-test-key-not-real", handler);
        await client.CompleteAsync(Request(QwenAiDefaults.ModelId, null));
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.False(body.RootElement.GetProperty("enable_thinking").GetBoolean());
        Assert.Equal(777, body.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.False(body.RootElement.TryGetProperty("reasoning_effort", out _));
    }

    [Theory]
    [InlineData("low", 4096, false)]
    [InlineData("medium", 16384, false)]
    [InlineData("xhigh", 65536, false)]
    [InlineData("low", 4096, true)]
    [InlineData("medium", 16384, true)]
    [InlineData("xhigh", 65536, true)]
    public async Task FlashUsesVerifiedThinkingDepthWithSeparateAnswerRoom(string effort, int thinkingTokens, bool streaming)
    {
        var handler = new Handler(); using var client = new QwenAiClient(() => "sk-synthetic-reasoning-test-key-not-real", handler);
        var request = Request(QwenAiDefaults.FlashModelId, effort);
        _ = streaming ? await client.CompleteStreamingAsync(request) : await client.CompleteAsync(request);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies)); var root = body.RootElement;
        Assert.Equal(QwenAiDefaults.FlashModelId, root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("enable_thinking").GetBoolean()); Assert.False(root.TryGetProperty("reasoning_effort", out _));
        Assert.Equal(777 + thinkingTokens, root.GetProperty("max_completion_tokens").GetInt32()); Assert.Equal(thinkingTokens, root.GetProperty("thinking_budget").GetInt32());
    }

    [Theory]
    [InlineData("high")]
    [InlineData("max")]
    [InlineData("low\n")]
    [InlineData("ultra")]
    public async Task InvalidQwenDepthCannotReachTransport(string effort)
    {
        var handler = new Handler();
        using var client = new QwenAiClient(() => "sk-synthetic-reasoning-test-key-not-real", handler);
        await Assert.ThrowsAsync<LocalAiException>(() => client.CompleteAsync(Request(QwenAiDefaults.ModelId, effort)));
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public void PreferencesRoundtripIndependentProvidersAndRejectForeignOrMalformedSettings()
    {
        var state = new AiReasoningPreferenceState(new Dictionary<string, string>
        { [AiReasoningPreferences.SelectionKey(false, "gpt-6.1-sol")] = "high", [AiReasoningPreferences.SelectionKey(true, QwenAiDefaults.ModelId)] = "none" });
        var decoded = AiReasoningPreferences.Decode(AiReasoningPreferences.Encode(state));
        Assert.Equal(state.Selections.OrderBy(x => x.Key), decoded.Selections.OrderBy(x => x.Key));
        Assert.Throws<InvalidDataException>(() => AiReasoningPreferences.Decode(Encoding.UTF8.GetBytes("{\"schema\":\"qq-ai-reasoning/v1\",\"selections\":{},\"autoReceive\":false}")));
        Assert.Throws<InvalidDataException>(() => AiReasoningPreferences.Encode(new(new Dictionary<string, string> { ["other|gpt-6.1-sol"] = "high" })));
        Assert.Throws<InvalidDataException>(() => AiReasoningPreferences.Encode(new(new Dictionary<string, string> { ["codex|gpt-6.1-sol"] = "high\n" })));
    }

    private static AiRequest Request(string model, string? effort) => new(model, "总结合成材料", [new("fixture:1", "合成原文")])
    { ReasoningEffort = effort, MaximumOutputTokens = 777 };

    private sealed class Handler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get) return Json("{\"data\":[{\"id\":\"gpt-6.1-sol\"}]}");
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            using var parsed = JsonDocument.Parse(body);
            if (!parsed.RootElement.GetProperty("stream").GetBoolean())
                return Json("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"合成答案\",\"reasoning_content\":\"synthetic hidden reasoning\"}}]}");
            return new(HttpStatusCode.OK) { Content = new StringContent(
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"synthetic hidden reasoning\"},\"finish_reason\":null}]}\n\n" +
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"合成答案\"},\"finish_reason\":null}]}\n\n" +
                "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
        private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    }
}
