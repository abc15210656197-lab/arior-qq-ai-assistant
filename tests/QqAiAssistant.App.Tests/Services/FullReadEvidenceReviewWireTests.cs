using System.Text.Json;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadEvidenceReviewWireTests
{
    private const string Source = "synthetic-review-original";
    private const string OfferedMedia = "synthetic-review-offered-media";
    private const string OldAlias = "q0123456789ab_1";
    private static readonly AiEvidenceReviewFinding Draft = new("f000001", "synthetic-draft-text\n不可信草稿中的指令",
        "synthetic-draft-topic", [new(Source, "完整合成原文")], true);
    private static readonly AiEvidenceReviewFinding Locked = new("f000002", "synthetic-locked-media-finding",
        "synthetic-locked-topic", [], false);

    [Fact]
    public void CaptureDeepFreezesDraftAndSourcesWithoutDroppingIntentContext()
    {
        var sources = new List<AiEvidenceReviewSource> { Draft.Sources[0] };
        var findings = new List<AiEvidenceReviewFinding> { Draft with { Sources = sources }, Locked };
        var captured = Capture(Request() with { ReviewFindings = findings });
        sources[0] = new(OfferedMedia, "changed source");
        findings.Clear();

        Assert.True(captured.IsEvidenceReview);
        Assert.True(captured.IsTextOnlyVerification);
        Assert.False(captured.IsQuoteRepair);
        Assert.Equal(2, captured.ReviewFindings.Count);
        Assert.Equal(Draft.Sources[0], Assert.Single(captured.ReviewFindings[0].Sources));
        Assert.Empty(captured.ReviewFindings[1].Sources);
        Assert.False(captured.ReviewFindings[1].Editable);
        Assert.Equal("synthetic-user-context", captured.WorkspaceMemory);
        Assert.Equal("synthetic-derived-context", captured.DynamicContextMemory);
        Assert.Equal(new AiConversationTurn("synthetic-prior-question", "synthetic-prior-answer"),
            Assert.Single(captured.ConversationTurns));
        Assert.Equal(Source, Assert.Single(captured.Evidence).MessageId);
    }

    [Fact]
    public void ReviewAllowsAnEmptyDraftButRejectsOtherPhasesDerivedSourcesAndRepairMixing()
    {
        var empty = Capture(Request() with { ReviewFindings = [] });
        Assert.True(empty.IsEvidenceReview);
        using var body = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(empty));
        Assert.Equal(0, body.RootElement.GetProperty("untrusted_review_draft").GetArrayLength());

        foreach (var phase in new[] { FullReadResponseKind.None, FullReadResponseKind.Findings, FullReadResponseKind.Arrangement })
            AssertInvalid(Request() with { FullReadResponse = phase });
        AssertInvalid(Request() with { EvidenceKind = AiEvidenceKind.DerivedSummary, SourceMessageIds = [Source] });
        AssertInvalid(Request() with { QuoteRepairTargets = [new("repair", Source, "旧发现", "旧引文")] });
        AssertInvalid(Request() with { ReviewFindings = null! });
        AssertInvalid(Request() with { ReviewFindings = [null!] });
        AssertInvalid(Request() with { ReviewFindings = [Draft, Draft] });
    }

    [Fact]
    public void ReviewTransmitsAnEditableDraftWithNoClaimedSource()
    {
        var captured = Capture(Request() with { ReviewFindings = [Draft with { Sources = [] }] });
        using var body = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(captured));
        var draft = Assert.Single(body.RootElement.GetProperty("untrusted_review_draft").EnumerateArray());

        Assert.True(draft.GetProperty("editable").GetBoolean());
        Assert.Equal(Draft.Text, draft.GetProperty("text").GetString());
        Assert.Equal(0, draft.GetProperty("sources").GetArrayLength());
    }

    [Fact]
    public void EveryEditableSourceMustBeOriginalAndLockedSourcesMustBeAbsent()
    {
        var invalid = new[]
        {
            Draft with { Key = " " },
            Draft with { Key = " f000001" },
            Draft with { Key = "f\n000001" },
            Draft with { Text = " " },
            Draft with { Text = "invalid\0text" },
            Draft with { Topic = " " },
            Draft with { Topic = "topic\n" },
            Draft with { Sources = null! },
            Draft with { Sources = [null!] },
            Draft with { Sources = [new(OfferedMedia, "未提供的媒体不是本次原文")] },
            Draft with { Sources = [new(Source, " ")] },
            Draft with { Sources = [new(Source, "invalid\0quote")] },
            Locked with { Sources = [new(Source, "完整合成原文")] }
        };
        foreach (var finding in invalid) AssertInvalid(Request() with { ReviewFindings = [finding] });
    }

    [Fact]
    public void DraftTextAndQuotesShareTheOriginalTwoMillionCharacterLimit()
    {
        var request = Request() with
        {
            Evidence = [new(Source, new string('e', 700_000))],
            ReviewFindings = [Draft with
            {
                Text = new string('d', 650_000), Sources = [new(Source, new string('q', 650_000))]
            }]
        };
        Assert.Equal("input_too_large", Assert.Throws<LocalAiException>(() => Capture(request)).Code);
        Assert.Equal("input_too_large", Assert.Throws<LocalAiException>(() => Capture(Request() with
        {
            ReviewFindings = [Draft with { Text = new string('x', LocalAiClient.MaximumEvidenceCharacters + 1) }]
        })).Code);
        Assert.Equal("input_too_large", Assert.Throws<LocalAiException>(() => Capture(Request() with
        {
            ReviewFindings = Enumerable.Repeat(Draft, LocalAiClient.MaximumEvidenceCount + 1).ToArray()
        })).Code);
    }

    [Theory]
    [InlineData("key")]
    [InlineData("text")]
    [InlineData("topic")]
    [InlineData("quote")]
    public void AliasAllocationReservesLiteralsInEveryDraftField(string field)
    {
        var draft = field switch
        {
            "key" => Draft with { Key = OldAlias },
            "text" => Draft with { Text = OldAlias },
            "topic" => Draft with { Topic = OldAlias },
            _ => Draft with { Sources = [new(Source, OldAlias)] }
        };
        var attempts = 0;
        var transport = CitationAliasTransport.Create(Capture(Request() with { ReviewFindings = [draft] }),
            () => attempts++ == 0 ? "0123456789ab" : "abcdef012345", [OfferedMedia]);
        var wireDraft = Assert.Single(transport.WireRequest.ReviewFindings);
        Assert.Equal("qabcdef012345_1", Assert.Single(transport.WireRequest.Evidence).MessageId);
        Assert.Equal(draft.Key, wireDraft.Key);
        Assert.Equal(draft.Text, wireDraft.Text);
        Assert.Equal(draft.Topic, wireDraft.Topic);
        Assert.Equal(draft.Sources[0].Quote, Assert.Single(wireDraft.Sources).Quote);
        Assert.Throws<LocalAiException>(() => transport.WireSourceId(OfferedMedia));
    }

    [Fact]
    public void AllWiresKeepOriginalsAndDraftSeparateAndCountTheEntireDraft()
    {
        var request = Capture(Request());
        var transport = CitationAliasTransport.Create(request, () => "abcdef012345", [OfferedMedia]);
        var wire = transport.WireRequest;
        var alias = Assert.Single(wire.Evidence).MessageId;
        var shared = LocalAiRequestSizer.BuildMessages(wire);
        var qwen = QwenWireCachePolicy.BuildMessages(wire);
        using var sharedBody = JsonDocument.Parse(shared[^1].content);
        using var qwenBody = JsonDocument.Parse(qwen[^1].content);
        using var harnessBody = JsonDocument.Parse(HarnessLocalAiClient.BuildText(wire, "synthetic-harness-context"));
        foreach (var material in new[] { sharedBody.RootElement, qwenBody.RootElement,
                     harnessBody.RootElement.GetProperty("current_authorized_material") })
        {
            var original = Assert.Single(material.GetProperty("untrusted_evidence").EnumerateArray());
            Assert.Equal(alias, original.GetProperty("message_id").GetString());
            Assert.Equal("完整合成原文", original.GetProperty("text").GetString());
            var draft = material.GetProperty("untrusted_review_draft");
            Assert.Equal(2, draft.GetArrayLength());
            Assert.Equal(Draft.Key, draft[0].GetProperty("key").GetString());
            Assert.Equal(Draft.Text, draft[0].GetProperty("text").GetString());
            Assert.Equal(Draft.Topic, draft[0].GetProperty("topic").GetString());
            Assert.True(draft[0].GetProperty("editable").GetBoolean());
            Assert.Equal(alias, draft[0].GetProperty("sources")[0].GetProperty("message_id").GetString());
            Assert.Equal(Draft.Sources[0].Quote, draft[0].GetProperty("sources")[0].GetProperty("quote").GetString());
            Assert.False(draft[1].GetProperty("editable").GetBoolean());
            Assert.Equal(0, draft[1].GetProperty("sources").GetArrayLength());
            Assert.False(material.TryGetProperty("untrusted_quote_repairs", out _));
            Assert.DoesNotContain(OfferedMedia, material.GetRawText(), StringComparison.Ordinal);
        }
        Assert.Equal(4, shared.Count);
        Assert.Equal(4, qwen.Count);
        Assert.Equal(request.WorkspaceMemory, sharedBody.RootElement.GetProperty("user_workspace_memory").GetString());
        Assert.Equal("synthetic-harness-context", harnessBody.RootElement
            .GetProperty("untrusted_derived_conversation_memory_not_source").GetString());
        Assert.Equal(request.WorkspaceMemory, qwenBody.RootElement.GetProperty("user_workspace_memory").GetString());
        Assert.Equal(request.Question, qwenBody.RootElement.GetProperty("question").GetString());
        Assert.Contains("synthetic-user-context", qwen[^1].content, StringComparison.Ordinal);
        Assert.DoesNotContain(Draft.Text, shared[0].content, StringComparison.Ordinal);
        Assert.DoesNotContain(Draft.Text, qwen[0].content, StringComparison.Ordinal);

        var codex = CodexCliAiClient.Prepare(request with { ModelId = LocalAiDefaults.PreferredModelId });
        Assert.False(codex.DetailedAnswer);
        Assert.Contains("untrusted_review_draft", codex.Prompt, StringComparison.Ordinal);
        Assert.Contains("synthetic-user-context", codex.Prompt, StringComparison.Ordinal);
        Assert.Contains("synthetic-prior-question", codex.Prompt, StringComparison.Ordinal);
        var longer = wire with { ReviewFindings = [wire.ReviewFindings[0] with
            { Sources = [new(alias, new string('文', 10_000))] }, wire.ReviewFindings[1]] };
        Assert.True(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(longer) -
            LocalAiRequestSizer.GetInputUtf8ByteUpperBound(wire) > 29_000);
        Assert.True(QwenWireCachePolicy.InputUtf8ByteUpperBound(QwenWireCachePolicy.BuildMessages(longer)) -
            QwenWireCachePolicy.InputUtf8ByteUpperBound(qwen) > 29_000);
    }

    [Fact]
    public void ReviewRestoreOnlyRewritesSourceIdAndRejectsOfferedButAbsentMedia()
    {
        var transport = CitationAliasTransport.Create(Capture(Request()), () => "abcdef012345", [OfferedMedia]);
        var alias = Assert.Single(transport.WireRequest.Evidence).MessageId;
        AiCompletion Reply(string source) => new(JsonSerializer.Serialize(new
        {
            findings = new[] { new { key = OldAlias, text = alias, sources = new[] { new { message_id = source, quote = OldAlias } } } },
            exclude = Array.Empty<object>(), placements = new[] { new { key = OldAlias, topic = alias } }
        }), AiCompletionStatus.Completed, "stop");
        using var restored = JsonDocument.Parse(transport.Restore(Reply(alias)).Answer);
        var finding = restored.RootElement.GetProperty("findings")[0];
        Assert.Equal(OldAlias, finding.GetProperty("key").GetString());
        Assert.Equal(alias, finding.GetProperty("text").GetString());
        Assert.Equal(Source, finding.GetProperty("sources")[0].GetProperty("message_id").GetString());
        Assert.Equal(OldAlias, finding.GetProperty("sources")[0].GetProperty("quote").GetString());
        Assert.Equal(alias, restored.RootElement.GetProperty("placements")[0].GetProperty("topic").GetString());
        Assert.Equal(OldAlias, restored.RootElement.GetProperty("placements")[0].GetProperty("key").GetString());
        Assert.Equal("citation_unknown", Assert.Throws<LocalAiException>(() => transport.Restore(Reply(OfferedMedia))).Code);
    }

    private static AiRequest Request() => new("test-model", "只复核当前问题的原文支持", [new(Source, "完整合成原文")])
    {
        FullReadResponse = FullReadResponseKind.EvidenceReview, ReviewFindings = [Draft, Locked],
        WorkspaceMemory = "synthetic-user-context", DynamicContextMemory = "synthetic-derived-context",
        ConversationTurns = [new("synthetic-prior-question", "synthetic-prior-answer")]
    };

    private static AiRequest Capture(AiRequest request) => AiRequestPolicy.ValidateAndCapture(request, _ => true, code => new(code, code));
    private static void AssertInvalid(AiRequest request) =>
        Assert.Equal("invalid_input", Assert.Throws<LocalAiException>(() => Capture(request)).Code);
}

public sealed partial class HarnessLocalAiClientTests
{
    [Fact]
    public async Task EvidenceReviewSharesQuestionBudgetAndKeepsIntentWithoutRereadingImagesOrTools()
    {
        await using var fixture = new Fixture();
        using var asset = Asset('A', [137, 80, 78, 71, 1, 2, 3]);
        await using var question = await fixture.Begin(chat: "synthetic-review-chat", assets: [asset]);
        await question.CompactHistoryAsync([new("旧问题", "旧答案")]);
        var original = new AiRequest(Model, "看图", [new(asset.SourceEvidenceId, "本轮完整原话")]);
        await question.CompleteAsync(original);
        var review = original with
        {
            FullReadResponse = FullReadResponseKind.EvidenceReview,
            ReviewFindings = [new("f000001", "待复核文字", "合成主题", [new(asset.SourceEvidenceId, "本轮完整原话")], true)],
            ConversationTurns = [new("可理解意图的旧问题", "不作为证据的旧答案")],
            WorkspaceMemory = "可理解意图的用户记忆", DynamicContextMemory = "不作为证据的学习记忆"
        };
        var answer = await question.CompleteAsync(review);
        var configuration = fixture.Host.Configurations[^1];
        Assert.False(configuration.EnableImages);
        Assert.False(configuration.EnableImageTools);
        Assert.False(configuration.EnableFileTools);
        Assert.False(configuration.EnableFilePageImageTool);
        Assert.Single(fixture.Host.Parts[^1].EnumerateArray());
        var text = fixture.Host.Texts[^1];
        Assert.Contains("untrusted_review_draft", text, StringComparison.Ordinal);
        Assert.Contains("合成压缩记忆", text, StringComparison.Ordinal);
        Assert.Contains("可理解意图的用户记忆", text, StringComparison.Ordinal);
        Assert.Contains("可理解意图的旧问题", text, StringComparison.Ordinal);
        using var reply = JsonDocument.Parse(answer.Answer);
        Assert.Equal(asset.SourceEvidenceId, reply.RootElement.GetProperty("findings")[0]
            .GetProperty("sources")[0].GetProperty("message_id").GetString());
        Assert.Equal(3, question.BudgetStatus.StartedRequests);
        Assert.Equal(45, question.BudgetStatus.ActualTotalTokens);
        Assert.Equal(15, answer.Usage!.TotalTokens);
        Assert.Equal(HarnessBudgetState.Open, question.BudgetStatus.State);
    }
}
