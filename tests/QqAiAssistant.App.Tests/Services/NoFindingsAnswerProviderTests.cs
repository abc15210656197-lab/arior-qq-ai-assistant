using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class NoFindingsAnswerProviderTests
{
    internal const string ArchiveText = "fixture-private-archive-021";
    internal const string OldAnswer = "fixture-prior-assistant-022";
    private const string UserMemory = "fixture-workspace-memory-023";
    private const string LearnedMemory = "fixture-learned-memory-024";
    private static readonly string ImageId = new('a', 64);
    private static readonly string ImageSource = $"attachment_{ImageId}_1";
    private const string ApiModel = "fixture-compatible-model";
    internal const string Reply = "本轮所选材料里没有看到能确认补交地点的信息。\n你指的是哪次实验？";
    internal static string ReplyJson => JsonSerializer.Serialize(new { answer = Reply });
    private static readonly Uri ApiBase = new("https://provider.invalid/v1/");

    internal static AiRequest Request(string model) => new(model, JsonSerializer.Serialize(new
    {
        user_question = "那后来可以去哪儿补交？",
        reading_scope = "实验课群，12 月 1 日",
        coverage = new { archived_messages = 12, delivered_visual_sources = 1 },
        previous_user_question = "这次实验要交纸质报告吗？"
    }), [])
    {
        FullReadResponse = FullReadResponseKind.NoFindingsAnswer,
        MaximumOutputTokens = FullReadPrompt.NoFindingsAnswerMaximumOutputTokens
    };

    [Theory]
    [InlineData("JsonSchema", "json_schema")]
    [InlineData("JsonObject", "json_object")]
    [InlineData("PromptOnly", null)]
    public async Task CompatibleApiSendsOnlyTheContextPayloadAndPreservesTheReply(string tier, string? responseFormat)
    {
        var handler = new Handler();
        using var client = ApiClient(handler, Enum.Parse<StructuredOutputTier>(tier));
        var request = Request(ApiModel);

        var completion = await client.CompleteAsync(request);

        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var root = body.RootElement;
        Assert.Equal(ApiModel, root.GetProperty("model").GetString());
        Assert.Equal(request.MaximumOutputTokens, root.GetProperty("max_tokens").GetInt32());
        Assert.False(root.TryGetProperty("tools", out _));
        Assert.False(root.TryGetProperty("tool_choice", out _));
        Assert.False(root.TryGetProperty("functions", out _));
        var messages = root.GetProperty("messages");
        Assert.Equal(new[] { "system", "user" }, messages.EnumerateArray().Select(message => message.GetProperty("role").GetString()));
        Assert.Equal(FullReadPrompt.SystemInstructions(request), messages[0].GetProperty("content").GetString());
        Assert.Equal(request.Question, messages[1].GetProperty("content").GetString());
        if (responseFormat is null) Assert.False(root.TryGetProperty("response_format", out _));
        else Assert.Equal(responseFormat, root.GetProperty("response_format").GetProperty("type").GetString());
        if (responseFormat == "json_schema")
        {
            var schema = root.GetProperty("response_format").GetProperty("json_schema");
            Assert.Equal("full_read_no_findings_answer", schema.GetProperty("name").GetString());
            Assert.True(schema.GetProperty("strict").GetBoolean());
            AssertAnswerSchema(schema.GetProperty("schema"));
        }
        Assert.Equal(AiCompletionStatus.Completed, completion.Status);
        Assert.Equal(ReplyJson, completion.Answer);
        Assert.Equal(Reply, FullReadPrompt.ParseNoFindingsAnswer(completion.Answer));
    }

    [Fact]
    public async Task CompatibleApiRejectsSourceAndHistoryFieldsBeforeSending()
    {
        var handler = new Handler();
        using var client = ApiClient(handler, StructuredOutputTier.JsonSchema);
        using var image = Asset();
        var request = Request(ApiModel);
        foreach (var invalid in new[]
        {
            request with { Evidence = [new("fixture-message", ArchiveText)] },
            request with { ConversationTurns = [new("Earlier private question", OldAnswer)] },
            request with { WorkspaceMemory = UserMemory },
            request with { DynamicContextMemory = LearnedMemory },
            request with { AcademicImages = [image] },
            request with { EnablePublicWeb = true }
        })
            Assert.Equal("invalid_input", (await Assert.ThrowsAsync<LocalAiException>(() => client.CompleteAsync(invalid))).Code);
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task CompatibleApiDoesNotResendTheFinalTurnAfterSchemaRejection()
    {
        var handler = new Handler(HttpStatusCode.BadRequest);
        using var client = ApiClient(handler, StructuredOutputTier.JsonSchema);

        await Assert.ThrowsAsync<LocalAiException>(() => client.CompleteAsync(Request(ApiModel)));

        Assert.Single(handler.Bodies);
    }

    [Theory]
    [InlineData(CodexCliAiClient.ModelId)]
    [InlineData("gpt-6-luna")]
    public async Task CodexPreparesIsolatedTextAndKeepsTheAnswerSchema(string model)
    {
        var request = Request(model);
        var turn = CodexCliAiClient.Prepare(request);
        Assert.EndsWith(request.Question, turn.Prompt.TrimEnd('\r', '\n'), StringComparison.Ordinal);
        Assert.DoesNotContain("untrusted_evidence", turn.Prompt, StringComparison.Ordinal);
        Assert.False(turn.EnablePublicWeb);
        Assert.Null(turn.Citations);
        Assert.Null(turn.AppendSessionKey);
        Assert.Null(turn.ContinuationPrompt);
        Assert.False(turn.KeepSessionThreadAlive);
        Assert.Equal(model, turn.ModelId);
        var schema = Assert.IsType<StructuredOutputSpec>(turn.OutputSchema);
        Assert.Equal("full_read_no_findings_answer", schema.Name);
        AssertAnswerSchema(schema.ParseSchemaElement());

        using var image = Asset();
        Assert.Equal("invalid_input", Assert.Throws<LocalAiException>(() => CodexCliAiClient.Prepare(request, [image])).Code);
        Assert.Equal("invalid_input", Assert.Throws<LocalAiException>(() => CodexCliAiClient.Prepare(request, hasMaterialTools: true)).Code);
        var plain = new CodexCliAiClient();
        var configured = plain.WithImages([image]).WithMaterialTools(new(new Uri("http://127.0.0.1/fixture-read"),
            "synthetic-material-token", new(true, true, true)));
        Assert.Equal(plain.GetInputUtf8ByteUpperBound(request), configured.GetInputUtf8ByteUpperBound(request));
        Assert.Contains("mcp_servers={}", CodexCliAppServerPool.BuildAppServerArguments());
        Assert.Contains("web_search=\"disabled\"", CodexCliAppServerPool.BuildAppServerArguments());

        using var events = new StringReader("{\"type\":\"turn.started\"}\n" + JsonSerializer.Serialize(new
        {
            type = "item.completed",
            item = new { type = "agent_message", text = ReplyJson }
        }) + "\n{\"type\":\"turn.completed\"}");
        var response = await CodexCliAiClient.ReadTurnAsync(events, CancellationToken.None);
        Assert.Equal(ReplyJson, response.Answer);
        Assert.Equal(Reply, FullReadPrompt.ParseNoFindingsAnswer(response.Answer));
    }

    private static HarnessImageAsset Asset() => new(ImageId, ImageSource, "image/png",
        new byte[] { 137, 80, 78, 71, 1, 2, 3 }, 1000);

    private static void AssertAnswerSchema(JsonElement schema)
    {
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("answer", Assert.Single(schema.GetProperty("required").EnumerateArray()).GetString());
        var answer = Assert.Single(schema.GetProperty("properties").EnumerateObject());
        Assert.Equal("answer", answer.Name);
        Assert.Equal("string", answer.Value.GetProperty("type").GetString());
    }

    private static QwenAiClient ApiClient(Handler handler, StructuredOutputTier tier)
    {
        var cache = new StructuredOutputCapabilityCache();
        cache.Set(ApiBase, ApiModel, tier);
        return new(() => "synthetic-api-key", handler, requestTimeout: null, cache, ApiBase);
    }

    private sealed class Handler(HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(new Uri(ApiBase, "chat/completions"), request.RequestUri);
            Bodies.Add(await request.Content!.ReadAsStringAsync(token));
            if (status != HttpStatusCode.OK)
                return new(status) { Content = new StringContent("""{"error":{"message":"response_format json_schema is not supported"}}""") };
            var payload = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { role = "assistant", content = ReplyJson }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 }
            });
            return new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        }
    }
}

public sealed partial class HarnessLocalAiClientTests
{
    [Fact]
    public async Task NoFindingsTurnCannotReuseQuestionMediaOrCompactedHistory()
    {
        const string imageLabel = "fixture-image-label-026";
        const string fileName = "fixture-pdf-name-027.pdf";
        await using var fixture = new Fixture();
        using var image = Asset('A', [137, 80, 78, 71, 1, 2, 3]);
        var imageMaterials = new HarnessImageMaterialSource(fixture.Scope,
            [new(new string('B', 64), "fixture-image-source", imageLabel, DateTimeOffset.UnixEpoch, 0)], true,
            (_, _) => throw new InvalidOperationException("Images must not be loaded by the fake engine."));
        var fileMaterials = new HarnessFileMaterialSource(fixture.Scope,
            [new(new string('C', 64), "fixture-file-source", fileName, fileName, DateTimeOffset.UnixEpoch, 0)], true,
            (_, _, _, _, _) => throw new InvalidOperationException("Files must not be loaded by the fake engine."),
            (_, _, _) => throw new InvalidOperationException("PDF pages must not be loaded by the fake engine."));
        var client = fixture.CreateClient("qwen", supportsNativeImages: _ => true);
        await client.GetModelsAsync();
        await using var question = await client.BeginQuestionAsync(new(fixture.Scope, Model,
            NativeChatId: "fixture-no-findings-chat", Assets: [image])
        {
            ImageMaterials = imageMaterials,
            FileMaterials = fileMaterials
        });
        var compacted = await question.CompactHistoryAsync([new("Earlier private question", NoFindingsAnswerProviderTests.OldAnswer)]);
        var initial = new AiRequest(Model, "Earlier archive-reading prompt", [new(image.SourceEvidenceId, NoFindingsAnswerProviderTests.ArchiveText)]);
        await question.CompleteAsync(initial);
        Assert.False(string.IsNullOrWhiteSpace(compacted));
        Assert.Contains(compacted, Assert.Single(fixture.Host.Texts), StringComparison.Ordinal);
        Assert.Contains(NoFindingsAnswerProviderTests.ArchiveText, fixture.Host.Texts[0], StringComparison.Ordinal);
        Assert.Contains(NoFindingsAnswerProviderTests.OldAnswer, Assert.Single(fixture.Host.AdmittedHistory), StringComparison.Ordinal);
        Assert.True(fixture.Host.Configurations[^1].EnableImages);
        Assert.True(fixture.Host.Configurations[^1].EnableImageTools);
        Assert.True(fixture.Host.Configurations[^1].EnableFileTools);
        Assert.True(fixture.Host.Configurations[^1].EnableFilePageImageTool);
        var checkpointSaves = fixture.Host.CheckpointSaves;

        var final = NoFindingsAnswerProviderTests.Request(Model);
        var completion = await question.CompleteAsync(final);

        var configuration = fixture.Host.Configurations[^1];
        Assert.True(configuration.IsolatedTextTurn);
        Assert.False(configuration.EnableImages);
        Assert.False(configuration.EnableImageTools);
        Assert.False(configuration.EnableFileTools);
        Assert.False(configuration.EnableFilePageImageTool);
        Assert.False(configuration.EnablePublicWebTools);
        using var runtime = JsonDocument.Parse(HarnessRuntimeHost.BuildConfiguration(configuration));
        var runtimeRoot = runtime.RootElement;
        var model = runtimeRoot.GetProperty("provider").GetProperty("qwen").GetProperty("models").GetProperty(Model);
        Assert.False(model.GetProperty("tool_call").GetBoolean());
        Assert.Equal("text", Assert.Single(model.GetProperty("modalities").GetProperty("input").EnumerateArray()).GetString());
        Assert.Equal(1, runtimeRoot.GetProperty("agent").GetProperty("qqai").GetProperty("steps").GetInt32());
        Assert.False(runtimeRoot.GetProperty("mcp").GetProperty("materials").GetProperty("enabled").GetBoolean());
        Assert.False(runtimeRoot.GetProperty("compaction").GetProperty("auto").GetBoolean());
        Assert.Equal(checkpointSaves, fixture.Host.CheckpointSaves);
        Assert.Single(fixture.Host.AdmittedHistory);
        var part = Assert.Single(fixture.Host.Parts[^1].EnumerateArray());
        Assert.Equal("text", part.GetProperty("type").GetString());
        Assert.Equal(final.Question, part.GetProperty("text").GetString());
        Assert.Equal(FullReadPrompt.SystemInstructions(final), fixture.Host.Instructions[^1]);
        Assert.Equal(NoFindingsAnswerProviderTests.ReplyJson, completion.Answer);
        Assert.Equal(NoFindingsAnswerProviderTests.Reply, FullReadPrompt.ParseNoFindingsAnswer(completion.Answer));
        Assert.Equal(15, completion.Usage!.TotalTokens);
        Assert.Equal(3, question.BudgetStatus.StartedRequests);
        var forwarded = fixture.Upstream.Bodies.ToArray();
        Assert.Equal(3, forwarded.Length);
        using var gatewayWire = JsonDocument.Parse(forwarded[^1]);
        Assert.False(gatewayWire.RootElement.TryGetProperty("tools", out _));
        var finalMessage = Assert.Single(gatewayWire.RootElement.GetProperty("messages").EnumerateArray());
        Assert.Equal("user", finalMessage.GetProperty("role").GetString());
        Assert.Equal(final.Question, finalMessage.GetProperty("content").GetString());
    }
}
