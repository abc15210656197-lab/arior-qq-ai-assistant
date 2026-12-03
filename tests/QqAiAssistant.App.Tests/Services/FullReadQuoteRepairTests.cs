using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadQuoteRepairTests
{
    private static readonly AiEvidence[] Evidence =
    [
        new("source-one", "第一条完整原文。第一条补充条件。"),
        new("source-two", "第二条完整原文。第二条补充条件。")
    ];
    private static readonly IReadOnlySet<string> NoMedia = new HashSet<string>(StringComparer.Ordinal);
    private const string Original = """
        {"findings":[
          {"text":"不得改写的第一项","sources":[{"message_id":"source-one","quote":"第一条完整原文。"}]},
          {"text":"**不得改写的第二项**\n保留这行及条件。","sources":[
            {"message_id":"source-one","quote":"第一条补充条件。"},
            {"message_id":"source-two","quote":"不是连续原话的第二条概括"}]},
          {"text":"不得丢掉的第三项","sources":[{"message_id":"source-one","quote":"不存在的第一条概括"}]}],
         "sections":[{"title":"原来的编排","finding_ids":["3","1","2"]}]}
        """;

    [Fact]
    public void APlanContainsOnlyFailedQuoteTargetsAndKeepsPrivateDataOutOfTheGenericQuestion()
    {
        var plan = Assert.IsType<FullReadQuoteRepairPlan>(FullReadFindings.PrepareQuoteRepair(Original, Evidence, NoMedia));

        Assert.Equal(new[] { "r2s2", "r3s1" }, plan.Targets.Select(target => target.Key));
        Assert.Equal(new[] { 2, 3 }, plan.Targets.Select(target => target.FindingIndex));
        Assert.Equal(new[] { 2, 1 }, plan.Targets.Select(target => target.SourceIndex));
        Assert.Equal(new[] { "source-two", "source-one" }, plan.Targets.Select(target => target.MessageId));
        Assert.Contains("不可信", plan.Question);
        Assert.DoesNotContain("source-one", plan.Question);
        Assert.DoesNotContain("source-two", plan.Question);
        Assert.DoesNotContain(plan.Targets[0].FindingText, plan.Question);
        Assert.DoesNotContain(plan.Targets[0].InvalidQuote, plan.Question);
        Assert.Contains("不换来源", plan.Question);
        // Planning does not turn the original invalid reply into accepted findings.
        var nextId = 0;
        Assert.Throws<LocalAiException>(() => FullReadFindings.Parse(Original, Evidence, NoMedia, ref nextId));
        Assert.Equal(0, nextId);
    }

    [Fact]
    public void RepairChangesOnlyInvalidQuotesAndPreservesEveryOriginalFindingAndValidSource()
    {
        var plan = FullReadFindings.PrepareQuoteRepair(Original, Evidence, NoMedia)!;
        // A reversed repair order must not reorder the original findings or their sources.
        var reply = Reply(("r3s1", "source-one", "第一条完整原文。"), ("r2s2", "source-two", "第二条完整原文。"));

        var patched = FullReadFindings.ApplyQuoteRepair(plan, reply, Evidence, NoMedia);
        using var before = JsonDocument.Parse(Original);
        using var after = JsonDocument.Parse(patched);
        var beforeRows = before.RootElement.GetProperty("findings");
        var afterRows = after.RootElement.GetProperty("findings");
        Assert.Equal(beforeRows.GetArrayLength(), afterRows.GetArrayLength());
        for (var index = 0; index < beforeRows.GetArrayLength(); index++)
        {
            Assert.Equal(beforeRows[index].GetProperty("text").GetString(), afterRows[index].GetProperty("text").GetString());
            var oldSources = beforeRows[index].GetProperty("sources");
            var newSources = afterRows[index].GetProperty("sources");
            Assert.Equal(oldSources.GetArrayLength(), newSources.GetArrayLength());
            for (var sourceIndex = 0; sourceIndex < oldSources.GetArrayLength(); sourceIndex++)
                Assert.Equal(oldSources[sourceIndex].GetProperty("message_id").GetString(), newSources[sourceIndex].GetProperty("message_id").GetString());
        }
        Assert.True(JsonElement.DeepEquals(beforeRows[0], afterRows[0]));
        Assert.True(JsonElement.DeepEquals(beforeRows[1].GetProperty("sources")[0], afterRows[1].GetProperty("sources")[0]));
        Assert.True(JsonElement.DeepEquals(before.RootElement.GetProperty("sections"), after.RootElement.GetProperty("sections")));
        Assert.Equal("第二条完整原文。", afterRows[1].GetProperty("sources")[1].GetProperty("quote").GetString());
        Assert.Equal("第一条完整原文。", afterRows[2].GetProperty("sources")[0].GetProperty("quote").GetString());
        var nextId = 10;
        var accepted = FullReadFindings.Parse(patched, Evidence, NoMedia, ref nextId);
        Assert.Equal(13, nextId);
        Assert.Equal(3, accepted.Findings.Count);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("duplicate")]
    [InlineData("changed-key")]
    [InlineData("changed-source")]
    [InlineData("bad-quote")]
    [InlineData("outside-source")]
    [InlineData("null-quote")]
    [InlineData("extra-source")]
    [InlineData("extra-quote")]
    public void InvalidCorrectionsCannotDropAddRewriteOrRedirectTargets(string scenario)
    {
        var plan = FullReadFindings.PrepareQuoteRepair(Original, Evidence, NoMedia)!;
        var rows = new List<(string Key, string Source, string? Quote)>
        {
            ("r2s2", "source-two", "第二条完整原文。"), ("r3s1", "source-one", "第一条完整原文。")
        };
        switch (scenario)
        {
            case "missing": rows.RemoveAt(1); break;
            case "extra": rows.Add(("r9s9", "source-one", "第一条完整原文。")); break;
            case "duplicate": rows[1] = rows[0]; break;
            case "changed-key": rows[0] = ("改写后的发现正文", "source-two", "第二条完整原文。"); break;
            case "changed-source": rows[0] = ("r2s2", "source-one", "第一条完整原文。"); break;
            case "bad-quote": rows[0] = ("r2s2", "source-two", "依然不是原文"); break;
            case "outside-source": rows[0] = ("r2s2", "outside-scope", "第二条完整原文。"); break;
            case "null-quote": rows[0] = ("r2s2", "source-two", null); break;
        }
        var reply = scenario is "extra-source" or "extra-quote" ? JsonSerializer.Serialize(new
        {
            findings = rows.Select(row => new
            {
                text = row.Key,
                sources = new[]
                {
                    new { message_id = row.Source, quote = row.Quote },
                    scenario == "extra-source"
                        ? new { message_id = "source-one", quote = (string?)"第一条完整原文。" }
                        : new { message_id = row.Source, quote = (string?)(row.Source == "source-one"
                            ? "第一条补充条件。" : "第二条补充条件。") }
                }
            }).ToArray()
        }) : Reply(rows.ToArray());

        var error = Assert.Throws<LocalAiException>(() => FullReadFindings.ApplyQuoteRepair(plan, reply, Evidence, NoMedia));

        Assert.Equal("full_read_invalid_findings", error.Code);
        if (scenario is "extra-source" or "extra-quote")
            Assert.Contains("每个修正目标必须恰好有一个来源", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepairReplyMayRepeatItsOnlyVerifiedCitationUnlessStrictModeIsEnabled(bool rejectDuplicateCitations)
    {
        var plan = FullReadFindings.PrepareQuoteRepair(Original, Evidence, NoMedia, rejectDuplicateCitations)!;
        const string reply = """
            {"findings":[
              {"text":"r2s2","sources":[
                {"message_id":"source-two","quote":"第二条完整原文。"},
                {"message_id":"source-two","quote":"第二条完整原文。"}]},
              {"text":"r3s1","sources":[{"message_id":"source-one","quote":"第一条完整原文。"}]}
            ]}
            """;
        var nextId = 7;

        if (rejectDuplicateCitations)
        {
            var error = Assert.Throws<LocalAiException>(() => FullReadFindings.ApplyAvailableQuoteRepairs(
                plan, reply, Evidence, NoMedia, ref nextId, out _, rejectDuplicateCitations));
            Assert.Equal("full_read_invalid_findings", error.Code);
            Assert.Contains("findings 第 1 项 / sources 第 2 条", error.Message);
            Assert.Contains("完全重复", error.Message);
            Assert.Equal(7, nextId);
            return;
        }

        var batch = FullReadFindings.ApplyAvailableQuoteRepairs(
            plan, reply, Evidence, NoMedia, ref nextId, out var corrected);

        Assert.Equal(2, corrected);
        Assert.Equal(10, nextId);
        Assert.Equal("第二条完整原文。", batch.Findings[1].Sources[1].Quote);
        Assert.All(batch.Findings, finding => Assert.False(finding.HasUnverifiedQuotes));
    }

    [Theory]
    [InlineData("""{"text":"extra","sources":[{"message_id":"outside-scope","quote":"未知原文"}]}""")]
    [InlineData("""{"text":"extra","sources":[{"message_id":"source-one","quote":null}]}""")]
    [InlineData("""{"text":"extra","sources":[{"message_id":"source-one","quote":" "}]}""")]
    [InlineData("""{"text":" ","sources":[{"message_id":"source-one","quote":"第一条完整原文。"}]}""")]
    [InlineData("""{"text":"extra","sources":[{"message_id":"source-one","quote":"第一条完整原文。","extra":true}]}""")]
    public void PlanningStillRejectsEveryNonQuotationFailureAfterAnEarlierMismatch(string invalidFinding)
    {
        var json = $$"""
            {"findings":[{"text":"bad quote first","sources":[{"message_id":"source-one","quote":"不存在的原话"}]},{{invalidFinding}}]}
            """;

        var error = Assert.Throws<LocalAiException>(() => FullReadFindings.PrepareQuoteRepair(json, Evidence, NoMedia));

        Assert.Equal("full_read_invalid_findings", error.Code);
        Assert.Contains("findings 第 2 项", error.Message);
    }

    [Fact]
    public void PlanningRejectsAFindingWithoutSourcesEvenWhenAnotherQuoteCouldBeRepaired()
    {
        const string json = """
            {"findings":[{"text":"bad quote first","sources":[{"message_id":"source-one","quote":"不存在的原话"}]},{"text":"extra","sources":[]}]}
            """;

        var failure = Assert.Throws<LocalAiException>(() => FullReadFindings.PrepareQuoteRepair(json, Evidence, NoMedia));
        Assert.Contains("findings 第 2 项，sources 为空", failure.Message);
    }

    [Fact]
    public void MediaOnlySourceWithAMismatchedTextQuoteIsNotEligibleForTextRepair()
    {
        var media = new HashSet<string>(StringComparer.Ordinal) { "read-media" };
        const string json = """{"findings":[{"text":"media","sources":[{"message_id":"read-media","quote":"没有提供文字片段"}]}]}""";
        Assert.Throws<LocalAiException>(() => FullReadFindings.PrepareQuoteRepair(json, Evidence, media));
    }

    [Fact]
    public void PartialRepairKeepsGroundedFindingsButDropsOneWithOnlyOverlapLeft()
    {
        var earlier = new AiEvidence("context", "上一批原话") { IsReadOnlyOverlapContext = true };
        AiEvidence[] evidence = [earlier, .. Evidence];
        const string json = """
            {"findings":[
               {"text":"只剩辅助来源","sources":[{"message_id":"context","quote":"上一批原话"},{"message_id":"source-one","quote":"错误引文"}]},
               {"text":"保留有效出处","sources":[{"message_id":"source-two","quote":"错误引文"},{"message_id":"source-one","quote":"第一条完整原文。"}]}
             ],"sections":[{"title":"主题","finding_ids":["1","2"]}]}
            """;
        var plan = Assert.IsType<FullReadQuoteRepairPlan>(FullReadFindings.PrepareQuoteRepair(json, evidence, NoMedia));
        var nextId = 0;
        var batch = FullReadFindings.ApplyAvailableQuoteRepairs(plan, """{"findings":[]}""", evidence, NoMedia,
            ref nextId, out var corrected);
        var finding = Assert.Single(batch.Findings);
        Assert.Equal("保留有效出处", finding.Text);
        Assert.True(finding.HasUnverifiedQuotes);
        Assert.Equal("主题", Assert.Single(batch.Sections).Title);
        Assert.Equal(1, nextId);
        Assert.Equal(0, corrected);
    }

    [Fact]
    public void ValidOriginalNeedsNoRepairAndAPlanCanBeConsumedOnlyOnce()
    {
        var valid = Reply(("already-valid", "source-one", "第一条完整原文。"));
        Assert.Null(FullReadFindings.PrepareQuoteRepair(valid, Evidence, NoMedia));
        var plan = FullReadFindings.PrepareQuoteRepair(Original, Evidence, NoMedia)!;
        var reply = Reply(("r2s2", "source-two", "第二条完整原文。"), ("r3s1", "source-one", "第一条完整原文。"));
        _ = FullReadFindings.ApplyQuoteRepair(plan, reply, Evidence, NoMedia);

        Assert.Throws<LocalAiException>(() => FullReadFindings.ApplyQuoteRepair(plan, reply, Evidence, NoMedia));
    }

    [Fact]
    public void RepairCannotTurnAValidTextSourceIntoANullMediaQuoteEvenIfThatMediaWasRead()
    {
        var media = new HashSet<string>(StringComparer.Ordinal) { "source-two" };
        var plan = FullReadFindings.PrepareQuoteRepair(Original, Evidence, media)!;
        var reply = Reply(("r2s2", "source-two", null), ("r3s1", "source-one", "第一条完整原文。"));
        Assert.Throws<LocalAiException>(() => FullReadFindings.ApplyQuoteRepair(plan, reply, Evidence, media));
    }

    [Fact]
    public void UnchangedValidSourcesAreRecheckedAgainstTheCurrentEvidenceBeforeReturningPatchedJson()
    {
        var plan = FullReadFindings.PrepareQuoteRepair(Original, Evidence, NoMedia)!;
        var changedEvidence = new[] { Evidence[0] with { Text = "第一条完整原文。" }, Evidence[1] };
        var reply = Reply(("r2s2", "source-two", "第二条完整原文。"), ("r3s1", "source-one", "第一条完整原文。"));
        Assert.Throws<LocalAiException>(() => FullReadFindings.ApplyQuoteRepair(plan, reply, changedEvidence, NoMedia));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RepairUsesTheSameDuplicatePolicyAndPreservesTheRestOfALargeBatch(
        bool bothQuotesNeedRepair, bool rejectDuplicateCitations)
    {
        const string sharedQuote = "原文包含：具体条件。";
        const string separateQuote = "同一消息的另一段原文。";
        AiEvidence[] evidence = [new("source-one", sharedQuote + separateQuote), new("source-two", sharedQuote)];
        var firstQuote = bothQuotesNeedRepair ? "第一处失效引文" : sharedQuote;
        var regularSources = new[] { new { message_id = "source-one", quote = separateQuote } };
        var sourcesWithCollision = new[]
        {
            new { message_id = "source-one", quote = firstQuote },
            new { message_id = "source-two", quote = sharedQuote },
            new { message_id = "source-one", quote = separateQuote },
            new { message_id = "source-one", quote = "第二处失效引文" }
        };
        var sectionOrder = Enumerable.Range(1, 25).Reverse().Select(index => index.ToString()).ToArray();
        var original = JsonSerializer.Serialize(new
        {
            findings = Enumerable.Range(1, 25).Select(index => new
            {
                text = $"第 {index} 项发现",
                sources = index == 24 ? sourcesWithCollision : regularSources
            }).ToArray(),
            sections = new[] { new { title = "原编排", finding_ids = sectionOrder } }
        });
        var plan = FullReadFindings.PrepareQuoteRepair(original, evidence, NoMedia, rejectDuplicateCitations)!;
        var reply = Reply(plan.Targets.Reverse().Select(target =>
            (target.Key, target.MessageId, (string?)"原文包含:具体条件。")).ToArray());
        var nextId = 7;

        if (rejectDuplicateCitations)
        {
            var error = Assert.Throws<LocalAiException>(() => FullReadFindings.ApplyAvailableQuoteRepairs(
                plan, reply, evidence, NoMedia, ref nextId, out _, rejectDuplicateCitations));
            Assert.Equal("full_read_invalid_findings", error.Code);
            Assert.Contains("findings 第 24 项 / sources 第 4 条", error.Message);
            Assert.Contains("完全重复", error.Message);
            Assert.Equal(7, nextId);
            return;
        }

        var batch = FullReadFindings.ApplyAvailableQuoteRepairs(
            plan, reply, evidence, NoMedia, ref nextId, out var corrected, rejectDuplicateCitations);

        Assert.Equal(32, nextId);
        Assert.Equal(bothQuotesNeedRepair ? 2 : 1, corrected);
        Assert.Equal(Enumerable.Range(1, 25).Select(index => $"第 {index} 项发现"),
            batch.Findings.Select(finding => finding.Text));
        Assert.All(batch.Findings, finding => Assert.False(finding.HasUnverifiedQuotes));
        Assert.Equal(new FullReadFindingSource[]
        {
            new("source-one", sharedQuote),
            new("source-two", sharedQuote),
            new("source-one", separateQuote)
        }, batch.Findings[23].Sources);
        var section = Assert.Single(batch.Sections);
        Assert.Equal("原编排", section.Title);
        Assert.Equal(batch.Findings.Reverse().Select(finding => finding.Id), section.FindingIds);
    }

    private static string Reply(params (string Key, string Source, string? Quote)[] rows) => JsonSerializer.Serialize(new
    {
        findings = rows.Select(row => new { text = row.Key, sources = new[] { new { message_id = row.Source, quote = row.Quote } } }).ToArray(),
        sections = Array.Empty<object>()
    });
}
