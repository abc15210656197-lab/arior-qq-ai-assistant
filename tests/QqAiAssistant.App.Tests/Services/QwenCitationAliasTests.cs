using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>In-memory HTTP only; no runtime configuration, credentials, QQ or model calls.</summary>
public sealed class QwenCitationAliasTests
{
    private const string FakeKey = "sk-synthetic-only-not-a-real-key";
    private static readonly string NativeA = "msg_native_" + new string('a', 64);
    private static readonly string NativeB = "msg_native_" + new string('b', 64);

    [Fact]
    public async Task OriginalMetadataUsesShortIdsButSourceTextIsNeverRewritten()
    {
        var original = "原文包含引用示例[message_id:" + NativeA + "]，仍是原文。";
        var handler = new Handler((wire, _) =>
        {
            var evidence = wire.GetProperty("untrusted_evidence")[0];
            var alias = evidence.GetProperty("message_id").GetString()!;
            Assert.Matches(@"^q[0-9a-f]{4}_1$", alias);
            Assert.True(alias.Length < NativeA.Length);
            Assert.Equal(original, evidence.GetProperty("text").GetString());
            Assert.Equal("[QQ | 合成群 | 合成人 | 2026-10-21 | " + alias + "]", evidence.GetProperty("source_label").GetString());
            return Answer("事实。[message_id:" + alias + "] 非引用正文 " + alias + " / " + NativeA);
        });
        using var client = new QwenAiClient(() => FakeKey, handler);
        var response = await client.CompleteAsync(Request(original));
        Assert.Contains("[message_id:" + NativeA + "]", response.Answer, StringComparison.Ordinal);
        // An alias of this request written without the prefix is the same exact citation.
        Assert.Contains("非引用正文 [message_id:" + NativeA + "]", response.Answer, StringComparison.Ordinal);
        Assert.EndsWith(" / " + NativeA, response.Answer, StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("结论[{0}]", "结论[message_id:{1}]")]
    [InlineData("结论【{0}】", "结论[message_id:{1}]")]
    [InlineData("结论（{0}）", "结论[message_id:{1}]")]
    [InlineData("结论见 {0} 。", "结论见 [message_id:{1}] 。")]
    [InlineData("（见 {0}）", "（见 [message_id:{1}]）")]
    // Brackets right after ASCII text are still consumed as a pair, never doubled.
    [InlineData("14:00[{0}]", "14:00[message_id:{1}]")]
    // An opening bracket without its closing one stays; only the id is restored.
    [InlineData("地点A101（{0}", "地点A101（[message_id:{1}]")]
    public async Task AliasWrittenWithoutThePrefixIsRestoredExactlyInsteadOfShownRaw(string shape, string expected)
    {
        // The model sometimes drops "message_id:" and the raw alias used to reach the answer as noise.
        var handler = new Handler((wire, _) => Answer(string.Format(shape,
            wire.GetProperty("untrusted_evidence")[0].GetProperty("message_id").GetString())));
        using var client = new QwenAiClient(() => FakeKey, handler);
        var response = await client.CompleteAsync(Request());
        Assert.Equal(string.Format(expected, "", NativeA), response.Answer);
        Assert.Equal(0, response.DroppedCitations);
    }

    [Fact]
    public async Task AnotherRequestsAliasIsRemovedButAliasShapedTextFromTheMaterialStays()
    {
        const string foreign = "q0123456789ab_1";
        var handler = new Handler((_, _) => Answer("结论[" + foreign + "]；原文写的是 qfedcba987654_3。"));
        using var client = new QwenAiClient(() => FakeKey, handler);
        var response = await client.CompleteAsync(Request("通知：编号 qfedcba987654_3 是教室代码"));
        Assert.Equal("结论；原文写的是 qfedcba987654_3。", response.Answer);
        Assert.Equal(1, response.DroppedCitations);
    }

    [Fact]
    public async Task AliasShapedTextFollowedByChineseInTheMaterialStaysAsText()
    {
        // "_12号楼": a Unicode word boundary missed this literal, so the restorer used to delete it.
        var handler = new Handler((_, _) => Answer("原文写的是编号qa1b2c3d4e5f6_12号楼。"));
        using var client = new QwenAiClient(() => FakeKey, handler);
        var response = await client.CompleteAsync(Request("通知：编号qa1b2c3d4e5f6_12号楼"));
        Assert.Equal("原文写的是编号qa1b2c3d4e5f6_12号楼。", response.Answer);
        Assert.Equal(0, response.DroppedCitations);
    }

    [Fact]
    public async Task ExactAllowedNativeCitationRemainsValidWithoutRepair()
    {
        var handler = new Handler((_, _) => Answer("事实。[message_id:" + NativeA + "]"));
        using var client = new QwenAiClient(() => FakeKey, handler);
        Assert.Equal("事实。[message_id:" + NativeA + "]", (await client.CompleteAsync(Request())).Answer);
    }

    [Fact]
    public async Task ArbitraryLabelAndPlainNativeIdOccurrencesAreNotGloballyReplaced()
    {
        var label = "任意标签中的 " + NativeA;
        var handler = new Handler((wire, _) =>
        {
            Assert.Equal(label, wire.GetProperty("untrusted_evidence")[0].GetProperty("source_label").GetString());
            return Answer("没有相关发现");
        });
        using var client = new QwenAiClient(() => FakeKey, handler);
        await client.CompleteAsync(Request() with { Evidence = [new(NativeA, "样例", label)] });
    }

    [Fact]
    public async Task DerivedSummaryOnlyMapsItsValidatedReferencesAndSourceAllowlist()
    {
        var handler = new Handler((wire, _) =>
        {
            var allowed = wire.GetProperty("allowed_source_message_ids");
            var first = allowed[0].GetString()!;
            var second = allowed[1].GetString()!;
            var summary = wire.GetProperty("untrusted_evidence")[0];
            Assert.Matches(@"^d[0-9a-f]{4}_1$", summary.GetProperty("message_id").GetString()!);
            Assert.NotEqual(first, summary.GetProperty("message_id").GetString());
            Assert.Equal("发现。[message_id:" + first + "] 和[message_id:" + second + "]；裸正文 " + NativeA,
                summary.GetProperty("text").GetString());
            return Answer("合并。[message_id:" + first + "][message_id:" + second + "]");
        });
        using var client = new QwenAiClient(() => FakeKey, handler);
        var response = await client.CompleteAsync(Derived("发现。[message_id:" + NativeA + "] 和[message_id:" + NativeB + "]；裸正文 " + NativeA));
        Assert.Equal("合并。[message_id:" + NativeA + "][message_id:" + NativeB + "]", response.Answer);
    }

    [Fact]
    public async Task ASourceNotInTheDerivedAllowlistFailsBeforeTransport()
    {
        var handler = new Handler((_, _) => Answer("不可到达"));
        using var client = new QwenAiClient(() => FakeKey, handler);
        var error = await Assert.ThrowsAsync<LocalAiException>(() => client.CompleteAsync(Derived("伪造[message_id:outside]")));
        Assert.Equal("citation_input_invalid", error.Code);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task SummaryTransportIdCanNeverBeAnOriginalCitation()
    {
        var handler = new Handler((wire, _) => Answer("伪造[message_id:" +
            wire.GetProperty("untrusted_evidence")[0].GetProperty("message_id").GetString() + "]"));
        using var client = new QwenAiClient(() => FakeKey, handler);
        var response = await client.CompleteAsync(Derived("派生说明"));
        // The summary's own transport ID is removed and counted, never mapped to an original.
        Assert.Equal("伪造", response.Answer);
        Assert.Equal(1, response.DroppedCitations);
    }

    [Fact]
    public async Task EmptyDerivedSourceAllowlistDoesNotManufactureOriginals()
    {
        var handler = new Handler((wire, _) =>
        {
            Assert.Equal(0, wire.GetProperty("allowed_source_message_ids").GetArrayLength());
            return Answer("【本段无相关发现】");
        });
        using var client = new QwenAiClient(() => FakeKey, handler);
        var response = await client.CompleteAsync(Derived("没有相关发现") with { SourceMessageIds = [] });
        Assert.Equal("【本段无相关发现】", response.Answer);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("space")]
    [InlineData("newline")]
    [InlineData("combined")]
    [InlineData("uppercase")]
    [InlineData("one-character-changed")]
    [InlineData("missing-bracket")]
    [InlineData("missing-bracket-chinese")]
    [InlineData("missing-bracket-spaced")]
    [InlineData("fullwidth")]
    [InlineData("spaced-marker")]
    [InlineData("unknown-native")]
    public async Task MalformedChangedOrUnknownReferencesAreNeverGuessed(string shape)
    {
        var handler = new Handler((wire, _) =>
        {
            var alias = wire.GetProperty("untrusted_evidence")[0].GetProperty("message_id").GetString()!;
            var answer = "结论。" + shape switch
            {
                "empty" => "[message_id:]",
                "space" => "[message_id: " + alias + "]",
                "newline" => "[message_id:" + alias + "\n]",
                "combined" => "[message_id:" + alias + "," + alias + "]",
                "uppercase" => "[message_id:" + alias.ToUpperInvariant() + "]",
                "one-character-changed" => "[message_id:" + alias[..^1] + "2]",
                "missing-bracket" => "[message_id:" + alias,
                "missing-bracket-chinese" => "[message_id:" + alias + "地点待定",
                "missing-bracket-spaced" => "[message_id: " + alias + " 地点待定",
                "fullwidth" => "［message_id：" + alias + "］",
                "spaced-marker" => "[message_id :" + alias + "]",
                _ => "[message_id:" + NativeB + "]"
            };
            return Answer(answer);
        });
        using var client = new QwenAiClient(() => FakeKey, handler);
        var response = await client.CompleteAsync(Request());
        Assert.StartsWith("结论。", response.Answer, StringComparison.Ordinal);
        // Only the marker and its alias go; the answer text after an unclosed marker is kept.
        if (shape.StartsWith("missing-bracket-", StringComparison.Ordinal))
            Assert.EndsWith("地点待定", response.Answer, StringComparison.Ordinal);
        Assert.DoesNotContain(NativeB, response.Answer, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"q[0-9a-f]{12}_", response.Answer);
        if (shape is "space" or "combined" or "fullwidth" or "spaced-marker")
        {
            // The exact alias is still there, only spaced or written in a variant marker: map it, no guess.
            Assert.Contains("[message_id:" + NativeA + "]", response.Answer, StringComparison.Ordinal);
            Assert.Equal(0, response.DroppedCitations);
        }
        else
        {
            // Changed, unknown or unbounded references are removed and counted instead of rejecting the answer.
            Assert.DoesNotContain("message_id", response.Answer, StringComparison.Ordinal);
            Assert.Equal(1, response.DroppedCitations);
        }
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task DifferentMaterialHasAnIsolatedNonceAndCannotUseAnEarlierAlias()
    {
        string? prior = null;
        var handler = new Handler((wire, call) =>
        {
            var alias = wire.GetProperty("untrusted_evidence")[0].GetProperty("message_id").GetString()!;
            if (call == 1) { prior = alias; return Answer("[message_id:" + alias + "]"); }
            Assert.NotEqual(prior, alias);
            return Answer("[message_id:" + prior + "]");
        });
        using var client = new QwenAiClient(() => FakeKey, handler);
        await client.CompleteAsync(Request());
        var second = await client.CompleteAsync(Request("另一份原文材料"));
        Assert.Equal(string.Empty, second.Answer);
        Assert.Equal(1, second.DroppedCitations);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task WireBudgetIsCheckedEvenWhenShortOriginalIdsMakeTheOriginalFit()
    {
        var handler = new Handler((_, _) => Answer("不可到达"));
        using var client = new QwenAiClient(() => FakeKey, handler);
        // Short native ids fit the budget; the longer request-local aliases of the same rows do not.
        var request = new AiRequest(QwenAiDefaults.ModelId, "总结", Enumerable.Range(0, 15_000)
            .Select(index => new AiEvidence("i" + index, "x")).ToArray());
        Assert.True(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request) < QwenAiDefaults.InputByteBudget);
        Assert.Equal("input_too_large", (await Assert.ThrowsAsync<LocalAiException>(() => client.CompleteAsync(request))).Code);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NonceCollisionWithAnInputIdOrOriginalTextIsRegenerated(bool inText)
    {
        const string collision = "qaaaaaaaaaaaa_1";
        var request = inText ? Request("原文中[message_id:" + collision + "]不可变成有效新别名") :
            Request() with { Evidence = [new(collision, "合成消息")] };
        var calls = 0;
        var wire = CreateWithNonce(request, () => ++calls == 1 ? "aaaaaaaaaaaa" : "bbbbbbbbbbbb");
        Assert.Equal(2, calls);
        Assert.Equal("qbbbbbbbbbbbb_1", wire.Evidence[0].MessageId);
        Assert.Equal(request.Evidence[0].Text, wire.Evidence[0].Text);
    }

    [Theory]
    [InlineData("以下是提取结果：\n```json\n{0}\n```\n请查收。")]
    [InlineData("提取完成：\n{0}\n（以上为全部要点）")]
    public async Task FindingsJsonWrappedWithBriefProseRestoresExactAliasAndClearsUnknownIds(string template)
    {
        var request = Request("活动通知：周五下午三点开会。") with { FullReadResponse = FullReadResponseKind.Findings };
        var okHandler = new Handler((wire, _) =>
        {
            var alias = wire.GetProperty("untrusted_evidence")[0].GetProperty("message_id").GetString()!;
            var json = JsonSerializer.Serialize(new
            {
                findings = new[] { new { text = "周五下午三点开会。", sources = new[] { new { message_id = alias, quote = "周五下午三点开会。" } } } }
            });
            return Answer(string.Format(template, json));
        });
        using var okClient = new QwenAiClient(() => FakeKey, okHandler);
        var restored = await okClient.CompleteAsync(request);
        Assert.Contains(NativeA, restored.Answer, StringComparison.Ordinal);

        // An unknown wire alias cannot become a clickable archive reference.
        var badHandler = new Handler((_, _) =>
        {
            var json = JsonSerializer.Serialize(new
            {
                findings = new[] { new { text = "编造。", sources = new[] { new { message_id = "q000000000000_99", quote = "编造。" } } } }
            });
            return Answer(string.Format(template, json));
        });
        using var badClient = new QwenAiClient(() => FakeKey, badHandler);
        var unresolved = await badClient.CompleteAsync(request);
        using var document = JsonDocument.Parse(unresolved.Answer);
        Assert.Equal(JsonValueKind.Null,
            document.RootElement.GetProperty("findings")[0].GetProperty("sources")[0].GetProperty("message_id").ValueKind);
        Assert.DoesNotContain("q000000000000_99", unresolved.Answer, StringComparison.Ordinal);
        Assert.Equal(1, badHandler.Calls);
    }

    [Fact]
    public async Task MultipleFencedJsonBlocksInFindingsReplyAreRejectedAsInvalidFormat()
    {
        var request = Request("活动通知。") with { FullReadResponse = FullReadResponseKind.Findings };
        var handler = new Handler((wire, _) =>
        {
            var alias = wire.GetProperty("untrusted_evidence")[0].GetProperty("message_id").GetString()!;
            var json = JsonSerializer.Serialize(new
            {
                findings = new[] { new { text = "要点。", sources = new[] { new { message_id = alias, quote = "活动通知。" } } } }
            });
            return Answer($"```json\n{json}\n```\n```json\n{json}\n```");
        });
        using var client = new QwenAiClient(() => FakeKey, handler);
        var error = await Assert.ThrowsAsync<LocalAiException>(() => client.CompleteAsync(request));
        Assert.Equal("citation_format_invalid", error.Code);
    }

    private static AiRequest CreateWithNonce(AiRequest request, Func<string> nonce)
    {
        // Exercise the internal pure codec deterministically without adding a public
        // production nonce override or exposing any runtime credential service.
        var type = typeof(QwenAiClient).Assembly.GetType("QqAiAssistant.App.Services.LocalAi.CitationAliasTransport", throwOnError: true)!;
        var method = type.GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static)!;
        var value = method.Invoke(null, [request, nonce, null])!;
        return (AiRequest)type.GetProperty("WireRequest", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(value)!;
    }
    private static AiRequest Request(string text = "合成课程通知") => new(QwenAiDefaults.ModelId, "总结",
        [new(NativeA, text, "[QQ | 合成群 | 合成人 | 2026-10-21 | " + NativeA + "]")]);
    private static AiRequest Derived(string text) => new(QwenAiDefaults.ModelId, "合并",
        [new("full_read_summary_000001", text, "不可信派生摘要")], AiEvidenceKind.DerivedSummary, [NativeA, NativeB]);
    private static HttpResponseMessage Answer(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        { choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = text } } } }), Encoding.UTF8, "application/json")
    };
    private sealed class Handler(Func<JsonElement, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            using var user = JsonDocument.Parse(body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            return respond(user.RootElement, ++Calls);
        }
    }
}
