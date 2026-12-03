using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicRuleModuleRequestTests
{
    private const string Original = "请填写本次课程确认表。";
    private const string UnknownRuleOnly = """[{"source":"m1","request_rule_modules":["unknown_rule"]}]""";
    private const string CompletedRow = """
        {"source":"m1","disposition":"actionable","decision_reason":"要求填写确认表。","items":[{"title":"课程确认表","kind":"task","evidence":"请填写本次课程确认表。","change":"create","date":null,"time":null,"end_time":null}]}
        """;

    [Theory]
    [InlineData("official")]
    [InlineData("community")]
    [InlineData("chronological")]
    public async Task PlainExtractionOffersSevenRulesAndCompletesInOneCall(string mode)
    {
        var client = new ScriptedClient("[" + CompletedRow + "]");
        var result = await Extract(mode, client);

        Assert.Equal(Original, Assert.Single(result["original"]).Evidence);
        var request = Assert.Single(client.Requests);
        var instructions = Assert.Single(LocalAiRequestSizer.BuildMessages(request), message => message.role == "system").content;
        foreach (var id in new[] { "linked_material", "learned_relevance", "lookup_repair", "pending_questions",
                     "open_fragments", "group_reading", "recheck_existing" })
            Assert.Contains(id, instructions, StringComparison.Ordinal);
        Assert.Contains("request_rule_modules", instructions, StringComparison.Ordinal);
        Assert.Null(request.AcademicBatchExtraRules);
    }

    [Theory]
    [InlineData("official")]
    [InlineData("community")]
    [InlineData("chronological")]
    public async Task MissingRuleArrivesWithOriginalEvidenceBeforeExtractionIsSettled(string mode)
    {
        // A repeated ID and an unknown ID accompany a real request. The second answer still names
        // the delivered rule, so a reader which treats an acknowledged request as new would loop.
        var client = new ScriptedClient(
            """[{"source":"m1","request_rule_modules":["linked_material","linked_material","unknown_rule"]}]""",
            FinalAnswerWithRequests("linked_material"));

        var result = await Extract(mode, client);

        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(Original, Assert.Single(result["original"]).Evidence);
        Assert.Empty(result.Lookups);
        Assert.Empty(result.Failures);
        Assert.Equal(0, result.RepairRequested);
        Assert.Equal(2, result.Composition?.Calls);
        Assert.Equal(2, result.TokenUsage?.Requests);
        Assert.Equal(20L, result.TokenUsage?.InputTokens);
        using var first = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(client.Requests[0]));
        using var second = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(client.Requests[1]));
        Assert.False(first.RootElement.TryGetProperty("batch_extra_rules", out _));
        Assert.Equal(AcademicExtractionPrompt.LinkedMaterialRules.Trim(),
            second.RootElement.GetProperty("batch_extra_rules").GetString()?.Trim());
        foreach (var key in new[] { "untrusted_evidence", "saved_items_for_comparison" })
            Assert.Equal(first.RootElement.GetProperty(key).GetRawText(), second.RootElement.GetProperty(key).GetRawText());
        var source = Assert.Single(second.RootElement.GetProperty("untrusted_evidence").EnumerateArray());
        Assert.Equal(Original, source.GetProperty("text").GetString());
        Assert.False(second.RootElement.TryGetProperty("repair_feedback", out _));
        Assert.False(second.RootElement.TryGetProperty("lookup_status", out _));
    }

    [Theory]
    [InlineData("official")]
    [InlineData("community")]
    [InlineData("chronological")]
    public async Task UnknownAndAlreadySuppliedRulesLeaveAValidFinalAnswerUsable(string mode)
    {
        var client = new ScriptedClient(FinalAnswerWithRequests("nonexistent", "lookup_repair"));
        var result = await Extract(mode, client, lookupStatus: "已核对原文。");

        var request = Assert.Single(client.Requests);
        Assert.Equal(AcademicExtractionPrompt.RepairAndLookupModule.Trim(), request.AcademicBatchExtraRules?.Trim());
        Assert.Equal(Original, Assert.Single(result["original"]).Evidence);
        Assert.Empty(result.Lookups);
        Assert.Empty(result.Failures);
    }

    [Theory]
    [InlineData("community")]
    [InlineData("chronological")]
    public async Task DuplicateFinalRowsStillRequestTheSameRuleModule(string mode)
    {
        var row = FinalAnswerWithRequests("linked_material")[1..^1];
        var client = new ScriptedClient($"[{row},{row}]", $"[{CompletedRow}]");

        var result = await Extract(mode, client);

        Assert.Equal(Original, Assert.Single(result["original"]).Evidence);
        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(AcademicExtractionPrompt.LinkedMaterialRules.Trim(), client.Requests[1].AcademicBatchExtraRules?.Trim());
    }

    [Theory]
    [InlineData("community")]
    [InlineData("chronological")]
    public async Task MalformedDuplicateFinalRowsCannotRequestAnotherModelCall(string mode)
    {
        var row = FinalAnswerWithRequests("linked_material")[1..^1]
            .Replace("\"items\":", "\"run\":\"tool\",\"items\":", StringComparison.Ordinal);
        var client = new ScriptedClient($"[{row},{row}]");

        await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => Extract(mode, client));

        Assert.Single(client.Requests);
    }

    [Theory]
    [InlineData("linked_material", AcademicExtractionPrompt.LinkedMaterialRules)]
    [InlineData("learned_relevance", AcademicExtractionPrompt.RelevanceRuleModule)]
    [InlineData("lookup_repair", AcademicExtractionPrompt.RepairAndLookupModule)]
    [InlineData("pending_questions", AcademicExtractionPrompt.ResolveQuestionModule)]
    [InlineData("open_fragments", AcademicExtractionPrompt.OpenFragmentsModule)]
    [InlineData("group_reading", AcademicExtractionPrompt.UserReadingRuleModule)]
    [InlineData("recheck_existing", AcademicExtractionPrompt.RecheckExisting)]
    public async Task EachCatalogIdDeliversOnlyItsOwnDetailedInstructions(string id, string expected)
    {
        var client = new ScriptedClient(
            JsonSerializer.Serialize(new[] { new { source = "m1", request_rule_modules = new[] { id } } }),
            "[" + CompletedRow + "]");
        var result = await Extract("official", client);

        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(expected.Trim(), client.Requests[1].AcademicBatchExtraRules?.Trim());
        Assert.Equal(Original, Assert.Single(result["original"]).Evidence);
    }

    [Fact]
    public async Task MultipleNewRulesArriveTogetherAlongsideThePreselectedRule()
    {
        var client = new ScriptedClient(
            """[{"source":"m1","request_rule_modules":["group_reading","lookup_repair","linked_material"]}]""",
            "[" + CompletedRow + "]");
        await Extract("community", client, lookupStatus: "已核对原文。");

        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(AcademicExtractionPrompt.RepairAndLookupModule.Trim(), client.Requests[0].AcademicBatchExtraRules?.Trim());
        var details = Assert.IsType<string>(client.Requests[1].AcademicBatchExtraRules);
        foreach (var rule in new[] { AcademicExtractionPrompt.UserReadingRuleModule, AcademicExtractionPrompt.LinkedMaterialRules,
                     AcademicExtractionPrompt.RepairAndLookupModule })
            Assert.Equal(2, details.Split(rule.Trim(), StringSplitOptions.None).Length);
        Assert.DoesNotContain(AcademicExtractionPrompt.RecheckExisting.Trim(), details, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("official")]
    [InlineData("community")]
    [InlineData("chronological")]
    public async Task UnknownRequestOnlyGetsOneExplicitOpportunityToReturnAFinalAnswer(string mode)
    {
        var client = new ScriptedClient(UnknownRuleOnly, "[" + CompletedRow + "]");
        var result = await Extract(mode, client);

        Assert.Equal(2, client.Requests.Count);
        using var first = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(client.Requests[0]));
        using var next = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(client.Requests[1]));
        var instructions = next.RootElement.GetProperty("batch_extra_rules").GetString();
        Assert.Equal(AcademicRuleModules.FinishWithoutAdditions, instructions);
        Assert.Equal(first.RootElement.GetProperty("untrusted_evidence").GetRawText(),
            next.RootElement.GetProperty("untrusted_evidence").GetRawText());
        Assert.Equal(Original, Assert.Single(result["original"]).Evidence);
        Assert.Equal(0, result.RepairRequested);
    }

    [Theory]
    [InlineData("official")]
    [InlineData("community")]
    [InlineData("chronological")]
    public async Task RepeatingOnlyUnknownRequestsFailsInsteadOfMarkingTheNoticeRead(string mode)
    {
        var client = new ScriptedClient(UnknownRuleOnly, UnknownRuleOnly);
        await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => Extract(mode, client));
        Assert.Equal(2, client.Requests.Count);
    }

    [Theory]
    [InlineData("m1")]
    [InlineData("absent")]
    public async Task OnlyCurrentNoticeAliasesCanRequestRulesDuringAChronologicalRead(string source)
    {
        var client = new ScriptedClient(JsonSerializer.Serialize(new[]
            { new { source, request_rule_modules = new[] { "linked_material" } } }));
        var current = new AcademicNotice(new("current", "group", "课程群", DateTimeOffset.UnixEpoch, IsCommunity: true), Original);
        var previous = new AcademicNotice(current.Source with { MessageId = "previous", SentAtUtc = DateTimeOffset.UnixEpoch.AddDays(-1) }, "旧消息");
        var extractor = new AcademicNoticeExtractor(client);

        await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => extractor.ExtractCommunityChronologicalAsync(
            [current], [previous], default, null, null, LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort,
            (_, _) => { }, verifyWithAi: false));
        using var first = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(Assert.Single(client.Requests)));
        var transcript = Assert.Single(first.RootElement.GetProperty("untrusted_evidence").EnumerateArray(),
            row => row.GetProperty("kind").GetString() == "transcript");
        Assert.Equal("m1", transcript.GetProperty("message_id").GetString());
    }

    private static string FinalAnswerWithRequests(params string[] ids)
    {
        var row = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(CompletedRow)!;
        row["request_rule_modules"] = JsonSerializer.SerializeToElement(ids);
        return JsonSerializer.Serialize(new[] { row });
    }

    private static async Task<AcademicExtractionResult> Extract(string mode, ScriptedClient client, string? lookupStatus = null)
    {
        var notice = new AcademicNotice(new("original", "group", "课程群", DateTimeOffset.UnixEpoch,
            IsCommunity: mode != "official"), Original) { LookupStatus = lookupStatus };
        var extractor = new AcademicNoticeExtractor(client);
        var result = await (mode switch
        {
            "official" => extractor.ExtractAsync([notice], verifyWithAi: false),
            "community" => extractor.ExtractCommunityAsync([notice], verifyWithAi: false),
            "chronological" => extractor.ExtractCommunityChronologicalAsync([notice], [], default, null, null,
                LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, (_, _) => { }, verifyWithAi: false),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        });
        return Assert.IsType<AcademicExtractionResult>(result);
    }

    private sealed class ScriptedClient(params string[] replies) : ILocalAiClient
    {
        public List<AiRequest> Requests { get; } = [];

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Assert.True(Requests.Count < replies.Length, "Unexpected additional model call.");
            var answer = replies[Requests.Count];
            Requests.Add(request);
            return Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop") { Usage = new(10, 2, 12) });
        }
    }
}
