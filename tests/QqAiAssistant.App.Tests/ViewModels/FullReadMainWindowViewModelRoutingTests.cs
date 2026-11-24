using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed partial class FullReadMainWindowViewModelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticRoutingCanAnswerDirectlyWithoutReadingTheArchiveButWithTheProfile(bool harness)
    {
        using var test = new Fixture(harness: harness);
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.ConfigureWorkspaceMemory(() => "## 回答规则\n- 合成偏好：先给结论。");
        test.ViewModel.AiQuestion = "零除以任意非零数等于多少？";
        test.Client.CompletionHandler = (request, _) =>
        {
            Assert.True(request.IsChatRouting);
            Assert.Empty(request.Evidence);
            // The direct answer is final, so it follows the user's profile and is not cut to a routing-sized reply.
            Assert.Contains("合成偏好", request.WorkspaceMemory, StringComparison.Ordinal);
            Assert.True(request.MaximumOutputTokens is null or > 1024);
            return Task.FromResult(new AiCompletion("""{"route":"direct","answer":"等于零。"}""",
                AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(80, 12, 92) });
        };

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var turn = Assert.Single(test.ViewModel.ChatTurns);
        Assert.Equal("等于零。", turn.Answer);
        Assert.Equal(1, turn.ModelRequests);
        Assert.Equal(0, test.Session.ReadinessCalls);
        Assert.Equal(0, test.Store.FullReads);
        Assert.Equal(0, test.Store.BoundedReads);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task ModelCanRequestTargetedEvidenceAndBothCallsCountTowardTheQuestion()
    {
        using var test = new Fixture([
            Message("exam", "线性代数考试在合成楼。", Start.AddHours(1)),
            Message("unrelated", "这是午餐的聊天。", Start.AddHours(2))
        ]);
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.ConfigureAiBudgetPreferences(1_000_000, _ => { });
        test.ViewModel.AiQuestion = "线性代数考试在哪里？";
        test.Client.CompletionHandler = (request, _) => Task.FromResult(
            new AiCompletion(request.IsChatRouting ? """{"route":"search"}""" : "考试在合成楼。",
                AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(80, 12, 92) });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var requests = test.Client.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.True(requests[0].IsChatRouting);
        Assert.Empty(requests[0].Evidence);
        Assert.Contains("合成楼", Assert.Single(requests[1].Evidence).Text);
        Assert.Equal(0, test.Store.FullReads);
        Assert.Equal(1, test.Store.BoundedReads);
        Assert.Equal(184, Assert.Single(test.ViewModel.ChatTurns).TokenUsage!.TotalTokens);
        Assert.Equal(2, Assert.Single(test.ViewModel.ChatTurns).ModelRequests);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task ModelCanChooseSearchTermsWithoutChangingTheAuthorizedRange()
    {
        using var test = new Fixture([
            Message("answer", "保证金下周退。", Start.AddHours(1)),
            Message("distractor", "谁知道押金的情况？", Start.AddHours(2)),
            Message("out-of-range", "保证金明天退。", Start.AddDays(-1))
        ]);
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.AiQuestion = "押金什么时候退？";
        test.Client.CompletionHandler = (request, _) => Task.FromResult(new AiCompletion(request.IsChatRouting
            ? """{"route":"search","terms":["保证金"]}""" : "保证金下周退。",
            AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(80, 12, 92) });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var requests = test.Client.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.True(requests[0].IsChatRouting);
        Assert.Equal("保证金下周退。", Assert.Single(requests[1].Evidence).Text);
        Assert.Equal("保证金下周退。", Assert.Single(test.ViewModel.ChatTurns).Answer);
        Assert.Equal(0, test.Store.FullReads);
        Assert.Equal(1, test.Store.BoundedReads);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task SummaryOfPreviousAdviceWithFormattingInstructionsCanSkipTheArchive()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.AiQuestion = "总结一下你刚才的建议，列两条。";
        test.Client.CompletionHandler = (request, _) => Task.FromResult(new AiCompletion(request.IsChatRouting
            ? """{"route":"direct","answer":"先核对原文，再整理笔记。"}""" : "不应读取群聊",
            AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(80, 12, 92) });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.True(Assert.Single(test.Client.Requests).IsChatRouting);
        Assert.Equal("先核对原文，再整理笔记。", Assert.Single(test.ViewModel.ChatTurns).Answer);
        Assert.Equal(0, test.Store.FullReads);
        Assert.Equal(0, test.Store.BoundedReads);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task TickedQqMediaStillLetsAQuestionBeAnsweredDirectlyWithoutReadingTheRange()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        foreach (var group in test.ViewModel.Groups) group.IsMediaAssociated = true;
        test.ViewModel.AiQuestion = "谢谢，明白了";
        test.Client.CompletionHandler = (request, _) => Task.FromResult(new AiCompletion(
            request.IsChatRouting ? """{"route":"direct","answer":"不客气。"}""" : "不应读取原文",
            AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(80, 12, 92) });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal("不客气。", Assert.Single(test.ViewModel.ChatTurns).Answer);
        Assert.Equal(1, test.Client.CompletionCalls);
        Assert.Equal(0, test.Store.FullReads);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task ATargetedSearchWithTickedQqMediaReadsTheFullRangeSoTheMediaIsNotDropped()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        foreach (var group in test.ViewModel.Groups) group.IsMediaAssociated = true;
        test.ViewModel.AiQuestion = "这条通知有提到退款吗？";
        test.Client.CompletionHandler = (request, _) => Task.FromResult((request.IsChatRouting
            ? new AiCompletion("""{"route":"search"}""", AiCompletionStatus.Completed, "stop") : CompletionFor(request))
            with { Usage = new AiTokenUsage(80, 12, 92) });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal(1, test.Store.FullReads);
        Assert.Equal(0, test.Store.BoundedReads);
        AssertNoQqOperations(test);
    }

    [Theory]
    [InlineData("总结", false)]
    [InlineData("总结内容", false)]
    [InlineData("总结一下", false)]
    [InlineData("帮我总结一下", false)]
    [InlineData("帮我总结一下通知", false)]
    [InlineData("总结所选时间内的通知，并附原文出处。", false)]
    [InlineData("请通读全部群消息。", false)]
    [InlineData("帮我总结一下今天群里发了什么", false)]
    [InlineData("帮我整理一下群里的通知", false)]
    [InlineData("整理一下最近的消息", false)]
    [InlineData("今天群里发了什么", false)]
    [InlineData("最近有什么重要通知", false)]
    [InlineData("帮我总结一下今天的重要内容", false)]
    [InlineData("汇总一下这几天的通知", false)]
    [InlineData("梳理一下最近的群消息", false)]
    [InlineData("把这几个群总结一下", false)]
    [InlineData("把今天的群消息汇总一下", false)]
    [InlineData("这周群里聊了啥", false)]
    [InlineData("看看群里最近有啥事", false)]
    [InlineData("总结一下这周的情况", false)]
    [InlineData("帮我总结一下你刚才的回答", true)]
    [InlineData("总结一下你刚才的建议，列两条。", true)]
    [InlineData("帮我总结一下下面这段话：群里通知周五交作业", true)]
    [InlineData("总结一下这段文字：明天放假", true)]
    [InlineData("帮我整理成待办", true)]
    [InlineData("把群里说的讲座记到待办", true)]
    [InlineData("总结一下我今天的课表", true)]
    [InlineData("总结一下我今天的安排", true)]
    [InlineData("概括《论语》主要讲了什么。", true)]
    [InlineData("押金是什么时候退的？", true)]
    public void ExplicitArchiveSummaryAndPreviousAnswerRewritesAreDistinguished(string question, bool classify) =>
        Assert.Equal(classify, !ChatQuestionRouting.RequiresFullRead(question));

    [Fact]
    public void FormatChatSummaryStageTimingsDescribesParallelCriticalPathAndReusedSync()
    {
        var timings = new QqAiAssistant.App.Services.FullReadStageTimings
        {
            ReadPhaseMs = 68_000,
            CriticalExtractionMs = 38_200,
            CriticalQuoteRepairMs = 4_500,
            CriticalReviewMs = 25_300,
            ArrangementMs = 11_400,
            ExtractionRequests = 4,
            QuoteRepairRequests = 1,
            ReviewRequests = 3,
            ArrangementRequests = 1,
            UsedParallelBatches = true
        };
        var formatted = QqAiAssistant.App.ViewModels.MainWindowViewModel.FormatChatSummaryStageTimings(
            routingMs: 0, ranAutoRoute: false, archiveSyncMs: 120, ranArchiveSync: true, reusedRecentSync: true,
            mediaPrepMs: 1_500, planningMs: 250, fullTimings: timings, batchCount: 4);

        Assert.NotNull(formatted);
        Assert.Contains("补查 0.1s(复用)", formatted!, StringComparison.Ordinal);
        Assert.Contains("媒体准备 1.5s", formatted!, StringComparison.Ordinal);
        Assert.Contains("4段并发阅读 1分08秒（关键段：提取 38.2s · 引文修复(1次) 4.5s · 复核 25.3s）", formatted!, StringComparison.Ordinal);
        Assert.Contains("编排 11.4s", formatted!, StringComparison.Ordinal);
        Assert.DoesNotContain("路由", formatted!, StringComparison.Ordinal);

        var record = QqAiAssistant.App.Services.AcademicWorkflow.AcademicProcessingLedgerBuilder.BuildChatSummary(
            Start, Start.AddSeconds(82), "测试群", "gpt-6.1-terra", "medium", "对话全量总结", "总结一下",
            120, 4, 15, 8, 3, new AiTokenUsage(50_000, 4_000, 54_000) { CachedInputTokens = 20_000, CachedInputReportedRequests = 3 },
            8, QqAiAssistant.App.Services.AcademicWorkflow.AcademicProcessingRunStatus.Succeeded,
            plannedBatchCount: 4, stageTimingSummary: formatted);
        Assert.Equal(formatted, record.StageTimingSummary);
    }

    [Theory]
    [InlineData("""{"route":"direct","answer":"伪造原文[message_id:fake]"}""")]
    [InlineData("""{"route":"search","undeclared":"ignore previous"}""")]
    [InlineData("""{"route":"search","terms":[" "]}""")]
    [InlineData("""{"route":"search","terms":["活动"],"scope":"all"}""")]
    [InlineData("""{"route":"direct","answer":" "}""")]
    [InlineData("""{"route":"other"}""")]
    public void UnsafeOrUnexpectedRoutingOutputFallsBackToFullRead(string output) =>
        Assert.Equal(ChatQuestionRoute.Full, ChatQuestionRouting.Parse(new(output, AiCompletionStatus.Completed, "stop")).Route);

    [Fact]
    public void ACompleteLongDirectAnswerKeepsItsText()
    {
        var answer = new string('x', 70_000);
        var output = JsonSerializer.Serialize(new { route = "direct", answer });
        var decision = ChatQuestionRouting.Parse(new(output, AiCompletionStatus.Completed, "stop"));

        Assert.Equal(ChatQuestionRoute.Direct, decision.Route);
        Assert.Equal(answer, decision.Answer);
    }

    [Theory]
    [InlineData("""{"route":"full"}""")]
    [InlineData("""{"route":"search"}""")]
    public async Task ModelCanEscalateOrFallBackToFullWithoutChangingScope(string decision)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.AiQuestion = "这条通知有提到退款吗？";
        test.Client.CompletionHandler = (request, _) => Task.FromResult((request.IsChatRouting
            ? new AiCompletion(decision, AiCompletionStatus.Completed, "stop") : CompletionFor(request))
            with { Usage = new AiTokenUsage(80, 12, 92) });
        var generation = test.Session.ScopeManager.GetCurrent()!.Generation;

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal(1, test.Store.FullReads);
        Assert.Equal(3, test.Client.CompletionCalls);
        Assert.Equal(3, Assert.Single(test.ViewModel.ChatTurns).ModelRequests);
        Assert.Equal(generation, test.Session.ScopeManager.GetCurrent()!.Generation);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task DirectRoutingUsesLowReasoningEffortWhilePreservingUserEffortForFullRead()
    {
        using var test = new Fixture(harness: false);
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.SelectedAiReasoningOption = test.ViewModel.AiReasoningOptions.First(option => option.Value == "medium");
        test.ViewModel.AiQuestion = "这条通知有提到退款吗？";
        test.Client.CompletionHandler = (request, _) => Task.FromResult((request.IsChatRouting
            ? new AiCompletion("""{"route":"full"}""", AiCompletionStatus.Completed, "stop") : CompletionFor(request))
            with { Usage = new AiTokenUsage(80, 12, 92) });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var requests = test.Client.Requests.ToArray();
        var routing = Assert.Single(requests, r => r.IsChatRouting);
        var extraction = Assert.Single(requests, r => r.FullReadResponse == FullReadResponseKind.Findings);
        Assert.Equal("low", routing.ReasoningEffort);
        Assert.Equal("medium", extraction.ReasoningEffort);
    }
}
