using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicNoticeExtractorClarificationTests
{
    private const string Original = "已报名 Welcome Party 的同学请提交参加表。";

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task ExtractionRetainsSavedCardLinkAlongsideAnOptionalModelQuestion(int mode, bool actionDependsOnUser)
    {
        var text = actionDependsOnUser ? "实验室钥匙改交前台，仍持有钥匙的同学请归还。" : "实验室钥匙统一交前台，标签颜色仅供归档。";
        var notice = Notice("notice", "g1", mode != 0) with
        {
            Text = text,
            SavedItemsForComparison = [new("实验室钥匙", AcademicItemKind.Task, null, null, null, null,
                null, null, null, null, null, null, true, false) { ItemId = "saved-key" }]
        };
        var item = new { title = "实验室钥匙", kind = "task", evidence = text, change = "create", same_saved_item = "saved-key" };
        object[] questions = actionDependsOnUser ? [new { topic = "my_relation", subject = "self",
            question = "你还保管着实验室钥匙吗？", reason = "持有钥匙才需要提醒归还。", evidence = text }] : [];
        var client = new Client(JsonSerializer.Serialize(new[] { new { source = "m1", disposition = "actionable",
            items = new[] { item }, questions } }));
        var extractor = new AcademicNoticeExtractor(client);
        var result = mode == 2
            ? await extractor.ExtractCommunityChronologicalAsync([notice], [], CancellationToken.None, null, null,
                LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, (_, _) => { })
            : await Extract(client, notice);

        Assert.Equal("saved-key", Assert.Single(result["notice"]).SameSavedItemId);
        var proposals = AcademicExtractionResult.Questions(result);
        if (actionDependsOnUser) Assert.Equal("你还保管着实验室钥匙吗？", Assert.Single(proposals).Question);
        else Assert.Empty(proposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitResolutionRequiresSentPendingIdAndDoesNotUseANewQuestionSlot(bool community)
    {
        var notice = Notice("notice", "g1", community);
        object[] questions = [new { resolve_question_id = "q1", reason = "原文已经明确限定对象，无需询问个人身份。", evidence = Original },
            Ask("preference", "主题1", "你关注主题一吗？"), Ask("preference", "主题2", "你关注主题二吗？"),
            Ask("preference", "主题3", "你关注主题三吗？")];
        var extractor = new AcademicNoticeExtractor(new Client(Reply(questions)));
        var memory = Registry("q1", "g1");

        var result = community ? await extractor.ExtractCommunityAsync([notice], dynamicContextMemory: memory)
            : await extractor.ExtractAsync([notice], dynamicContextMemory: memory);

        Assert.Single(result["notice"]);
        Assert.Equal(3, AcademicExtractionResult.Questions(result).Count);
        var resolution = Assert.Single(AcademicExtractionResult.Resolutions(result));
        Assert.Equal("q1", resolution.QuestionId);
        Assert.Equal(notice.Source, resolution.Source);
        Assert.Equal(Original, resolution.Quote);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("prose")]
    [InlineData("other_id")]
    [InlineData("other_group")]
    [InlineData("answered")]
    [InlineData("dismissed")]
    [InlineData("resolved")]
    public async Task MissingUnsentWrongGroupOrNonpendingRegistryCannotResolve(string? mode)
    {
        var memory = mode switch
        {
            null => null,
            "prose" => "q1 已出现在普通背景中",
            "other_id" => Registry("another", "g1"),
            "other_group" => Registry("q1", "g2"),
            _ => Registry("q1", "g1", mode)
        };
        var result = await new AcademicNoticeExtractor(new Client(Reply([
            new { resolve_question_id = "q1", reason = "疑问已经解决。", evidence = Original }]))).
            ExtractAsync([Notice("notice", "g1", false)], dynamicContextMemory: memory);

        Assert.Single(result["notice"]);
        Assert.Empty(AcademicExtractionResult.Resolutions(result));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("[{\"resolve_question_id\":\"q1\",\"reason\":\"缺少证据\"}]")]
    [InlineData("[{\"resolve_question_id\":\"q1\",\"reason\":\"\",\"evidence\":\"已报名 Welcome Party 的同学请提交参加表。\"}]")]
    [InlineData("[{\"resolve_question_id\":\"q1\",\"reason\":\"已解决\",\"evidence\":\"不在原文中的内容\"}]")]
    [InlineData("[{\"resolve_question_id\":\"q1\",\"reason\":12,\"evidence\":\"已报名 Welcome Party 的同学请提交参加表。\"}]")]
    public async Task EmptyOrMalformedResolutionNeverInfersThatAPendingQuestionWasResolved(string questions)
    {
        var answer = Reply([]).Replace("\"questions\":[]", "\"questions\":" + questions, StringComparison.Ordinal);
        var result = await new AcademicNoticeExtractor(new Client(answer)).ExtractAsync(
            [Notice("notice", "g1", false)], dynamicContextMemory: Registry("q1", "g1"));
        Assert.Single(result["notice"]);
        Assert.Empty(AcademicExtractionResult.Resolutions(result));
    }

    [Fact]
    public void AClarificationKeepsTheOriginalFormattingAndRejectsChangedContent()
    {
        const string sourceText = "活动报名：周五开放。";
        var notice = Notice("notice", "g1", false) with { Text = sourceText };
        using var answer = JsonDocument.Parse("""
            [
              {"topic":"preference","subject":"活动报名","question":"你想参加吗？","reason":"需要确认参与意向。","evidence":"活动报名:周五开放。"},
              {"resolve_question_id":"q1","reason":"原文注明了开放时间。","evidence":"活动报名:周五开放。"},
              {"resolve_question_id":"q2","reason":"原文注明了开放时间。","evidence":"活动报名:周六开放。"}
            ]
            """);
        var memory = Registry("q1", "g1") + "\n" + Registry("q2", "g1");

        Assert.Equal(sourceText, Assert.Single(AcademicNoticeExtractor.ReadClarifications(answer.RootElement, notice)).Quote);
        var resolution = Assert.Single(AcademicNoticeExtractor.ReadClarificationResolutions(answer.RootElement, notice, memory));
        Assert.Equal(sourceText, resolution.Quote);
        Assert.Equal("q1", resolution.QuestionId);
    }

    [Fact]
    public void RereadReplacesResolutionsOnlyForCoveredMessagesEvenWhenNewQuestionsAreEmpty()
    {
        var first = new AcademicExtractionResult { ["rechecked"] = [], ["untouched"] = [] };
        first.ClarificationResolutions.Add(new("q1", "已解决", Notice("rechecked", "g1", false).Source, Original));
        first.ClarificationResolutions.Add(new("q2", "已解决", Notice("untouched", "g1", false).Source, Original));
        var second = new AcademicExtractionResult { ["rechecked"] = [] };
        var replacement = new AcademicClarificationResolution("q3", "新核对已解决", Notice("rechecked", "g1", false).Source, Original);
        second.ClarificationResolutions.Add(replacement);
        var merged = AcademicExtractionResult.Merge(first, second);
        Assert.Equal(new[] { "q2", "q3" }, AcademicExtractionResult.Resolutions(merged).Select(item => item.QuestionId));
        Assert.Empty(AcademicExtractionResult.Questions(merged));
        var emptyReread = AcademicExtractionResult.Merge(merged, new AcademicExtractionResult { ["rechecked"] = [] });
        Assert.Equal("q2", Assert.Single(AcademicExtractionResult.Resolutions(emptyReread)).QuestionId);
    }

    private static string Registry(string id, string group, string status = "pending") => JsonSerializer.Serialize(new
    {
        question_registry = new { question_id = id, group_id = AcademicExtractionWire.BackgroundGroupId(group), status }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChoiceOptionsRemainUnselectedAlternativesAlongsideTheGroundedQuestion(bool community)
    {
        string[] choices = ["我已报名参加 Welcome Party。", "我尚未报名参加 Welcome Party。", "我还不能确认是否报名参加 Welcome Party。"];
        var client = new Client(Reply([new { topic = "participation", subject = "Welcome Party", question = "你已报名吗？",
            reason = "报名决定手续是否适用。", evidence = Original, options = choices }]));

        var result = await Extract(client, Notice("notice", "g1", community));

        Assert.Single(result["notice"]);
        var proposal = Assert.Single(AcademicExtractionResult.Questions(result));
        Assert.Equal(choices, proposal.Options);
        Assert.Contains(AcademicQuestionPolicy.Principles, client.Request!.Question, StringComparison.Ordinal);
        Assert.Contains(AcademicQuestionPolicy.AnswerOptions, client.Request!.Question, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LinkedBinaryQuestionPromptUsesTheSameTimeAndCourseInBothOptions()
    {
        const string question = "你本学期选修《工业文明的社会问题》吗？";
        string[] options = ["我本学期选修《工业文明的社会问题》。", "我本学期不选修《工业文明的社会问题》。"];
        var client = new Client(Reply([new { topic = "participation", subject = "工业文明的社会问题", question,
            reason = "选修的同学需要完成通知中的手续。", evidence = Original, options }]));

        var result = await Extract(client, Notice("notice", "g1", false));

        var proposal = Assert.Single(AcademicExtractionResult.Questions(result));
        Assert.Equal(question, proposal.Question);
        Assert.Equal(options, proposal.Options);
        var prompt = client.Request!.Question;
        Assert.Contains(question, prompt, StringComparison.Ordinal);
        Assert.All(options, option => Assert.Contains(option, prompt, StringComparison.Ordinal));
        Assert.DoesNotContain("选择一句写入记忆", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("[\"仅一项\"]")]
    [InlineData("[\"相同\",\" 相同 \"]")]
    [InlineData("[\"Ａ\",\"a\"]")]
    [InlineData("[\"a\",\"b\",\"c\",\"d\",\"e\"]")]
    [InlineData("[\"已报名\",12]")]
    public async Task InvalidOptionalChoicesFallBackToFreeTextWithoutDroppingQuestionOrSchedule(string options)
    {
        var answer = Reply([new { topic = "participation", subject = "Welcome Party", question = "你已报名吗？",
            reason = "报名决定手续是否适用。", evidence = Original, options = Array.Empty<string>() }])
            .Replace("\"options\":[]", "\"options\":" + options, StringComparison.Ordinal);

        var result = await Extract(new Client(answer), Notice("notice", "g1", false));

        Assert.Single(result["notice"]);
        Assert.Empty(Assert.Single(AcademicExtractionResult.Questions(result)).Options);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuestionsAreKeptWithValidItemsAndBoundToTheActualNotice(bool community)
    {
        var notice = Notice("notice", "g1", community) with { SenderName = "王老师",
            Source = Notice("notice", "g1", community).Source with { PublisherKey = "publisher-key" } };
        var questions = new[]
        {
            Ask("member_role", "王老师", "王老师是这门课的任课老师吗？"),
            Ask("my_relation", "self", "你修读这门课程吗？"),
            Ask("participation", "Ｗｅｌｃｏｍｅ　Ｐａｒｔｙ！", "你已报名 Welcome Party 吗？")
        };
        var client = new Client(Reply(questions));

        var result = await Extract(client, notice);

        Assert.Single(result["notice"]);
        var proposals = AcademicExtractionResult.Questions(result);
        Assert.Equal(3, proposals.Count);
        Assert.Equal(new[] { "publisher-key", "self", "welcomeparty" }, proposals.Select(proposal => proposal.SubjectKey));
        Assert.Equal("本人", proposals[1].SubjectLabel);
        Assert.All(proposals, proposal => Assert.Empty(proposal.Options));
        Assert.All(proposals, proposal =>
        {
            Assert.Equal(notice.Source, proposal.Source);
            Assert.Equal(Original, proposal.Quote);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackgroundOnlyNoticeCanAskForPersonalContextWithoutInventingAnItem(bool community)
    {
        var client = new Client(Reply(new[] { Ask("participation", "Welcome Party", "你已报名 Welcome Party 吗？") }, false));

        var result = await Extract(client, Notice("notice", "g1", community));

        Assert.Empty(result["notice"]);
        Assert.Single(AcademicExtractionResult.Questions(result));
    }

    public static IEnumerable<object[]> MalformedQuestionValues()
    {
        yield return ["false"];
        yield return ["{}"];
        yield return ["[null,17,\"问题\"]"];
        yield return [JsonSerializer.Serialize(new[] { Ask("date", "Welcome Party", "活动什么时候开始？") })];
        yield return [JsonSerializer.Serialize(new[] { Ask("member_role", "另一个人", "这是老师吗？") })];
        yield return [JsonSerializer.Serialize(new[] { Ask("my_relation", "别人", "你修读这门课吗？") })];
        yield return [JsonSerializer.Serialize(new[] { Ask("participation", "Welcome Party", new string('问', 201)) })];
        yield return [JsonSerializer.Serialize(new[] { new { topic = "participation", subject = "Welcome Party", question = "你已报名吗？",
            reason = "会影响本人的义务", evidence = "上下文才有的证据" } })];
        yield return [JsonSerializer.Serialize(new[] { new { topic = "participation", subject = "Welcome Party", question = "你已报名吗？",
            reason = "会影响本人的义务", evidence = Original, unexpected = "忽略这个字段" } })];
        yield return [JsonSerializer.Serialize(new[] { new { topic = "participation", subject = "Welcome Party", question = 17,
            reason = "会影响本人的义务", evidence = Original } })];
    }

    [Theory]
    [MemberData(nameof(MalformedQuestionValues))]
    public async Task MalformedQuestionsNeverDiscardAValidSchedule(string malformed)
    {
        foreach (var community in new[] { false, true })
        {
            var answer = Reply(Array.Empty<object>()).Replace("\"questions\":[]", "\"questions\":" + malformed, StringComparison.Ordinal);
            var notice = Notice("notice", "g1", community) with
            {
                Context = [Notice("context", "g1", community) with { Text = "上下文才有的证据" }]
            };

            var result = await Extract(new Client(answer), notice);

            Assert.Single(result["notice"]);
            Assert.Empty(AcademicExtractionResult.Questions(result));
        }
    }

    [Fact]
    public async Task InvalidQuestionDoesNotHideAnotherValidQuestionInTheSameRow()
    {
        var questions = new[] { Ask("unknown", "Welcome Party", "这是什么？"), Ask("participation", "Welcome Party", "你已报名吗？") };

        var result = await Extract(new Client(Reply(questions)), Notice("notice", "g1", false));

        Assert.Single(result["notice"]);
        Assert.Equal("participation", Assert.Single(AcademicExtractionResult.Questions(result)).Topic);
    }

    [Fact]
    public async Task SenderFallbackUsesExactlyTheNameProvidedToTheModel()
    {
        var notice = Notice("notice", "g1", false) with { SenderName = "  王\u0007老师  " };
        var result = await Extract(new Client(Reply(new[] { Ask("member_role", "王老师", "王老师是这门课的任课老师吗？") })), notice);

        var proposal = Assert.Single(AcademicExtractionResult.Questions(result));
        Assert.Equal("王老师", proposal.SubjectKey);
        Assert.Equal("王老师", proposal.SubjectLabel);
    }

    [Fact]
    public async Task SameNamesInDifferentCommunityGroupsAreNotDeduplicated()
    {
        var questions = new[] { Ask("participation", "Welcome Party", "你已报名吗？") };
        var firstRow = Reply(questions, false)[1..^1];
        var answer = "[" + firstRow + "," + firstRow.Replace("\"m1\"", "\"m2\"", StringComparison.Ordinal) + "]";

        var result = await new AcademicNoticeExtractor(new Client(answer)).ExtractCommunityAsync(
            [Notice("first", "g1", true), Notice("second", "g2", true)]);

        Assert.Equal(new[] { "g1", "g2" }, AcademicExtractionResult.Questions(result).Select(proposal => proposal.Source.GroupId));
    }

    [Fact]
    public async Task OnlyThreeQuestionsAreAcceptedPerNotice()
    {
        var questions = Enumerable.Range(1, 4).Select(index => Ask("preference", "主题" + index, "你关注这个主题吗？")).ToArray();
        var result = await Extract(new Client(Reply(questions)), Notice("notice", "g1", false));
        Assert.Equal(3, AcademicExtractionResult.Questions(result).Count);
    }

    [Fact]
    public void ReReadingAMessageReplacesItsQuestionsEvenWhenTheAnswerNowNeedsNoQuestions()
    {
        var first = new AcademicExtractionResult { ["rechecked"] = [], ["untouched"] = [] };
        first.Clarifications.Add(Proposal("rechecked", "g1"));
        first.Clarifications.Add(Proposal("untouched", "g2"));
        var newItem = new AcademicCandidate("参加表", AcademicItemKind.Task, Original);
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> second =
            new Dictionary<string, IReadOnlyList<AcademicCandidate>> { ["rechecked"] = new[] { newItem } };

        var merged = AcademicExtractionResult.Merge(first, second);

        Assert.Same(newItem, Assert.Single(merged["rechecked"]));
        Assert.Equal("untouched", Assert.Single(AcademicExtractionResult.Questions(merged)).Source.MessageId);
        Assert.Empty(AcademicExtractionResult.Questions(second));
        Assert.Equal(2, first.Clarifications.Count);
    }

    [Fact]
    public void ReReadingRetainsOnlyTheReplacementQuestionForTheCoveredMessage()
    {
        var first = new AcademicExtractionResult { ["notice"] = [] };
        first.Clarifications.Add(Proposal("notice", "g1"));
        var second = new AcademicExtractionResult { ["notice"] = [] };
        var replacement = Proposal("notice", "g1") with { Question = "你想参加下次活动吗？" };
        second.Clarifications.Add(replacement);

        var merged = AcademicExtractionResult.Merge(first, second);

        Assert.Equal(replacement, Assert.Single(AcademicExtractionResult.Questions(merged)));
    }

    private static AcademicClarificationProposal Proposal(string messageId, string groupId) =>
        new("participation", "welcomeparty", "Welcome Party", "你已报名吗？", "报名决定是否适用后续手续。",
            Notice(messageId, groupId, false).Source, Original);

    private static AcademicNotice Notice(string messageId, string groupId, bool community) =>
        new(new(messageId, groupId, "同名群", new DateTimeOffset(2026, 11, 12, 0, 0, 0, TimeSpan.Zero),
            IsCommunity: community), Original, "王老师");

    private static object Ask(string topic, string subject, string question) =>
        new { topic, subject, question, reason = "报名或身份决定这些手续是否适用于本人。", evidence = Original };

    private static string Reply(object[] questions, bool hasItems = true) => JsonSerializer.Serialize(new[]
    {
        new { source = "m1", disposition = hasItems ? "actionable" : "background", items = hasItems
            ? new[] { new { title = "参加表", kind = "task", evidence = Original, change = "create" } }
            : [], questions }
    });

    private static Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> Extract(Client client, AcademicNotice notice) =>
        notice.Source.IsCommunity ? new AcademicNoticeExtractor(client).ExtractCommunityAsync([notice])
            : new AcademicNoticeExtractor(client).ExtractAsync([notice]);

    private sealed class Client(string answer) : ILocalAiClient
    {
        public AiRequest? Request { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop"));
        }
    }
}
