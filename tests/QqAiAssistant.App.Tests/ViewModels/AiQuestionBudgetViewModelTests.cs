using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class AiQuestionBudgetViewModelTests
{
    private static MainWindowViewModel Create()
    {
        var start = DateTimeOffset.Parse("2026-10-25T00:00:00Z");
        return new(new LocalMessageQueryService(new InMemoryMessageCatalog()),
            [new GroupOptionViewModel("synthetic-budget-group", "合成群")],
            new TimeRangeViewModel(start.AddDays(-1), start.AddDays(2), start, start.AddDays(1), TimeZoneInfo.Utc));
    }

    [Fact]
    public async Task BudgetOnlyChangesAfterSuccessfulSaveAndCapturedQuestionKeepsItsSnapshot()
    {
        using var vm = Create();
        var saves = new List<long>();
        vm.ConfigureAiBudgetPreferences(1_000_000, saves.Add);
        var currentQuestion = vm.CaptureAiBudgetSettings();
        Assert.True(vm.IsAiBudgetConfigured);
        vm.AiBudgetLimitText = "50,000";
        Assert.Equal(1_000_000, vm.CaptureAiBudgetSettings().TokenLimit);
        await Execute(vm.SaveAiBudgetPreferenceCommand);
        Assert.Equal(new long[] { 50_000 }, saves);
        Assert.Equal(50_000, vm.CaptureAiBudgetSettings().TokenLimit);
        Assert.Equal(1_000_000, currentQuestion.TokenLimit);
        Assert.Contains("下一题", vm.AiBudgetPreferenceStatus);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("4999")]
    [InlineData("10000001")]
    [InlineData("1e6")]
    [InlineData("100万")]
    [InlineData("50,00")]
    public async Task InvalidEditsNeverChangeTheEffectiveBudgetOrWritePreferences(string input)
    {
        using var vm = Create();
        var saves = new List<long>();
        vm.ConfigureAiBudgetPreferences(1_000_000, saves.Add);
        vm.AiBudgetLimitText = input;
        await Execute(vm.SaveAiBudgetPreferenceCommand);
        Assert.Empty(saves);
        Assert.Equal(1_000_000, vm.CaptureAiBudgetSettings().TokenLimit);
        Assert.True(vm.HasWorkspaceNotice);
        Assert.Contains("未改变", vm.AiBudgetPreferenceStatus);
    }

    [Fact]
    public async Task SaveFailureIsVisibleAndDoesNotApplyTheDraftLimit()
    {
        using var vm = Create();
        vm.ConfigureAiBudgetPreferences(1_000_000, _ => throw new IOException("synthetic failure"));
        vm.AiBudgetLimitText = "50000";
        await Execute(vm.SaveAiBudgetPreferenceCommand);
        Assert.Equal(1_000_000, vm.CaptureAiBudgetSettings().TokenLimit);
        Assert.Contains("未能保存", vm.WorkspaceNoticeMessage);
        Assert.False(vm.IsAiBudgetSaving);
    }

    [Fact]
    public void InvalidLoadedBudgetFallsBackToDefaultSafetyLimit()
    {
        using var vm = Create();
        vm.ConfigureAiBudgetPreferences(-1, null);
        Assert.True(vm.IsAiBudgetConfigured);
        Assert.Equal(5_000_000, vm.CaptureAiBudgetSettings().TokenLimit);
        Assert.True(vm.HasWorkspaceNotice);
        Assert.Contains("已启用默认单题上限", vm.AiBudgetPreferenceStatus);
    }

    [Fact]
    public async Task OpenAdditionalChatUsesTheLatestSavedSettingForItsNextQuestion()
    {
        using var primary = Create();
        using var secondary = Create();
        primary.ConfigureAiBudgetPreferences(5_000_000, _ => { });
        secondary.ConfigureAiBudgetPreferences(5_000_000, null, readShared: primary.CaptureAiBudgetSettings);
        var currentQuestion = secondary.CaptureAiBudgetSettings();
        primary.AiBudgetLimitText = "2000000";
        await Execute(primary.SaveAiBudgetPreferenceCommand);
        Assert.Equal(2_000_000, secondary.CaptureAiBudgetSettings().TokenLimit);
        Assert.Equal(5_000_000, currentQuestion.TokenLimit);
    }

    [Fact]
    public void PreviewSeparatesKnownFirstRoundFromUnknownReductionAndCanBeCleared()
    {
        using var vm = Create();
        vm.ConfigureAiBudgetPreferences(1_000_000, null);
        vm.ReportAiBudgetPreview(new(12_000, 4, 4, 300_000, 32_768, true, 1_000_000, 8192));
        Assert.True(vm.HasAiBudgetPreview);
        Assert.Contains("首轮", vm.AiBudgetPreviewText);
        Assert.Contains("汇总用量另计", vm.AiBudgetPreviewText);
        Assert.Contains("尚未知", vm.AiBudgetPreviewDetails);
        Assert.Contains("非精确账单", vm.AiBudgetPreviewText);
        vm.ClearAiBudgetPreview();
        Assert.False(vm.HasAiBudgetPreview);
        Assert.Empty(vm.AiBudgetPreviewDetails);
    }

    [Fact]
    public void InterruptedBudgetReportsKnownUsageAndKeepsUnknownConsumptionExplicit()
    {
        using var vm = Create();
        vm.ConfigureAiBudgetPreferences(1_000_000, null);
        vm.ReportAiBudgetFailure(new Failure(new(1_000_000, new AiTokenUsage(4000, 500, 4500), 2, 1, 9000, 0, 9000)));
        Assert.Contains("本题未完成", vm.AiBudgetPreviewText);
        Assert.Contains($"已报告 {4500:N0} token", vm.AiBudgetPreviewText);
        Assert.Contains("其余用量未知", vm.AiBudgetPreviewText);
        Assert.Contains("1/2 次请求", vm.AiBudgetPreviewDetails);
        Assert.Contains($"保留 {9000:N0} 保护量", vm.AiBudgetPreviewDetails);
        Assert.Contains("已停止后续请求", vm.AiBudgetPreviewText);
        Assert.Equal(1_000_000, vm.CaptureAiBudgetSettings().TokenLimit);
    }

    [Fact]
    public void InterruptedBudgetWithNoReportShowsUnknownUsageAndStaysIncomplete()
    {
        using var vm = Create();
        vm.ReportAiBudgetFailure(new Failure(new(1_000_000, null, 1, 0, 9000, 0, 9000)));
        Assert.Equal("本题未完成 · 用量未知 · 已停止后续请求", vm.AiBudgetPreviewText);
        Assert.Contains("用量未知（0/1 次请求已报告）", vm.AiBudgetPreviewDetails);
    }

    private sealed record Failure(AiQuestionBudgetStatus BudgetStatus) : IAiQuestionBudgetFailure;
    private static async Task Execute(AsyncRelayCommand command)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, EventArgs args) { if (command.CanExecute(null)) completed.TrySetResult(); }
        command.CanExecuteChanged += Changed;
        try
        {
            Assert.True(command.CanExecute(null));
            command.Execute(null);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { command.CanExecuteChanged -= Changed; }
    }
}
