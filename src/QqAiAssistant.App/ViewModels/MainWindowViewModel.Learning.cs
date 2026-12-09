using System.Collections.ObjectModel;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed record LearningModelOption(string Id, string Label);
public sealed record LearningIntervalOption(int Minutes, string Label);
public sealed record LearningSecondsOption(int Seconds, string Label);
public sealed record LearningApplicationOption(bool AutoApply, string Label);

public sealed record LearnedMemoryRow(string Id, string? AccountKey, string Topic, string Summary, string Detail, string Evidence,
    string SourceGroups, AsyncRelayCommand ForgetCommand);

public sealed record PendingLearningProposalRow(string Id, string? AccountKey, string Topic, string Summary, string SourceGroups,
    string Evidence, AsyncRelayCommand ApproveCommand, AsyncRelayCommand RejectCommand)
{
    public bool HasEvidence => Evidence.Length > 0;
}

public sealed record ManualRejectRuleRow(string Id, string? AccountKey, string Text, string CreatedLabel, AsyncRelayCommand RemoveCommand);

public sealed partial class MainWindowViewModel
{
    private AcademicLearningSettings? _learningSettingsSnapshot;
    private string? _learningAccountKey;
    private bool _learningSettingsDirty;
    private bool _learningEnabled = true;
    private bool _learnFromSummaries = true;
    private bool _learnFromFeedback = true;
    private bool _useLearnedMemory = true;
    private bool _autoApplyLearnedRules = true;
    private string _learningModelId = "gpt-6-astra";
    private string _learningReasoning = "high";
    private string _summaryModelId = LocalAiDefaults.PreferredModelId;
    private string _summaryReasoning = LocalAiDefaults.ReasoningEffort;
    private int _officialGroupQuietWindowMinutes = AcademicLearningSettings.DefaultOfficialGroupQuietWindowMinutes;
    private int _officialQuietSettleSeconds = AcademicLearningSettings.DefaultOfficialQuietSettleSeconds;
    private int _officialGroupMaxAgeMinutes = AcademicLearningSettings.DefaultOfficialGroupMaxAgeMinutes;
    private int _communitySummaryIntervalMinutes = 180;
    private int _learningIntervalMinutes;
    private string _newManualRejectRuleText = string.Empty;
    private string _manualRejectRuleStatus = string.Empty;
    private string _learningStatus = "登录后可查看规则。";
    private string _learningSaveStatus = string.Empty;
    private string _learningReviewStatus = string.Empty;
    private string _summaryIntervalSaveStatus = string.Empty;
    private string _reviewLearningIntervalSaveStatus = string.Empty;
    private string _learningApplicationSaveStatus = string.Empty;
    private Task _learningIntervalSave = Task.CompletedTask;
    private Task _learningApplicationSave = Task.CompletedTask;
    private string _learnedMemoryCount = "尚无已学规则";
    private readonly Lock _learningSnapshotApplyGate = new();
    private long _learningReadVersion;
    private long _learningEditVersion;
    private bool _learningBusy;
    private bool _restoringLearningIntervals;
    private Action? _learningChangedHandler;
    private AcademicWorkflowController? _learningSubscribedWorkflow;
    private MainWindowViewModel? _learningReviewOwner;
    private int _learningRefreshQueued;
    private IReadOnlyList<LearningModelOption> _learningModels = [ModelOption("gpt-6-astra"), ModelOption(LocalAiDefaults.PreferredModelId)];

    public bool CanEditLearning => !_disposed && !_learningBusy && _learningSettingsSnapshot is not null;
    public ObservableCollection<LearnedMemoryRow> LearnedMemories { get; } = [];
    public ObservableCollection<PendingLearningProposalRow> PendingLearningProposals { get; } = [];
    public ObservableCollection<ManualRejectRuleRow> ManualRejectRules { get; } = [];
    public bool HasManualRejectRules => ManualRejectRules.Count > 0;
    public bool HasNoLearnedMemories => LearnedMemories.Count == 0;
    public string EngineCardSummary
    {
        get
        {
            var model = IsGlobalQwenProvider ? GlobalQwenBackgroundModelLabel : ModelOption(_summaryModelId).Label;
            var official = $"官方等安静 {FormatCompactMinutes(_officialGroupQuietWindowMinutes)}/{FormatCompactSeconds(_officialQuietSettleSeconds)}/{FormatCompactMinutes(_officialGroupMaxAgeMinutes)}";
            var community = _communitySummaryIntervalMinutes == 1440
                ? "其他群每天"
                : $"其他群每 {FormatCompactMinutes(_communitySummaryIntervalMinutes)}";
            return $"{model} · {official} · {community}";
        }
    }
    public string FilteringCardSummary => $"手动拒收 {ManualRejectRules.Count:N0} 条 · 已学规则 {LearnedMemories.Count:N0} 条";
    public string ManualRejectCardSummary => ManualRejectRules.Count == 0
        ? "尚未添加 · 用日常语言写明绝不收取的内容"
        : $"已添加 {ManualRejectRules.Count:N0} 条 · 立即生效，优先级高于自动学习";
    public string LearningCardSummary => $"{_learnedMemoryCount} · {(_autoApplyLearnedRules ? "自动应用" : "逐条确认")}";
    private static string FormatCompactMinutes(int minutes) => minutes switch
    {
        _ when minutes >= 1440 && minutes % 1440 == 0 => $"{minutes / 1440} 天",
        _ when minutes >= 60 && minutes % 60 == 0 => $"{minutes / 60} 小时",
        _ => $"{minutes} 分钟"
    };
    private static string FormatCompactSeconds(int seconds) => seconds switch
    {
        _ when seconds >= 60 && seconds % 60 == 0 => $"{seconds / 60} 分钟",
        _ => $"{seconds} 秒"
    };
    public string NewManualRejectRuleText
    {
        get => _newManualRejectRuleText;
        set
        {
            if (SetProperty(ref _newManualRejectRuleText, value ?? string.Empty))
                AddManualRejectRuleCommand?.NotifyCanExecuteChanged();
        }
    }
    public string ManualRejectRuleStatus { get => _manualRejectRuleStatus; private set => SetProperty(ref _manualRejectRuleStatus, value); }
    public AsyncRelayCommand? AddManualRejectRuleCommand { get; private set; }
    public MainWindowViewModel LearningReviewOwner => _learningReviewOwner ?? this;
    public bool HasPendingLearningProposals => PendingLearningProposals.Count > 0;
    public string PendingLearningProposalCountLabel => $"{PendingLearningProposals.Count:N0} 条规则待确认";
    public string PendingLearningProposalBadge => PendingLearningProposals.Count > 9 ? "9+" : PendingLearningProposals.Count.ToString();
    internal void SetLearningReviewOwner(MainWindowViewModel owner)
    {
        _learningReviewOwner = owner;
        OnPropertyChanged(nameof(LearningReviewOwner));
    }
    public IReadOnlyList<LearningModelOption> LearningModels => _learningModels;
    public IReadOnlyList<AiReasoningOption> LearningReasoningOptions => ReasoningEffortPolicy.GetOptions(false, _learningModelId);
    public IReadOnlyList<AiReasoningOption> SummaryReasoningOptions => ReasoningEffortPolicy.GetOptions(false, _summaryModelId);
    private static readonly IReadOnlyList<LearningIntervalOption> AllOfficialQuietMaxAgeIntervals =
        [new(5, "5 分钟"), new(10, "10 分钟"), new(15, "15 分钟"), new(20, "20 分钟"), new(30, "30 分钟"), new(45, "45 分钟"), new(60, "1 小时")];

    public IReadOnlyList<LearningIntervalOption> OfficialQuietWindowIntervals { get; private set; } =
        [new(5, "5 分钟"), new(10, "10 分钟"), new(15, "15 分钟"), new(20, "20 分钟"), new(30, "30 分钟")];
    public IReadOnlyList<LearningSecondsOption> OfficialQuietSettleIntervals { get; private set; } =
        [new(30, "30 秒"), new(60, "1 分钟"), new(120, "2 分钟"), new(180, "3 分钟"), new(300, "5 分钟")];
    public IReadOnlyList<LearningIntervalOption> OfficialQuietMaxAgeIntervals { get; private set; } =
        AllOfficialQuietMaxAgeIntervals.Where(option => option.Minutes >= AcademicLearningSettings.DefaultOfficialGroupQuietWindowMinutes).ToArray();
    public bool HasCustomOfficialCadence =>
        _officialGroupQuietWindowMinutes != AcademicLearningSettings.DefaultOfficialGroupQuietWindowMinutes ||
        _officialQuietSettleSeconds != AcademicLearningSettings.DefaultOfficialQuietSettleSeconds ||
        _officialGroupMaxAgeMinutes != AcademicLearningSettings.DefaultOfficialGroupMaxAgeMinutes;
    public string OfficialCadenceRuleSummary => _officialGroupMaxAgeMinutes <= _officialGroupQuietWindowMinutes
        ? $"第一条通知到达后等 {FormatCompactMinutes(_officialGroupQuietWindowMinutes)}就一起整理（最长跨度与冷静期相同，到点直接打包）。"
        : $"第一条通知到达后至少等 {FormatCompactMinutes(_officialGroupQuietWindowMinutes)}；到点时若距最后一条已过 {FormatCompactSeconds(_officialQuietSettleSeconds)}（可与冷静期重叠）就立即打包，否则继续等安静满 {FormatCompactSeconds(_officialQuietSettleSeconds)}，最多 {FormatCompactMinutes(_officialGroupMaxAgeMinutes)}。";
    public IReadOnlyList<LearningIntervalOption> CommunitySummaryIntervals { get; private set; } =
        [new(30, "30 分钟"), new(60, "1 小时"), new(180, "3 小时"), new(360, "6 小时"), new(720, "12 小时"), new(1440, "每天")];
    public IReadOnlyList<LearningIntervalOption> LearningIntervals { get; private set; } =
        [new(0, "处理后立即检查"), new(5, "5 分钟"), new(15, "15 分钟"), new(30, "30 分钟"), new(60, "1 小时")];
    public IReadOnlyList<LearningApplicationOption> LearningApplicationOptions { get; } =
        [new(true, "自动应用"), new(false, "逐条确认")];
    public string LearningStatus { get => _learningStatus; private set => SetProperty(ref _learningStatus, value); }
    public string LearningSaveStatus { get => _learningSaveStatus; private set => SetProperty(ref _learningSaveStatus, value); }
    public string LearningReviewStatus { get => _learningReviewStatus; private set => SetProperty(ref _learningReviewStatus, value); }
    public string SummaryIntervalSaveStatus { get => _summaryIntervalSaveStatus; private set => SetProperty(ref _summaryIntervalSaveStatus, value); }
    public string ReviewLearningIntervalSaveStatus { get => _reviewLearningIntervalSaveStatus; private set => SetProperty(ref _reviewLearningIntervalSaveStatus, value); }
    public string LearningApplicationSaveStatus { get => _learningApplicationSaveStatus; private set => SetProperty(ref _learningApplicationSaveStatus, value); }
    internal Task PendingLearningIntervalSave => _learningIntervalSave;
    internal Task PendingLearningApplicationSave => _learningApplicationSave;
    public string LearnedMemoryCount { get => _learnedMemoryCount; private set => SetProperty(ref _learnedMemoryCount, value); }
    public AsyncRelayCommand? RefreshLearningCommand { get; private set; }
    public AsyncRelayCommand? SaveLearningSettingsCommand { get; private set; }
    public AsyncRelayCommand? ClearLearnedMemoryCommand { get; private set; }
    public AsyncRelayCommand? LearnNowCommand { get; private set; }

    public bool LearningEnabled
    {
        get => _learningEnabled;
        set { if (SetProperty(ref _learningEnabled, value)) LearningSettingEdited(); }
    }
    public bool LearnFromSummaries
    {
        get => _learnFromSummaries;
        set { if (SetProperty(ref _learnFromSummaries, value)) LearningSettingEdited(); }
    }
    public bool LearnFromFeedback
    {
        get => _learnFromFeedback;
        set { if (SetProperty(ref _learnFromFeedback, value)) LearningSettingEdited(); }
    }
    public bool UseLearnedMemory
    {
        get => _useLearnedMemory;
        set { if (SetProperty(ref _useLearnedMemory, value)) LearningSettingEdited(); }
    }

    public bool AutoApplyLearnedRules
    {
        get => _autoApplyLearnedRules;
        set
        {
            if (_disposed || _learningBusy && _academicFeedback is not null || !SetProperty(ref _autoApplyLearnedRules, value)) return;
            OnPropertyChanged(nameof(LearningCardSummary));
            LearningSettingEdited();
            if (CanEditLearning && _academicFeedback is { } workflow && _learningAccountKey is { } accountKey)
                _learningApplicationSave = SaveLearningApplicationAsync(workflow, accountKey, value);
        }
    }

    public string LearningModelId
    {
        get => _learningModelId;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || !_learningModels.Any(model => model.Id == value) ||
                !SetProperty(ref _learningModelId, value)) return;
            var options = LearningReasoningOptions;
            if (!options.Any(option => option.Value == _learningReasoning))
                _learningReasoning = options.FirstOrDefault(option => option.Value == "high")?.Value ?? options[0].Value;
            OnPropertyChanged(nameof(LearningReasoningOptions));
            OnPropertyChanged(nameof(LearningReasoning));
            LearningSettingEdited();
        }
    }
    public string LearningReasoning
    {
        get => _learningReasoning;
        set
        {
            if (!LearningReasoningOptions.Any(option => option.Value == value) || !SetProperty(ref _learningReasoning, value)) return;
            LearningSettingEdited();
        }
    }
    public string SummaryModelId
    {
        get => _summaryModelId;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || !_learningModels.Any(model => model.Id == value) ||
                !SetProperty(ref _summaryModelId, value)) return;
            var options = SummaryReasoningOptions;
            if (!options.Any(option => option.Value == _summaryReasoning))
                _summaryReasoning = options.FirstOrDefault(option => option.Value == "medium")?.Value ?? options[0].Value;
            OnPropertyChanged(nameof(SummaryReasoningOptions));
            OnPropertyChanged(nameof(SummaryReasoning));
            OnPropertyChanged(nameof(EngineCardSummary));
            LearningSettingEdited();
        }
    }
    public string SummaryReasoning
    {
        get => _summaryReasoning;
        set
        {
            if (!SummaryReasoningOptions.Any(option => option.Value == value) || !SetProperty(ref _summaryReasoning, value)) return;
            LearningSettingEdited();
        }
    }
    public int OfficialGroupQuietWindowMinutes
    {
        get => _officialGroupQuietWindowMinutes;
        set
        {
            AcademicWorkflowController? workflowToSave = null;
            string? accountKeyToSave = null;
            lock (_learningSnapshotApplyGate)
            {
                if (_restoringLearningIntervals || _learningBusy && _academicFeedback is not null ||
                    !OfficialQuietWindowIntervals.Any(option => option.Minutes == value) ||
                    _officialGroupQuietWindowMinutes == value) return;
                Interlocked.Increment(ref _learningReadVersion);
                _officialGroupQuietWindowMinutes = value;
                _officialGroupMaxAgeMinutes = AcademicLearningSettings.ResolveOfficialMaxSpanMinutes(
                    _officialGroupMaxAgeMinutes, value);
                _restoringLearningIntervals = true;
                try
                {
                    OfficialQuietMaxAgeIntervals = FilterMaxAgeChoices(value);
                    OnPropertyChanged(nameof(OfficialGroupQuietWindowMinutes));
                    OnPropertyChanged(nameof(OfficialQuietMaxAgeIntervals));
                    OnPropertyChanged(nameof(OfficialGroupMaxAgeMinutes));
                }
                finally { _restoringLearningIntervals = false; }
                OnPropertyChanged(nameof(OfficialCadenceRuleSummary));
                OnPropertyChanged(nameof(HasCustomOfficialCadence));
                OnPropertyChanged(nameof(EngineCardSummary));
                LearningSettingEdited();
                if (CanEditLearning && _academicFeedback is { } workflow && _learningAccountKey is { } accountKey)
                {
                    workflowToSave = workflow;
                    accountKeyToSave = accountKey;
                }
            }
            if (workflowToSave is not null && accountKeyToSave is not null)
                _learningIntervalSave = SaveLearningIntervalAsync(workflowToSave, accountKeyToSave, AcademicLearningInterval.OfficialQuietWindow, value);
        }
    }
    public int OfficialQuietSettleSeconds
    {
        get => _officialQuietSettleSeconds;
        set
        {
            AcademicWorkflowController? workflowToSave = null;
            string? accountKeyToSave = null;
            lock (_learningSnapshotApplyGate)
            {
                if (_restoringLearningIntervals || _learningBusy && _academicFeedback is not null ||
                    !OfficialQuietSettleIntervals.Any(option => option.Seconds == value) ||
                    _officialQuietSettleSeconds == value) return;
                Interlocked.Increment(ref _learningReadVersion);
                SetProperty(ref _officialQuietSettleSeconds, value, nameof(OfficialQuietSettleSeconds));
                OnPropertyChanged(nameof(OfficialCadenceRuleSummary));
                OnPropertyChanged(nameof(HasCustomOfficialCadence));
                OnPropertyChanged(nameof(EngineCardSummary));
                LearningSettingEdited();
                if (CanEditLearning && _academicFeedback is { } workflow && _learningAccountKey is { } accountKey)
                {
                    workflowToSave = workflow;
                    accountKeyToSave = accountKey;
                }
            }
            if (workflowToSave is not null && accountKeyToSave is not null)
                _learningIntervalSave = SaveLearningIntervalAsync(workflowToSave, accountKeyToSave, AcademicLearningInterval.OfficialQuietSettle, value);
        }
    }
    public int OfficialGroupMaxAgeMinutes
    {
        get => _officialGroupMaxAgeMinutes;
        set
        {
            AcademicWorkflowController? workflowToSave = null;
            string? accountKeyToSave = null;
            lock (_learningSnapshotApplyGate)
            {
                if (_restoringLearningIntervals || _learningBusy && _academicFeedback is not null ||
                    value < _officialGroupQuietWindowMinutes ||
                    !OfficialQuietMaxAgeIntervals.Any(option => option.Minutes == value) ||
                    _officialGroupMaxAgeMinutes == value) return;
                Interlocked.Increment(ref _learningReadVersion);
                SetProperty(ref _officialGroupMaxAgeMinutes, value, nameof(OfficialGroupMaxAgeMinutes));
                OnPropertyChanged(nameof(OfficialCadenceRuleSummary));
                OnPropertyChanged(nameof(HasCustomOfficialCadence));
                OnPropertyChanged(nameof(EngineCardSummary));
                LearningSettingEdited();
                if (CanEditLearning && _academicFeedback is { } workflow && _learningAccountKey is { } accountKey)
                {
                    workflowToSave = workflow;
                    accountKeyToSave = accountKey;
                }
            }
            if (workflowToSave is not null && accountKeyToSave is not null)
                _learningIntervalSave = SaveLearningIntervalAsync(workflowToSave, accountKeyToSave, AcademicLearningInterval.OfficialQuietMaxAge, value);
        }
    }
    public int CommunitySummaryIntervalMinutes
    {
        get => _communitySummaryIntervalMinutes;
        set
        {
            ChangeLearningInterval(ref _communitySummaryIntervalMinutes, value, CommunitySummaryIntervals,
                AcademicLearningInterval.CommunitySummary, nameof(CommunitySummaryIntervalMinutes));
            OnPropertyChanged(nameof(EngineCardSummary));
        }
    }
    public int LearningIntervalMinutes
    {
        get => _learningIntervalMinutes;
        set => ChangeLearningInterval(ref _learningIntervalMinutes, value, LearningIntervals,
            AcademicLearningInterval.ReviewLearning, nameof(LearningIntervalMinutes));
    }

    private void ChangeLearningInterval(ref int field, int minutes, IReadOnlyList<LearningIntervalOption> choices,
        AcademicLearningInterval interval, string propertyName)
    {
        AcademicWorkflowController? workflowToSave = null;
        string? accountKeyToSave = null;
        lock (_learningSnapshotApplyGate)
        {
            if (_restoringLearningIntervals || _learningBusy && _academicFeedback is not null ||
                !choices.Any(option => option.Minutes == minutes) ||
                field == minutes) return;
            Interlocked.Increment(ref _learningReadVersion);
            SetProperty(ref field, minutes, propertyName);
            LearningSettingEdited();
            if (CanEditLearning && _academicFeedback is { } workflow && _learningAccountKey is { } accountKey)
            {
                workflowToSave = workflow;
                accountKeyToSave = accountKey;
            }
        }
        if (workflowToSave is not null && accountKeyToSave is not null)
            _learningIntervalSave = SaveLearningIntervalAsync(workflowToSave, accountKeyToSave, interval, minutes);
    }

    private async Task SaveLearningIntervalAsync(AcademicWorkflowController workflow, string accountKey,
        AcademicLearningInterval interval, int minutes)
    {
        SetLearningBusy(true);
        SetIntervalSaveStatus(interval, "正在保存频率…");
        Interlocked.Increment(ref _learningReadVersion);
        try
        {
            var settings = await workflow.SaveLearningIntervalAsync(interval, minutes, accountKey);
            lock (_learningSnapshotApplyGate)
            {
                if (!IsCurrentLearningScope(workflow, accountKey)) return;
                Interlocked.Increment(ref _learningReadVersion);
                _learningSettingsSnapshot = settings;
                UpdateLearningSettingsDirty();
                SetIntervalSaveStatus(interval, "频率已保存");
            }
        }
        catch (Exception error)
        {
            var isOfficialCadence = interval is AcademicLearningInterval.OfficialQuietWindow
                or AcademicLearningInterval.OfficialQuietSettle or AcademicLearningInterval.OfficialQuietMaxAge;
            if (isOfficialCadence || error is ArgumentOutOfRangeException)
            {
                AcademicLearningSnapshot? latestSnapshot = null;
                try { latestSnapshot = await Task.Run(workflow.ReadLearningSnapshot); }
                catch (Exception) { /* Fall back to cached snapshot when live read is unavailable. */ }
                lock (_learningSnapshotApplyGate)
                {
                    if (!IsCurrentLearningScope(workflow, accountKey)) return;
                    Interlocked.Increment(ref _learningReadVersion);
                    var baseline = latestSnapshot?.Settings ?? _learningSettingsSnapshot;
                    if (latestSnapshot is not null) _learningSettingsSnapshot = latestSnapshot.Settings;
                    var saved = (baseline ?? new AcademicLearningSettings()).NormalizeOfficialCadence();
                    _officialGroupQuietWindowMinutes = saved.OfficialGroupQuietWindowMinutes;
                    _officialQuietSettleSeconds = saved.OfficialQuietSettleSeconds;
                    _officialGroupMaxAgeMinutes = saved.OfficialGroupMaxAgeMinutes;
                    if (baseline is not null)
                    {
                        if (interval == AcademicLearningInterval.CommunitySummary)
                            _communitySummaryIntervalMinutes = baseline.CommunitySummaryIntervalMinutes;
                        else if (interval == AcademicLearningInterval.ReviewLearning)
                            _learningIntervalMinutes = baseline.LearningIntervalMinutes;
                    }
                    RestoreLearningIntervals();
                    UpdateLearningSettingsDirty();
                    SetIntervalSaveStatus(interval, "频率未保存，已恢复为已保存设置。");
                }
            }
            else if (IsCurrentLearningScope(workflow, accountKey))
            {
                SetIntervalSaveStatus(interval, "频率未保存，可点「保存设置」重试。");
            }
        }
        finally { SetLearningBusy(false); }
    }

    private void SetIntervalSaveStatus(AcademicLearningInterval interval, string status)
    {
        if (interval == AcademicLearningInterval.ReviewLearning) ReviewLearningIntervalSaveStatus = status;
        else SummaryIntervalSaveStatus = status;
    }

    private async Task SaveLearningApplicationAsync(AcademicWorkflowController workflow, string accountKey, bool autoApply)
    {
        SetLearningBusy(true);
        LearningApplicationSaveStatus = "正在保存生效方式…";
        try
        {
            var settings = await workflow.SaveLearningAutoApplyAsync(autoApply, accountKey);
            if (!IsCurrentLearningScope(workflow, accountKey)) return;
            Interlocked.Increment(ref _learningReadVersion);
            _learningSettingsSnapshot = settings;
            UpdateLearningSettingsDirty();
            LearningApplicationSaveStatus = "生效方式已保存。";
            await RefreshLearningAsync();
        }
        catch (Exception)
        {
            if (!IsCurrentLearningScope(workflow, accountKey)) return;
            if (_learningSettingsSnapshot is { } saved)
                SetProperty(ref _autoApplyLearnedRules, saved.AutoApplyLearnedRules, nameof(AutoApplyLearnedRules));
            UpdateLearningSettingsDirty();
            LearningApplicationSaveStatus = "生效方式未保存，请重新选择。";
        }
        finally { SetLearningBusy(false); }
    }

    private void ConfigureLearningSettings()
    {
        PropertyChanged += OnEngineProviderPropertyChanged;
        RefreshLearningCommand = new AsyncRelayCommand(() => RefreshLearningAsync(loadModels: true), () => !_disposed && !_learningBusy);
        SaveLearningSettingsCommand = new AsyncRelayCommand(SaveLearningSettingsAsync, () => CanEditLearning && _learningSettingsDirty);
        ClearLearnedMemoryCommand = new AsyncRelayCommand(ClearLearnedMemoryAsync, () => CanEditLearning);
        LearnNowCommand = new AsyncRelayCommand(LearnNowAsync, () => CanEditLearning && !_learningSettingsDirty && _learningSettingsSnapshot is { Enabled: true });
        AddManualRejectRuleCommand = new AsyncRelayCommand(AddManualRejectRuleAsync,
            () => CanEditLearning && !string.IsNullOrWhiteSpace(_newManualRejectRuleText));
        foreach (var name in new[] { nameof(RefreshLearningCommand), nameof(SaveLearningSettingsCommand),
                     nameof(ClearLearnedMemoryCommand), nameof(LearnNowCommand), nameof(AddManualRejectRuleCommand) }) OnPropertyChanged(name);
    }

    private void OnEngineProviderPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(IsGlobalQwenProvider) or nameof(GlobalQwenBackgroundModelLabel))
            OnPropertyChanged(nameof(EngineCardSummary));
    }

    private void SubscribeLearningChanges(AcademicWorkflowController workflow)
    {
        var dispatcher = System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread);
        var context = SynchronizationContext.Current;
        void Post(Action action)
        {
            if (dispatcher is not null) dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, action);
            else if (context is not null) context.Post(_ => action(), null);
            else action();
        }
        _learningSubscribedWorkflow = workflow;
        _learningChangedHandler = () =>
        {
            if (_disposed) return;
            Interlocked.Increment(ref _learningReadVersion);
            if (Interlocked.Exchange(ref _learningRefreshQueued, 1) != 0) return;
            try
            {
                Post(() =>
                {
                    Volatile.Write(ref _learningRefreshQueued, 0);
                    if (_disposed || !ReferenceEquals(_academicFeedback, workflow)) return;
                    _ = RefreshLearningAsync();
                    if (IsMemoryDataVisible) _ = RefreshAcademicFeedbackAsync();
                });
            }
            catch (InvalidOperationException) { Volatile.Write(ref _learningRefreshQueued, 0); }
        };
        workflow.LearningChanged += _learningChangedHandler;
        _ = RefreshLearningAsync();
    }

    private void DisposeLearningSettings()
    {
        if (_learningSubscribedWorkflow is { } workflow && _learningChangedHandler is { } handler)
            workflow.LearningChanged -= handler;
        _learningSubscribedWorkflow = null;
        _learningChangedHandler = null;
        PropertyChanged -= OnMemorySettingsVisibilityChanged;
        PropertyChanged -= OnEngineProviderPropertyChanged;
        Interlocked.Increment(ref _learningReadVersion);
        _academicFeedbackReadVersion++;
        Volatile.Write(ref _learningRefreshQueued, 0);
    }

    private void LearningSettingEdited()
    {
        _learningEditVersion++;
        UpdateLearningSettingsDirty();
    }

    private void UpdateLearningSettingsDirty()
    {
        _learningSettingsDirty = _learningSettingsSnapshot != CaptureLearningSettings();
        LearningSaveStatus = _learningSettingsDirty ? "有未保存的设置" : string.Empty;
        SaveLearningSettingsCommand?.NotifyCanExecuteChanged();
        LearnNowCommand?.NotifyCanExecuteChanged();
    }

    private AcademicLearningSettings CaptureLearningSettings() => new(LearningEnabled, LearnFromSummaries,
        LearnFromFeedback, UseLearnedMemory, LearningModelId, LearningReasoning)
    {
        SummaryModelId = SummaryModelId,
        SummaryReasoningEffort = SummaryReasoning,
        OfficialGroupQuietWindowMinutes = OfficialGroupQuietWindowMinutes,
        OfficialQuietSettleSeconds = OfficialQuietSettleSeconds,
        OfficialGroupMaxAgeMinutes = OfficialGroupMaxAgeMinutes,
        CommunitySummaryIntervalMinutes = CommunitySummaryIntervalMinutes,
        LearningIntervalMinutes = LearningIntervalMinutes,
        AutoApplyLearnedRules = AutoApplyLearnedRules,
        Advanced = _advancedOptions
    };

    private async Task RefreshLearningAsync(bool loadModels = false, bool requireAppliedSnapshot = false)
    {
        if (_disposed || _academicFeedback is not { } workflow) return;
        var version = Interlocked.Increment(ref _learningReadVersion);
        try
        {
            AcademicLearningSnapshot? snapshot;
            while (true)
            {
                snapshot = await Task.Run(workflow.ReadLearningSnapshot);
                lock (_learningSnapshotApplyGate)
                {
                    if (_disposed || !ReferenceEquals(_academicFeedback, workflow)) return;
                    if (version == Volatile.Read(ref _learningReadVersion))
                    {
                        ApplyLearningSnapshot(snapshot);
                        break;
                    }
                    if (!requireAppliedSnapshot) return;
                    // A queued change can supersede the post-save read. A rule command must still
                    // wait for a current snapshot to be displayed before it returns.
                    version = Interlocked.Increment(ref _learningReadVersion);
                }
            }
            if (!loadModels || snapshot is null) return;
            try
            {
                var models = await workflow.GetLearningModelsAsync(_lifetime.Token);
                if (_disposed || version != Volatile.Read(ref _learningReadVersion) || !ReferenceEquals(_academicFeedback, workflow)) return;
                SetLearningModels(models.Select(model => model.Id));
            }
            catch (OperationCanceledException) when (_disposed || _lifetime.IsCancellationRequested) { }
            catch (Exception)
            {
                if (!_disposed && version == Volatile.Read(ref _learningReadVersion))
                    LearningSaveStatus = "模型列表暂未刷新，保留当前选择。";
            }
        }
        catch (Exception)
        {
            if (!_disposed && version == Volatile.Read(ref _learningReadVersion)) LearningStatus = "暂时无法读取规则。";
        }
    }

    internal void ApplyLearningSnapshot(AcademicLearningSnapshot? snapshot)
    {
        if (_disposed) return;
        if (snapshot is null)
        {
            _learningSettingsSnapshot = null;
            _learningAccountKey = null;
            _learningSettingsDirty = false;
            LearningSaveStatus = LearningReviewStatus = string.Empty;
            SummaryIntervalSaveStatus = ReviewLearningIntervalSaveStatus = string.Empty;
            LearningApplicationSaveStatus = string.Empty;
            ApplyLearningSettings(new());
            if (LearnedMemories.Count > 0) LearnedMemories.Clear();
            OnPropertyChanged(nameof(HasNoLearnedMemories));
            UpdatePendingLearningProposals([]);
            RefreshManualRejectRuleRows([]);
            ManualRejectRuleStatus = string.Empty;
            LearnedMemoryCount = "尚无已学规则";
            OnPropertyChanged(nameof(FilteringCardSummary));
            OnPropertyChanged(nameof(ManualRejectCardSummary));
            OnPropertyChanged(nameof(LearningCardSummary));
            OnPropertyChanged(nameof(EngineCardSummary));
            LearningStatus = "登录后可查看规则。";
            NotifyLearningCommands();
            return;
        }
        if (!string.Equals(_learningAccountKey, snapshot.AccountKey, StringComparison.Ordinal))
        {
            _learningAccountKey = snapshot.AccountKey;
            _learningSettingsDirty = false;
            LearningSaveStatus = LearningReviewStatus = string.Empty;
            SummaryIntervalSaveStatus = ReviewLearningIntervalSaveStatus = string.Empty;
            LearningApplicationSaveStatus = string.Empty;
        }
        var previous = _learningSettingsSnapshot;
        _learningSettingsSnapshot = snapshot.Settings;
        if (!_learningSettingsDirty && CaptureLearningSettings() != snapshot.Settings)
            ApplyLearningSettings(snapshot.Settings);
        else if (_learningSettingsDirty && previous is not null)
        {
            // Adopt externally saved intervals only where this view has no pending edit.
            var intervalsChanged = UpdateInterval(ref _officialGroupQuietWindowMinutes, previous.OfficialGroupQuietWindowMinutes,
                snapshot.Settings.OfficialGroupQuietWindowMinutes);
            intervalsChanged |= UpdateInterval(ref _officialQuietSettleSeconds, previous.OfficialQuietSettleSeconds,
                snapshot.Settings.OfficialQuietSettleSeconds);
            intervalsChanged |= UpdateInterval(ref _officialGroupMaxAgeMinutes, previous.OfficialGroupMaxAgeMinutes,
                snapshot.Settings.OfficialGroupMaxAgeMinutes);
            intervalsChanged |= UpdateInterval(ref _communitySummaryIntervalMinutes, previous.CommunitySummaryIntervalMinutes,
                snapshot.Settings.CommunitySummaryIntervalMinutes);
            intervalsChanged |= UpdateInterval(ref _learningIntervalMinutes, previous.LearningIntervalMinutes,
                snapshot.Settings.LearningIntervalMinutes);
            var reconciledMaxAge = AcademicLearningSettings.ResolveOfficialMaxSpanMinutes(
                _officialGroupMaxAgeMinutes, _officialGroupQuietWindowMinutes);
            if (reconciledMaxAge != _officialGroupMaxAgeMinutes)
            {
                _officialGroupMaxAgeMinutes = reconciledMaxAge;
                intervalsChanged = true;
            }
            if (intervalsChanged) RestoreLearningIntervals();
            if (_autoApplyLearnedRules == previous.AutoApplyLearnedRules)
                SetProperty(ref _autoApplyLearnedRules, snapshot.Settings.AutoApplyLearnedRules, nameof(AutoApplyLearnedRules));
            // Advanced options save at once; adopt an external change unless a pick of this view is still on its way.
            if (_advancedOptions == previous.Advanced) RestoreAdvancedOptions(snapshot.Settings.Advanced);
            if (!_learningBusy) UpdateLearningSettingsDirty();
        }
        RefreshLearnedMemoryRows(snapshot);
        RefreshPendingLearningProposals(snapshot);
        RefreshManualRejectRuleRows(snapshot.ManualRejectRules);
        LearnedMemoryCount = snapshot.Memories.Count == 0 ? "尚无已学规则" : $"已学规则 · {snapshot.Memories.Count:N0} 条";
        OnPropertyChanged(nameof(LearningCardSummary));
        LearningStatus = snapshot.Status ?? (snapshot.Pending > 0 ? $"已记录 {snapshot.Pending:N0} 条，等待提炼" :
            snapshot.LastLearnedAtUtc is { } learned ? $"上次归纳 {learned.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm}" : "等待待确认事项的处理记录");
        NotifyLearningCommands();
    }

    private static bool UpdateInterval(ref int current, int saved, int updated)
    {
        if (current != saved || current == updated) return false;
        current = updated;
        return true;
    }

    private void RefreshLearnedMemoryRows(AcademicLearningSnapshot snapshot)
    {
        var rows = snapshot.Memories.OrderByDescending(memory => memory.UpdatedAtUtc).Select(memory =>
        {
            var id = memory.Id;
            var accountKey = snapshot.AccountKey;
            var detail = $"与我无关 · 更新于 {memory.UpdatedAtUtc.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm}";
            var evidence = string.Join("\n\n", memory.Citations.Select(citation => citation.Quote));
            var sourceGroups = LearningSourceGroups(memory, snapshot.RecentRecords);
            return LearnedMemories.FirstOrDefault(row => row.Id == id && row.AccountKey == accountKey &&
                row.Topic == memory.Topic && row.Summary == memory.Summary && row.Detail == detail && row.Evidence == evidence &&
                row.SourceGroups == sourceGroups)
                ?? new LearnedMemoryRow(id, accountKey, memory.Topic, memory.Summary, detail, evidence, sourceGroups,
                    new AsyncRelayCommand(() => ForgetLearnedMemoryAsync(id, accountKey),
                        () => CanEditLearning && string.Equals(_learningAccountKey, accountKey, StringComparison.Ordinal)));
        }).ToArray();
        SyncLearningRows(LearnedMemories, rows);
        OnPropertyChanged(nameof(HasNoLearnedMemories));
        OnPropertyChanged(nameof(FilteringCardSummary));
        OnPropertyChanged(nameof(LearningCardSummary));
    }

    private void RefreshPendingLearningProposals(AcademicLearningSnapshot snapshot)
    {
        var records = snapshot.RecentRecords.ToLookup(record => record.Id, StringComparer.Ordinal);
        var rows = snapshot.PendingProposals.OrderByDescending(memory => memory.UpdatedAtUtc).Select(memory =>
        {
            var sourceGroups = LearningSourceGroups(memory, snapshot.RecentRecords);
            var evidence = string.Join("\n\n", memory.Citations.Select(citation =>
            {
                var record = records[citation.RecordId].FirstOrDefault();
                if (record is null) return citation.Quote;
                var action = record.MarkedUnrelated ? "移到与我无关" : "事项处理记录";
                return $"{record.RecordedAtUtc.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm} · {action}\n{citation.Quote}";
            }));
            var same = PendingLearningProposals.FirstOrDefault(row => row.Id == memory.Id && row.AccountKey == snapshot.AccountKey &&
                row.Topic == memory.Topic && row.Summary == memory.Summary && row.SourceGroups == sourceGroups && row.Evidence == evidence);
            if (same is not null) return same;
            PendingLearningProposalRow? row = null;
            bool CanResolve() => row is not null && CanEditLearning && row.AccountKey is not null &&
                string.Equals(_learningAccountKey, row.AccountKey, StringComparison.Ordinal) && PendingLearningProposals.Contains(row);
            row = new(memory.Id, snapshot.AccountKey, memory.Topic, memory.Summary, sourceGroups, evidence,
                new AsyncRelayCommand(() => ResolveLearningProposalAsync(row!, approve: true), CanResolve),
                new AsyncRelayCommand(() => ResolveLearningProposalAsync(row!, approve: false), CanResolve));
            return row;
        }).ToArray();
        UpdatePendingLearningProposals(rows);
    }

    private string LearningSourceGroups(AcademicLearnedMemory memory, IReadOnlyList<AcademicLearningRecord> records)
    {
        var recordIds = memory.Citations.Select(citation => citation.RecordId).ToHashSet(StringComparer.Ordinal);
        var sources = records.Where(record => recordIds.Contains(record.Id)).SelectMany(record => record.Sources)
            .ToLookup(source => source.GroupId, StringComparer.Ordinal);
        var names = memory.GroupIds.Distinct(StringComparer.Ordinal).Select(id =>
        {
            var group = Groups.FirstOrDefault(group => group.GroupId == id);
            var category = group is null ? _conversationCategoryAssignments.GetValueOrDefault(id) : CategoryId(group);
            var name = group?.NameAndRemark;
            if (string.IsNullOrWhiteSpace(name) || name == id)
                name = sources[id].FirstOrDefault(source => !string.IsNullOrWhiteSpace(source.GroupName) && source.GroupName != id)?.GroupName;
            var community = sources[id].FirstOrDefault()?.IsCommunity;
            var sourceLabel = category == "social" ? "水群" : community switch
            {
                true => "其他群",
                false => "官方通知群",
                null => "来源群聊"
            };
            return (Category: sourceLabel, Name: name);
        }).ToArray();
        var named = names.Where(source => source.Name is not null).GroupBy(source => source.Category)
            .Select(group => $"{group.Key} · {string.Join("、", group.Select(source => source.Name).Distinct(StringComparer.Ordinal))}");
        var namedGroups = string.Join("\n", named);
        if (namedGroups.Length == 0) return "来源群聊名称暂不可用。";
        return names.Any(source => source.Name is null)
            ? namedGroups + "\n部分来源群聊的名称暂不可用。"
            : namedGroups;
    }

    private void UpdatePendingLearningProposals(IReadOnlyList<PendingLearningProposalRow> rows)
    {
        var previousCount = PendingLearningProposals.Count;
        SyncLearningRows(PendingLearningProposals, rows);
        if (PendingLearningProposals.Count == previousCount) return;
        OnPropertyChanged(nameof(HasPendingLearningProposals));
        OnPropertyChanged(nameof(PendingLearningProposalCountLabel));
        OnPropertyChanged(nameof(PendingLearningProposalBadge));
    }

    private static void SyncLearningRows<T>(ObservableCollection<T> items, IReadOnlyList<T> rows) where T : class
    {
        for (var index = 0; index < rows.Count; index++)
        {
            if (index < items.Count && ReferenceEquals(items[index], rows[index])) continue;
            var previous = items.IndexOf(rows[index]);
            if (previous >= 0) items.Move(previous, index);
            else items.Insert(index, rows[index]);
        }
        while (items.Count > rows.Count) items.RemoveAt(items.Count - 1);
    }

    private void SetLearningModels(IEnumerable<string> models)
    {
        _learningModels = models.Append(_learningModelId).Append(_summaryModelId).Distinct(StringComparer.Ordinal)
            .OrderBy(id => id == _learningModelId ? 0 : 1).ThenBy(id => id, StringComparer.Ordinal).Select(ModelOption).ToArray();
        OnPropertyChanged(nameof(LearningModels));
        OnPropertyChanged(nameof(LearningModelId));
        OnPropertyChanged(nameof(SummaryModelId));
    }

    private void ApplyLearningSettings(AcademicLearningSettings settings)
    {
        _learningEnabled = settings.Enabled;
        _learnFromSummaries = settings.LearnFromSummaries;
        _learnFromFeedback = settings.LearnFromFeedback;
        _useLearnedMemory = settings.UseLearnedMemory;
        _autoApplyLearnedRules = settings.AutoApplyLearnedRules;
        _learningModelId = settings.ModelId;
        _learningReasoning = settings.ReasoningEffort;
        _summaryModelId = settings.SummaryModelId;
        _summaryReasoning = settings.SummaryReasoningEffort;
        var normalized = settings.NormalizeOfficialCadence();
        _officialGroupQuietWindowMinutes = normalized.OfficialGroupQuietWindowMinutes;
        _officialQuietSettleSeconds = normalized.OfficialQuietSettleSeconds;
        _officialGroupMaxAgeMinutes = normalized.OfficialGroupMaxAgeMinutes;
        _communitySummaryIntervalMinutes = settings.CommunitySummaryIntervalMinutes;
        _learningIntervalMinutes = settings.LearningIntervalMinutes;
        RestoreAdvancedOptions(settings.Advanced);
        RestoreLearningIntervals();
        SetLearningModels(_learningModels.Select(model => model.Id));
        foreach (var name in new[] { nameof(LearningEnabled), nameof(LearnFromSummaries), nameof(LearnFromFeedback),
                     nameof(UseLearnedMemory), nameof(AutoApplyLearnedRules), nameof(LearningReasoningOptions), nameof(LearningReasoning),
                     nameof(SummaryReasoningOptions), nameof(SummaryReasoning),
                     nameof(HasCustomOfficialCadence), nameof(OfficialCadenceRuleSummary),
                     nameof(EngineCardSummary), nameof(FilteringCardSummary), nameof(ManualRejectCardSummary), nameof(LearningCardSummary) }) OnPropertyChanged(name);
    }

    private void RestoreLearningIntervals()
    {
        // Rebinding ComboBox choices during restoration can also raise SelectedValue changes.
        _restoringLearningIntervals = true;
        try
        {
            OfficialQuietMaxAgeIntervals = FilterMaxAgeChoices(_officialGroupQuietWindowMinutes);
            CommunitySummaryIntervals = IncludeSavedInterval(CommunitySummaryIntervals, _communitySummaryIntervalMinutes);
            LearningIntervals = IncludeSavedInterval(LearningIntervals, _learningIntervalMinutes);
            foreach (var name in new[] { nameof(OfficialQuietWindowIntervals),
                         nameof(OfficialQuietSettleIntervals), nameof(OfficialQuietMaxAgeIntervals),
                         nameof(CommunitySummaryIntervals), nameof(LearningIntervals),
                         nameof(OfficialGroupQuietWindowMinutes),
                         nameof(OfficialQuietSettleSeconds), nameof(OfficialGroupMaxAgeMinutes),
                         nameof(HasCustomOfficialCadence),
                         nameof(OfficialCadenceRuleSummary), nameof(CommunitySummaryIntervalMinutes),
                         nameof(LearningIntervalMinutes), nameof(EngineCardSummary) })
                OnPropertyChanged(name);
        }
        finally { _restoringLearningIntervals = false; }
    }

    private static IReadOnlyList<LearningIntervalOption> FilterMaxAgeChoices(int minMinutes) =>
        AllOfficialQuietMaxAgeIntervals.Where(option => option.Minutes >= minMinutes).ToArray();

    private static IReadOnlyList<LearningIntervalOption> IncludeSavedInterval(IReadOnlyList<LearningIntervalOption> options, int saved) =>
        options.Any(option => option.Minutes == saved) ? options : options.Append(new(saved, $"{saved} 分钟")).OrderBy(option => option.Minutes).ToArray();

    private async Task SaveLearningSettingsAsync()
    {
        if (_academicFeedback is not { } workflow || !CanEditLearning) return;
        var settings = CaptureLearningSettings();
        var editVersion = _learningEditVersion;
        var accountKey = _learningAccountKey;
        SetLearningBusy(true);
        try
        {
            await workflow.SaveLearningSettingsAsync(settings, accountKey);
            if (!IsCurrentLearningScope(workflow, accountKey)) return;
            _learningSettingsSnapshot = settings;
            if (editVersion == _learningEditVersion) _learningSettingsDirty = false;
            LearningSaveStatus = _learningSettingsDirty ? "设置已保存，另有新的修改未保存。" : "已保存";
            SummaryIntervalSaveStatus = ReviewLearningIntervalSaveStatus = string.Empty;
            await RefreshLearningAsync();
        }
        catch (Exception) { if (IsCurrentLearningScope(workflow, accountKey)) LearningSaveStatus = "未能保存，请重试。"; }
        finally { SetLearningBusy(false); }
    }

    private async Task ClearLearnedMemoryAsync()
    {
        if (_academicFeedback is not { } workflow || !CanEditLearning) return;
        var accountKey = _learningAccountKey;
        SetLearningBusy(true);
        try
        {
            await workflow.ClearLearnedMemoryAsync(accountKey);
            if (!IsCurrentLearningScope(workflow, accountKey)) return;
            LearningSaveStatus = "已清空规则和处理记录。";
            await RefreshLearningAsync();
        }
        catch (Exception) { if (IsCurrentLearningScope(workflow, accountKey)) LearningSaveStatus = "未能清除规则，请重试。"; }
        finally { SetLearningBusy(false); }
    }

    private async Task ForgetLearnedMemoryAsync(string id, string? accountKey)
    {
        if (_academicFeedback is not { } workflow || !CanEditLearning ||
            !string.Equals(_learningAccountKey, accountKey, StringComparison.Ordinal)) return;
        SetLearningBusy(true);
        try
        {
            await workflow.ForgetLearnedMemoryAsync(id, accountKey);
            if (IsCurrentLearningScope(workflow, accountKey)) await RefreshLearningAsync();
        }
        catch (Exception) { if (IsCurrentLearningScope(workflow, accountKey)) LearningSaveStatus = "未能移除这条规则，请重试。"; }
        finally { SetLearningBusy(false); }
    }

    private async Task ResolveLearningProposalAsync(PendingLearningProposalRow row, bool approve)
    {
        if (_academicFeedback is not { } workflow || !CanEditLearning || row.AccountKey is not { } accountKey ||
            !IsCurrentLearningScope(workflow, accountKey) || !PendingLearningProposals.Contains(row)) return;
        SetLearningBusy(true);
        try
        {
            await workflow.ResolveLearningProposalAsync(row.Id, approve, accountKey);
            if (!IsCurrentLearningScope(workflow, accountKey)) return;
            await RefreshLearningAsync();
            if (IsCurrentLearningScope(workflow, accountKey))
                LearningReviewStatus = !approve ? "已不采用这条规则。"
                    : _learningSettingsSnapshot?.UseLearnedMemory == false ? "规则已确认。开启「应用已学规则」后会使用。"
                    : "规则已确认。";
        }
        catch (Exception)
        {
            if (!IsCurrentLearningScope(workflow, accountKey)) return;
            await RefreshLearningAsync();
            if (IsCurrentLearningScope(workflow, accountKey)) LearningReviewStatus = "未能处理这条规则，请重试。";
        }
        finally { SetLearningBusy(false); }
    }

    private async Task LearnNowAsync()
    {
        if (_academicFeedback is not { } workflow || !CanEditLearning) return;
        var accountKey = _learningAccountKey;
        try
        {
            await workflow.RetryLearningAsync(accountKey);
            if (IsCurrentLearningScope(workflow, accountKey)) LearningSaveStatus = "已安排更新规则";
        }
        catch (Exception) { if (IsCurrentLearningScope(workflow, accountKey)) LearningSaveStatus = "暂时无法更新规则，请重试。"; }
    }

    private bool IsCurrentLearningScope(AcademicWorkflowController workflow, string? accountKey) =>
        !_disposed && ReferenceEquals(workflow, _academicFeedback) &&
        string.Equals(accountKey, _learningAccountKey, StringComparison.Ordinal);

    private void SetLearningBusy(bool value)
    {
        _learningBusy = value;
        NotifyLearningCommands();
    }

    private void RefreshManualRejectRuleRows(IReadOnlyList<AcademicManualRejectRule> rules)
    {
        var existing = ManualRejectRules.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var accountKey = _learningAccountKey;
        var next = rules.Select(rule =>
        {
            var created = rule.CreatedAtUtc.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm");
            if (existing.TryGetValue(rule.Id, out var current) && current.AccountKey == accountKey && current.Text == rule.Text)
                return current;
            var id = rule.Id;
            return new ManualRejectRuleRow(id, accountKey, rule.Text, created,
                new AsyncRelayCommand(() => RemoveManualRejectRuleAsync(id, accountKey), () => CanEditLearning));
        }).ToArray();
        SyncLearningRows(ManualRejectRules, next);
        OnPropertyChanged(nameof(HasManualRejectRules));
        OnPropertyChanged(nameof(FilteringCardSummary));
        OnPropertyChanged(nameof(ManualRejectCardSummary));
    }

    internal async Task AddManualRejectRuleAsync()
    {
        if (_academicFeedback is not { } workflow || !CanEditLearning || _learningAccountKey is not { } accountKey) return;
        var lines = (_newManualRejectRuleText ?? string.Empty)
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().TrimStart('·', '•', '-', '*').Trim())
            .Where(line => line.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (lines.Length == 0) return;
        SetLearningBusy(true);
        ManualRejectRuleStatus = "正在保存手动拒收规则…";
        var addedCount = 0;
        string? firstError = null;
        try
        {
            foreach (var line in lines)
            {
                try
                {
                    await workflow.AddManualRejectRuleAsync(line, accountKey);
                    addedCount++;
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException)
                {
                    firstError ??= error.Message;
                }
            }
            if (!IsCurrentLearningScope(workflow, accountKey)) return;
            if (addedCount > 0) NewManualRejectRuleText = string.Empty;
            ManualRejectRuleStatus = addedCount switch
            {
                > 1 => $"已添加 {addedCount} 条规则，将对后续整理立即生效。" + (firstError is null ? "" : $"（部分跳过：{firstError}）"),
                1 => "已添加，将对后续整理立即生效。" + (firstError is null ? "" : $"（另有规则跳过：{firstError}）"),
                _ => firstError ?? "未能添加规则，请检查输入。"
            };
            await RefreshLearningAsync(requireAppliedSnapshot: true);
        }
        catch (Exception error)
        {
            if (IsCurrentLearningScope(workflow, accountKey))
                ManualRejectRuleStatus = error is ArgumentException or InvalidOperationException ? error.Message : "未能添加这条规则，请重试。";
        }
        finally { SetLearningBusy(false); }
    }

    private async Task RemoveManualRejectRuleAsync(string id, string? accountKey)
    {
        if (_academicFeedback is not { } workflow || !CanEditLearning || accountKey is null ||
            !IsCurrentLearningScope(workflow, accountKey)) return;
        SetLearningBusy(true);
        try
        {
            await workflow.RemoveManualRejectRuleAsync(id, accountKey);
            if (!IsCurrentLearningScope(workflow, accountKey)) return;
            ManualRejectRuleStatus = "已移除这条手动拒收规则。";
            await RefreshLearningAsync(requireAppliedSnapshot: true);
        }
        catch (Exception)
        {
            if (IsCurrentLearningScope(workflow, accountKey)) ManualRejectRuleStatus = "未能移除这条规则，请重试。";
        }
        finally { SetLearningBusy(false); }
    }

    private void NotifyLearningCommands()
    {
        OnPropertyChanged(nameof(CanEditLearning));
        SaveLearningSettingsCommand?.NotifyCanExecuteChanged();
        RefreshLearningCommand?.NotifyCanExecuteChanged();
        ClearLearnedMemoryCommand?.NotifyCanExecuteChanged();
        LearnNowCommand?.NotifyCanExecuteChanged();
        AddManualRejectRuleCommand?.NotifyCanExecuteChanged();
        _restoreAdvancedDefaultsCommand?.NotifyCanExecuteChanged();
        foreach (var memory in LearnedMemories) memory.ForgetCommand.NotifyCanExecuteChanged();
        foreach (var rule in ManualRejectRules) rule.RemoveCommand.NotifyCanExecuteChanged();
        foreach (var proposal in PendingLearningProposals)
        {
            proposal.ApproveCommand.NotifyCanExecuteChanged();
            proposal.RejectCommand.NotifyCanExecuteChanged();
        }
    }

    private static LearningModelOption ModelOption(string id) => new(id,
        CodexCliModelCatalog.TryGetModel(id)?.DisplayName ?? id switch
        {
            "gpt-6-astra" => "GPT-6 Astra",
            "gpt-6.1-terra" => "GPT-6.1 Terra",
            "gpt-6.1-sol" => "GPT-6.1 Sol",
            "gpt-6-sol" => "GPT-6 Sol",
            "gpt-6-luna" => "GPT-6 Luna",
            _ => id
        });
}
