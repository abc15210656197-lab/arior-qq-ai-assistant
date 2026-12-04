using System.Collections.ObjectModel;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly Dictionary<string, string> _reasoningSelections = new(StringComparer.Ordinal);
    private Action<AiReasoningPreferenceState>? _saveAiReasoning;
    private IReadOnlyList<AiReasoningOption> _aiReasoningOptions = [];
    private AiReasoningOption? _selectedAiReasoningOption;
    private string _aiReasoningPreferenceStatus = string.Empty;

    public IReadOnlyList<AiReasoningOption> AiReasoningOptions => _aiReasoningOptions;
    public bool CanChangeAiReasoning => !_disposed && !_aiBusy && !string.IsNullOrWhiteSpace(SelectedAiModel) && AiReasoningOptions.Count > 1;
    public string AiReasoningPreferenceStatus { get => _aiReasoningPreferenceStatus; private set => SetProperty(ref _aiReasoningPreferenceStatus, value); }
    public string AiReasoningHelp => "更深的思考通常更慢、用量更多；上下文容量由所选模型决定，单题总用量默认不限额。切换只影响下一道问题，不会重新发送已有聊天。";
    public string AiReasoningToolTip => string.IsNullOrWhiteSpace(SelectedAiModel)
        ? "模型载入后可选择思考深度"
        : AiReasoningOptions.Count <= 1 ? "此模型尚无可核实的其他档位，保持原有低思考默认值。" : AiReasoningHelp;
    public AiReasoningOption? SelectedAiReasoningOption
    {
        get => _selectedAiReasoningOption;
        set
        {
            if (!CanChangeAiReasoning || value is null) return;
            var allowed = AiReasoningOptions.FirstOrDefault(item => item.Value == value.Value);
            if (allowed is null || _selectedAiReasoningOption?.Value == allowed.Value) return;
            ResetScopeAppendSession();
            SetProperty(ref _selectedAiReasoningOption, allowed);
            OnPropertyChanged(nameof(AiEffortLabel));
            var key = AiReasoningPreferences.SelectionKey(IsQwenProvider, SelectedAiModel!);
            _reasoningSelections[key] = allowed.Value;
            try
            {
                _saveAiReasoning?.Invoke(CaptureAiReasoningPreferenceState());
                AiReasoningPreferenceStatus = "已记住此模型的思考深度。";
            }
            catch
            {
                AiReasoningPreferenceStatus = "思考深度已临时生效，但未能保存到 D 盘；下次启动可能恢复默认值。";
                AddApplicationNotice(AiReasoningPreferenceStatus);
            }
        }
    }

    private void InitializeReasoning()
    {
        PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(SelectedAiModel) or nameof(SelectedAiProvider)) RefreshReasoningOptions();
            else if (change.PropertyName == nameof(CanChangeAiProvider)) OnPropertyChanged(nameof(CanChangeAiReasoning));
        };
        RefreshReasoningOptions();
    }

    public void ConfigureAiReasoningPreferences(AiReasoningPreferenceState state,
        Action<AiReasoningPreferenceState>? save, string? loadNotice = null)
    {
        if (_disposed) return;
        ArgumentNullException.ThrowIfNull(state);
        AiReasoningPreferences.Validate(state);
        _reasoningSelections.Clear();
        foreach (var item in state.Selections) _reasoningSelections.Add(item.Key, item.Value);
        _saveAiReasoning = save;
        AiReasoningPreferenceStatus = loadNotice ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(loadNotice)) AddApplicationNotice(loadNotice);
        RefreshReasoningOptions();
    }

    private AiReasoningPreferenceState CaptureAiReasoningPreferenceState() => new(
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(_reasoningSelections, StringComparer.Ordinal)));

    private void RefreshReasoningOptions()
    {
        _aiReasoningOptions = string.IsNullOrWhiteSpace(SelectedAiModel) ? [] : ReasoningEffortPolicy.GetOptions(IsQwenProvider, SelectedAiModel);
        var saved = !string.IsNullOrWhiteSpace(SelectedAiModel) &&
            _reasoningSelections.TryGetValue(AiReasoningPreferences.SelectionKey(IsQwenProvider, SelectedAiModel), out var value) ? value : null;
        var selected = _aiReasoningOptions.FirstOrDefault(item => item.Value == saved) ??
            _aiReasoningOptions.FirstOrDefault(item => item.Value == ReasoningEffortPolicy.DefaultEffort(IsQwenProvider, SelectedAiModel)) ??
            _aiReasoningOptions.FirstOrDefault();
        if (saved is not null && selected?.Value != saved)
            AiReasoningPreferenceStatus = "已保存的档位不适用于当前模型，暂用原有默认值；其他模型的选择保留。";
        if (_selectedAiReasoningOption?.Value != selected?.Value) ResetScopeAppendForSettingsChange();
        _selectedAiReasoningOption = selected;
        foreach (var property in new[] { nameof(AiReasoningOptions), nameof(SelectedAiReasoningOption), nameof(CanChangeAiReasoning), nameof(AiReasoningToolTip), nameof(AiEffortLabel) })
            OnPropertyChanged(property);
    }

    private string CaptureAiReasoningEffort() => ReasoningEffortPolicy.Resolve(IsQwenProvider,
        SelectedAiModel ?? throw new InvalidOperationException("A model must be selected."), _selectedAiReasoningOption?.Value);
}
