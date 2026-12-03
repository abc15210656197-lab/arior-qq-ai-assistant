using System.Xml.Linq;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AiBudgetPresentationTests
{
    [Fact]
    public void CacheCountIsShownAsAnInputSubsetWithoutSubtractingFromTotal()
    {
        var turn = Turn(new AiTokenUsage(1000, 100, 1100) { CachedInputTokens = 600, CachedInputReportedRequests = 1 });
        Assert.Contains($"{1100:N0} token", turn.UsageText);
        Assert.Contains("输入中缓存命中 600", turn.UsageText);
        Assert.Equal(1100, turn.TokenUsage!.TotalTokens);
    }

    [Fact]
    public void PartialCacheReportsAreDistinguishedFromPartialOverallUsage()
    {
        var turn = Turn(new AiTokenUsage(1000, 100, 1100) { CachedInputTokens = 300, CachedInputReportedRequests = 1 })
            with { ModelRequests = 3, UsageReportedRequests = 2 };
        Assert.Contains($"已报告 {1100:N0} token", turn.UsageText);
        Assert.Contains("仅 2/3 次请求已报告", turn.UsageText);
        Assert.Contains("其余用量未知", turn.UsageText);
        Assert.Contains("缓存仅 1/2 次请求已报告", turn.UsageText);
    }

    [Fact]
    public void MissingCacheCountIsUnknownRatherThanZero()
    {
        Assert.Contains("缓存用量未报告", Turn(new(1000, 100, 1100)).UsageText);
        var zero = Turn(new AiTokenUsage(1000, 100, 1100) { CachedInputTokens = 0, CachedInputReportedRequests = 1 });
        Assert.Contains("缓存命中 0", zero.UsageText);
        Assert.DoesNotContain("缓存用量未报告", zero.UsageText);
    }

    [Fact]
    public void InterruptedHistoryStillShowsAlreadyReportedConsumption()
    {
        var turn = Turn(new(1000, 100, 1100)) with { HistoryStatus = ChatHistoryTurnStatus.Interrupted };
        Assert.Contains("未完成", turn.CompletionSummary);
        Assert.Contains($"{1100:N0} token", turn.CompletionSummary);
        Assert.Contains("未自动重发", turn.CompletionSummary);
    }

    [Fact]
    public void CompletedAnswerSeparatesUnknownUsageFromReportedZeroAndLocalOnly()
    {
        var unknown = Turn(null);
        Assert.Equal("1 次请求累计 · 用量未知", unknown.UsageText);
        Assert.DoesNotContain("未完成", unknown.CompletionSummary);
        Assert.Contains("用量未知", unknown.CompletionSummary);

        var reportedZero = Turn(new(0, 0, 0));
        Assert.Contains("0 token", reportedZero.UsageText);
        Assert.DoesNotContain("用量未知", reportedZero.UsageText);
        Assert.Equal("未调用模型", (unknown with { ModelRequests = 0 }).UsageText);
    }

    [Fact]
    public void BudgetEditorStaysInSettingsAndSelectionEstimateIsPlainTextBelowTheComposer()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var editor = document.Descendants(ui + "TextBox").Single(element =>
            ((string?)element.Attribute("Text"))?.Contains("AiBudgetLimitText", StringComparison.Ordinal) == true);
        Assert.Contains(editor.Ancestors(ui + "TabItem"), element => (string?)element.Attribute("Header") == "模型与授权");
        Assert.DoesNotContain(document.Descendants(ui + "Border"), element =>
            ((string?)element.Attribute("Visibility"))?.Contains("HasAiBudgetPreview", StringComparison.Ordinal) == true);
        var preview = document.Descendants(ui + "TextBlock").Single(element =>
            ((string?)element.Attribute("Text"))?.Contains("SelectionCostText", StringComparison.Ordinal) == true);
        Assert.Null(preview.Attribute("Background"));
        Assert.Contains("SelectionCostDetails", (string?)preview.Attribute("ToolTip"));
    }

    private static ChatTurnViewModel Turn(AiTokenUsage? usage) => new("合成问题", "合成答案", "", "", "model")
    {
        TokenUsage = usage, ModelRequests = 1, UsageReportedRequests = usage is null ? 0 : 1,
        CompletedAtUtc = DateTimeOffset.Parse("2026-10-25T00:00:00Z")
    };
}
