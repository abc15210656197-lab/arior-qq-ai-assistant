using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long? _contextUsedTokens;
    private bool _contextUsageIsEstimated;
    public long ContextWindowTokens => HarnessModelContextPolicy.Window(IsQwenProvider ? "qwen" : "codex", SelectedAiModel ?? string.Empty);
    public long? ContextUsedTokens => _contextUsedTokens;
    public bool ContextUsageIsEstimated => _contextUsageIsEstimated;
    public double ContextUsageFraction => ContextUsedTokens is { } used ? Math.Clamp(used / (double)ContextWindowTokens, 0, 1) : 0;
    public string ContextUsageText => ContextUsedTokens is not { } used
        ? $"上下文占用待确认 · 窗口 {ContextWindowTokens:N0} token；累计用量另行统计。"
        : (_contextUsageIsEstimated ? "当前请求预估" : "最近一次请求") + $"上下文 {used:N0} / {ContextWindowTokens:N0} token（{ContextUsageFraction:P0}）" +
            (_contextUsageIsEstimated ? "，含输出预留；不是实际账单。" : "；累计用量见回答下方。");

    private void InitializeContextUsage()
    {
        PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(SelectedAiProvider) or nameof(SelectedAiModel) or nameof(CurrentChatSessionId) or nameof(SelectedCount))
                ResetContextUsage();
        };
        TimeRange.RangeChanged += (_, _) => { if (!_aiBusy) ResetContextUsage(); };
    }

    private void ResetContextUsage()
    {
        _contextUsedTokens = null; _contextUsageIsEstimated = false;
        NotifyContextUsage();
    }

    private void CaptureHarnessContextUsage(IHarnessQuestionSession? question)
    {
        if (question is null || _disposed) return;
        var status = question.BudgetStatus;
        if (status.ScopeGeneration != _liveSession?.ScopeManager.GetCurrent()?.Generation) return;
        _contextUsedTokens = status.CurrentContextTokens;
        _contextUsageIsEstimated = status.ContextUsageIsEstimated;
        NotifyContextUsage();
    }

    private void NotifyContextUsage()
    {
        foreach (var name in new[] { nameof(ContextWindowTokens), nameof(ContextUsedTokens), nameof(ContextUsageIsEstimated),
            nameof(ContextUsageText), nameof(ContextUsageFraction) }) OnPropertyChanged(name);
    }
}
