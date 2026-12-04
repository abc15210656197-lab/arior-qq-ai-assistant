using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HarnessFullReadImageRequestTests
{
    private const string RunnerBearer = "synthetic-full-read-runner";
    private const string ChatInput = """
        {"messages":[{"role":"user","content":"消息原文"}]}
        """;

    [Theory]
    [InlineData(HarnessProviderRequestKind.ChatCompletions)]
    [InlineData(HarnessProviderRequestKind.Responses)]
    public async Task StreamsAuthorizedVisualsAboveOldLimitsWithTextAndMatchingEvidenceInOrder(HarnessProviderRequestKind kind)
    {
        var chat = kind == HarnessProviderRequestKind.ChatCompletions;
        using var first = Image('a', 3 * 1024 * 1024 + 13);
        using var second = Image('b', 3 * 1024 * 1024 + 17);
        var binding = Binding();
        var body = chat ? ChatInput : """{"input":"消息原文"}""";
        var original = HarnessProviderRequestPolicy.Capture(binding, kind, Encoding.UTF8.GetBytes(body), true);
        var request = HarnessProviderRequestPolicy.AddFullReadImages(binding, original,
            [new(first, "m1", 1200), new(second, "m2", 1400)]);

        using var content = request.CreateHttpContent();
        Assert.True(content.Headers.ContentLength > HarnessProviderRequestPolicy.MaximumRequestBytes);
        using var uploaded = new MemoryStream();
        await content.CopyToAsync(uploaded);
        Assert.Equal<long?>(uploaded.Length, content.Headers.ContentLength);
        Assert.Equal(2600L, request.VisualInputReservationTokens);
        Assert.Equal(uploaded.Length - request.InlineImagePayloadUtf8Bytes +
            HarnessProviderRequestPolicy.InputFramingReserve + 2600, request.InputReservationTokens);
        Assert.DoesNotContain("data:image/", request.Json, StringComparison.Ordinal);

        uploaded.Position = 0;
        using var wire = await JsonDocument.ParseAsync(uploaded);
        var parts = wire.RootElement.GetProperty(chat ? "messages" : "input")[0].GetProperty("content");
        Assert.Equal("消息原文", parts[0].GetProperty("text").GetString());
        Assert.Contains("[message_id:m1]", parts[1].GetProperty("text").GetString(), StringComparison.Ordinal);
        AssertImage(parts[2], first, chat);
        Assert.Contains("[message_id:m2]", parts[3].GetProperty("text").GetString(), StringComparison.Ordinal);
        AssertImage(parts[4], second, chat);
    }

    [Fact]
    public void LargeVisualTokenTotalStillCannotOverflowModelContext()
    {
        using var first = Image('a', 1);
        using var second = Image('b', 1);
        var binding = Binding("generic-vision");
        var original = HarnessProviderRequestPolicy.Capture(binding, HarnessProviderRequestKind.ChatCompletions, Encoding.UTF8.GetBytes(ChatInput), true);
        var failure = Assert.Throws<HarnessProviderRequestException>(() => HarnessProviderRequestPolicy.AddFullReadImages(binding, original,
            [new(first, "m1", 65_536), new(second, "m2", 65_536)]));
        Assert.Equal("harness_context_window_exceeded", failure.Code);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "unknown")]
    [InlineData(HttpStatusCode.BadRequest, "context_length_exceeded")]
    [InlineData(HttpStatusCode.BadRequest, "InvalidParameter")]
    public async Task ProviderSizeRejectionReleasesTheReservationForTheNextOrderedBatch(HttpStatusCode status, string errorCode)
    {
        using var first = Image('a', 3);
        using var second = Image('b', 4);
        var handler = new FullReadUpstream(status, errorCode);
        await using var gateway = new HarnessProviderGateway(_ => true, () => "synthetic-full-read-provider-key",
            () => null, RunnerBearer, handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        gateway.RegisterAlias(lease, "session", "combined", textOnly: false, allowProviderSizeRecovery: true,
            fullReadImages: [new(first, "m1", 900), new(second, "m2", 900)]);
        gateway.RegisterAlias(lease, "session", "left", textOnly: false, allowProviderSizeRecovery: true,
            fullReadImages: [new(first, "m1", 900)]);
        gateway.RegisterAlias(lease, "session", "right", textOnly: false, allowProviderSizeRecovery: true,
            fullReadImages: [new(second, "m2", 900)]);
        await gateway.StartAsync();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = gateway.QuestionBaseUri(lease)
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RunnerBearer);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await SendAsync(client, "combined"));
        Assert.True(gateway.WasInputSizeRejected(lease, "session", "combined"));
        Assert.Equal(HarnessBudgetState.Open, gateway.GetStatus(lease).State);
        Assert.Equal(0L, gateway.GetStatus(lease).UncertainReservedTokens);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await SendAsync(client, "combined"));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(client, "left"));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(client, "right"));

        var m1 = HarnessFullReadImageRequest.Label("m1");
        var m2 = HarnessFullReadImageRequest.Label("m2");
        Assert.Collection(handler.ImageOrders,
            order => Assert.Equal(new[] { m1, m2 }, order),
            order => Assert.Equal(new[] { m1 }, order),
            order => Assert.Equal(new[] { m2 }, order));
        var final = gateway.GetStatus(lease);
        Assert.Equal(3, final.StartedRequests);
        Assert.Equal(2, final.UsageReportedRequests);
        Assert.Equal(60L, final.ActualTotalTokens);
    }

    private static HarnessQuestionBinding Binding(string model = QwenAiDefaults.ModelId) =>
        new("root", "root_message", Guid.NewGuid(), "qwen", model, "none", [], maximumOutputTokens: 128);

    private static HarnessImageAsset Image(char identifier, int size)
    {
        var id = new string(identifier, 64);
        var bytes = new byte[size];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)((i + identifier) % 253);
        return new(id, "attachment_" + id + "_1", "image/jpeg", bytes, 1200);
    }

    private static void AssertImage(JsonElement part, HarnessImageAsset asset, bool chat)
    {
        var imageUrl = part.GetProperty("image_url");
        var data = (chat ? imageUrl.GetProperty("url") : imageUrl).GetString()!;
        Assert.StartsWith("data:image/jpeg;base64,", data, StringComparison.Ordinal);
        var decoded = Convert.FromBase64String(data[(data.IndexOf(',') + 1)..]);
        Assert.True(asset.EncodedBytes.Span.SequenceEqual(decoded));
    }

    private static async Task<HttpStatusCode> SendAsync(HttpClient client, string id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
        {
            Content = new StringContent(ChatInput, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("x-opencode-session-id", "session");
        request.Headers.Add("x-qqai-user-message-id", id);
        using var result = await client.SendAsync(request);
        return result.StatusCode;
    }

    private sealed class FullReadUpstream(HttpStatusCode status, string errorCode) : HttpMessageHandler
    {
        internal List<string?[]> ImageOrders { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var wire = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            var imageLabels = wire.RootElement.GetProperty("messages")[0].GetProperty("content").EnumerateArray()
                .Where(part => part.GetProperty("type").GetString() == "text")
                .Select(part => part.GetProperty("text").GetString()).Skip(1).ToArray();
            ImageOrders.Add(imageLabels);
            var response = ImageOrders.Count == 1
                ? JsonSerializer.Serialize(new { error = new { code = errorCode, message = "Range of input length should be [1, 1000]" } })
                : """{"choices":[{"finish_reason":"stop"}],"usage":{"prompt_tokens":20,"completion_tokens":10,"total_tokens":30}}""";
            return new(ImageOrders.Count == 1 ? status : HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            };
        }
    }
}

public sealed partial class HarnessLocalAiClientTests
{
    private const string EmptyFullReadFindings = """{"findings":[],"sections":[]}""";

    [Fact]
    public async Task QwenFullReadUsesAuxiliaryEffortAtTheGatewayWithinTheOriginalQuestionBudget()
    {
        await using var fixture = new Fixture();
        await fixture.Client.GetModelsAsync();
        fixture.Host.ForwardPrompt = true;
        await using var question = await fixture.Client.BeginQuestionAsync(new(fixture.Scope, Model, "xhigh")
        {
            FullReadArchive = true
        });
        await question.CompactHistoryAsync([new("旧问题", "只供提取参考的旧回答")]);
        var source = new AiEvidence("archive-source", "本轮完整原话");
        var extraction = new AiRequest(Model, "总结群里的通知", [source])
        {
            FullReadResponse = FullReadResponseKind.Findings,
            ReasoningEffort = "xhigh"
        };
        fixture.Host.ArrangementAnswer = EmptyFullReadFindings;
        await question.CompleteAsync(extraction);

        fixture.Host.ArrangementAnswer = null;
        await question.CompleteAsync(extraction with
        {
            ReasoningEffort = "none",
            QuoteRepairTargets = [new("r1s1", source.MessageId, "待核对发现", "不是原文")]
        });
        fixture.Host.ArrangementAnswer = """{"sections":[{"title":"通知","finding_ids":["f000001"]}]}""";
        await question.CompleteAsync(new AiRequest(Model, "编排发现", [new("f000001", "recorded-finding")], AiEvidenceKind.DerivedSummary, [])
        {
            FullReadResponse = FullReadResponseKind.Arrangement,
            ReasoningEffort = "low"
        });
        await question.CompleteAsync(NoFindingsAnswerProviderTests.Request(Model) with { ReasoningEffort = "none" });

        var requests = fixture.Upstream.Bodies.Skip(1).ToArray(); // The first request condensed old dialogue.
        Assert.Collection(requests,
            first => AssertThinking(first, "xhigh"),
            repair => AssertThinking(repair, "none"),
            arrangement =>
            {
                AssertThinking(arrangement, "low");
                using var wire = JsonDocument.Parse(arrangement);
                using var payload = JsonDocument.Parse(wire.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!);
                Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("untrusted_derived_conversation_memory_not_source").ValueKind);
                Assert.Contains("recorded-finding", arrangement, StringComparison.Ordinal);
            },
            noFindings => AssertThinking(noFindings, "none"));
        Assert.Equal(5, question.BudgetStatus.StartedRequests);
        Assert.Equal(75, question.BudgetStatus.ActualTotalTokens);
        Assert.Equal(HarnessBudgetState.Open, question.BudgetStatus.State);

        static void AssertThinking(string body, string effort)
        {
            using var document = JsonDocument.Parse(body);
            var request = document.RootElement;
            Assert.Equal(effort != "none", request.GetProperty("enable_thinking").GetBoolean());
            if (effort == "none")
                Assert.False(request.TryGetProperty("thinking_budget", out _));
            else
                Assert.Equal(QwenOutputPolicy.ThinkingTokens(Model, effort), request.GetProperty("thinking_budget").GetInt32());
        }
    }

    [Fact]
    public async Task QwenFullReadPlansAndSendsCjkAndLargeImagesInOneRequest()
    {
        await using var fixture = new Fixture();
        var manager = new ActiveQueryScopeManager();
        var start = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
        var scope = manager.Propose(new QueryScope(["full-read-group"], start, start.AddDays(1)));
        fixture.Scope = manager.Apply(scope, manager.Confirm(scope)).Generation;
        var messages = Enumerable.Range(0, 130).Select(i =>
        {
            var time = start.AddMinutes(i);
            return new CanonicalMessage(MessageIdentity.CreateStableNative("full-read-group", $"m{i}"),
                "full-read-group", "合成群", "sender", "合成同学", time, time, time,
                [new MessageElement(0, MessageElementKind.Text, new string('课', 3000))]);
        }).ToArray();
        using var first = Asset('A', new byte[3 * 1024 * 1024]);
        using var second = Asset('B', new byte[3 * 1024 * 1024 + 1]);
        var attachments = new[]
        {
            new AiEvidence(first.SourceEvidenceId, "附带第一张图", "第一张图片") { FullReadAnchorMessageId = messages[0].MessageId },
            new AiEvidence(second.SourceEvidenceId, "附带第二张图", "第二张图片") { FullReadAnchorMessageId = messages[^1].MessageId }
        };
        var client = fixture.CreateClient("qwen", _ => true);
        await client.GetModelsAsync();
        fixture.Host.ForwardPrompt = true;
        fixture.Host.ArrangementAnswer = EmptyFullReadFindings;
        await using var question = await client.BeginQuestionAsync(new(fixture.Scope, Model, "low", Assets: [first, second])
        { FullReadArchive = true });
        var service = new FullReadAiService(question, new FullReadPlanner(manager, new SyntheticFullArchive(messages)));

        var prepared = await service.PrepareAsync(fixture.Scope, Model, "看图总结", reasoningEffort: "low", attachmentEvidence: attachments);
        var batch = Assert.Single(prepared.Plan.Batches);
        Assert.Equal(messages.Length, prepared.Plan.MessageCount);
        Assert.Equal(2, batch.Evidence.Count(item => item.FullReadAnchorMessageId is not null));
        var original = new AiRequest(Model, "看图总结", batch.Evidence)
        {
            FullReadResponse = FullReadResponseKind.Findings,
            ReasoningEffort = "low"
        };
        var budget = Assert.IsAssignableFrom<ILocalAiTokenBudget>(question);
        Assert.Equal(600_000, budget.GetPlanningInputTokenBudget(Model));
        Assert.InRange(budget.GetInputTokenUpperBound(original), 490_000, 600_000);
        Assert.True(budget.GetWireInputUtf8Bytes(original) > budget.GetInputTokenLimit(original));
        Assert.True(budget.GetInputTokenUpperBound(original) < budget.GetInputTokenLimit(original));

        var completion = await question.CompleteAsync(original);
        Assert.Equal(AiCompletionStatus.Completed, completion.Status);
        var nativePart = Assert.Single(Assert.Single(fixture.Host.Parts).EnumerateArray());
        Assert.Equal("text", nativePart.GetProperty("type").GetString());
        using var wire = JsonDocument.Parse(Assert.Single(fixture.Upstream.Bodies));
        var content = wire.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(2, content.EnumerateArray().Count(part => part.GetProperty("type").GetString() == "image_url"));
        Assert.Contains("实际附带的原生图片", Assert.Single(fixture.Host.Instructions), StringComparison.Ordinal);
        Assert.DoesNotContain("本题没有提供QQ图片", fixture.Host.Instructions[0], StringComparison.Ordinal);
        Assert.Equal(1, question.BudgetStatus.StartedRequests);
    }

    [Fact]
    public async Task FullReadBatchCannotOfferAnotherGroupsOnDemandImages()
    {
        await using var fixture = new Fixture();
        var source = new HarnessImageMaterialSource(fixture.Scope,
            [new(new string('a', 64), "other-image", "另一群的图片", DateTimeOffset.UtcNow, 0) { GroupId = "group-b" }],
            true, (_, _) => throw new InvalidOperationException("Catalog preparation must not load its images."));
        var client = fixture.CreateClient("qwen", _ => true);
        await client.GetModelsAsync();
        fixture.Host.ArrangementAnswer = EmptyFullReadFindings;
        await using var question = await client.BeginQuestionAsync(new(fixture.Scope, Model)
        { FullReadArchive = true, ImageMaterials = source });
        var groupA = new AiSourceMetadata("群甲", "同学", DateTimeOffset.UtcNow, []) { GroupId = "group-a" };
        var groupB = groupA with { GroupId = "group-b", GroupDisplayName = "群乙" };
        var request = new AiRequest(Model, "总结", [new("first", "群甲原文") { Metadata = groupA }])
        { FullReadResponse = FullReadResponseKind.Findings };

        await question.CompleteAsync(request);
        await question.CompleteAsync(request with { Evidence = [new("second", "群乙原文") { Metadata = groupB }] });

        Assert.Collection(fixture.Host.Configurations,
            configuration => Assert.False(configuration.EnableImageTools),
            configuration => Assert.True(configuration.EnableImageTools));
    }

    private sealed class SyntheticFullArchive(IReadOnlyList<CanonicalMessage> messages) : IFullScopeMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default) => messages;
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Scoped read required.");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException("Scoped read required.");
    }
}
