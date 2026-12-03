using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicGroupBackgroundReaderTests
{
    private static readonly DateTimeOffset Sent = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static AcademicNotice Message(string id, string text) => new(new(id, "g1", "课程群", Sent), text, "老师");
    private const string Valid = """[{"topic":"用途","summary":"讨论课程","kind":"context","citations":[{"record_id":"r1","quote":"课程通知"}],"replaces":null}]""";
    private const string PersonalQuestion = """{"topic":"待确认问题","summary":"你修读这门课程吗？","kind":"tentative","citations":[{"record_id":"r1","quote":"课程通知"}],"replaces":null,"clarification":{"topic":"my_relation","subject":"self","reason":"是否修读决定课程作业是否适用。"}}""";

    [Fact]
    public async Task ReportsProviderUsageEvenWhenTheReturnedSummaryFailsValidation()
    {
        var usage = new AiTokenUsage(120, 32, 152);
        var client = new Client(Valid.Replace("课程通知", "伪造的通知", StringComparison.Ordinal)) { Usage = usage };
        var updates = new List<(string? Description, AiTokenUsage? Usage)>();
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low")
        {
            ModelRequestChanged = (description, reported) => updates.Add((description, reported))
        };

        await Assert.ThrowsAsync<LocalAiException>(() => reader.ReadBatchAsync("g1", [Message("m1", "课程通知")], null));

        Assert.Collection(updates,
            started => { Assert.NotNull(started.Description); Assert.Null(started.Usage); },
            finished => { Assert.Null(finished.Description); Assert.Equal(usage, finished.Usage); },
            repair => { Assert.StartsWith("纠正", repair.Description); Assert.Null(repair.Usage); },
            finished => { Assert.Null(finished.Description); Assert.Equal(usage, finished.Usage); });
    }

    [Fact]
    public async Task BackgroundChoiceOptionsSurviveReadingAndSynthesisWithoutBeingConfirmedFacts()
    {
        var answer = "[" + PersonalQuestion.Replace("\"reason\":", "\"options\":[\"我修读线性代数。\",\"我未修读线性代数。\",\"我还不能确认是否修读线性代数。\"],\"reason\":", StringComparison.Ordinal) + "]";
        string[] choices = ["我修读线性代数。", "我未修读线性代数。", "我还不能确认是否修读线性代数。"];
        var client = new Client(answer);
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low");

        var batch = await reader.ReadBatchAsync("g1", [Message("m1", "课程通知")], "用户只确认了姓名，尚未核实名单。");
        Assert.Equal(choices, Assert.Single(batch.Clarifications).Options);
        Assert.Contains(AcademicQuestionPolicy.Principles, client.Request!.Question, StringComparison.Ordinal);
        Assert.Contains(AcademicQuestionPolicy.AnswerOptions, client.Request!.Question, StringComparison.Ordinal);

        var result = await reader.SynthesizeAsync("g1", "课程群", [batch], "用户只确认了姓名，尚未核实名单。");

        Assert.Equal(choices, Assert.Single(result.Clarifications).Options);
        Assert.Contains(AcademicQuestionPolicy.AnswerOptions, client.Request!.Question, StringComparison.Ordinal);
        Assert.Contains("options", client.Request.Evidence[0].AcademicLearningContext!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BackgroundQuestionsHaveExplicitPersonalTopicAndOneVerifiedOriginal()
    {
        var message = Message("original", "这是课程通知") with
        { Source = Message("original", "").Source with { PublisherKey = "publisher" } };
        var client = new Client("[" + PersonalQuestion + "]");
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low");

        var batch = await reader.ReadBatchAsync("g1", [message], null);

        var proposal = Assert.Single(batch.Clarifications);
        Assert.Equal("my_relation", proposal.Topic);
        Assert.Equal("self", proposal.SubjectKey);
        Assert.Empty(proposal.Options);
        Assert.Equal(message.Source, proposal.Source);
        Assert.Contains(AcademicExtractionWire.BackgroundGroupId("g1"), client.Request!.Evidence[0].AcademicLearningContext!, StringComparison.Ordinal);
        Assert.Equal("课程通知", proposal.Quote);
        Assert.Equal(proposal.Question, Assert.Single(batch.Questions));
        var synthesized = await reader.SynthesizeAsync("g1", "课程群", [batch], null);
        var finalQuestion = Assert.Single(synthesized.Clarifications);
        Assert.Equal("original", finalQuestion.Source.MessageId);
        Assert.Equal("g1", finalQuestion.Source.GroupId);
        Assert.Equal("self", finalQuestion.SubjectKey);
        Assert.Contains(AcademicExtractionWire.BackgroundGroupId("g1"), client.Request!.Evidence[0].AcademicLearningContext!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("role")]
    [InlineData("multiple_sources")]
    [InlineData("forged_quote")]
    [InlineData("unknown_source")]
    [InlineData("no_personal_topic")]
    public async Task UnboundOrInvalidQuestionIsDroppedWithoutLosingValidBackground(string invalid)
    {
        var question = invalid switch
        {
            "role" => PersonalQuestion.Replace("my_relation", "member_role", StringComparison.Ordinal),
            "multiple_sources" => PersonalQuestion.Replace("\"citations\":[", "\"citations\":[{\"record_id\":\"r1\",\"quote\":\"课程通知\"},", StringComparison.Ordinal),
            "forged_quote" => PersonalQuestion.Replace("\"quote\":\"课程通知\"", "\"quote\":\"未提供的原文\"", StringComparison.Ordinal),
            "unknown_source" => PersonalQuestion.Replace("\"r1\"", "\"r9\"", StringComparison.Ordinal),
            _ => PersonalQuestion.Replace("\"clarification\":{", "\"clarification\":{\"extra\":\"未知\",", StringComparison.Ordinal)
        };
        var client = new Client(Valid[..^1] + "," + question + "]");
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low");

        var result = await reader.ReadBatchAsync("g1", [Message("m1", "课程通知")], null);

        Assert.Contains("讨论课程", result.Summary, StringComparison.Ordinal);
        Assert.Empty(result.Clarifications);
        Assert.Empty(result.Questions);
    }

    [Fact]
    public async Task SynthesisCanRemoveAnEarlierQuestionAnsweredByLaterEvidenceOrUserProfile()
    {
        var client = new Client("[" + PersonalQuestion + "]");
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low");
        var earlier = await reader.ReadBatchAsync("g1", [Message("m1", "课程通知")], null);
        Assert.Single(earlier.Clarifications);
        client.Response = Valid;

        var result = await reader.SynthesizeAsync("g1", "课程群", [earlier], "用户确认：我修读这门课程。");

        Assert.Empty(result.Questions);
        Assert.Empty(result.Clarifications);
        Assert.Equal("用户确认：我修读这门课程。", client.Request!.WorkspaceMemory);
        Assert.Contains("my_relation", client.Request.Evidence[0].AcademicLearningContext!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadsAllRecordsWithSelectedModelAndValidatesOriginalCitation()
    {
        var client = new Client(Valid);
        var result = await new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "high").ReadBatchAsync("g1",
            [Message("m1", "这是课程通知"), Message("m2", "")], "用户确认的资料");
        Assert.Equal(2, result.ReadMessageCount);
        Assert.Equal("m1", Assert.Single(result.Citations).MessageId);
        Assert.Contains("无可读文字", result.Summary);
        Assert.Equal("gpt-6.1-sol", client.Request!.ModelId);
        Assert.Equal("high", client.Request.ReasoningEffort);
        Assert.Equal("用户确认的资料", client.Request.WorkspaceMemory);
        _ = CodexCliAiClient.Prepare(client.Request);
    }

    [Fact]
    public async Task RejectsForgedQuoteAndMixedGroups()
    {
        var client = new Client(Valid.Replace("课程通知", "捏造的引用"));
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low");
        await Assert.ThrowsAsync<LocalAiException>(() => reader.ReadBatchAsync("g1", [Message("m1", "课程通知")], null));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadBatchAsync("g2", [Message("m1", "课程通知")], null));
    }

    [Fact]
    public async Task SynthesisPreservesCountAndChecksQuotesAgainstOriginals()
    {
        var client = new Client(Valid);
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "high");
        var batch = new AcademicGroupBackgroundBatch("本群讨论课程", [], [new("m1", "课程通知", Sent)], 3);
        var result = await reader.SynthesizeAsync("g1", "课程群", [batch], null);
        Assert.Equal(3, result.ReadMessageCount);
        Assert.Equal("m1", Assert.Single(result.Citations).MessageId);
        Assert.Equal("gpt-6.1-sol", client.Request!.ModelId);
        Assert.Equal("high", client.Request.ReasoningEffort);
        Assert.Contains(AcademicQuestionPolicy.Principles, client.Request!.Question, StringComparison.Ordinal);
        _ = CodexCliAiClient.Prepare(client.Request!);
        client.Response = Valid.Replace("课程通知", "不在原文中");
        await Assert.ThrowsAsync<LocalAiException>(() => reader.SynthesizeAsync("g1", "课程群", [batch], null));
    }

    [Fact]
    public async Task LongMessageIsSplitWithoutBreakingSurrogatesOrInflatingMessageCount()
    {
        var client = new Client("[]");
        var input = new string('a', 23999) + "😀" + new string('b', 100);
        var result = await new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low").ReadBatchAsync("g1", [Message("m1", input)], null);
        Assert.Equal(1, result.ReadMessageCount);
        Assert.True(client.Requests.Count > 1);
        Assert.Equal(input, string.Concat(client.Requests.SelectMany(x => x.Evidence).Select(x => x.Text)));
        Assert.All(client.Requests.SelectMany(x => x.Evidence), x =>
        {
            Assert.False(char.IsHighSurrogate(x.Text[^1]));
            Assert.False(char.IsLowSurrogate(x.Text[0]));
        });
    }

    [Fact]
    public async Task FiveHundredShortMessagesFitOneRequestAndNamesUseContext()
    {
        var client = new Client("[]");
        var rows = Enumerable.Range(0, 512).Select(i => Message("m" + i, "短") with
            { SenderName = i == 0 ? new string('人', 1500) : "老师" }).ToArray();
        var result = await new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low").ReadBatchAsync("g1", rows, null);
        Assert.Equal(512, result.ReadMessageCount);
        Assert.Single(client.Requests);
        Assert.Equal(512, client.Request!.Evidence.Count);
        Assert.All(client.Request.Evidence, e => Assert.DoesNotContain("人人人", e.SourceLabel!));
        _ = CodexCliAiClient.Prepare(client.Request);
    }

    [Fact]
    public async Task ActualProviderInputLimitSplitsWithoutLosingMessages()
    {
        var client = new LimitedClient();
        var rows = Enumerable.Range(0, 7).Select(i => Message("m" + i, "消息" + i)).ToArray();
        var result = await new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low").ReadBatchAsync("g1", rows, null);
        Assert.Equal(7, result.ReadMessageCount);
        Assert.Equal(rows.Select(x => x.Text), client.Requests.SelectMany(r => r.Evidence).Select(e => e.Text));
        Assert.All(client.Requests, r => Assert.InRange(r.Evidence.Count, 1, 2));
    }

    [Fact]
    public async Task LongChineseSynthesisUsesBoundedActualRequests()
    {
        var client = new Client(Valid);
        var batches = Enumerable.Range(0, 8).Select(i => new AcademicGroupBackgroundBatch(
            new string('群', 10000), [], [new("m" + i, "课程通知", Sent)], 1)).ToArray();
        var result = await new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low").SynthesizeAsync("g1", "课程群", batches, null);
        Assert.Equal(8, result.ReadMessageCount);
        Assert.All(client.Requests, request => _ = CodexCliAiClient.Prepare(request));
    }

    [Fact]
    public async Task CapturedProviderModelAndReasoningStayTogetherAcrossReadingAndSynthesis()
    {
        var codex = new Client(Valid);
        var qwen = new Client(Valid);
        var selected = AcademicGroupBackgroundModelSelection.Capture(true, QwenAiDefaults.ModelId, "none", codex, qwen);
        var reader = new AcademicGroupBackgroundReader(selected.Client, selected.ModelId, selected.ReasoningEffort);
        // A later UI selection does not reroute an already captured run.
        _ = AcademicGroupBackgroundModelSelection.Capture(false, "gpt-6.1-sol", "high", codex, qwen);
        var batch = await reader.ReadBatchAsync("g1", [Message("m1", "课程通知")], null);
        await reader.SynthesizeAsync("g1", "课程群", [batch], null);
        Assert.Empty(codex.Requests);
        Assert.Equal(2, qwen.Requests.Count);
        Assert.All(qwen.Requests, request =>
        {
            Assert.Equal(QwenAiDefaults.ModelId, request.ModelId);
            Assert.Equal("none", request.ReasoningEffort);
        });
    }

    [Fact]
    public async Task IncrementalReadUsesPrecedingMessagesForContextAndNeverAcceptsTheirCitations()
    {
        var client = new Client(Valid);
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low");
        var preceding = Enumerable.Range(1, 10).Select(index => Message("old" + index, "旧课通知 " + index)).ToArray();
        var added = new[] { Message("new", "课程通知") };

        var batch = await reader.ReadBatchAsync("g1", added, null, default, null, preceding);

        Assert.Equal(1, batch.ReadMessageCount);
        Assert.Equal("new", Assert.Single(batch.Citations).MessageId);
        Assert.Equal(11, client.Request!.Evidence.Count);
        Assert.All(client.Request.Evidence.Skip(1), record => Assert.Contains("preceding_context", record.SourceLabel));
        _ = CodexCliAiClient.Prepare(client.Request);

        client.Response = Valid.Replace("r1", "r2", StringComparison.Ordinal).Replace("课程通知", "旧课通知 1", StringComparison.Ordinal);
        var error = await Assert.ThrowsAsync<LocalAiException>(() => reader.ReadBatchAsync("g1", added, null, default, null, preceding));
        Assert.Equal("background_invalid_citation", error.Code);
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadBatchAsync("g1", added, null, default, null, [added[0]]));
    }

    [Fact]
    public async Task IncrementalMergePreservesUnchangedParagraphsAndUsesNewEvidenceForCorrections()
    {
        const string existing = "本群通知课程 [message_id:old-purpose]\n\n作业星期三截止 [message_id:old-date]";
        const string update = """
            [{"topic":"用途","summary":"本群通知课程。","kind":"context","citations":[{"record_id":"r1","quote":"作业延期到周五"}],"replaces":null},
            {"topic":"事项判断","summary":"作业周五截止。","kind":"context","citations":[{"record_id":"r1","quote":"作业延期到周五"}],"replaces":"p2"}]
            """;
        var previous = new AcademicGroupBackground("g1", "课程群", existing, [],
            [new("old-purpose", "从未重发的旧用途原文", Sent), new("old-date", "从未重发的旧日期原文", Sent)],
            30, 30, Sent, Sent, Sent, true);
        var batch = new AcademicGroupBackgroundBatch("作业延期", [], [new("new", "作业延期到周五", Sent.AddDays(1))], 2);
        var client = new Client(update);
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low");

        var result = await reader.SynthesizeIncrementalAsync("g1", "课程群", previous, [batch], null);

        Assert.Equal(2, result.ReadMessageCount);
        Assert.StartsWith("本群通知课程 [message_id:old-purpose]", result.Summary);
        Assert.Equal(1, result.Summary.Split("本群通知课程", StringSplitOptions.None).Length - 1);
        Assert.Contains("作业周五截止。 [message_id:new]", result.Summary);
        Assert.DoesNotContain("星期三截止", result.Summary);
        Assert.Equal(["old-purpose", "new"], result.Citations.Select(citation => citation.MessageId));
        var request = Assert.Single(client.Requests);
        Assert.Contains(request.Evidence, record => record.SourceLabel!.Contains("previous_memory", StringComparison.Ordinal));
        Assert.DoesNotContain(request.Evidence, record => record.Text.Contains("从未重发", StringComparison.Ordinal));
        _ = CodexCliAiClient.Prepare(request);

        client.Response = Valid.Replace("r1", "r2", StringComparison.Ordinal).Replace("课程通知", "本群通知课程", StringComparison.Ordinal);
        var error = await Assert.ThrowsAsync<LocalAiException>(() => reader.SynthesizeIncrementalAsync("g1", "课程群", previous, [batch], null));
        Assert.Equal("background_invalid_citation", error.Code);
    }

    [Fact]
    public async Task IncrementalMergeAppliesAnExplicitReplacementWithTheSameWording()
    {
        const string existing = "星系观测报告周五截止。 （待核实） [message_id:old-date]";
        const string update = """
            [{"topic":"事项判断","summary":"星系观测报告周五截止。","kind":"context",
              "citations":[{"record_id":"r1","quote":"确认报告周五截止"}],"replaces":"p1"},
             {"topic":"事项判断","summary":"星系观测报告周五截止。","kind":"context",
              "citations":[{"record_id":"r1","quote":"确认报告周五截止"}],"replaces":null}]
            """;
        var previous = new AcademicGroupBackground("g1", "课程群", existing, [],
            [new("old-date", "听说报告周五截止", Sent)], 30, 30, Sent, Sent, Sent, true);
        var batch = new AcademicGroupBackgroundBatch("报告日期确认", [],
            [new("new-date", "确认报告周五截止", Sent.AddDays(1))], 1);
        var reader = new AcademicGroupBackgroundReader(new Client(update), "gpt-6.1-sol", "low");

        var result = await reader.SynthesizeIncrementalAsync("g1", "课程群", previous, [batch], null);

        Assert.Contains("星系观测报告周五截止。 [message_id:new-date]", result.Summary);
        Assert.Equal(1, result.Summary.Split("星系观测报告周五截止", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("待核实", result.Summary);
        Assert.Equal("new-date", Assert.Single(result.Citations).MessageId);
    }

    [Theory]
    [InlineData("equivalent", null)]
    [InlineData("different_summary", "background_invalid_fields")]
    [InlineData("different_kind", "background_invalid_fields")]
    [InlineData("different_evidence", "background_invalid_fields")]
    [InlineData("unverified_evidence", "background_invalid_citation")]
    public async Task IncrementalMergeCollapsesOnlyEquivalentVerifiedReplacements(string variant, string? expectedError)
    {
        const string replacement = """
            {"topic":"事项判断","summary":"观测报告周五截止。","kind":"context","citations":[
             {"record_id":"r1","quote":"观测报告延期到周五"},{"record_id":"r2","quote":"确认周五截止"}],"replaces":"p1"}
            """;
        const string newFinding = """
            {"topic":"事项判断","summary":"实验室周六开放。","kind":"context",
             "citations":[{"record_id":"r3","quote":"实验室周六开放"}],"replaces":null}
            """;
        var duplicate = variant switch
        {
            "equivalent" => """
                {"topic":"事项判断","summary":"观测报告周五截止。","kind":"context","citations":[
                 {"record_id":"r2","quote":"确认周五截止"},{"record_id":"r1","quote":"观测报告延期到周五"}],"replaces":"p1"}
                """,
            "different_summary" => replacement.Replace("观测报告周五截止。", "观测报告周六截止。", StringComparison.Ordinal),
            "different_kind" => replacement.Replace("\"context\"", "\"tentative\"", StringComparison.Ordinal),
            "different_evidence" => replacement.Replace("确认周五截止", "周五截止", StringComparison.Ordinal),
            "unverified_evidence" => replacement.Replace("确认周五截止", "不存在的原文", StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(variant))
        };
        var previous = new AcademicGroupBackground("g1", "课程群", "观测报告周三截止 [message_id:old]", [],
            [new("old", "观测报告周三截止", Sent)], 30, 30, Sent, Sent, Sent, true);
        var batch = new AcademicGroupBackgroundBatch("观测报告延期，实验室开放", [],
            [new("new-date", "观测报告延期到周五", Sent.AddDays(1)),
             new("confirmation", "确认周五截止", Sent.AddDays(1)),
             new("lab", "实验室周六开放", Sent.AddDays(1))], 3);
        var client = new Client($"[{replacement},{duplicate},{newFinding}]");
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low");

        if (expectedError is not null)
        {
            var error = await Assert.ThrowsAsync<LocalAiException>(
                () => reader.SynthesizeIncrementalAsync("g1", "课程群", previous, [batch], null));
            Assert.Equal(expectedError, error.Code);
            return;
        }

        var result = await reader.SynthesizeIncrementalAsync("g1", "课程群", previous, [batch], null);

        Assert.Single(client.Requests);
        Assert.Equal(3, result.ReadMessageCount);
        Assert.Equal(1, result.Summary.Split("观测报告周五截止。", StringSplitOptions.None).Length - 1);
        Assert.Contains("实验室周六开放。 [message_id:lab]", result.Summary);
        Assert.Equal(["new-date", "confirmation", "lab"], result.Citations.Select(citation => citation.MessageId));
    }

    [Fact]
    public async Task IncrementalMergeWithNoNewFindingsReusesSavedMemoryWithoutRequest()
    {
        var previous = new AcademicGroupBackground("g1", "课程群", "已经生成的背景", [],
            [new("old", "旧消息", Sent)], 30, 30, Sent, Sent, Sent, true);
        var client = new Client("[]");
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low");

        var result = await reader.SynthesizeIncrementalAsync("g1", "课程群", previous,
            [new("新增只有图片占位", [], [], 1)], null);

        Assert.Equal(1, result.ReadMessageCount);
        Assert.Equal(previous.Summary, result.Summary);
        Assert.Equal(previous.Citations, result.Citations);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task IncrementalMergeKeepsAllOldParagraphsAndBoundsTheComparisonRequest()
    {
        var existing = new[] { "星系观测报告周三截止 [message_id:old-date]" }
            .Concat(Enumerable.Range(1, 300).Select(index => $"旧课程章节{index}历史资料与讲义" + new string('文', 1000))).ToArray();
        var previous = new AcademicGroupBackground("g1", "课程群", string.Join("\n\n", existing), [],
            [new("old-date", "旧日期", Sent)], 400, 400, Sent, Sent, Sent, true);
        var batch = new AcademicGroupBackgroundBatch("星系观测报告下周截止", [], [new("new", "星系观测报告延期到周五", Sent.AddDays(1))], 1);
        const string update = """
            [{"topic":"事项判断","summary":"星系观测报告周五截止。","kind":"context","citations":[{"record_id":"r1","quote":"星系观测报告延期到周五"}],"replaces":"p1"}]
            """;
        var client = new Client(update);
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low");

        var result = await reader.SynthesizeIncrementalAsync("g1", "课程群", previous, [batch], null);

        Assert.Contains("星系观测报告周五截止", result.Summary);
        Assert.All(existing.Skip(1), paragraph => Assert.Contains(paragraph, result.Summary));
        var request = Assert.Single(client.Requests);
        var comparison = request.Evidence.Skip(1).ToArray();
        Assert.InRange(comparison.Length, 1, 80);
        Assert.Contains("p1\"", comparison[0].SourceLabel);
        Assert.InRange(comparison.Sum(record => System.Text.Encoding.UTF8.GetByteCount(record.Text)), 1, 48 * 1024);
        _ = CodexCliAiClient.Prepare(request);
    }

    [Fact]
    public async Task FirstMeaningfulIncrementRemovesThePreviousEmptyArchivePlaceholder()
    {
        var previous = new AcademicGroupBackground("g1", "课程群", "这个群目前没有本机已归档消息，尚无依据判断群用途或本人关系。",
            [], [], 0, 0, null, null, Sent, true);
        var client = new Client(Valid);
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low");
        var batch = new AcademicGroupBackgroundBatch("课程通知", [], [new("new", "课程通知", Sent)], 1);

        var result = await reader.SynthesizeIncrementalAsync("g1", "课程群", previous, [batch], null);

        Assert.Contains("讨论课程", result.Summary);
        Assert.DoesNotContain("没有本机已归档消息", result.Summary);
    }

    [Fact]
    public void InvalidProviderModelOrReasoningNeverFallsBackToAnotherProvider()
    {
        var codex = new Client(Valid);
        var qwen = new Client(Valid);
        Assert.Throws<InvalidOperationException>(() =>
            AcademicGroupBackgroundModelSelection.Capture(true, "gpt-6.1-sol", "medium", codex, qwen));
        Assert.Throws<InvalidOperationException>(() =>
            AcademicGroupBackgroundModelSelection.Capture(false, QwenAiDefaults.ModelId, "none", codex, qwen));
        Assert.Throws<InvalidOperationException>(() =>
            AcademicGroupBackgroundModelSelection.Capture(true, QwenAiDefaults.ModelId, "high", codex, qwen));
        Assert.Throws<InvalidOperationException>(() =>
            AcademicGroupBackgroundModelSelection.Capture(false, null, null, codex, qwen));
        Assert.Empty(codex.Requests);
        Assert.Empty(qwen.Requests);
    }

    [Fact]
    public async Task GroupBackgroundUsesCleanSystemInstructionsWithoutFeedbackRules()
    {
        var client = new Client(Valid);
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low");

        await reader.ReadBatchAsync("g1", [Message("m1", "课程通知")], "姓名：测试同学");

        var request = Assert.IsType<AiRequest>(client.Request);
        Assert.True(request.IsAcademicGroupBackground);
        var system = LocalAiRequestSizer.BuildMessages(request)[0].content;
        Assert.DoesNotContain("新无关反馈", system, StringComparison.Ordinal);
        Assert.DoesNotContain("comparison", system, StringComparison.Ordinal);
        Assert.Contains("user_workspace_memory", system, StringComparison.Ordinal);
    }

    private sealed class Client(string response) : ILocalAiClient
    {
        public string Response { get; set; } = response;
        public AiTokenUsage? Usage { get; init; }
        public AiRequest? Request { get; private set; }
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-terra")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            Requests.Add(request);
            return Task.FromResult(new AiCompletion(Response, AiCompletionStatus.Completed, "stop") { Usage = Usage });
        }
    }

    private sealed class LimitedClient : ILocalAiClient, ILocalAiRequestInputSizer
    {
        public List<AiRequest> Requests { get; } = [];
        public long GetInputUtf8ByteUpperBound(AiRequest request) => request.Evidence.Count > 2
            ? LocalAiRequestSizer.MaximumInputUtf8Bytes + 1L : LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request);
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-terra")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new AiCompletion("[]", AiCompletionStatus.Completed, "stop"));
        }
    }
}
