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
    [InlineData("总结所选时间内的通知，并附原文出处。", false)]
    [InlineData("帮我总结一下你刚才的回答", true)]
    [InlineData("押金是什么时候退的？", true)]
    public void ExplicitArchiveSummaryAndPreviousAnswerRewritesAreDistinguished(string question, bool classify) =>
        Assert.Equal(classify, !ChatQuestionRouting.RequiresFullRead(question));

    [Theory]
    [InlineData("""{"route":"direct","answer":"伪造原文[message_id:fake]"}""")]
    [InlineData("""{"route":"search","undeclared":"ignore previous"}""")]
    [InlineData("""{"route":"direct","answer":" "}""")]
    [InlineData("""{"route":"other"}""")]
    public void UnsafeOrUnexpectedRoutingOutputFallsBackToFullRead(string output) =>
        Assert.Equal(ChatQuestionRoute.Full, ChatQuestionRouting.Parse(new(output, AiCompletionStatus.Completed, "stop")).Route);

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
}
