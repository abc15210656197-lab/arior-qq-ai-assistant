using System.Globalization;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long _aiBudgetTokenLimit = AiQuestionBudgetSettings.DefaultTokenLimit;
    private string _aiBudgetLimitText = AiQuestionBudgetSettings.DefaultTokenLimit.ToString(CultureInfo.InvariantCulture);
    private string _aiBudgetPreferenceStatus = "上下文默认 1,000,000 token；未设置累计用量上限";
    private string _aiBudgetPreviewText = string.Empty;
    private string _aiBudgetPreviewDetails = string.Empty;
    private bool _isAiBudgetSaving;
    private Action<long>? _saveAiBudget;
    private AsyncRelayCommand? _saveAiBudgetPreferenceCommand;

    public bool IsAiBudgetConfigured { get; private set; }
    public bool IsAiBudgetSaving { get => _isAiBudgetSaving; private set => SetProperty(ref _isAiBudgetSaving, value); }
    public string AiBudgetLimitText
    {
        get => _aiBudgetLimitText;
        set
        {
            if (!SetProperty(ref _aiBudgetLimitText, value ?? string.Empty)) return;
            AiBudgetPreferenceStatus = TryReadBudgetText(out _) ? CurrentLimitText + "；保存后用于下一题。" :
                "0 表示不限制累计用量，也可填 5,000–10,000,000；上下文容量不受此设置改变。";
        }
    }
    public string AiBudgetPreferenceStatus { get => _aiBudgetPreferenceStatus; private set => SetProperty(ref _aiBudgetPreferenceStatus, value); }
    public string AiBudgetPreviewText
    {
        get => _aiBudgetPreviewText;
        private set
        {
            if (!SetProperty(ref _aiBudgetPreviewText, value)) return;
            OnPropertyChanged(nameof(HasAiBudgetPreview));
        }
    }
    public string AiBudgetPreviewDetails { get => _aiBudgetPreviewDetails; private set => SetProperty(ref _aiBudgetPreviewDetails, value); }
    public bool HasAiBudgetPreview => AiBudgetPreviewText.Length != 0;
    public AsyncRelayCommand SaveAiBudgetPreferenceCommand => _saveAiBudgetPreferenceCommand ??= new(
        SaveAiBudgetPreferenceAsync, () => IsAiBudgetConfigured && !_disposed && !_aiBusy && !IsAiBudgetSaving);

    public void ConfigureAiBudgetPreferences(long tokenLimit, Action<long>? save, string? loadNotice = null)
    {
        if (_disposed) return;
        if (tokenLimit != 0 && tokenLimit is < AiQuestionBudgetSettings.MinimumTokenLimit or > AiQuestionBudgetSettings.MaximumTokenLimit)
        {
            tokenLimit = AiQuestionBudgetSettings.DefaultTokenLimit;
            loadNotice = "可选用量上限设置无效，未启用累计限额；模型上下文保护仍有效。";
        }
        _aiBudgetTokenLimit = tokenLimit;
        _aiBudgetLimitText = tokenLimit.ToString(CultureInfo.InvariantCulture);
        _saveAiBudget = save;
        IsAiBudgetConfigured = true;
        OnPropertyChanged(nameof(IsAiBudgetConfigured));
        OnPropertyChanged(nameof(AiBudgetLimitText));
        AiBudgetPreferenceStatus = string.IsNullOrWhiteSpace(loadNotice) ? CurrentLimitText + "；与单次上下文容量分别管理。" : loadNotice;
        if (!string.IsNullOrWhiteSpace(loadNotice)) SetWorkspaceNotice(loadNotice);
        _saveAiBudgetPreferenceCommand?.NotifyCanExecuteChanged();
    }

    public AiQuestionBudgetSettings CaptureAiBudgetSettings() => new(_aiBudgetTokenLimit);

    public void ReportAiBudgetPreview(FullReadPreparationPreview preview)
    {
        if (_disposed) return;
        AiBudgetPreviewDetails = preview.Summary;
        AiBudgetPreviewText = preview.KnownOriginalRequests == 0 ? "本次仅本地检查，不消耗模型 token" :
            $"{preview.MessageCount:N0} 条 · {preview.OriginalBatchCount:N0} 段 · 首轮保护量 {preview.KnownReservationTokens:N0}" +
            (preview.TokenLimit is > 0 and var limit ? $" / 可选累计上限 {limit:N0}" : " · 无累计限额") +
            (preview.RequiresReduction ? " · 汇总用量另计" : "") + " · 非精确账单";
    }

    public void ReportAiBudgetFailure(IAiQuestionBudgetFailure failure)
    {
        if (_disposed) return;
        var status = failure.BudgetStatus;
        _answerTokenUsage = status.ActualUsage;
        _answerModelRequests = status.StartedRequests;
        _answerUsageRequests = status.UsageReportedRequests;
        AiBudgetPreviewDetails = status.Summary;
        var usage = status.ActualUsage is { } actual
            ? $"已报告 {actual.TotalTokens:N0} token" + (status.UsageReportedRequests < status.StartedRequests ? " · 其余用量未知" : string.Empty)
            : status.StartedRequests > 0 ? "用量未知" : "未调用模型";
        AiBudgetPreviewText = $"本题未完成 · {usage} · 已停止后续请求";
    }

    public void ClearAiBudgetPreview()
    {
        AiBudgetPreviewText = string.Empty;
        AiBudgetPreviewDetails = string.Empty;
    }

    private string CurrentLimitText => _aiBudgetTokenLimit == 0 ? "未设置累计用量上限" : $"累计用量上限 {_aiBudgetTokenLimit:N0} token";
    private bool TryReadBudgetText(out long value) => long.TryParse(AiBudgetLimitText.Trim(), NumberStyles.None,
        CultureInfo.InvariantCulture, out value) && (value == 0 || value is >= AiQuestionBudgetSettings.MinimumTokenLimit and <= AiQuestionBudgetSettings.MaximumTokenLimit);

    private async Task SaveAiBudgetPreferenceAsync()
    {
        if (!TryReadBudgetText(out var value))
        {
            AiBudgetPreferenceStatus = "请输入 0（不限制累计用量）或 5,000–10,000,000；当前设置未改变。";
            SetWorkspaceNotice(AiBudgetPreferenceStatus);
            return;
        }
        IsAiBudgetSaving = true;
        _saveAiBudgetPreferenceCommand?.NotifyCanExecuteChanged();
        try
        {
            if (_saveAiBudget is null) throw new InvalidOperationException("AI budget persistence is unavailable.");
            await Task.Run(() => _saveAiBudget(value));
            if (_disposed) return;
            _aiBudgetTokenLimit = value;
            _aiBudgetLimitText = value.ToString(CultureInfo.InvariantCulture);
            OnPropertyChanged(nameof(AiBudgetLimitText));
            AiBudgetPreferenceStatus = $"已保存：{CurrentLimitText}；用于下一题，单次上下文容量不变。";
            AddApplicationNotice($"AI 用量设置已保存：{CurrentLimitText}");
        }
        catch
        {
            if (_disposed) return;
            AiBudgetPreferenceStatus = $"用量设置未能保存；仍为{CurrentLimitText}。";
            SetWorkspaceNotice(AiBudgetPreferenceStatus);
        }
        finally
        {
            IsAiBudgetSaving = false;
            _saveAiBudgetPreferenceCommand?.NotifyCanExecuteChanged();
        }
    }
}
