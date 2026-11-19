using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HarnessProviderRequestPolicyTests
{
    [Theory]
    [InlineData(null, true, 4096)]
    [InlineData("none", false, 0)]
    [InlineData("low", true, 4096)]
    [InlineData("medium", true, 16384)]
    [InlineData("xhigh", true, 65536)]
    public void FlashCapturesVerifiedThinkingSwitchAndSeparateAnswerAllowance(string? effort, bool thinking, int thinkingTokens)
    {
        var binding = Binding(effort, model: QwenAiDefaults.FlashModelId);
        var request = Capture(binding, HarnessProviderRequestKind.ChatCompletions,
            """{"model":"qwen3.8-max","max_tokens":999999,"max_completion_tokens":999999,"max_output_tokens":999999,"enable_thinking":true,"reasoning_effort":"max","thinking_budget":999999,"messages":[{"role":"user","content":"合成 Flash 输入"}]}""");
        using var json = JsonDocument.Parse(request.Json); var root = json.RootElement;
        Assert.Equal(QwenAiDefaults.FlashModelId, root.GetProperty("model").GetString());
        Assert.Equal(thinking, root.GetProperty("enable_thinking").GetBoolean());
        Assert.Equal(128 + thinkingTokens, root.GetProperty("max_completion_tokens").GetInt32());
        Assert.Equal(128 + thinkingTokens, request.MaximumOutputTokens);
        Assert.False(root.TryGetProperty("max_tokens", out _)); Assert.False(root.TryGetProperty("max_output_tokens", out _));
        if (thinking) Assert.Equal(thinkingTokens, root.GetProperty("thinking_budget").GetInt32());
        else Assert.False(root.TryGetProperty("thinking_budget", out _));
        Assert.False(root.TryGetProperty("reasoning_effort", out _));
        Assert.False(root.GetProperty("preserve_thinking").GetBoolean());
        Assert.True(root.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.Equal("合成 Flash 输入", root.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("high")]
    [InlineData("max")]
    public void FlashCannotAcquireAnUnapprovedDepthThroughTheProviderWirePolicy(string effort)
    {
        var failure = Assert.Throws<HarnessProviderRequestException>(() => Capture(Binding(effort, model: QwenAiDefaults.FlashModelId),
            HarnessProviderRequestKind.ChatCompletions, """{"messages":[{"role":"user","content":"合成输入"}]}"""));
        Assert.Equal("harness_invalid_request", failure.Code); Assert.Null(failure.InnerException);
    }

    [Fact]
    public void MaxKeepsItsExistingThinkingOffWireBehavior()
    {
        var request = Capture(Binding("none"), HarnessProviderRequestKind.ChatCompletions,
            """{"messages":[{"role":"user","content":"合成 Max 输入"}]}""");
        using var json = JsonDocument.Parse(request.Json); var root = json.RootElement;
        Assert.Equal(QwenAiDefaults.ModelId, root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("enable_thinking").GetBoolean()); Assert.False(root.TryGetProperty("reasoning_effort", out _));
        Assert.Equal(128, root.GetProperty("max_completion_tokens").GetInt32());
    }
    [Fact]
    public void ChatCapturesModelReasoningFullOutputCapAndMandatoryUsageWithoutChangingSourceText()
    {
        var binding = Binding("low");
        var raw = """{"model":"unapproved","max_tokens":9999999,"max_completion_tokens":9999999,"max_output_tokens":9999999,"store":true,"stream":false,"stream_options":{"include_usage":false},"reasoning_effort":"max","thinking_budget":999999,"enable_thinking":false,"messages":[{"role":"user","content":"完整原文😀"}]}""";
        var request = Capture(binding, HarnessProviderRequestKind.ChatCompletions, raw);
        using var json = JsonDocument.Parse(request.Json);
        var root = json.RootElement;
        Assert.Equal("qwen3.8-max", root.GetProperty("model").GetString());
        Assert.Equal(4224, root.GetProperty("max_completion_tokens").GetInt32());
        Assert.False(root.TryGetProperty("max_tokens", out _));
        Assert.False(root.TryGetProperty("max_output_tokens", out _));
        Assert.Equal(4096, root.GetProperty("thinking_budget").GetInt32());
        Assert.True(root.GetProperty("enable_thinking").GetBoolean());
        Assert.False(root.TryGetProperty("reasoning_effort", out _));
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.True(root.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.Equal("完整原文😀", root.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal(Encoding.UTF8.GetByteCount(request.Json) + 8192, request.InputReservationTokens);
        Assert.DoesNotContain("完整原文", request.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ResponsesCapturesItsNativeOutputAndReasoningFieldsAndPreventsSilentServerTruncation()
    {
        var request = Capture(Binding("medium"), HarnessProviderRequestKind.Responses,
            """{"model":"ignored","input":[{"role":"user","content":[{"type":"input_text","text":"合成问题"}]}],"max_output_tokens":999999,"reasoning":{"effort":"max"},"truncation":"auto","store":true,"background":false,"include":["reasoning.encrypted_content"]}""");
        using var json = JsonDocument.Parse(request.Json);
        var root = json.RootElement;
        // No cap is sent, so the budget must not treat a longer reported output as unknown usage.
        Assert.False(root.TryGetProperty("max_output_tokens", out _));
        Assert.True(request.OutputUncapped);
        Assert.Equal("medium", root.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.Equal("disabled", root.GetProperty("truncation").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.False(root.GetProperty("background").GetBoolean());
        Assert.False(root.TryGetProperty("max_completion_tokens", out _));
    }

    [Theory]
    [InlineData(HarnessProviderRequestKind.ChatCompletions)]
    [InlineData(HarnessProviderRequestKind.Responses)]
    public void AllHistoricalTextToolSchemasAndToolResultsAreIncludedInTheInputUpperBound(HarnessProviderRequestKind kind)
    {
        var body = kind == HarnessProviderRequestKind.ChatCompletions ? ChatWithTool() : ResponsesWithTool();
        var small = Capture(Binding(), kind, body.ToJsonString());
        if (kind == HarnessProviderRequestKind.ChatCompletions)
            body["messages"]![0]!["content"] = new string('界', 1000);
        else body["instructions"] = new string('界', 1000);
        var larger = Capture(Binding(), kind, body.ToJsonString());
        Assert.True(larger.InputReservationTokens >= small.InputReservationTokens + 2900);
        Assert.Contains("synthetic tool output", larger.Json, StringComparison.Ordinal);
        Assert.Contains("source description", larger.Json, StringComparison.Ordinal);
        Assert.Equal(larger.Utf8ByteCount + 8192, larger.InputReservationTokens);
    }

    [Theory]
    [InlineData("{\"messages\":[],\"n\":2}")]
    [InlineData("{\"messages\":[],\"n\":0}")]
    [InlineData("{\"messages\":[],\"background\":true}")]
    [InlineData("{\"messages\":[],\"service_tier\":\"priority\"}")]
    [InlineData("{\"messages\":[],\"best_of\":2}")]
    [InlineData("{\"messages\":[],\"web_search_options\":{}}")]
    [InlineData("{\"messages\":[],\"previous_response_id\":\"hidden-history\"}")]
    [InlineData("{\"messages\":[],\"functions\":[]}")]
    public void UnboundedBillingAndHiddenStateOptionsFailClosed(string raw) =>
        Assert.Throws<HarnessProviderRequestException>(() => Capture(Binding(), HarnessProviderRequestKind.ChatCompletions, raw));

    [Theory]
    [InlineData(HarnessProviderRequestKind.ChatCompletions)]
    [InlineData(HarnessProviderRequestKind.Responses)]
    public void OnlyApprovedFunctionToolsCanBeDeclaredOrSelected(HarnessProviderRequestKind kind)
    {
        var body = kind == HarnessProviderRequestKind.ChatCompletions ? ChatWithTool() : ResponsesWithTool();
        Assert.NotNull(Capture(Binding(), kind, body.ToJsonString()));
        body["tools"]![0]!["type"] = "web_search";
        Assert.Equal("harness_tool_not_authorized", Assert.Throws<HarnessProviderRequestException>(() =>
            Capture(Binding(), kind, body.ToJsonString())).Code);
        body = kind == HarnessProviderRequestKind.ChatCompletions ? ChatWithTool() : ResponsesWithTool();
        var function = kind == HarnessProviderRequestKind.ChatCompletions ? body["tools"]![0]!["function"]! : body["tools"]![0]!;
        function["name"] = "shell_not_approved";
        Assert.Equal("harness_tool_not_authorized", Assert.Throws<HarnessProviderRequestException>(() =>
            Capture(Binding(), kind, body.ToJsonString())).Code);
    }

    [Theory]
    [InlineData(HarnessProviderRequestKind.ChatCompletions)]
    [InlineData(HarnessProviderRequestKind.Responses)]
    public void ImageDataRequiresItsExactAuthorizedHashAndAddsTheHostSuppliedVisualBound(HarnessProviderRequestKind kind)
    {
        byte[] bytes = [1, 2, 3, 4, 5];
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var binding = Binding(images: new Dictionary<string, long> { [hash] = 12000 });
        var body = ImageBody(kind, "data:image/png;base64," + Convert.ToBase64String(bytes));
        var request = Capture(binding, kind, body.ToJsonString());
        Assert.Equal(12000, request.VisualInputReservationTokens);
        Assert.Equal(request.Utf8ByteCount - request.InlineImagePayloadUtf8Bytes + 8192 + 12000, request.InputReservationTokens);
        Assert.Equal("harness_image_not_authorized", Assert.Throws<HarnessProviderRequestException>(() =>
            Capture(Binding(), kind, body.ToJsonString())).Code);
    }

    [Fact]
    public void LargeAuthorizedImageUsesItsDecodedAssetBoundInsteadOfBase64CharactersAsTokens()
    {
        var bytes = new byte[1_000_000];
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var binding = Binding(images: new Dictionary<string, long> { [hash] = 12_000 });
        var body = ImageBody(HarnessProviderRequestKind.ChatCompletions, "data:image/png;base64," + Convert.ToBase64String(bytes));
        var request = Capture(binding, HarnessProviderRequestKind.ChatCompletions, body.ToJsonString());
        Assert.True(request.Utf8ByteCount > 1_000_000);
        Assert.Equal(1_333_336, request.InlineImagePayloadUtf8Bytes);
        Assert.InRange(request.InputReservationTokens, 20_192, 21_000);
        Assert.Equal(12_000, request.VisualInputReservationTokens);
        Assert.Contains("data:image/png;base64,", request.Json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://synthetic.invalid/private-image?secret=test")]
    [InlineData("file:///D:/private.png")]
    [InlineData("data:image/png;base64,not-base64!")]
    [InlineData("data:image/svg+xml;base64,AA==")]
    [InlineData("data:image/png;base64,")]
    public void RemoteFilesAndUnapprovedImageEncodingNeverReachTheProvider(string uri)
    {
        var raw = ImageBody(HarnessProviderRequestKind.ChatCompletions, uri).ToJsonString();
        var error = Assert.Throws<HarnessProviderRequestException>(() => Capture(Binding(), HarnessProviderRequestKind.ChatCompletions, raw));
        Assert.Equal("harness_image_not_authorized", error.Code);
        Assert.DoesNotContain(uri, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ResponsesToolResultImagesUseTheSameAuthorizationAndCannotUseNativeFiles()
    {
        var body = ResponsesWithTool();
        body["input"]![2]!["output"] = new JsonArray(new JsonObject { ["type"] = "input_file", ["file_id"] = "file_hidden" });
        Assert.Throws<HarnessProviderRequestException>(() => Capture(Binding(), HarnessProviderRequestKind.Responses, body.ToJsonString()));
        body = ResponsesWithTool();
        body["input"]!.AsArray().Add(new JsonObject { ["type"] = "item_reference", ["id"] = "hidden" });
        Assert.Throws<HarnessProviderRequestException>(() => Capture(Binding(), HarnessProviderRequestKind.Responses, body.ToJsonString()));
    }

    [Fact]
    public void DuplicatePropertiesMalformedJsonAndProviderDenialNeverEchoPayloadOrCredentialLikeValues()
    {
        const string sensitive = "synthetic-secret-never-echo";
        string[] inputs = ["{\"model\":\"" + sensitive + "\",\"model\":\"two\"}",
            "{\"api_key\":\"" + sensitive + "\",\"messages\":[]}", "{\"messages\":[\"" + sensitive + "\"]}", "{not-json"];
        foreach (var raw in inputs)
        {
            var error = Assert.Throws<HarnessProviderRequestException>(() => Capture(Binding(), HarnessProviderRequestKind.ChatCompletions, raw));
            Assert.DoesNotContain(sensitive, error.ToString(), StringComparison.Ordinal);
            Assert.Null(error.InnerException);
        }
        Assert.Equal("harness_provider_denied", Assert.Throws<HarnessProviderRequestException>(() =>
            HarnessProviderRequestPolicy.Capture(Binding(), HarnessProviderRequestKind.ChatCompletions,
                Encoding.UTF8.GetBytes("{}"), providerAllowed: false)).Code);
    }

    private static HarnessQuestionBinding Binding(string? effort = "none", IReadOnlyDictionary<string, long>? images = null, string model = QwenAiDefaults.ModelId) => new(
        "ses_synthetic", "msg_synthetic", Guid.Parse("d6842973-f8e5-450b-8f99-811e538187d0"), "qwen", model,
        effort, ["qq_read"], maximumOutputTokens: 128, authorizedImageTokenBounds: images);
    private static HarnessPreparedProviderRequest Capture(HarnessQuestionBinding binding, HarnessProviderRequestKind kind, string json) =>
        HarnessProviderRequestPolicy.Capture(binding, kind, Encoding.UTF8.GetBytes(json), providerAllowed: true);
    private static JsonObject ChatWithTool() => JsonNode.Parse("""
        {"messages":[{"role":"user","content":"question"},{"role":"assistant","content":null,"tool_calls":[{"id":"call_one","type":"function","function":{"name":"qq_read","arguments":"{}"}}]},{"role":"tool","tool_call_id":"call_one","content":"synthetic tool output"}],"tools":[{"type":"function","function":{"name":"qq_read","description":"source description","parameters":{"type":"object","properties":{}}}}],"tool_choice":{"type":"function","function":{"name":"qq_read"}}}
        """)!.AsObject();
    private static JsonObject ResponsesWithTool() => JsonNode.Parse("""
        {"input":[{"role":"user","content":[{"type":"input_text","text":"question"}]},{"type":"function_call","call_id":"call_one","name":"qq_read","arguments":"{}"},{"type":"function_call_output","call_id":"call_one","output":"synthetic tool output"}],"tools":[{"type":"function","name":"qq_read","description":"source description","parameters":{"type":"object","properties":{}}}],"tool_choice":{"type":"function","name":"qq_read"}}
        """)!.AsObject();
    private static JsonObject ImageBody(HarnessProviderRequestKind kind, string uri) => kind == HarnessProviderRequestKind.ChatCompletions
        ? new JsonObject { ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(
            new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = uri } }) }) }
        : new JsonObject { ["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(
            new JsonObject { ["type"] = "input_image", ["image_url"] = uri }) }) };
}
