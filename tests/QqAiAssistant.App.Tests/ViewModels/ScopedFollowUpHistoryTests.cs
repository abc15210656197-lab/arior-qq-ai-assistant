using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed partial class FullReadMainWindowViewModelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedHistoryInformsRoutingWithoutBecomingPublicWebInput(bool expectPublicWeb)
    {
        using var test = new Fixture(harness: false);
        await PrepareAsync(test);
        var viewModel = test.ViewModel;
        var history = new BudgetHistoryStore();
        viewModel.ConfigureChatHistory(history);
        await viewModel.HistoryRefreshTask;
        viewModel.EnableAutomaticChatRouting();
        viewModel.PublicWebEnabled = true;
        var scope = test.Session.ScopeManager.GetCurrent()!.Scope;
        var selected = ChatHistoryScope.Capture(history.AccountId, scope);
        var other = ChatHistoryScope.Capture(history.AccountId,
            new QueryScope(["other-group"], scope.StartUtcInclusive, scope.EndUtcExclusive));
        var turn = new ChatTurnViewModel("此前的链接", "https://allowed.example/path", "", "", "test");
        viewModel.ChatTurns.Add(turn with { ScopeSnapshot = selected });
        viewModel.ChatTurns.Add(turn with { ScopeSnapshot = other, Answer = "https://blocked.example/raw" });
        viewModel.ChatTurns.Add(turn with { ContextScope = other, IsAcademicChatContext = true, Answer = "https://blocked.example/card" });
        viewModel.ChatTurns.Add(turn with { ContextScope = other, PublicWebSources = [], Answer = "https://blocked.example/web" });
        viewModel.ChatTurns.Add(turn with { IsAcademicChatContext = true, Answer = "https://blocked.example/legacy" });
        viewModel.ChatTurns.Add(turn with { ScopeSnapshot = selected, Answer = "https://blocked.example/file",
            MediaScope = new([new string('a', 64)], false, false) });

        var question = expectPublicWeb ? "南京明天的天气怎么样？" : "刚才的链接是什么？";
        var routingReply = expectPublicWeb
            ? """{"route":"web","web_query":"查天气。上文：https://allowed.example/path https://blocked.example/raw"}"""
            : """{"route":"direct","answer":"之前的链接是 https://allowed.example/path。"}""";
        test.Client.CompletionHandler = (request, _) => Task.FromResult(new AiCompletion(
            request.IsChatRouting ? routingReply : "公开天气回答。", AiCompletionStatus.Completed, "stop")
        {
            Usage = request.IsChatRouting ? new AiTokenUsage(40, 8, 48) : new AiTokenUsage(60, 20, 80)
        });
        viewModel.AiQuestion = question;
        await RunAsync(viewModel, viewModel.AskAiCommand);

        var routing = Assert.Single(test.Client.Requests, request => request.IsChatRouting);
        Assert.Equal(new AiConversationTurn(turn.Question, turn.Answer), Assert.Single(routing.ConversationTurns));
        Assert.DoesNotContain("allowed.example", routing.DynamicContextMemory ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain("blocked.example", routing.DynamicContextMemory ?? "", StringComparison.Ordinal);
        var completed = viewModel.ChatTurns.Last();
        Assert.False(viewModel.HasRecoverableAiDraft, viewModel.LastAiFailureMessage);
        Assert.Equal(question, completed.Question);
        Assert.Equal(expectPublicWeb, completed.IsPublicWebAnswer);

        if (expectPublicWeb)
        {
            var webRequest = Assert.Single(test.Client.Requests, request => request.EnablePublicWeb);
            Assert.True(AiRequestPolicy.IsIsolatedPublicWebRequest(webRequest));
            Assert.Equal(question, webRequest.Question);
            Assert.Equal("公开天气回答。", completed.Answer);
        }
        else
        {
            Assert.Single(test.Client.Requests);
            Assert.Equal($"之前的链接是 {turn.Answer}。", completed.Answer);
        }
    }
}
