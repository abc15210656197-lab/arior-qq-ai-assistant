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
        var first = Request();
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
        Assert.Equal(3, before.GetArrayLength());
        Assert.Equal(5, after.GetArrayLength());
        Assert.Equal(before[0].GetProperty("content").GetString(), after[0].GetProperty("content").GetString());
        Assert.Equal(before[1].GetProperty("content").GetString(), after[1].GetProperty("content").GetString());
        var instructions = after[0].GetProperty("content").GetString()!;
        Assert.Contains("第一条 user 材料消息", instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("最后一条 user 中的 untrusted_evidence", instructions, StringComparison.Ordinal);
        using var material = JsonDocument.Parse(after[1].GetProperty("content").GetString()!);
        Assert.False(material.RootElement.TryGetProperty("question", out _));
        using var historicalQuestion = JsonDocument.Parse(after[2].GetProperty("content").GetString()!);
        using var historicalAnswer = JsonDocument.Parse(after[3].GetProperty("content").GetString()!);
        using var question = JsonDocument.Parse(after[4].GetProperty("content").GetString()!);
        Assert.Equal("上轮问题", historicalQuestion.RootElement.GetProperty("previous_question").GetString());
        Assert.Equal("上轮完整回答", historicalAnswer.RootElement.GetProperty("previous_answer").GetString());
        Assert.Equal("另一条只在最后出现的问题", question.RootElement.GetProperty("question").GetString());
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
        Assert.Equal("UTC", transported.RootElement.GetProperty("timezone").GetString());
        Assert.Equal(new[] { "合成群" }, transported.RootElement.GetProperty("groups").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(new[] { "合成成员" }, transported.RootElement.GetProperty("senders").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(new[] { "20261025" }, transported.RootElement.GetProperty("dates").EnumerateArray().Select(item => item.GetString()));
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
        return evidence.ValueKind == JsonValueKind.Array ? evidence[0].GetString()! : evidence.GetProperty("message_id").GetString()!;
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
