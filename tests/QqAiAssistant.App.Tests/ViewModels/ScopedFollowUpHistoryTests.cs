using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed partial class FullReadMainWindowViewModelTests
{
    [Fact]
    public async Task ScopedRouterUsesOnlyCoveredHistoryForAnswersAndRecentUrls()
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

        test.Client.CompletionHandler = (_, _) => Task.FromResult(new AiCompletion(
            """{"route":"direct","answer":"根据已选范围回答。"}""", AiCompletionStatus.Completed, "stop"));
        viewModel.AiQuestion = "刚才的链接是什么？";
        await RunAsync(viewModel, viewModel.AskAiCommand);
        var request = Assert.Single(test.Client.Requests, candidate => candidate.IsChatRouting);
        Assert.Equal(turn.Answer, Assert.Single(request.ConversationTurns).Answer);
        Assert.Contains("https://allowed.example/path", request.DynamicContextMemory, StringComparison.Ordinal);
        Assert.DoesNotContain("blocked.example", request.DynamicContextMemory ?? "", StringComparison.Ordinal);
    }
}
