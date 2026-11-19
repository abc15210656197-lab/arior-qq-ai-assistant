using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Func<bool>? _openChatWindow;
    private Func<ChatHistorySession, Task>? _openHistoryThread;
    private Func<bool>? _hasAnyActiveChatQuestion;
    private Func<MainWindowViewModel>? _navigateToWorkspaceOwner;
    private Func<bool>? _hasOtherChatWindows;
    private Func<bool>? _isSharedStorageBusy;
    private IReadOnlySet<string> _runningChatSessionIds = new HashSet<string>(StringComparer.Ordinal);

    public bool IsAdditionalChatWindow { get; private set; }
    public bool CanManageWorkspace => !IsAdditionalChatWindow;
    public bool CanOpenWorkspacePages => CanManageWorkspace || _navigateToWorkspaceOwner is not null;
    public IReadOnlySet<string> RunningChatSessionIds => _runningChatSessionIds;
    internal ActiveQueryScopeManager? ChatScopeManager => _chatScopeManager;
    internal bool HasAnyActiveChatQuestion => HasActiveQuestion || _hasAnyActiveChatQuestion?.Invoke() == true;
    private bool HasOtherChatWindows => _hasOtherChatWindows?.Invoke() == true;
    private bool IsSharedStorageBusy => _isSharedStorageBusy?.Invoke() == true;

    internal void ConfigureChatWindows(Func<bool> openChatWindow, bool isAdditionalChatWindow = false)
    {
        _openChatWindow = openChatWindow;
        IsAdditionalChatWindow = isAdditionalChatWindow;
        if (isAdditionalChatWindow) SettingsPageIndex = 1;
        OnPropertyChanged(nameof(IsAdditionalChatWindow));
        OnPropertyChanged(nameof(CanManageWorkspace));
        OnPropertyChanged(nameof(WindowTitle));
        ConnectCommand.NotifyCanExecuteChanged();
        StopCollectionCommand.NotifyCanExecuteChanged();
        PauseHistoryCommand.NotifyCanExecuteChanged();
        OpenSettingsCommand.NotifyCanExecuteChanged();
        RefreshHistoryCommands();
    }

    internal void ConfigureHistoryThreadNavigation(Func<ChatHistorySession, Task> openThread)
    {
        _openHistoryThread = openThread;
        RefreshHistoryCommands();
    }

    internal void ConfigureActiveChatGuard(Func<bool> hasAnyActiveThread) => _hasAnyActiveChatQuestion = hasAnyActiveThread;

    internal void ConfigureWorkspaceNavigation(Func<MainWindowViewModel> navigateToWorkspaceOwner)
    {
        _navigateToWorkspaceOwner = navigateToWorkspaceOwner;
        OnPropertyChanged(nameof(CanOpenWorkspacePages));
    }

    private MainWindowViewModel NavigateToWorkspaceOwner() => _navigateToWorkspaceOwner?.Invoke() ?? this;

    internal void ReportChatNavigationFailure(Exception error, string message)
    {
        if (_disposed) return;
        DiagnosticEvents.Record(DiagnosticOperation.UiFailure, DiagnosticOutcome.Failed, DiagnosticFailure.Unexpected);
        SetWorkspaceNotice($"{message}（{error.GetType().Name}）");
    }

    internal void SetRunningChatSessions(IReadOnlySet<string> sessionIds)
    {
        if (_runningChatSessionIds.SetEquals(sessionIds)) return;
        _runningChatSessionIds = sessionIds;
        OnPropertyChanged(nameof(RunningChatSessionIds));
    }

    internal void ConfigureOtherChatWindows(Func<bool> hasOtherChatWindows, Func<bool>? isSharedStorageBusy = null)
    {
        _hasOtherChatWindows = hasOtherChatWindows;
        _isSharedStorageBusy = isSharedStorageBusy;
        NotifyOtherChatWindowsChanged();
    }

    internal void NotifyOtherChatWindowsChanged(bool invalidateCleanupPlan = true)
    {
        if (invalidateCleanupPlan) InvalidateStorageCleanupPlan();
        RefreshStorageManagementAvailability();
        RefreshFileLibraryAvailability();
        RefreshAttachmentAvailability();
        RefreshLocalAiAvailability();
        RefreshHistoryCommands();
    }

    internal void ConfigureChatAcademicContext(AcademicWorkflowController workflow)
    {
        _academicFeedback = workflow;
        UseRuleGroupReviewDefaults(workflow);
    }

    internal void CopyChatConnectionStatusFrom(MainWindowViewModel source)
    {
        _isConnected = source._isConnected;
        _autoReceiveEnabled = source.AutoReceiveEnabled;
        _startupOfflineSelected = source._startupOfflineSelected;
        ConnectionStatus = source.ConnectionStatus;
        CollectorStatus = source.CollectorStatus;
        HistoryProgress = source.HistoryProgress;
        SetReceptionHealth(source.ReceptionHealth);
        OnPropertyChanged(nameof(AutoReceiveEnabled));
        RefreshWorkspaceStatus();
        RefreshSearchAvailability();
    }
}
