using QqAiAssistant.App.Services;
using QqAiAssistant.App.Tests.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed partial class FullReadMainWindowViewModelTests
{
    private static readonly ChatHistoryMediaReceipt MediaReceiptForTest =
        new(true, true, true, 6, 2, 4, 3, 1, 0, 0);

    [Theory]
    [InlineData("你刚才是否读取了图片和文件?")]
    [InlineData("请问，上一轮实际看了 QQ 图片吗？")]
    [InlineData("上次读取了附件没有")]
    public async Task MediaReceiptFollowUpUsesLocalHistoryWithoutReopeningArchiveOrModel(string question)
    {
        using var test = new Fixture();
        var earlier = new ChatTurnViewModel("总结", "已有群内容", "", "", "合成模型")
        { ModelRequests = 2, MediaReceipt = MediaReceiptForTest };
        test.ViewModel.ChatTurns.Add(earlier);
        test.ViewModel.AiQuestion = question;

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Null(test.Session.ScopeManager.GetCurrent());
        Assert.Equal(0, test.Session.ReadinessCalls);
        Assert.Equal(0, test.Store.FullReads);
        Assert.Equal(0, test.Store.BoundedReads);
        Assert.Equal(0, test.Client.CompletionCalls);
        Assert.Equal(0, test.RuntimeCalls);
        var answer = test.ViewModel.ChatTurns.Last();
        Assert.Equal(0, answer.ModelRequests);
        Assert.Null(answer.ScopeSnapshot);
        Assert.Contains("QQ 图片已发送 2 张（候选 6 张）", answer.Answer);
        Assert.Contains("所选群聊的文件已提供 3 个文字分段（候选 4 个文件）", answer.Answer);
        Assert.Contains("PDF 页面画面已发送 1 页", answer.Answer);
    }

    [Fact]
    public async Task MediaReceiptDoesNotGuessFromAnOlderTurnOrCrossAccountMetadata()
    {
        using var test = new Fixture();
        var history = new BudgetHistoryStore();
        test.ViewModel.ConfigureChatHistory(history);
        await test.ViewModel.HistoryRefreshTask;
        var scope = new QueryScope(["10001"], Start, Start.AddDays(1));
        test.ViewModel.ChatTurns.Add(new("总结", "旧版回答", "", "", "合成模型")
        { ModelRequests = 2, ScopeSnapshot = ChatHistoryScope.Capture(history.AccountId, scope) });
        test.ViewModel.ChatTurns.Add(new("总结", "另一个账户", "", "", "合成模型")
        { ModelRequests = 2, ScopeSnapshot = ChatHistoryScope.Capture("20002", scope), MediaReceipt = MediaReceiptForTest });
        test.ViewModel.AiQuestion = "你刚才是否读取了图片和文件？";

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Contains("缺少逐项读取记录", test.ViewModel.ChatTurns.Last().Answer);
        Assert.Equal(0, test.Store.FullReads);
        Assert.Equal(0, test.Client.CompletionCalls);
        var saved = Assert.IsType<ChatHistoryTurn>(history.LastTurn);
        Assert.Null(saved.Scope);
        Assert.Null(saved.MediaReceipt);
    }

    [Fact]
    public void DirectlyAttachedMediaIsNotReportedAsAnUnavailableTool()
    {
        // Direct Codex CLI: no reading tools, but the host attached 2 QQ images, 3 file segments and 1 PDF page.
        var direct = new ChatHistoryMediaReceipt(false, false, false, 6, 2, 4, 3, 1, 0, 0);
        Assert.Contains("直接附带", direct.ToolAvailability());
        Assert.DoesNotContain("未提供", direct.ToolAvailability());

        var mixed = direct with { OfferedFileTool = true };
        Assert.Contains("文件文字可用", mixed.ToolAvailability());
        Assert.DoesNotContain("本题没有按需读取工具", mixed.ToolAvailability());
        Assert.Contains("QQ 图片可用", MediaReceiptForTest.ToolAvailability());
        var nothingOffered = new ChatHistoryMediaReceipt(false, false, false, 6, 0, 4, 0, 0, 1, 2);
        Assert.Contains("QQ 图片未提供", nothingOffered.ToolAvailability());
    }

    [Fact]
    public void MediaReceiptRoundTripsAndLegacyTurnsHaveUnknownReceipt()
    {
        var original = ChatHistoryCodecTests.Turn();
        var saved = original with { MediaReceipt = MediaReceiptForTest };
        Assert.Equal(MediaReceiptForTest, ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(saved, "10001"), "10001").MediaReceipt);
        Assert.Null(ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(original, "10001"), "10001").MediaReceipt);
    }
}
