using System.Collections.ObjectModel;
using System.Diagnostics;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed record ApplicationNotice(string Time, string Text);

internal enum ChatLocalPreparation { None, CheckingArchive, WaitingForArchive, PreparingAttachments }

public sealed partial class MainWindowViewModel
{
    private bool _settingsVisible;
    private int _settingsPageIndex;
    private bool _autoReceiveEnabled = true;
    private bool _syncBeforeAsk = true;
    private Func<bool, Task>? _saveAutoReceive;
    private long _autoReceiveSaveVersion;
    private Stopwatch? _aiStopwatch;
    private readonly AiLoadingTrail _aiLoadingTrail = new();
    private bool _isAiLoadingStepsExpanded = true;
    private string _aiLoadingHeadline = "正在整理回答";
    private AiTokenUsage? _answerTokenUsage;
    private int _answerModelRequests;
    private int _answerUsageRequests;
    private CancellationTokenSource? _receptionCancellation;
    private CancellationTokenSource? _restoreReceptionCancellation;
    private bool _startupReceptionConnecting;
    private long _receptionVersion;
    private DesktopReceptionHealth _receptionHealth = new(ReceptionHealthState.Idle);
    private string _receptionNoticeText = string.Empty;
    private string _startupSyncProgressText = string.Empty;
    private string _workspaceNoticeMessage = string.Empty;
    private bool _workspaceNoticeIsError;
    private bool _startupOfflineSelected;
    public ObservableCollection<ApplicationNotice> ApplicationNotices { get; } = [];
    public RelayCommand OpenSettingsCommand { get; private set; } = null!;
    public RelayCommand CloseSettingsCommand { get; private set; } = null!;
    public RelayCommand PauseHistoryCommand { get; private set; } = null!;
    public RelayCommand DismissWorkspaceNoticeCommand { get; private set; } = null!;
    public RelayCommand OpenModelSettingsFromNoticeCommand { get; private set; } = null!;
    public bool IsSettingsVisible
    {
        get => _settingsVisible;
        set
        {
            if (!SetProperty(ref _settingsVisible, value)) return;
            if (value) { IsHistoryVisible = false; IsMemoryManagementVisible = false; }
            OnPropertyChanged(nameof(IsWorkspaceVisible));
            OnPropertyChanged(nameof(IsMemoryDataVisible));
        }
    }
    public bool IsWorkspaceVisible => !IsSettingsVisible && !IsHistoryVisible;
    public string WorkspaceNoticeMessage
    {
        get => _workspaceNoticeMessage;
        private set
        {
            if (!SetProperty(ref _workspaceNoticeMessage, value)) return;
            OnPropertyChanged(nameof(HasWorkspaceNotice));
            OnPropertyChanged(nameof(CanConnectFromNotice));
            OnPropertyChanged(nameof(CanRetrySyncFromNotice));
            RetrySyncFromNoticeCommand?.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanConnectModelFromNotice));
            OnPropertyChanged(nameof(CanOpenModelSettingsFromNotice));
            OnPropertyChanged(nameof(CanCancelFromNotice));
        }
    }
    public bool WorkspaceNoticeIsError { get => _workspaceNoticeIsError; private set => SetProperty(ref _workspaceNoticeIsError, value); }
    internal bool WorkspaceNoticeAutoDismiss { get; private set; }
    public bool HasWorkspaceNotice => !string.IsNullOrWhiteSpace(WorkspaceNoticeMessage);
    public bool CanConnectFromNotice => ConnectCommand?.CanExecute(null) == true && (!_isConnected ||
        ReceptionHealth.State is ReceptionHealthState.Failed or ReceptionHealthState.Paused) &&
        (WorkspaceNoticeMessage.Contains("QQ", StringComparison.OrdinalIgnoreCase) ||
         WorkspaceNoticeMessage.Contains("来源", StringComparison.Ordinal) ||
         WorkspaceNoticeMessage.Contains("补查", StringComparison.Ordinal));
    public bool CanRetrySyncFromNotice => IsLive && (!_aiBusy || CanContinueWithArchived) && !_disposed && !IsStorageManagementBusy &&
        (_liveSession is IArchiveRefreshSession || CanContinueWithArchived) &&
        (WorkspaceNoticeMessage.Contains("同步", StringComparison.Ordinal) ||
         WorkspaceNoticeMessage.Contains("补查", StringComparison.Ordinal) ||
         WorkspaceNoticeMessage.Contains("历史", StringComparison.Ordinal));
    public bool CanConnectModelFromNotice => IsLive && !_disposed &&
        (WorkspaceNoticeMessage.Contains("模型", StringComparison.Ordinal) ||
         WorkspaceNoticeMessage.Contains("Codex", StringComparison.Ordinal) ||
         WorkspaceNoticeMessage.Contains("千问", StringComparison.Ordinal) ||
         WorkspaceNoticeMessage.Contains("订阅", StringComparison.Ordinal) ||
         WorkspaceNoticeMessage.Contains("凭据", StringComparison.Ordinal) ||
         WorkspaceNoticeMessage.Contains("授权", StringComparison.Ordinal));
    public bool CanOpenModelSettingsFromNotice => CanConnectModelFromNotice;
    public bool CanCancelFromNotice => CanContinueWithArchived || IsAiBusy;
    private const int SettingsConnectionPage = 0;
    private const int SettingsTimePage = 1;
    private const int SettingsModelPage = 2;
    private const int SettingsModelUsagePage = 3;
    private const int SettingsAcademicPage = 4;
    // 会话分组 is part of 群组规则 now (the hidden page 6 keeps the later indices).
    private const int SettingsGroupingPage = 4;
    private const int SettingsSearchPage = 5;
    private const int SettingsRetiredGroupingPage = 6;
    private const int SettingsFileLibraryPage = 7;
    private const int SettingsStoragePage = 8;
    private const int SettingsPersonalizationPage = 9;
    private const int SettingsHelpPage = 10;
    public int SettingsPageIndex
    {
        get => _settingsPageIndex;
        set => SetProperty(ref _settingsPageIndex, RedirectSettingsPage(Math.Clamp(value, 0, SettingsHelpPage)));
    }

    internal void OpenAcademicSettings()
    {
        var owner = NavigateToWorkspaceOwner();
        owner.SettingsPageIndex = SettingsAcademicPage;
        owner.IsSettingsVisible = true;
    }
    public bool SyncBeforeAsk
    {
        get => _syncBeforeAsk;
        set
        {
            if (!SetProperty(ref _syncBeforeAsk, value)) return;
            _automaticArchiveSync?.Cancel();
            _automaticQueuedScopeKey = null;
            if (value) ScheduleAutomaticRangeSync();
        }
    }
    public bool AutoReceiveEnabled
    {
        get => _autoReceiveEnabled;
        set
        {
            if (!CanManageWorkspace || !SetProperty(ref _autoReceiveEnabled, value)) return;
            _receptionVersion++;
            _receptionCancellation?.Cancel();
            _restoreReceptionCancellation?.Cancel();
            _ = SaveReceptionPreferenceAsync(value, ++_autoReceiveSaveVersion);
            if (!value)
            {
                UpdateStartupSyncProgress(null);
                SetReceptionHealth(new(ReceptionHealthState.Paused));
                if (_liveSession is IAutomaticReceptionSession reception) reception.StopAutomaticReception();
                else _liveSession?.StopCollection();
                AddApplicationNotice("自动收件已关闭");
            }
            else
            {
                SetReceptionHealth(new(_isConnected ? ReceptionHealthState.Starting : ReceptionHealthState.Idle));
                AddApplicationNotice(_isConnected ? "正在开启自动收件" : "自动收件已开启；连接 QQ 后生效");
                if (_isConnected) ReceptionPreferenceTask = ApplyReceptionPreferenceAsync(_receptionVersion);
            }
            RefreshWorkspaceStatus();
        }
    }
    public Task ReceptionPreferenceTask { get; private set; } = Task.CompletedTask;
    public DesktopReceptionHealth ReceptionHealth => _receptionHealth;
    public string StartupSyncProgressText => _startupSyncProgressText;
    public bool HasStartupSyncProgress => StartupSyncProgressText.Length != 0;

    internal void UpdateStartupSyncProgress(StartupIncrementalSyncProgress? progress)
    {
        if (_disposed) return;
        var text = AutoReceiveEnabled ? progress switch
        {
            { Phase: StartupIncrementalSyncPhase.WaitingReception } => "正在准备启动补查…",
            { Phase: StartupIncrementalSyncPhase.CheckingMessages } =>
                $"启动补查 · {progress.CompletedConversations}/{progress.TotalConversations} 个会话 · {progress.Pages} 页",
            _ => string.Empty
        } : string.Empty;
        if (SetProperty(ref _startupSyncProgressText, text, nameof(StartupSyncProgressText)))
            OnPropertyChanged(nameof(HasStartupSyncProgress));
    }

    public string ReceptionHealthText => !AutoReceiveEnabled ? "自动收件已关闭" : ReceptionHealth.State switch
    {
        ReceptionHealthState.Starting => "正在连接收件通道",
        ReceptionHealthState.Receiving => "收件通道已连接" + (ReceptionHealth.HasPotentialGap ? " · 全局收件历史待核对" : string.Empty),
        ReceptionHealthState.Reconnecting => $"收件重连中 · {ReceptionHealth.RetryAttempt}/5",
        ReceptionHealthState.Paused => "收件已暂停 · 请重新连接",
        ReceptionHealthState.Failed => "收件失败 · 已停止",
        _ => "等待连接收件通道"
    };
    public string ReceptionHealthExplanation => "这是整个 QQ 收件通道的状态。全局待核对标记记录曾有断线、未知会话或无效事件，不表示当前所选群聊和时段仍有缺口。下方彩条只针对所选范围：绿色表示来源核对请求结束（不保证 QQ 历史完整），紫色表示正在同步，闪动的浅蓝色表示本次核对或读取尚未完成。";
    public string AiElapsedText => _aiStopwatch is null ? string.Empty : $"已等待 {_aiStopwatch.Elapsed:mm\\:ss}";
    private string _loginPreparationStatus = string.Empty;
    public void ReportLoginPreparation(string message)
    {
        if (_disposed) return;
        _loginPreparationStatus = message;
        OnPropertyChanged(nameof(WorkspaceStatus));
    }
    public string WorkspaceStatus => IsAiBusy ? AiStageLabel + " · " + AiElapsedText :
        _loginPreparationStatus.Length != 0 ? _loginPreparationStatus :
        AutoReceiveEnabled && ReceptionHealth.State is ReceptionHealthState.Failed or ReceptionHealthState.Paused
            ? ReceptionHealthText :
        HistoryProgress.Phase is DesktopHistoryPhase.Starting or DesktopHistoryPhase.Reading ? $"同步中 · {HistoryProgress.Processed} 条" :
        ReceptionHealthText;
    public string AiStageLabel { get; private set; } = "准备中";
    internal ChatLocalPreparation AiLocalPreparation { get; private set; }
    public ObservableCollection<AiLoadingStepViewModel> AiLoadingSteps => _aiLoadingTrail.Steps;
    public bool HasAiLoadingSteps => _aiLoadingTrail.Steps.Count > 0;
    public string AiLoadingHeadline
    {
        get => _aiLoadingHeadline;
        private set => SetProperty(ref _aiLoadingHeadline, value);
    }
    public bool IsAiLoadingStepsExpanded
    {
        get => _isAiLoadingStepsExpanded;
        set => SetProperty(ref _isAiLoadingStepsExpanded, value);
    }
    public RelayCommand ToggleAiLoadingStepsCommand { get; private set; } = null!;
    public string ReferenceTimeLabel => $"{TimeRange.StartLocalText} — {(TimeRange.FollowNow ? "现在" : TimeRange.EndLocalText)}";

    private void InitializeWorkspace()
    {
        InitializeMemoryManagement();
        ToggleAiLoadingStepsCommand = new RelayCommand(() => IsAiLoadingStepsExpanded = !IsAiLoadingStepsExpanded);
        OpenSettingsCommand = new RelayCommand(() => NavigateToWorkspaceOwner().IsSettingsVisible = true);
        CloseSettingsCommand = new RelayCommand(() => IsSettingsVisible = false);
        DismissWorkspaceNoticeCommand = new RelayCommand(() =>
        {
            if (_archivedOnlyDecision is { } decision) decision.TrySetCanceled();
            else SetWorkspaceNotice(string.Empty);
        });
        OpenModelSettingsFromNoticeCommand = new RelayCommand(() =>
        {
            var owner = NavigateToWorkspaceOwner();
            owner.SettingsPageIndex = SettingsModelPage;
            owner.IsSettingsVisible = true;
        });
        PauseHistoryCommand = new RelayCommand(() =>
        {
            _automaticSyncPaused = true;
            _automaticArchiveSync?.Cancel();
            _manualArchiveSync?.Cancel();
            if (_liveSession is IHistoryCollectionSession history) history.StopHistoryCollection();
            HistoryProgress = HistoryProgress with { Phase = DesktopHistoryPhase.Paused };
            AddApplicationNotice("历史补查已暂停，自动收件开关不变");
        }, () => !_disposed && IsLive && CanManageWorkspace);
        AddApplicationNotice("工作台已就绪");
    }
    public void ConfigureReceptionPreference(bool enabled, Action<bool>? save)
        => ConfigureReceptionPreferencePersistence(enabled, value => { save?.Invoke(value); return Task.CompletedTask; });

    internal void ConfigureReceptionPreferencePersistence(bool enabled, Func<bool, Task> save)
    {
        _autoReceiveEnabled = enabled;
        _saveAutoReceive = save;
        SetReceptionHealth(new(enabled ? ReceptionHealthState.Idle : ReceptionHealthState.Paused));
        OnPropertyChanged(nameof(AutoReceiveEnabled));
        RefreshWorkspaceStatus();
    }

    private async Task SaveReceptionPreferenceAsync(bool enabled, long version)
    {
        try { if (_saveAutoReceive is { } save) await save(enabled); }
        catch
        {
            if (!_disposed && version == _autoReceiveSaveVersion)
                AddApplicationNotice("收件开关未能保存；本次选择已生效，请检查 D 盘后重试。");
        }
    }

    private async Task ApplyReceptionPreferenceAsync(long version, CancellationToken operationCancellation = default)
    {
        if (_liveSession is not IConversationDesktopSession inbox) return;
        _receptionCancellation?.Cancel();
        _receptionCancellation?.Dispose();
        _receptionCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, operationCancellation);
        var token = _receptionCancellation.Token;
        try
        {
            if (!AutoReceiveEnabled || version != _receptionVersion) return;
            SetReceptionHealth(new(ReceptionHealthState.Starting));
            await inbox.StartAllCollectionAsync(token);
            // An older start must never stop a newer enabled generation.
            if (!AutoReceiveEnabled)
            {
                if (_liveSession is IAutomaticReceptionSession reception) reception.StopAutomaticReception();
                else _liveSession.StopCollection();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            if (version != _receptionVersion || !AutoReceiveEnabled || _disposed) return;
            SetReceptionHealth(new(ReceptionHealthState.Paused));
            SetWorkspaceNotice("QQ 自动收件启动已取消，请重新连接；已有归档仍可查询。", isError: false);
        }
        catch (Exception error)
        {
            if (version != _receptionVersion || !AutoReceiveEnabled || _disposed) return;
            SetReceptionHealth(new(ReceptionHealthState.Failed));
            AddApplicationNotice("自动收件尚未启动；已有本地归档保留。");
            SetWorkspaceNotice(DescribeQqConnectionFailure(error));
        }
    }
    public async Task StartAutomaticReceptionAsync(Func<CancellationToken, Task<bool>> restoreLogin,
        CancellationToken startupCancellation = default)
    {
        if (!AutoReceiveEnabled || _disposed || _startupReceptionConnecting) return;
        _startupOfflineSelected = false;
        _restoreReceptionCancellation?.Cancel();
        _restoreReceptionCancellation?.Dispose();
        _restoreReceptionCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, startupCancellation);
        var token = _restoreReceptionCancellation.Token;
        var version = _receptionVersion;
        LastLoginRestoreFailure = null;
        try
        {
            SetStartupReceptionConnecting(true);
            SetReceptionHealth(new(ReceptionHealthState.Starting));
            AddApplicationNotice("正在恢复 QQ 连接");
            bool restored;
            try { restored = await restoreLogin(token); }
            catch (NapCatLoginException exception)
            {
                if (version != _receptionVersion || !AutoReceiveEnabled || _disposed) return;
                LastLoginRestoreFailure = exception.Message;
                SetReceptionHealth(new(ReceptionHealthState.Paused));
                AddApplicationNotice("QQ 登录未恢复：" + exception.Message);
                SetWorkspaceNotice("QQ 登录未恢复：" + exception.Message + " 自动收件尚未启动；已有归档仍可查询。");
                return;
            }
            if (!restored)
            {
                if (version != _receptionVersion || !AutoReceiveEnabled || _disposed) return;
                SetReceptionHealth(new(ReceptionHealthState.Paused));
                AddApplicationNotice("QQ 需要重新登录");
                SetWorkspaceNotice("QQ 登录未恢复，自动收件尚未启动。请从当前提示连接 QQ；已有归档仍可查询。");
                return;
            }
            token.ThrowIfCancellationRequested();
            if (version != _receptionVersion || !AutoReceiveEnabled) return;
            await ConnectAsync(startInbox: true, loginAlreadyReady: true, operationCancellation: token);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (version != _receptionVersion || !AutoReceiveEnabled || _disposed) return;
            SetReceptionHealth(new(ReceptionHealthState.Failed));
            AddApplicationNotice("QQ 未自动连接");
            SetWorkspaceNotice("QQ 未自动连接，自动收件尚未启动。请从当前提示连接 QQ；已有归档仍可查询。");
        }
        finally { SetStartupReceptionConnecting(false); }
    }

    private void SetStartupReceptionConnecting(bool value)
    {
        _startupReceptionConnecting = value;
        ConnectCommand.NotifyCanExecuteChanged();
        StartAllCollectionCommand.NotifyCanExecuteChanged();
        RefreshWorkspaceStatus();
    }

    internal void ReportBackgroundStartupReceptionIncomplete()
    {
        if (_disposed || !AutoReceiveEnabled ||
            ReceptionHealth.State is ReceptionHealthState.Receiving or ReceptionHealthState.Reconnecting) return;
        if (ReceptionHealth.State is ReceptionHealthState.Idle or ReceptionHealthState.Starting)
            SetReceptionHealth(new(ReceptionHealthState.Paused));
        const string message = "QQ 后台连接尚未确认，可在工作台重新连接。";
        AddApplicationNotice(message);
    }

    /// <summary>One-session offline choice, never a change to the user's saved reception switch.</summary>
    public void PauseReceptionForStartupOffline()
    {
        if (_disposed) return;
        _startupOfflineSelected = true;
        _receptionVersion++;
        _receptionCancellation?.Cancel();
        _restoreReceptionCancellation?.Cancel();
        _automaticSyncPaused = true;
        _automaticArchiveSync?.Cancel();
        _manualArchiveSync?.Cancel();
        if (_liveSession is IAutomaticReceptionSession reception) reception.StopAutomaticReception();
        else _liveSession?.StopCollection();
        _isConnected = false;
        ConnectionStatus = "○ QQ 未连接";
        SetReceptionHealth(new(ReceptionHealthState.Paused));
        SetWorkspaceNotice("本次按已有归档进入；QQ 新消息尚未确认同步，自动收件开关偏好未改变。", isError: false);
        AddApplicationNotice("本次按已有归档进入，未把同步缺口当作完成");
        RefreshSearchAvailability();
        RefreshWorkspaceStatus();
    }
    public async Task DrainStartupRangeSynchronizationAsync(CancellationToken token)
    {
        await AutomaticArchiveSyncTask.WaitAsync(token);
        await _archiveSyncOperation.WaitAsync(token);
        _archiveSyncOperation.Release();
    }
    public void RefreshWorkspaceStatus()
    {
        OnPropertyChanged(nameof(AiElapsedText));
        OnPropertyChanged(nameof(WorkspaceStatus));
        OnPropertyChanged(nameof(ReceptionHealthText));
        OnPropertyChanged(nameof(AiStageLabel));
        OnPropertyChanged(nameof(ReferenceTimeLabel));
        OnPropertyChanged(nameof(CanConnectFromNotice));
        OnPropertyChanged(nameof(CanRetrySyncFromNotice));
        RetrySyncFromNoticeCommand?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanCancelFromNotice));
    }

    // Invoked by the existing dispatched session-status observer. History/catalog
    // messages do not carry reception health and cannot hide a failed receiver.
    private void ObserveReceptionHealthStatus(DesktopSessionStatus status)
    {
        if (status.ReceptionHealth is not { } health || _disposed || !AutoReceiveEnabled || _startupOfflineSelected) return;
        var previous = ReceptionHealth;
        SetReceptionHealth(health);
        if (previous.State == health.State && previous.HasPotentialGap == health.HasPotentialGap &&
            previous.RetryAttempt == health.RetryAttempt) return;
        if (health.State is ReceptionHealthState.Failed or ReceptionHealthState.Paused or ReceptionHealthState.Reconnecting ||
            health.HasPotentialGap)
        {
            _receptionNoticeText = status.Message;
            SetWorkspaceNotice(_receptionNoticeText, isError: health.State == ReceptionHealthState.Failed);
            AddApplicationNotice(status.Message);
        }
        else if (_receptionNoticeText.Length != 0 && WorkspaceNoticeMessage == _receptionNoticeText)
        {
            SetWorkspaceNotice(string.Empty, isError: false);
            _receptionNoticeText = string.Empty;
        }
    }

    private void SetReceptionHealth(DesktopReceptionHealth health)
    {
        if (SetProperty(ref _receptionHealth, health, nameof(ReceptionHealth))) RefreshWorkspaceStatus();
    }
    private void SetAiStage(string label, ChatLocalPreparation preparation = ChatLocalPreparation.None)
    {
        AiStageLabel = label;
        AiLocalPreparation = preparation;
        if (preparation is ChatLocalPreparation.CheckingArchive or ChatLocalPreparation.WaitingForArchive)
            SetFullReadLocalStage(label, AiLoadingStepKind.Sync);
        else if (preparation == ChatLocalPreparation.PreparingAttachments)
            SetFullReadLocalStage(label, AiLoadingStepKind.Media);
        RefreshWorkspaceStatus();
    }

    private void ResetAiLoadingTrail(string headline = "正在整理回答", string? placeholderTitle = "正在准备本次请求")
    {
        AiLoadingHeadline = headline;
        IsAiLoadingStepsExpanded = true;
        _aiLoadingTrail.Reset(placeholderTitle);
        OnPropertyChanged(nameof(HasAiLoadingSteps));
    }

    private void ClearAiLoadingTrail()
    {
        _aiLoadingTrail.Clear();
        OnPropertyChanged(nameof(HasAiLoadingSteps));
    }

    private void EnterAiLoadingStep(string key, AiLoadingStepKind kind, string activeTitle, string completedTitle,
        string? detail = null)
    {
        _aiLoadingTrail.EnterStep(key, kind, activeTitle, completedTitle, detail);
        OnPropertyChanged(nameof(HasAiLoadingSteps));
    }

    private void UpdateAiLoadingStep(string? activeTitle = null, string? detail = null, string? completedTitle = null) =>
        _aiLoadingTrail.UpdateActive(activeTitle, detail, completedTitle);

    private void CompleteAiLoadingStep(string key, string? completedTitleOverride = null, string? completedDetail = null,
        TimeSpan? elapsedOverride = null) =>
        _aiLoadingTrail.CompleteStep(key, completedTitleOverride, completedDetail, elapsedOverride);
    internal void AddApplicationNotice(string text)
    {
        if (_disposed) return;
        if (ApplicationNotices.FirstOrDefault()?.Text == text) return;
        ApplicationNotices.Insert(0, new(TimeRange.CaptureUtcNow().ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm"), text));
        while (ApplicationNotices.Count > 6) ApplicationNotices.RemoveAt(ApplicationNotices.Count - 1);
    }

    private void SetWorkspaceNotice(string message, bool isError = true, bool isArchiveDecision = false, bool autoDismiss = false)
    {
        // Background reception may report separately while the question is waiting on this choice.
        if (_archivedOnlyDecision is not null && !isArchiveDecision) return;
        WorkspaceNoticeMessage = message ?? string.Empty;
        WorkspaceNoticeIsError = isError && !string.IsNullOrWhiteSpace(message);
        if (!WorkspaceNoticeAutoDismiss && !autoDismiss) return;
        WorkspaceNoticeAutoDismiss = autoDismiss;
        OnPropertyChanged(nameof(WorkspaceNoticeAutoDismiss));
    }

    internal void ReportAcademicActionError(string message) => SetWorkspaceNotice(message);

    internal void DismissTransientWorkspaceNotice()
    {
        if (WorkspaceNoticeAutoDismiss) SetWorkspaceNotice(string.Empty);
    }

    /// <summary>The fixed reason of the latest failed silent QQ restore, shown on the splash prompt.</summary>
    public string? LastLoginRestoreFailure { get; private set; }

    // The splash animation is cosmetic: its failure never replaces a banner that
    // reports sync gaps, missing configuration or an offline choice.
    public void ReportStartupAnimationFailure(string message)
    {
        if (string.IsNullOrWhiteSpace(WorkspaceNoticeMessage)) SetWorkspaceNotice(message, isError: false);
        else AddApplicationNotice(message);
    }

    /// <summary>Startup check results stay in the notice list after the banner expires.</summary>
    public void ReportStartupSyncLimitations(string message, bool autoDismiss = true)
    {
        SetWorkspaceNotice(message, isError: false, autoDismiss: autoDismiss);
        AddApplicationNotice(message);
    }

    /// <summary>Records a startup status message in the left-bottom notice log without showing a top-right popup banner.</summary>
    public void RecordStartupNotice(string message)
    {
        ClearStartupTransientBanner();
        if (!string.IsNullOrWhiteSpace(message))
            AddApplicationNotice(message);
    }

    /// <summary>Dismisses transient startup history/reception banners once startup completes cleanly into the workspace.</summary>
    public void ClearStartupTransientBanner()
    {
        if (WorkspaceNoticeAutoDismiss ||
            (_receptionNoticeText.Length != 0 && WorkspaceNoticeMessage == _receptionNoticeText) ||
            (_historyFailureNoticeText.Length != 0 && WorkspaceNoticeMessage == _historyFailureNoticeText))
        {
            SetWorkspaceNotice(string.Empty, isError: false);
        }
        _receptionNoticeText = string.Empty;
        _historyFailureNoticeText = string.Empty;
    }

    public bool ContinueStartupWithLiveReception(string gapNotice)
    {
        if (!AutoReceiveEnabled || ReceptionHealth.State != ReceptionHealthState.Receiving || !_isConnected) return false;
        _startupOfflineSelected = false;
        // The startup prompt already disclosed this gap and the user chose to
        // continue. Acknowledge that exact notice only, not a newer unrelated error.
        if (WorkspaceNoticeMessage == _receptionNoticeText || WorkspaceNoticeMessage == gapNotice ||
            (_historyFailureNoticeText.Length != 0 && WorkspaceNoticeMessage == _historyFailureNoticeText))
        {
            SetWorkspaceNotice(string.Empty, isError: false);
            _receptionNoticeText = string.Empty;
        }
        _historyFailureNoticeText = string.Empty;
        AddApplicationNotice("实时收件继续；历史缺口仍保留，可在时间状态条或设置中重试。" +
            (string.IsNullOrWhiteSpace(gapNotice) ? string.Empty : "\n" + gapNotice.Trim()));
        return true;
    }

    public void ReportUnexpectedUiFailure(Exception? exception = null)
    {
        if (_disposed) return;
        var question = IsAiBusy ? AiPendingQuestion : ChatTurns.LastOrDefault()?.Question;
        if (_aiBusy)
        {
            _aiOperation?.Cancel();
            AiStreamingText = string.Empty;
            AiRuntimeStatus = "回答显示时发生意外错误；未展示不完整结果，问题草稿可恢复。";
            AiEvidenceNotice = "本次回答未能完整显示，请恢复问题后重试。";
        }
        if (!string.IsNullOrWhiteSpace(question)) PreserveAiDraft(question);
        var errorType = exception?.GetType().Name;
        SetWorkspaceNotice($"界面处理时发生意外错误{(string.IsNullOrWhiteSpace(errorType) ? string.Empty : $"（{errorType}）")}。现有归档仍保留；如果刚才在提问，问题草稿可恢复后重试。");
    }
}
