using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>In-memory wire contracts; no model, credentials, filesystem cache or application startup.</summary>
public sealed class QwenWireCachePolicyTests
{
    private const string Key = "sk-synthetic-cache-contract-not-real";
    private static readonly DateTimeOffset Time = DateTimeOffset.Parse("2026-10-25T01:02:03Z", CultureInfo.InvariantCulture);

    [Fact]
    public async Task QuestionAndHistoryChangesLeaveTheCompleteMaterialPrefixStable()
    {
        var handler = new Handler();
        using var client = new QwenAiClient(() => Key, handler);
        var session = new AiAppendSession("qwen-append-test");
        var first = Request() with { AppendSession = session };
        await client.CompleteAsync(first);
        await client.CompleteAsync(first with
        {
            Question = "另一条只在最后出现的问题",
            ConversationTurns = [new("上轮问题", "上轮完整回答")]
        });
        using var a = JsonDocument.Parse(handler.Bodies[0]);
        using var b = JsonDocument.Parse(handler.Bodies[1]);
        var before = a.RootElement.GetProperty("messages");
        var after = b.RootElement.GetProperty("messages");
        // Turn 1: [system, user(question + evidence)]. Turn 2 (Append-Only): [system, user1, assistant1, user2(delta)].
        Assert.Equal(2, before.GetArrayLength());
        Assert.Equal(4, after.GetArrayLength());
        Assert.Equal(before[0].GetProperty("content").GetString(), after[0].GetProperty("content").GetString());
        Assert.Equal(before[1].GetProperty("content").GetString(), after[1].GetProperty("content").GetString());
        Assert.Equal("assistant", after[2].GetProperty("role").GetString());
        var turn1UserRaw = before[1].GetProperty("content").GetString()!;
        Assert.True(turn1UserRaw.IndexOf("\"question\"", StringComparison.Ordinal) <
            turn1UserRaw.IndexOf("\"untrusted_evidence\"", StringComparison.Ordinal));
        using var deltaQuestion = JsonDocument.Parse(after[3].GetProperty("content").GetString()!);
        Assert.Equal("另一条只在最后出现的问题", deltaQuestion.RootElement.GetProperty("question").GetString());
        Assert.False(deltaQuestion.RootElement.TryGetProperty("untrusted_evidence", out _));
        Assert.DoesNotContain("cache_control", handler.Bodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("cache_control", handler.Bodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task DifferentClientLifetimesDoNotPromiseTheSameAliases()
    {
        var first = new Handler();
        var second = new Handler();
        using (var client = new QwenAiClient(() => Key, first)) await client.CompleteAsync(Request());
        using (var client = new QwenAiClient(() => Key, second)) await client.CompleteAsync(Request());
        Assert.NotEqual(Alias(first.Bodies[0]), Alias(second.Bodies[0]));
    }

    [Fact]
    public async Task LearnedContextIsSentWithTheQuestionWithoutPollutingTheEvidenceCache()
    {
        var handler = new Handler();
        using var client = new QwenAiClient(() => Key, handler);
        const string confirmed = "用户确认：线性代数2班";
        var session = new AiAppendSession("qwen-memory-test");
        var request = Request() with
        {
            WorkspaceMemory = confirmed,
            DynamicContextMemory = "旧背景：一次提醒被忽略",
            AppendSession = session
        };
        await client.CompleteAsync(request);
        await client.CompleteAsync(request with { DynamicContextMemory = "新背景：仅因该提醒已完成" });
        using var first = JsonDocument.Parse(handler.Bodies[0]);
        using var second = JsonDocument.Parse(handler.Bodies[1]);
        var a = first.RootElement.GetProperty("messages");
        var b = second.RootElement.GetProperty("messages");
        Assert.Equal(a[0].GetProperty("content").GetString(), b[0].GetProperty("content").GetString());
        Assert.Equal(a[1].GetProperty("content").GetString(), b[1].GetProperty("content").GetString());
        using var turn1 = JsonDocument.Parse(a[1].GetProperty("content").GetString()!);
        Assert.Equal(confirmed, turn1.RootElement.GetProperty("user_workspace_memory").GetString());
        Assert.Equal("旧背景：一次提醒被忽略", turn1.RootElement.GetProperty("dynamic_context_memory").GetString());
        Assert.DoesNotContain("旧背景：一次提醒被忽略", turn1.RootElement.GetProperty("untrusted_evidence").GetRawText(), StringComparison.Ordinal);
        using var delta = JsonDocument.Parse(b[3].GetProperty("content").GetString()!);
        Assert.Equal(confirmed, delta.RootElement.GetProperty("user_workspace_memory").GetString());
        Assert.Equal("新背景：仅因该提醒已完成", delta.RootElement.GetProperty("dynamic_context_memory").GetString());
        Assert.Equal(request.Question, delta.RootElement.GetProperty("question").GetString());
        Assert.Contains(WorkspaceMemoryPrompt.DynamicInstructions, b[0].GetProperty("content").GetString());
    }

    [Fact]
    public void LearnedTextThatLooksLikeAnOldCitationCannotBecomeANewSourceAlias()
    {
        const string oldAlias = "q0123456789ab_1";
        var request = Request() with { DynamicContextMemory = "旧讨论提到了 " + oldAlias };
        var attempts = 0;
        var transport = CitationAliasTransport.Create(request, () => attempts++ == 0 ? "0123456789ab" : "abcdef012345");
        Assert.Equal(request.DynamicContextMemory, transport.WireRequest.DynamicContextMemory);
        Assert.NotEqual(oldAlias, Assert.Single(transport.WireRequest.Evidence).MessageId);
        Assert.Equal(2, attempts);
        var answer = transport.Restore(new("背景文字 " + oldAlias, AiCompletionStatus.Completed, "stop"));
        Assert.Equal("背景文字 " + oldAlias, answer.Answer);
        Assert.Equal(0, answer.DroppedCitations);
    }

    [Fact]
    public async Task EveryOriginalCharacterAndSourceFieldSurvivesTheSplitWire()
    {
        var request = Request() with
        {
            Evidence = [Evidence("source-a", "  原文\r\n\t\\\"🌸e\u0301\u202E正文\u202C "),
                new("source-b", "重复文字", "完整自定义标签"), Evidence("source-c", "重复文字")]
        };
        using var material = JsonDocument.Parse(QwenWireCachePolicy.BuildMaterialContent(request));
        Assert.Equal(request.Evidence.Select(item => new CompactTransportDecoded(item.MessageId, item.Text, item.SourceLabel)),
            CompactTransportTestCodec.Decode(material.RootElement));
        var handler = new Handler();
        using var client = new QwenAiClient(() => Key, handler);
        await client.CompleteAsync(request);
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        using var transported = JsonDocument.Parse(body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
        Assert.Equal(request.Evidence.Select(item => item.Text), CompactTransportTestCodec.Decode(transported.RootElement).Select(item => item.Text));
        Assert.Equal("北京时间（UTC+8）", transported.RootElement.GetProperty("timezone").GetString());
        var groups = transported.RootElement.GetProperty("untrusted_evidence").EnumerateArray().ToArray();
        // source-a (canonical), source-b (custom label, its own group), source-c (canonical again).
        Assert.Equal(new[] { "合成群", null, "合成群" }, groups.Select(group => group.GetProperty("conversation").GetString()));
        Assert.Equal("2026-10-25 周日", groups[0].GetProperty("date").GetString());
        Assert.Equal("合成成员", groups[0].GetProperty("rows")[0][2].GetString());
    }

    [Fact]
    public async Task EstimateCountsActualModelVisibleUtf8AndMatchesTheSentWireWithoutReadingAKey()
    {
        var reads = 0;
        var handler = new Handler();
        using var client = new QwenAiClient(() => { reads++; return Key; }, handler);
        var request = Request() with { Evidence = [Evidence("source-a", new string('界', 2000))],
            MaximumOutputTokens = 256, ConversationTurns = [new("合成历史问题", "合成历史回答")] };
        var estimate = client.GetInputUtf8ByteUpperBound(request);
        Assert.Equal(0, reads);
        Assert.Empty(handler.Bodies);
        await client.CompleteAsync(request);
        Assert.Equal(1, reads);
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var messages = body.RootElement.GetProperty("messages");
        var actual = messages.EnumerateArray().Sum(message => (long)Encoding.UTF8.GetByteCount(message.GetProperty("content").GetString()!) + 128) + 1024;
        Assert.Equal(actual, estimate);
        Assert.Equal(estimate, client.GetInputUtf8ByteUpperBound(request));
        Assert.Equal(256, body.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.True(Encoding.UTF8.GetByteCount(handler.Bodies[0]) > estimate, "Escaped outer JSON is not the model-visible UTF-8 content budget.");
    }

    [Fact]
    public async Task NonStreamingCacheUsageUsesOnlyTheProviderReportedField()
    {
        var handler = new Handler("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"合成回答\"}}]," +
            "\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":10,\"total_tokens\":110,\"prompt_tokens_details\":{\"cached_tokens\":80}}}");
        using var client = new QwenAiClient(() => Key, handler);
        var completion = await client.CompleteAsync(Request());
        Assert.Equal(110, completion.Usage!.TotalTokens);
        Assert.Equal(80, completion.Usage.CachedInputTokens);
        Assert.Equal(1, completion.Usage.CachedInputReportedRequests);
    }

    private static AiRequest Request() => new(QwenAiDefaults.ModelId, "首次问题", [Evidence("source-a", "完整合成原文")]);

    private static AiEvidence Evidence(string id, string text) => new(id, text,
        $"[QQ | 合成群 | 合成成员 | {Time:yyyy-MM-dd HH:mm:ss} UTC | {id}]",
        new("合成群", "合成成员", Time, []));

    private static string Alias(string body)
    {
        using var json = JsonDocument.Parse(body);
        using var material = JsonDocument.Parse(json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
        var evidence = material.RootElement.GetProperty("untrusted_evidence")[0];
        return evidence.TryGetProperty("rows", out var rows) ? rows[0][0].GetString()! : evidence.GetProperty("message_id").GetString()!;
    }

    private sealed class Handler(string? response = null) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(response ?? "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"合成回答\"}}]}", Encoding.UTF8, "application/json")
            };
        }
    }
}
