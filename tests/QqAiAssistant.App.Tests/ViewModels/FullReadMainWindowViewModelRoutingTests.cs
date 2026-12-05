using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;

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
    public async Task ArchiveRouteUsesTheSingleCheckStartedDuringRoutingAndWaitsForTheArchiveDecision()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        var model = test.ViewModel;
        model.EnableAutomaticChatRouting();
        var active = test.Session.ScopeManager.GetCurrent()!;
        var routeResult = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var archiveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var archiveResult = new TaskCompletionSource<ArchiveRangeReadiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        var decisionOffered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var usage = new AiTokenUsage(80, 12, 92);
        test.Session.ReadinessHandler = token =>
        {
            archiveStarted.TrySetResult();
            return archiveResult.Task.WaitAsync(token);
        };
        test.Client.CompletionHandler = (request, token) =>
            request.IsChatRouting ? routeResult.Task.WaitAsync(token) : Task.FromResult(CompletionFor(request) with { Usage = usage });
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(model.CanContinueWithArchived) && model.CanContinueWithArchived)
                decisionOffered.TrySetResult();
        };

        var ask = RunAsync(model, model.AskAiCommand);
        await archiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(Assert.Single(test.Client.Requests).Evidence);
        Assert.True(model.IsAiBusy);
        Assert.False(model.CanContinueWithArchived);
        var key = Assert.Single(active.Scope.ConversationIds);
        archiveResult.SetResult(new(false, [new(key, HistoryFailureCode.Incomplete)]));
        Assert.False(model.CanContinueWithArchived);
        Assert.Equal(0, test.Store.FullReads);
        routeResult.SetResult(new("""{"route":"full"}""", AiCompletionStatus.Completed, "stop") { Usage = usage });
        await decisionOffered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, test.Session.ReadinessCalls);
        Assert.Equal(0, test.Store.FullReads);

        model.ContinueWithArchivedCommand.Execute(null);
        await ask;
        Assert.Equal(1, test.Session.ReadinessCalls);
        Assert.Equal(1, test.Store.FullReads);
        Assert.True(model.QuestionUsedArchivedOnly);
        AssertNoQqOperations(test);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DelayedDirectRouteCancelsAnyOptedInArchiveCheckWithoutWaitingForArchiveEvidence(bool syncBeforeAsk)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        var model = test.ViewModel;
        model.EnableAutomaticChatRouting();
        model.SyncBeforeAsk = syncBeforeAsk;
        var syncStatusBeforeQuestion = model.AutoSyncStatus;
        var routingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var routeResult = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var archiveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var archiveCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Session.ReadinessHandler = async token =>
        {
            archiveStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return ArchiveRangeReadiness.Ready;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                archiveCancelled.TrySetResult();
                throw;
            }
        };
        test.Client.CompletionHandler = (request, token) =>
        {
            Assert.True(request.IsChatRouting);
            Assert.Empty(request.Evidence);
            routingStarted.TrySetResult();
            return routeResult.Task.WaitAsync(token);
        };

        var ask = RunAsync(model, model.AskAiCommand);
        await routingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (syncBeforeAsk) await archiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        routeResult.SetResult(new("""{"route":"direct","answer":"合成直接回答"}""", AiCompletionStatus.Completed, "stop")
        {
            Usage = new AiTokenUsage(80, 12, 92)
        });
        await ask;

        Assert.Equal(syncBeforeAsk ? 1 : 0, test.Session.ReadinessCalls);
        if (syncBeforeAsk) await archiveCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("合成直接回答", Assert.Single(model.ChatTurns).Answer);
        Assert.False(model.CanContinueWithArchived);
        Assert.Equal(syncStatusBeforeQuestion, model.AutoSyncStatus);
        Assert.Equal(0, test.Store.FullReads);
        Assert.Equal(0, test.Store.BoundedReads);
        AssertNoQqOperations(test);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AQuickQuestionReadsTheWholeRangeWithoutAskingTheRouter(bool unusual, bool questionAfterMaterial)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.ViewModel.QuestionPlacement.SelectedIndex = questionAfterMaterial ? 1 : 0;
        test.ViewModel.EnableAutomaticChatRouting();
        test.Client.CompletionHandler = (request, _) => Task.FromResult((request.IsChatRouting
            ? new AiCompletion("""{"route":"direct","answer":"不应走路由"}""", AiCompletionStatus.Completed, "stop")
            : CompletionFor(request)) with { Usage = new AiTokenUsage(80, 12, 92) });

        test.ViewModel.AiQuestion = string.Empty;
        await RunQuickAsync(test.ViewModel, unusual ? test.ViewModel.SendUnusualQuestionCommand : test.ViewModel.SendSummaryQuestionCommand);

        Assert.DoesNotContain(test.Client.Requests, request => request.IsChatRouting);
        Assert.NotEmpty(test.Client.Requests);
        Assert.All(test.Client.Requests, request => Assert.Equal(questionAfterMaterial, request.QuestionAfterMaterial));
        Assert.Equal(1, test.Store.FullReads);
        Assert.Equal(0, test.Store.BoundedReads);
        AssertNoQqOperations(test);
    }

    [Theory]
    [InlineData("总结内容", false, false)]
    [InlineData("总结一下！", false, false)]
    [InlineData("梳理一下", true, false)]
    [InlineData("summarize", false, true)]
    public async Task TypedSummaryReadsTheSelectedArchiveWithoutModelRouting(string question, bool publicWeb, bool harness)
    {
        using var test = new Fixture(harness: harness);
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.PublicWebEnabled = publicWeb;
        test.ViewModel.AiQuestion = question;
        test.Client.CompletionHandler = (request, _) => Task.FromResult(CompletionFor(request)
            with { Usage = new AiTokenUsage(80, 12, 92) });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var extraction = Assert.Single(test.Client.Requests);
        Assert.False(extraction.IsChatRouting);
        Assert.False(extraction.EnablePublicWeb);
        Assert.NotEmpty(extraction.Evidence);
        Assert.Equal(1, test.Store.FullReads);
        Assert.Equal(1, Assert.Single(test.ViewModel.ChatTurns).ModelRequests);
    }

    [Theory]
    [InlineData("这次怎么办？", false, true)]
    [InlineData("帮我总结一下今天群里发了什么", false, true)]
    [InlineData("把群里说的讲座记到待办", false, true)]
    [InlineData("总结所选时间内的通知，并加到日程。", false, true)]
    [InlineData("总结一下群里的通知，并记住这里的报名规则。", false, true)]
    [InlineData("总结群聊，再联网查一下学校官网。", true, true)]
    [InlineData("总结一下《群聊规范》这份文档。", false, true)]
    [InlineData("总结内容", false, false)]
    public async Task ConcurrentIntentAndUnscopedSummaryStillUseModelRouting(string question, bool publicWeb, bool hasSelectedScope)
    {
        using var test = new Fixture(harness: false);
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.PublicWebEnabled = publicWeb;
        if (!hasSelectedScope)
            foreach (var group in test.ViewModel.Groups) group.IsSelected = false;
        test.ViewModel.AiQuestion = question;
        test.Client.CompletionHandler = (request, _) => Task.FromResult(
            new AiCompletion("""{"route":"direct","answer":"路由测试回答。"}""", AiCompletionStatus.Completed, "stop")
            { Usage = new AiTokenUsage(40, 12, 52) });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var routing = Assert.Single(test.Client.Requests);
        Assert.True(routing.IsChatRouting);
        Assert.Equal(publicWeb, routing.AllowPublicWebRoute);
        Assert.Empty(routing.Evidence);
        Assert.Equal(0, test.Store.FullReads);
    }

    [Fact]
    public async Task RoutingBoundsRecentTurnsWithoutTruncatingTheFullReadHistory()
    {
        using var test = new Fixture(harness: false);
        await PrepareAsync(test);
        test.ViewModel.ConfigureChatHistory(new BudgetHistoryStore());
        await test.ViewModel.HistoryRefreshTask;
        test.ViewModel.EnableAutomaticChatRouting();

        const string longQuestion = "课程案例题要怎么解？";
        var longAnswer = "第一步是核对条件。" + string.Concat(Enumerable.Repeat("合成例子🌸。", 1200));
        var earlierQuestions = new[] { "什么是微积分？", "什么是平均值？", longQuestion, "怎样写演算过程？" };
        test.Client.CompletionHandler = (request, _) => Task.FromResult(
            new AiCompletion(JsonSerializer.Serialize(new { route = "direct", answer = request.Question == longQuestion ? longAnswer : "合成旧回答" }),
                AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(40, 12, 52) });
        foreach (var question in earlierQuestions)
        {
            test.ViewModel.AiQuestion = question;
            await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        }
        test.Client.Requests.Clear();
        test.Client.CompletionHandler = (request, _) => Task.FromResult((request.IsChatRouting
            ? new AiCompletion("""{"route":"full"}""", AiCompletionStatus.Completed, "stop")
            : CompletionFor(request)) with { Usage = new AiTokenUsage(80, 12, 92) });
        test.ViewModel.AiQuestion = "群通知里的要求和之前的建议有冲突吗？";

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var routing = Assert.Single(test.Client.Requests, request => request.IsChatRouting);
        Assert.Equal(earlierQuestions[1..], routing.ConversationTurns.Select(turn => turn.Question));
        var shortTurn = Assert.Single(routing.ConversationTurns, turn => turn.Question == longQuestion);
        Assert.StartsWith("第一步是核对条件。", shortTurn.Answer, StringComparison.Ordinal);
        Assert.EndsWith(LocalAiRequestSizer.ShortenedAnswerMarker, shortTurn.Answer, StringComparison.Ordinal);
        Assert.InRange(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
            .GetByteCount(shortTurn.Answer), 1, 4 * 1024);
        var fullRead = Assert.Single(test.Client.Requests, request => request.FullReadResponse == FullReadResponseKind.Findings);
        Assert.Equal(longAnswer, Assert.Single(fullRead.ConversationTurns, turn => turn.Question == longQuestion).Answer);
    }

    private static async Task RunQuickAsync(MainWindowViewModel model, RelayCommand command)
    {
        Assert.True(command.CanExecute(null));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        EventHandler observer = (_, _) =>
        {
            if (model.CancelAiCommand.CanExecute(null)) started = true;
            else if (started) completed.TrySetResult();
        };
        model.CancelAiCommand.CanExecuteChanged += observer;
        try
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new InlineContext());
            try { command.Execute(null); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally { model.CancelAiCommand.CanExecuteChanged -= observer; }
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
    public async Task ARouterReplyAskingForTheRemovedSearchWithTickedQqMediaReadsTheFullRange()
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
    [InlineData("总结", true)]
    [InlineData("总结内容", true)]
    [InlineData("总结一下", true)]
    [InlineData("帮我总结", true)]
    [InlineData("帮我总结一下", true)]
    [InlineData("梳理一下", true)]
    [InlineData("全量阅读", true)]
    [InlineData("summarize", true)]
    [InlineData("帮我总结一下今天群里发了什么", false)]
    [InlineData("帮我整理一下群里的通知", false)]
    [InlineData("帮我总结一下你刚才的回答", false)]
    [InlineData("帮我总结一下下面这段话：群里通知周五交作业", false)]
    [InlineData("帮我整理成待办", false)]
    [InlineData("把群里说的讲座记到待办", false)]
    [InlineData("总结一下我今天的课表", false)]
    [InlineData("概括《论语》主要讲了什么。", false)]
    [InlineData("押金是什么时候退的？", false)]
    public void ExplicitArchiveSummaryAndPreviousAnswerRewritesAreDistinguished(string question, bool isStandalone) =>
        Assert.Equal(isStandalone, ChatQuestionRouting.IsStandaloneSummary(question));

    [Fact]
    public void FormatChatSummaryStageTimingsDescribesParallelCriticalPathAndReusedSync()
    {
        var timings = new QqAiAssistant.App.Services.FullReadStageTimings
        {
            ReadPhaseMs = 68_000,
            CriticalExtractionMs = 38_200,
            ArrangementMs = 11_400,
            ExtractionRequests = 4,
            ArrangementRequests = 1,
            UsedParallelBatches = true
        };
        var formatted = QqAiAssistant.App.ViewModels.MainWindowViewModel.FormatChatSummaryStageTimings(
            routingMs: 0, ranAutoRoute: false, archiveSyncMs: 120, ranArchiveSync: true, reusedRecentSync: true,
            mediaPrepMs: 1_500, planningMs: 250, fullTimings: timings, batchCount: 4);

        Assert.NotNull(formatted);
        Assert.Contains("补查 0.1s(复用)", formatted!, StringComparison.Ordinal);
        Assert.Contains("媒体准备 1.5s", formatted!, StringComparison.Ordinal);
        Assert.Contains("4段并发阅读 1分08秒（关键段：提取 38.2s）", formatted!, StringComparison.Ordinal);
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
        Assert.Equal(2, test.Client.CompletionCalls);
        Assert.Equal(2, Assert.Single(test.ViewModel.ChatTurns).ModelRequests);
        Assert.Equal(generation, test.Session.ScopeManager.GetCurrent()!.Generation);
        AssertNoQqOperations(test);
    }

    [Theory]
    [InlineData("""{"route":"search"}""")]
    [InlineData("""{"route":"search","terms":["退款"]}""")]
    public async Task ARouterSearchDecisionReadsTheWholeRangeWithoutAKeywordSearch(string decision)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.AiQuestion = "这条通知有提到退款吗？";
        test.Client.CompletionHandler = (request, _) => Task.FromResult((request.IsChatRouting
            ? new AiCompletion(decision, AiCompletionStatus.Completed, "stop") : CompletionFor(request))
            with { Usage = new AiTokenUsage(80, 12, 92) });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal(1, test.Store.FullReads);
        // The keyword evidence builder reads through the bounded store; a full read never touches it.
        Assert.Equal(0, test.Store.BoundedReads);
        var turn = Assert.Single(test.ViewModel.ChatTurns);
        Assert.EndsWith("· 全量", turn.ModelLabel, StringComparison.Ordinal);
        Assert.DoesNotContain(test.Client.Requests, request => request.Question.Contains("关键词检索片段", StringComparison.Ordinal));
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
        Assert.Equal(LocalAiDefaults.PreferredModelId, routing.ModelId);
        Assert.Equal("none", routing.ReasoningEffort);
        Assert.Equal("medium", extraction.ReasoningEffort);
    }

    [Fact]
    public async Task PublicWebEnabledUsesOnDemandRoutingSoLocalArchiveQuestionsStillReadLocalArchive()
    {
        using var test = new Fixture(harness: false);
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.PublicWebEnabled = true;
        test.ViewModel.AiQuestion = "昨天群里通知作业几点交？";
        test.Client.CompletionHandler = (request, _) => Task.FromResult((request.IsChatRouting
            ? new AiCompletion("""{"route":"full","answer":null}""", AiCompletionStatus.Completed, "stop")
            : CompletionFor(request)) with { Usage = new AiTokenUsage(80, 12, 92) });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var routing = Assert.Single(test.Client.Requests, r => r.IsChatRouting);
        Assert.True(routing.AllowPublicWebRoute);
        Assert.DoesNotContain(test.Client.Requests, r => r.EnablePublicWeb);
        Assert.Equal(1, test.Store.FullReads);
        Assert.False(Assert.Single(test.ViewModel.ChatTurns).IsPublicWebAnswer);
    }

    [Fact]
    public async Task PublicWebEnabledRoutesExternalQuestionsToIsolatedPublicWebSearchOnDemand()
    {
        using var test = new Fixture(harness: false);
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        const string personalText = "## 个人资料\n- 合成标记 PRIVATE_PROFILE_41";
        const string question = "今天南京天气怎么样？";
        test.ViewModel.ConfigureWorkspaceMemory(() => personalText);
        test.ViewModel.PublicWebEnabled = true;
        test.ViewModel.AiQuestion = question;
        test.Client.CompletionHandler = (request, _) =>
        {
            if (request.IsChatRouting)
            {
                Assert.True(request.AllowPublicWebRoute);
                Assert.Equal(personalText, request.WorkspaceMemory);
                return Task.FromResult(new AiCompletion("""{"route":"web","answer":null,"web_query":"今天南京天气怎么样？ PRIVATE_PROFILE_41 https://example.com/private-archive"}""",
                    AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(40, 8, 48) });
            }
            Assert.True(request.EnablePublicWeb);
            Assert.True(AiRequestPolicy.IsIsolatedPublicWebRequest(request));
            return Task.FromResult(new AiCompletion(
                "今天晴，[查看天气](https://www.iana.org/help/example-domains)。",
                AiCompletionStatus.Completed, "stop")
            {
                Usage = new AiTokenUsage(60, 20, 80),
                PublicWebSources = [new("https://www.iana.org/help/example-domains", "天气预报") { WasOpened = true }]
            });
        };

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal(0, test.Store.FullReads);
        Assert.Equal(0, test.Store.BoundedReads);
        var webRequest = Assert.Single(test.Client.Requests, r => r.EnablePublicWeb);
        Assert.Equal(question, webRequest.Question);
        Assert.Null(webRequest.WorkspaceMemory);
        Assert.Empty(webRequest.Evidence);
        var turn = Assert.Single(test.ViewModel.ChatTurns);
        Assert.True(turn.IsPublicWebAnswer);
        Assert.Equal(2, turn.ModelRequests);
        Assert.Equal(128, turn.TokenUsage?.TotalTokens);
        Assert.Contains("按需联网", turn.EvidenceNotice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublicWebEnabledStillRunsQuickFullReadPromptAgainstLocalArchive()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.PublicWebEnabled = true;
        test.Client.CompletionHandler = (request, _) => Task.FromResult(CompletionFor(request)
            with { Usage = new AiTokenUsage(80, 12, 92) });

        test.ViewModel.AiQuestion = string.Empty;
        await RunQuickAsync(test.ViewModel, test.ViewModel.SendSummaryQuestionCommand);

        Assert.DoesNotContain(test.Client.Requests, r => r.IsChatRouting);
        Assert.DoesNotContain(test.Client.Requests, r => r.EnablePublicWeb);
        Assert.Equal(1, test.Store.FullReads);
    }

    [Fact]
    public async Task UnscopedPublicWebStillRoutesFirstSoDirectAndArchiveQuestionsDoNotBlindlySearchWeb()
    {
        using var test = new Fixture(harness: false);
        await PrepareAsync(test);
        foreach (var group in test.ViewModel.Groups) group.IsSelected = false;
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.PublicWebEnabled = true;

        // 1. Direct answer without selecting any QQ group: router answers directly, zero web search.
        test.ViewModel.AiQuestion = "什么是拉格朗日中值定理？";
        test.Client.CompletionHandler = (request, _) =>
        {
            Assert.True(request.IsChatRouting);
            Assert.True(request.AllowPublicWebRoute);
            return Task.FromResult(new AiCompletion("""{"route":"direct","answer":"若函数在闭区间连续且开区间可导，则存在一点导数等于平均变化率。"}""",
                AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(30, 20, 50) });
        };
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        Assert.DoesNotContain(test.Client.Requests, r => r.EnablePublicWeb);
        Assert.Contains("平均变化率", test.ViewModel.AiAnswer, StringComparison.Ordinal);

        // 2. Question about QQ group chats while no group is selected: pure LLM router returns "full",
        //    and the app prompts to select a group without calling public web.
        test.Client.Requests.Clear();
        test.ViewModel.AiQuestion = "群里今天发了什么作业通知？";
        test.Client.CompletionHandler = (request, _) =>
        {
            Assert.True(request.IsChatRouting);
            Assert.Contains("左侧尚未勾选任何 QQ 会话", request.DynamicContextMemory ?? string.Empty, StringComparison.Ordinal);
            return Task.FromResult(new AiCompletion("""{"route":"full","answer":null}""",
                AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(30, 8, 38) });
        };
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        Assert.Single(test.Client.Requests, r => r.IsChatRouting);
        Assert.DoesNotContain(test.Client.Requests, r => r.EnablePublicWeb);
        Assert.Contains("请先在左侧选择", test.ViewModel.AiAnswer, StringComparison.Ordinal);

        // 3. Natural-language calendar note with NO keyword bypass: goes through LLM router -> academic_import.
        test.Client.Requests.Clear();
        test.ViewModel.AiQuestion = "我明天中午要去健身房，12点，放在日历里";
        test.Client.CompletionHandler = (request, _) =>
        {
            Assert.True(request.IsChatRouting);
            return Task.FromResult(new AiCompletion("""{"route":"academic_import"}""",
                AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(30, 8, 38) });
        };
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        Assert.Single(test.Client.Requests, r => r.IsChatRouting);
        Assert.DoesNotContain(test.Client.Requests, r => r.EnablePublicWeb);

        // 4. External question without selecting any QQ group: router chooses web, then isolated public web runs.
        test.Client.Requests.Clear();
        test.ViewModel.AiQuestion = "南京明天天气怎么样？";
        test.Client.CompletionHandler = (request, _) =>
        {
            if (request.IsChatRouting)
                return Task.FromResult(new AiCompletion("""{"route":"web","answer":null}""",
                    AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(30, 8, 38) });
            Assert.True(request.EnablePublicWeb);
            Assert.True(AiRequestPolicy.IsIsolatedPublicWebRequest(request));
            return Task.FromResult(new AiCompletion("明天晴。", AiCompletionStatus.Completed, "stop")
                { Usage = new AiTokenUsage(40, 10, 50) });
        };
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        Assert.Single(test.Client.Requests, r => r.IsChatRouting);
        Assert.Single(test.Client.Requests, r => r.EnablePublicWeb);
        Assert.Equal("明天晴。", test.ViewModel.AiAnswer);
    }

    [Fact]
    public async Task PriorSummaryRemainsInConversationContextAfterDeselectingGroupsWhileBlockingNewArchiveReads()
    {
        using var test = new Fixture(harness: false);
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.PublicWebEnabled = true;

        // Turn 1: Summarize selected QQ group.
        test.Client.CompletionHandler = (request, _) => Task.FromResult(CompletionFor(request)
            with { Usage = new AiTokenUsage(80, 20, 100) });
        test.ViewModel.AiQuestion = string.Empty;
        await RunQuickAsync(test.ViewModel, test.ViewModel.SendSummaryQuestionCommand);
        Assert.Equal(1, test.Store.FullReads);
        var summaryAnswer = Assert.Single(test.ViewModel.ChatTurns).Answer;
        Assert.False(string.IsNullOrWhiteSpace(summaryAnswer));

        // Now user deselects all QQ groups, so next turn cannot read the local archive anymore,
        // yet the prior summary in this conversation still flows to the next turn.
        foreach (var group in test.ViewModel.Groups) group.IsSelected = false;
        test.Client.Requests.Clear();
        test.ViewModel.AiQuestion = "把刚才总结里那件事再解释一下";
        IReadOnlyList<AiConversationTurn>? observedTurns = null;
        test.Client.CompletionHandler = (request, _) =>
        {
            if (request.IsChatRouting) observedTurns = request.ConversationTurns;
            return Task.FromResult(new AiCompletion("""{"route":"direct","answer":"基于上一轮总结为你展开说明。"}""",
                AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(40, 15, 55) });
        };

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal(1, test.Store.FullReads);
        Assert.Equal(0, test.Store.BoundedReads);
        Assert.Single(test.Client.Requests, r => r.IsChatRouting);
        var priorTurn = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<AiConversationTurn>>(observedTurns));
        Assert.Equal(LocalAiRequestSizer.WithoutCitations(summaryAnswer), priorTurn.Answer);
        Assert.Equal("基于上一轮总结为你展开说明。", test.ViewModel.AiAnswer);
    }

    [Fact]
    public void ChatRoutingSpecAndParserSupportWebOnlyWhenAllowed()
    {
        var baseReq = new AiRequest("gpt-6.1-terra", "今天天气", []) { IsChatRouting = true };
        Assert.Same(StructuredOutputPolicy.ChatRoutingSpec, StructuredOutputPolicy.SpecFor(baseReq));
        Assert.Same(StructuredOutputPolicy.ChatRoutingWithWebSpec,
            StructuredOutputPolicy.SpecFor(baseReq with { AllowPublicWebRoute = true }));
        Assert.Equal(ChatQuestionRoute.Full,
            ChatQuestionRouting.Parse(new("""{"route":"web","answer":null}""", AiCompletionStatus.Completed, "stop"), allowWeb: false).Route);
        Assert.Equal(ChatQuestionRoute.Web,
            ChatQuestionRouting.Parse(new("""{"route":"web","answer":null}""", AiCompletionStatus.Completed, "stop"), allowWeb: true).Route);

        Assert.DoesNotContain("web_query", StructuredOutputPolicy.ChatRoutingWithWebSpec.SchemaJson, StringComparison.Ordinal);
        var rewritten = ChatQuestionRouting.Parse(
            new("""{"route":"web","answer":null,"web_query":"PRIVATE_ARCHIVE_CONTEXT"}""",
                AiCompletionStatus.Completed, "stop"),
            allowWeb: true);
        Assert.Equal(new ChatRoutingDecision(ChatQuestionRoute.Web), rewritten);
    }

    [Fact]
    public async Task ArchiveAcademicImportRouteReadsSelectedArchiveBeforeFinishing()
    {
        using var test = new Fixture(harness: false);
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.AiQuestion = "把群里刚说的讲座记下来";
        test.Client.CompletionHandler = (request, _) => Task.FromResult(request.IsChatRouting
            ? new AiCompletion("""{"route":"archive_academic_import"}""", AiCompletionStatus.Completed, "stop")
                { Usage = new AiTokenUsage(20, 6, 26) }
            : CompletionFor(request) with { Usage = new AiTokenUsage(80, 12, 92) });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Contains(test.Client.Requests, request => request.IsChatRouting);
        Assert.Contains(test.Client.Requests, request => !request.IsChatRouting && request.Evidence.Count > 0);
        Assert.Equal(1, test.Store.FullReads);
    }

    [Theory]
    [InlineData("打开 https://www.iana.org/help/example-domains", true, true, true)]
    [InlineData("打开 https://www.iana.org/help/example-domains", false, true, false)]
    [InlineData("打开 https://www.iana.org/help/example-domains", true, false, false)]
    [InlineData("研究 https://www.iana.org/help/example-domains 和 https://example.org/", true, true, false)]
    [InlineData("这个网页是做什么的？", true, true, false)]
    [InlineData("打开 https://www.iana.org/help/example-domains?secret=not-previously-opened", true, true, false)]
    public async Task PublicWebReopensOnlyAnExplicitUserLinkPreviouslyOpenedInTheConversation(
        string priorQuestion, bool priorWasWeb, bool priorUrlWasOpened, bool shouldReopen)
    {
        const string url = "https://www.iana.org/help/example-domains";
        const string question = "打开刚才那个公开链接";
        using var test = new Fixture(harness: false);
        await PrepareAsync(test);
        var history = new BudgetHistoryStore();
        test.ViewModel.ConfigureChatHistory(history);
        await test.ViewModel.HistoryRefreshTask;
        test.ViewModel.EnableAutomaticChatRouting();
        test.ViewModel.PublicWebEnabled = true;

        var scope = ChatHistoryScope.Capture(history.AccountId, test.Session.ScopeManager.GetCurrent()!.Scope);
        var previousAnswer = $"PRIVATE_ARCHIVE_CONTEXT {url}";
        test.ViewModel.ChatTurns.Add(new(priorQuestion, previousAnswer, string.Empty, string.Empty, "合成回答")
        {
            ContextScope = priorWasWeb ? scope : null,
            ScopeSnapshot = priorWasWeb ? null : scope,
            PublicWebSources = priorWasWeb ? [new(url, "PRIVATE_SOURCE_TITLE") { WasOpened = priorUrlWasOpened }] : null,
            CompletedAtUtc = Start.AddMinutes(1),
            ModelRequests = 1
        });

        test.ViewModel.AiQuestion = question;
        test.Client.CompletionHandler = (request, _) => Task.FromResult(request.IsChatRouting
            ? new AiCompletion("""{"route":"web","web_query":"PRIVATE_ARCHIVE_CONTEXT https://example.com/private-archive"}""",
                AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(50, 16, 66) }
            : new AiCompletion("已打开公开网页。", AiCompletionStatus.Completed, "stop")
            {
                Usage = new AiTokenUsage(70, 24, 94),
                PublicWebSources = [new(url, url) { WasOpened = true }]
            });

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var routeRequest = Assert.Single(test.Client.Requests, request => request.IsChatRouting);
        Assert.Contains(routeRequest.ConversationTurns, turn => turn.Answer == previousAnswer);
        var completed = test.ViewModel.ChatTurns.Last();
        Assert.Equal(question, completed.Question);
        Assert.Equal(shouldReopen, completed.IsPublicWebAnswer);
        if (shouldReopen)
        {
            var webRequest = Assert.Single(test.Client.Requests, request => request.EnablePublicWeb);
            Assert.True(AiRequestPolicy.IsIsolatedPublicWebRequest(webRequest));
            Assert.Equal($"{question}\n公开链接：{url}", webRequest.Question);
            Assert.Contains("重新打开上轮公开链接", completed.EvidenceNotice, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain(test.Client.Requests, request => request.EnablePublicWeb);
            Assert.Contains("请把要打开的公开链接粘贴到当前问题里", completed.Answer, StringComparison.Ordinal);
        }
        Assert.Equal(0, test.Store.FullReads);
    }

    [Fact]
    public void ChatRoleModelEditing_DoesNotRebindModelOptionsCollectionDuringKeystrokes()
    {
        using var test = new Fixture(harness: false);
        var changed = new List<string?>();
        test.ViewModel.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        var initialOptions = test.ViewModel.ChatRoutingModelOptions;
        changed.Clear();

        test.ViewModel.ChatRoutingModelId = "gpt-6.2-s";
        Assert.Equal("gpt-6.2-s", test.ViewModel.ChatRoutingModelId);
        Assert.DoesNotContain(nameof(MainWindowViewModel.ChatRoutingModelOptions), changed);
        Assert.Same(initialOptions, test.ViewModel.ChatRoutingModelOptions);
    }

    [Fact]
    public async Task PerRoleChatModelSettingsRouteIndependentlyIncludingCustomApiProvider()
    {
        using var test = new Fixture(harness: false);
        await PrepareAsync(test);
        test.ViewModel.EnableAutomaticChatRouting();

        var apiClient = new FakeClient
        {
            CompletionHandler = (request, _) => Task.FromResult(new AiCompletion(
                """{"route":"direct","answer":"由独立 API 路由模型直接回复。"}""",
                AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(30, 10, 40) })
        };
        test.ViewModel.ConfigureDirectApiClient(apiClient);

        AiRoleModelSetting? savedRouting = null;
        AiRoleModelSetting? savedImport = null;
        test.ViewModel.ConfigureChatRoleModels(
            AiRoleModelSetting.DefaultFastRole,
            AiRoleModelSetting.DefaultFastRole,
            (routing, import) => { savedRouting = routing; savedImport = import; });

        // Verify defaults are gpt-6.1-terra with thinking disabled ("none").
        Assert.Equal(LocalAiDefaults.PreferredModelId, test.ViewModel.ChatRoutingModelId);
        Assert.Equal("none", test.ViewModel.ChatRoutingEffort);
        Assert.Equal(LocalAiDefaults.PreferredModelId, test.ViewModel.ChatAcademicImportModelId);
        Assert.Equal("none", test.ViewModel.ChatAcademicImportEffort);

        // Configure routing to use an independent API Key provider + custom model, while import stays Codex Terra + low.
        test.ViewModel.ChatRoutingProvider = AiRoleModelSetting.ApiProviderKey;
        test.ViewModel.ChatRoutingModelId = "deepseek-chat";
        test.ViewModel.ChatAcademicImportProvider = AiRoleModelSetting.CodexProviderKey;
        test.ViewModel.ChatAcademicImportModelId = LocalAiDefaults.PreferredModelId;
        test.ViewModel.ChatAcademicImportEffort = "low";
        test.ViewModel.SaveChatRoleModelsCommand.Execute(null);

        Assert.Equal(new AiRoleModelSetting("api", "deepseek-chat", "none"), savedRouting);
        Assert.Equal(new AiRoleModelSetting("codex", LocalAiDefaults.PreferredModelId, "low"), savedImport);

        // ResolveChatRoleTarget must resolve routing to apiClient/deepseek-chat and import to codex/gpt-6.1-terra/low.
        var importTarget = test.ViewModel.ResolveChatRoleTarget(
            test.ViewModel.ChatAcademicImportModelSetting, test.Client, LocalAiDefaults.PreferredModelId, "medium", isRouting: false);
        Assert.Same(test.Client, importTarget.Client);
        Assert.Equal(LocalAiDefaults.PreferredModelId, importTarget.ModelId);
        Assert.Equal("low", importTarget.ReasoningEffort);
        Assert.False(importTarget.IsApiProvider);

        // Ask a question and confirm semantic routing hits the configured API client + custom model instead of main Codex client.
        test.Client.Requests.Clear();
        test.ViewModel.AiQuestion = "1加1等于几？";
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var apiReq = Assert.Single(apiClient.Requests);
        Assert.True(apiReq.IsChatRouting);
        Assert.Equal("deepseek-chat", apiReq.ModelId);
        Assert.Equal("none", apiReq.ReasoningEffort);
        Assert.Empty(test.Client.Requests);
        Assert.Equal("由独立 API 路由模型直接回复。", test.ViewModel.AiAnswer);
    }

    [Fact]
    public async Task UnscopedNaturalRememberRoutesViaLlmToConfirmationCardWithoutSilentSave()
    {
        var archivePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"arior-remember-route-{Guid.NewGuid():N}.db");
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        const string account = "10001";
        try
        {
            using var archive = QqAiAssistant.Platform.Windows.Storage.EncryptedMessageArchive.OpenForTests(archivePath, key);
            archive.BindAccount(account);
            var desktop = (LiveDesktopSession)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(desktop, archive);
            await using var workflow = new QqAiAssistant.App.Services.AcademicWorkflow.AcademicWorkflowController(
                desktop, new FakeClient(), _ => Task.CompletedTask, deferBackgroundWorkers: true);
            workflow.SetContext(account, []);

            using var test = new Fixture(harness: false);
            test.ViewModel.ConfigureAcademicFeedback(workflow);
            await PrepareAsync(test);
            test.ViewModel.EnableAutomaticChatRouting();
            foreach (var group in test.ViewModel.Groups) group.IsSelected = false;
            Assert.Equal(0, test.ViewModel.SelectedCount);

            test.Client.CompletionHandler = (request, _) =>
            {
                Assert.True(request.IsChatRouting);
                return Task.FromResult(new AiCompletion(
                    """{"route":"remember","answer":null,"memory_fact":"每月底提交一次实验总结","memory_kind":"convention","memory_key":null,"memory_scope":"global"}""",
                    AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(45, 20, 65) });
            };

            test.ViewModel.AiQuestion = "以后注意一下，每月底都要提交一次实验总结";
            Assert.True(test.ViewModel.CanAskAi);
            await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

            var turn = Assert.Single(test.ViewModel.ChatTurns);
            var proposal = Assert.Single(turn.KnowledgeProposals!);
            Assert.Equal("每月底提交一次实验总结", proposal.Text);
            Assert.True(proposal.IsPending);
            // Must NOT save silently before user clicks SaveCommand.
            Assert.Empty(new QqAiAssistant.App.Services.AcademicWorkflow.AcademicWorkflowStore(archive, account)
                .ReadKnowledgeCards(new HashSet<string>(StringComparer.Ordinal)));

            // Clicking SaveCommand persists the card.
            proposal.SaveCommand.Execute(null);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (proposal.SaveCommand.IsRunning && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert.False(proposal.IsPending);
            var saved = Assert.Single(new QqAiAssistant.App.Services.AcademicWorkflow.AcademicWorkflowStore(archive, account)
                .ReadKnowledgeCards(new HashSet<string>(StringComparer.Ordinal)));
            Assert.Equal("每月底提交一次实验总结", saved.Text);
        }
        finally
        {
            if (System.IO.File.Exists(archivePath)) System.IO.File.Delete(archivePath);
        }
    }

    [Fact]
    public async Task UnscopedComposerSaveToMemoryQuickButtonAppearsOnlyWithoutSelectedGroupsAndGeneratesPreviewCard()
    {
        var archivePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"arior-quick-mem-{Guid.NewGuid():N}.db");
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        const string account = "10001";
        try
        {
            using var archive = QqAiAssistant.Platform.Windows.Storage.EncryptedMessageArchive.OpenForTests(archivePath, key);
            archive.BindAccount(account);
            var desktop = (LiveDesktopSession)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(desktop, archive);
            await using var workflow = new QqAiAssistant.App.Services.AcademicWorkflow.AcademicWorkflowController(
                desktop, new FakeClient(), _ => Task.CompletedTask, deferBackgroundWorkers: true);
            workflow.SetContext(account, []);

            using var test = new Fixture(harness: false);
            test.ViewModel.ConfigureAcademicFeedback(workflow);
            await PrepareAsync(test);

            // With a group selected, quick memory prompt stays hidden.
            Assert.True(test.ViewModel.SelectedCount > 0);
            test.ViewModel.AiQuestion = "老地方是仙二201";
            Assert.False(test.ViewModel.CanSaveToMemoryPrompt);

            // Deselecting all groups while text is present surfaces the quick button.
            foreach (var group in test.ViewModel.Groups) group.IsSelected = false;
            Assert.Equal(0, test.ViewModel.SelectedCount);
            Assert.True(test.ViewModel.CanSaveToMemoryPrompt);

            // Clearing input hides it again.
            test.ViewModel.AiQuestion = "   ";
            Assert.False(test.ViewModel.CanSaveToMemoryPrompt);

            // Typing natural text without prefix and clicking SaveToMemoryCommand creates a confirmation card locally.
            test.ViewModel.AiQuestion = "老地方就是仙二201";
            Assert.True(test.ViewModel.CanSaveToMemoryPrompt);
            await RunAsync(test.ViewModel, test.ViewModel.SaveToMemoryCommand);

            Assert.Empty(test.Client.Requests);
            var turn = Assert.Single(test.ViewModel.ChatTurns);
            var proposal = Assert.Single(turn.KnowledgeProposals!);
            Assert.Equal("老地方就是仙二201", proposal.Text);
            Assert.True(proposal.IsPending);
            Assert.False(proposal.HasGroup);
        }
        finally
        {
            if (System.IO.File.Exists(archivePath)) System.IO.File.Delete(archivePath);
        }
    }
}
