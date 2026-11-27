using System.ComponentModel;
using System.Collections.Specialized;
using System.Windows;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App;

public partial class App
{
    private readonly List<ChatThreadEntry> _chatThreads = [];
    private readonly Dictionary<string, Task<ChatThreadEntry?>> _openingChatThreads = new(StringComparer.Ordinal);
    private MainWindow? _chatHostWindow;
    private MainWindowViewModel? _primaryChatViewModel;
    private MainWindowViewModel[] _openChatViewModels = [];
    private MainWindowViewModel[] _chatQuestionOwners = [];
    private IReadOnlyList<DesktopGroup> _chatCatalog = [];
    private ChatWindowConfiguration? _chatWindowConfiguration;
    private Task? _sessionDisposalTask;
    private bool _chatShutdownStarted;
    private long _chatNavigationVersion;
    private bool _publishingChatHistory;
    private ChatThreadEntry? _workspaceReturnThread;
    private bool _workspacePageOpened;
    private bool _chatMaterialAvailabilityQueued;

    private sealed record ChatWindowConfiguration(ClientPreferences Preferences, AriorMemoryDocument MemoryDocument,
        AiReasoningPreferences Reasoning, HarnessRuntimeHost HarnessHost, string HarnessToken, string MaterialToken,
        CodexCliAiClient DirectCodex);

    private sealed class ChatThreadEntry(MainWindowViewModel viewModel, ActiveQueryScopeManager? scope)
    {
        internal MainWindowViewModel ViewModel { get; } = viewModel;
        internal ActiveQueryScopeManager? Scope { get; } = scope;
        internal Task Preparation { get; set; } = Task.CompletedTask;
        internal string? OpeningSessionId { get; set; }
    }

    private void ConfigurePrimaryChatOwner(MainWindowViewModel viewModel)
    {
        if (ReferenceEquals(_primaryChatViewModel, viewModel)) return;
        _primaryChatViewModel = viewModel;
        _chatShutdownStarted = false;
        if (viewModel.IsLive) viewModel.ConfigureChatWindows(OpenAdditionalChatWindow);
        ConfigureSharedChatGuards(viewModel);
        viewModel.AcademicGroupsChanged += BroadcastChatGrouping;
        viewModel.AutomaticAttachmentScopesChanged += BroadcastChatGrouping;
        viewModel.MediaAssociationsChanged += BroadcastChatGrouping;
        viewModel.PropertyChanged += OnPrimaryChatPreferenceChanged;
        Volatile.Write(ref _chatQuestionOwners, [viewModel]);
    }

    private void ConfigureSharedChatGuards(MainWindowViewModel viewModel)
    {
        viewModel.ConfigureActiveChatGuard(() => Volatile.Read(ref _chatQuestionOwners).Any(owner => owner.HasActiveQuestion));
        viewModel.ConfigureOtherChatWindows(
            () => Volatile.Read(ref _openChatViewModels).Any(other => !ReferenceEquals(other, viewModel)),
            () => Volatile.Read(ref _chatQuestionOwners).Any(other => !ReferenceEquals(other, viewModel) &&
                (other.IsStorageManagementBusy || other.IsFileLibraryBusy)));
        viewModel.ConfigureSharedMaterialAccess(
            () => Volatile.Read(ref _chatQuestionOwners).Any(other => !ReferenceEquals(other, viewModel) && other.HasSharedChatMaterialUse),
            () => Volatile.Read(ref _chatQuestionOwners).Any(other => !ReferenceEquals(other, viewModel) && other.CurrentChatSessionId is not null));
        viewModel.ConfigureHistoryThreadNavigation(session => OpenHistoryThreadAsync(viewModel, session));
        if (!ReferenceEquals(viewModel, _primaryChatViewModel))
            viewModel.ConfigureWorkspaceNavigation(NavigateToPrimaryWorkspace);
    }

    private MainWindowViewModel NavigateToPrimaryWorkspace()
    {
        if (!Dispatcher.CheckAccess()) return Dispatcher.Invoke(NavigateToPrimaryWorkspace);
        var primary = _primaryChatViewModel ?? throw new InvalidOperationException("当前工作区已经关闭。");
        _chatNavigationVersion++;
        var returnTo = _chatThreads.FirstOrDefault(item => ReferenceEquals(item.ViewModel, _chatHostWindow?.DataContext) &&
            !ReferenceEquals(item.ViewModel, primary));
        var entry = _chatThreads.FirstOrDefault(item => ReferenceEquals(item.ViewModel, primary));
        if (entry is not null) ShowChatThread(entry);
        _workspaceReturnThread = returnTo;
        _workspacePageOpened = false;
        return primary;
    }

    private void ShowChatThread(ChatThreadEntry entry, bool animateNewChat = false)
    {
        if (_chatShutdownStarted || _chatHostWindow is not { } window || !_chatThreads.Contains(entry)) return;
        ClearWorkspaceReturn();
        var viewModel = entry.ViewModel;
        viewModel.IsHistoryVisible = false;
        viewModel.IsSettingsVisible = false;
        viewModel.IsMemoryManagementVisible = false;
        viewModel.IsInboxMode = false;
        if (animateNewChat) window.ShowNewChatThread(viewModel);
        else window.DataContext = viewModel;
        PublishRunningChatSessions();
    }

    /// <summary>
    /// After switching to <paramref name="shown"/>, closes the other opened threads that are idle: their view model
    /// is disposed and their authorized scope released, so a past conversation the user left no longer keeps a live
    /// scope for model and material requests. The workspace owner, an unsent draft (reused for "new chat"), and any
    /// thread with a running question, pending reads, attached files or unsaved history stay open. Reopening a
    /// released conversation reads it again from the saved history.
    /// </summary>
    private void ReleaseIdleChatThreads(ChatThreadEntry shown)
    {
        var released = false;
        foreach (var entry in _chatThreads.ToArray())
        {
            var viewModel = entry.ViewModel;
            if (ReferenceEquals(entry, shown) || entry.Scope is null || ReferenceEquals(viewModel, _primaryChatViewModel) ||
                ReferenceEquals(entry, _workspaceReturnThread) || entry.OpeningSessionId is not null || !entry.Preparation.IsCompleted ||
                !viewModel.HasStartedChat || viewModel.HasActiveQuestion || viewModel.IsAiBusy || viewModel.HasAttachments ||
                viewModel.IsStorageManagementBusy || viewModel.IsFileLibraryBusy || viewModel.HasSharedChatMaterialUse ||
                !viewModel.ChatHistorySaveTask.IsCompleted) continue;
            _chatThreads.Remove(entry);
            viewModel.PropertyChanged -= OnChatThreadStateChanged;
            viewModel.HistorySessions.CollectionChanged -= OnChatHistorySessionsChanged;
            viewModel.SharedMaterialContentChanged -= OnSharedChatMaterialContentChanged;
            released = true;
            _ = ReleaseChatThreadAsync(entry);
        }
        if (released) PublishChatWindowSnapshot();
    }

    private async Task ReleaseChatThreadAsync(ChatThreadEntry entry)
    {
        await DrainChatThreadAsync(entry);
        try { entry.ViewModel.Dispose(); }
        catch { DiagnosticEvents.Record(DiagnosticOperation.UiFailure, DiagnosticOutcome.Failed, DiagnosticFailure.Unexpected); }
        finally
        {
            try { if (entry.Scope is not null) _liveSession?.ReleaseChatScope(entry.Scope); }
            catch { DiagnosticEvents.Record(DiagnosticOperation.UiFailure, DiagnosticOutcome.Failed, DiagnosticFailure.Unexpected); }
        }
    }

    private Window? GetActiveChatDialogOwner() => Windows.Cast<Window>().FirstOrDefault(window => window.IsActive) ??
        (MainWindow is { IsVisible: true } current ? current : _chatHostWindow);

    private void RegisterChatWindow(MainWindow window, MainWindowViewModel viewModel)
    {
        ConfigurePrimaryChatOwner(viewModel);
        _chatHostWindow = window;
        _chatThreads.Add(new(viewModel, null));
        window.Closed += OnApplicationChatWindowClosed;
        viewModel.PropertyChanged += OnChatThreadStateChanged;
        viewModel.HistorySessions.CollectionChanged += OnChatHistorySessionsChanged;
        viewModel.SharedMaterialContentChanged += OnSharedChatMaterialContentChanged;
        PublishChatWindowSnapshot();
    }

    private bool OpenAdditionalChatWindow()
    {
        if (!Dispatcher.CheckAccess()) return Dispatcher.Invoke(OpenAdditionalChatWindow);
        if (_chatShutdownStarted || _chatHostWindow?.DataContext is not MainWindowViewModel current ||
            Volatile.Read(ref _chatQuestionOwners).Any(owner => owner.IsStorageManagementBusy)) return false;
        _chatNavigationVersion++;
        ClearWorkspaceReturn();
        // The current unsent draft is already the one new-thread destination.
        if (!current.HasStartedChat) return true;
        var draft = _chatThreads.FirstOrDefault(entry => entry.OpeningSessionId is null && !entry.ViewModel.HasStartedChat);
        if (draft is not null)
        {
            ShowChatThread(draft, animateNewChat: true);
            ReleaseIdleChatThreads(draft);
            return true;
        }
        try
        {
            draft = CreateChatThread();
            if (draft is null) return false;
            ShowChatThread(draft, animateNewChat: true);
            ReleaseIdleChatThreads(draft);
            return true;
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            current.ReportChatNavigationFailure(error, "暂时无法新建对话，请重试");
            return false;
        }
    }

    private ChatThreadEntry? CreateChatThread(string? openingSessionId = null)
    {
        if (_chatShutdownStarted || _chatWindowConfiguration is not { } configuration ||
            _primaryChatViewModel is not { } primary || _liveSession is not { } session ||
            _aiRuntime is null || _aiClient is null || _qwenClient is null || _qwenCredentials is null ||
            _harnessGateway is null || _harnessMaterials is null ||
            Volatile.Read(ref _chatQuestionOwners).Any(owner => owner.IsStorageManagementBusy)) return null;

        var scope = session.CreateChatScope();
        MainWindowViewModel? viewModel = null;
        ChatThreadEntry? entry = null;
        try
        {
            viewModel = CreateAdditionalChatViewModel(session, scope, primary, configuration);
            ConfigureSharedChatGuards(viewModel);
            entry = new(viewModel, scope) { OpeningSessionId = openingSessionId };
            _chatThreads.Add(entry);
            viewModel.PropertyChanged += OnChatThreadStateChanged;
            viewModel.HistorySessions.CollectionChanged += OnChatHistorySessionsChanged;
            viewModel.SharedMaterialContentChanged += OnSharedChatMaterialContentChanged;
            PublishChatWindowSnapshot();
            entry.Preparation = PrepareAdditionalChatAsync(entry);
            return entry;
        }
        catch
        {
            if (entry is not null)
            {
                _chatThreads.Remove(entry);
                viewModel!.PropertyChanged -= OnChatThreadStateChanged;
                viewModel.HistorySessions.CollectionChanged -= OnChatHistorySessionsChanged;
                viewModel.SharedMaterialContentChanged -= OnSharedChatMaterialContentChanged;
                PublishChatWindowSnapshot();
            }
            try { viewModel?.Dispose(); }
            finally { session.ReleaseChatScope(scope); }
            throw;
        }
    }

    private async Task OpenHistoryThreadAsync(MainWindowViewModel requester, ChatHistorySession session)
    {
        if (!Dispatcher.CheckAccess())
        {
            await Dispatcher.InvokeAsync(() => OpenHistoryThreadAsync(requester, session)).Task.Unwrap();
            return;
        }
        if (_chatShutdownStarted || _chatHostWindow is null ||
            Volatile.Read(ref _chatQuestionOwners).Any(owner => owner.IsStorageManagementBusy)) return;
        var version = ++_chatNavigationVersion;
        ClearWorkspaceReturn();
        var existing = _chatThreads.FirstOrDefault(entry => entry.OpeningSessionId is null &&
            string.Equals(entry.ViewModel.CurrentChatSessionId, session.SessionId, StringComparison.Ordinal));
        if (existing is not null)
        {
            ShowChatThread(existing);
            ReleaseIdleChatThreads(existing);
            return;
        }
        if (!_openingChatThreads.TryGetValue(session.SessionId, out var opening))
        {
            opening = LoadHistoryThreadAsync(session);
            _openingChatThreads.Add(session.SessionId, opening);
        }
        try
        {
            var entry = await opening;
            if (version == _chatNavigationVersion && entry is not null)
            {
                ShowChatThread(entry);
                ReleaseIdleChatThreads(entry);
            }
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            if (!_chatShutdownStarted) requester.ReportChatNavigationFailure(error, "暂时无法打开这段历史，请重试");
        }
        finally
        {
            if (_openingChatThreads.TryGetValue(session.SessionId, out var current) && ReferenceEquals(current, opening))
                _openingChatThreads.Remove(session.SessionId);
        }
    }

    private async Task<ChatThreadEntry?> LoadHistoryThreadAsync(ChatHistorySession session)
    {
        var entry = CreateChatThread(session.SessionId);
        if (entry is null) return null;
        try
        {
            // The initial list read and the selected-history read share a version guard.
            await entry.ViewModel.HistoryRefreshTask;
            if (_chatShutdownStarted) return null;
            await entry.ViewModel.OpenSavedChatAsync(session);
            if (_chatShutdownStarted) return null;
            if (!string.Equals(entry.ViewModel.CurrentChatSessionId, session.SessionId, StringComparison.Ordinal))
                throw new InvalidOperationException("这段历史未能读取；现有对话已保留。");
            entry.OpeningSessionId = null;
            return entry;
        }
        catch
        {
            if (!_chatShutdownStarted)
            {
                _chatThreads.Remove(entry);
                entry.ViewModel.PropertyChanged -= OnChatThreadStateChanged;
                entry.ViewModel.HistorySessions.CollectionChanged -= OnChatHistorySessionsChanged;
                entry.ViewModel.SharedMaterialContentChanged -= OnSharedChatMaterialContentChanged;
                try { entry.ViewModel.Dispose(); }
                finally { if (entry.Scope is not null) _liveSession?.ReleaseChatScope(entry.Scope); }
                PublishChatWindowSnapshot();
            }
            throw;
        }
    }

    private MainWindowViewModel CreateAdditionalChatViewModel(LiveDesktopSession session, ActiveQueryScopeManager scope,
        MainWindowViewModel primary, ChatWindowConfiguration configuration)
    {
        var now = TimeProvider.System.GetUtcNow();
        var timeRange = new TimeRangeViewModel(now.AddYears(-10), now.AddYears(1), now.AddDays(-7), now.AddMinutes(1),
            allowSampleFallback: false);
        timeRange.ApplyPreference(EffectiveLastTimeRange(configuration.Preferences));
        var planner = session.CreateChatFullReadPlanner(scope);
        // A facade owns its model allowlist. Sharing its underlying transport, gateway and
        // material host is safe; clearing one facade's catalog must not invalidate another chat.
        var codex = new HarnessLocalAiClient("codex", _aiClient!, _harnessGateway!, _harnessMaterials!,
            configuration.HarnessHost, configuration.HarnessToken, configuration.MaterialToken, session.IsChatScopeActive, () => true);
        var qwen = new HarnessLocalAiClient("qwen", _qwenClient!, _harnessGateway!, _harnessMaterials!,
            configuration.HarnessHost, configuration.HarnessToken, configuration.MaterialToken, session.IsChatScopeActive,
            IsQwenChatConfigured, readModels: GetQwenChatModelsAsync);
        Func<CancellationToken, Task> ensureRuntime = _aiRuntime!.EnsureRunningAsync;
        var viewModel = new MainWindowViewModel(session.QueryService,
            _chatCatalog.Select(group => new GroupOptionViewModel(group)), timeRange,
            liveSession: session, confirmAiScope: ConfirmAiScope, autoAuthorizeSelectedScope: primary.AutoAuthorizeSelectedScope,
            aiClient: codex, aiEvidenceBuilder: session.CreateChatEvidenceBuilder(scope),
            ensureAiRuntime: ensureRuntime, loginAiSubscription: LoginAiSubscriptionAsync,
            readArchiveSnapshot: session.ReadLocalArchiveSnapshot,
            fullReadAiService: new FullReadAiService(codex, planner, ensureRuntime), chatScopeManager: scope);
        try
        {
            viewModel.ConfigureChatWindows(OpenAdditionalChatWindow, isAdditionalChatWindow: true);
            viewModel.SetLearningReviewOwner(primary);
            viewModel.EnableAutomaticChatRouting();
            viewModel.PublicWebEnabled = EffectivePublicWebEnabled(configuration.Preferences);
            viewModel.ConfigureDirectCodexClient(configuration.DirectCodex, new FullReadAiService(configuration.DirectCodex,
                planner.ForProvider(FullReadPlanner.DefaultInputByteBudget, "OpenAI", stableMaterialPacking: true)));
            viewModel.ConfigureQwenProvider(qwen,
                new FullReadAiService(qwen, planner.ForProvider(QwenAiDefaults.InputByteBudget, "阿里云千问", stableMaterialPacking: true)),
                ConfigureQwenKeyAsync);
            viewModel.ConfigureDirectApiClient(_qwenClient!);
            viewModel.ConfigureCodexLogin(configuration.DirectCodex.RunInteractiveLoginAsync);
            viewModel.ConfigureCodexMaterialTools((generation, images, files, token) => CodexCliMaterialSession.OpenAsync(
                _harnessMaterials!, configuration.MaterialToken, generation, images, files, () => session.IsChatScopeActive(generation), token));
            viewModel.ConfigureQwenKeyState(IsQwenChatConfigured);
            ConfigureChatAiProvider(viewModel, configuration.Preferences);
            viewModel.ConfigureChatRoleModels(configuration.Preferences.ChatRoutingModel,
                configuration.Preferences.ChatAcademicImportModel, save: null);
            viewModel.ConfigureDisplayName(configuration.Preferences.DisplayName, _ => { });
            viewModel.ConfigureQuestionDefaults(configuration.Preferences.QuestionDefaults, save: null);
            viewModel.QuestionPlacement = primary.QuestionPlacement;
            viewModel.ConfigureWorkspaceMemory(configuration.MemoryDocument.Read);
            if (_academicWorkflow is { } workflow) viewModel.ConfigureChatAcademicContext(workflow);
            viewModel.ConfigureAiBudgetPreferences(primary.CaptureAiBudgetSettings().TokenLimit, save: null);
            viewModel.ConfigureAiReasoningPreferences(configuration.Reasoning.State, configuration.Reasoning.Save, configuration.Reasoning.LoadNotice);
            viewModel.CopyChatGroupingFrom(primary);
            viewModel.ConfigureMediaAssociationOwner(primary);
            viewModel.CopyChatConnectionStatusFrom(primary);
            viewModel.ConfigureAttachmentWorkspace(session.CreateChatAttachmentWorkspace(scope));
            viewModel.ConfigureFileLibrary(session.FileLibrary);
            viewModel.ConfigureHarnessImagePreparation(session.CreateChatImagePreparation(scope));
            viewModel.ConfigureHarnessImageMaterials(session.CreateHarnessImageMaterialsAsync);
            viewModel.ConfigureHarnessFileMaterials(session.CreateHarnessQuestionFileMaterialsAsync);
            viewModel.ConfigureChatHistory(session.ChatHistoryStore);
            viewModel.ConfigureCoverageTimeline(session);
            viewModel.ConfigureModelUsageLedger(_modelUsageLedger);
            return viewModel;
        }
        catch { viewModel.Dispose(); throw; }
    }

    private async Task PrepareAdditionalChatAsync(ChatThreadEntry entry)
    {
        try
        {
            await Task.WhenAll(entry.ViewModel.HistoryRefreshTask, entry.ViewModel.InitializeActiveAiProviderAsync());
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!_chatShutdownStarted && _chatThreads.Contains(entry))
                entry.ViewModel.ReportChatNavigationFailure(error, "对话的模型选项尚未全部加载，请重试");
        }
    }

    private void OnChatCatalogChanged(IReadOnlyList<DesktopGroup> catalog) => _chatCatalog = catalog.ToArray();

    private void BroadcastChatGrouping()
    {
        if (_primaryChatViewModel is not { } primary) return;
        foreach (var child in Volatile.Read(ref _openChatViewModels))
            if (!ReferenceEquals(child, primary)) child.CopyChatGroupingFrom(primary, preserveLocalChoices: true);
    }

    private void OnPrimaryChatPreferenceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_primaryChatViewModel is not { } primary) return;
        if (args.PropertyName == nameof(MainWindowViewModel.AutoAuthorizeSelectedScope))
            foreach (var child in Volatile.Read(ref _openChatViewModels))
                if (!ReferenceEquals(child, primary)) child.AutoAuthorizeSelectedScope = primary.AutoAuthorizeSelectedScope;
        if (args.PropertyName is nameof(MainWindowViewModel.AutoReceiveEnabled) or nameof(MainWindowViewModel.ReceptionHealth))
            foreach (var child in Volatile.Read(ref _openChatViewModels))
                if (!ReferenceEquals(child, primary)) child.CopyChatConnectionStatusFrom(primary);
        if (args.PropertyName is nameof(MainWindowViewModel.ChatRoutingModelSetting) or nameof(MainWindowViewModel.ChatAcademicImportModelSetting))
            foreach (var child in Volatile.Read(ref _openChatViewModels))
                if (!ReferenceEquals(child, primary)) child.CopyChatRoleModelsFrom(primary);
    }

    private void OnChatThreadStateChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MainWindowViewModel.IsStorageManagementBusy) or nameof(MainWindowViewModel.IsFileLibraryBusy) or
            nameof(MainWindowViewModel.IsAttachmentBusy) or nameof(MainWindowViewModel.HasAttachments) or
            nameof(MainWindowViewModel.IsAiBusy) or nameof(MainWindowViewModel.CurrentChatSessionId) or
            nameof(MainWindowViewModel.StatusMessage) or nameof(MainWindowViewModel.InboxStatus) or nameof(MainWindowViewModel.HistoryProgress))
        {
            NotifyChatWindowAvailability(invalidateCleanupPlan: false);
            if (!_chatMaterialAvailabilityQueued)
            {
                _chatMaterialAvailabilityQueued = true;
                Dispatcher.BeginInvoke((Action)(() =>
                {
                    _chatMaterialAvailabilityQueued = false;
                    if (_chatShutdownStarted) return;
                    NotifyChatWindowAvailability(invalidateCleanupPlan: false);
                    var reads = Volatile.Read(ref _chatQuestionOwners).SelectMany(owner => owner.CapturePendingChatMaterialReads()).Distinct().ToArray();
                    if (reads.Length != 0) _ = RefreshAfterChatMaterialReadsAsync(reads);
                }));
            }
        }
        if (args.PropertyName is nameof(MainWindowViewModel.IsAiBusy) or nameof(MainWindowViewModel.CurrentChatSessionId))
            PublishRunningChatSessions();
        ObserveWorkspaceReturn(sender, args.PropertyName);
        if (ReferenceEquals(sender, _chatHostWindow?.DataContext) && sender is MainWindowViewModel viewModel &&
            ((args.PropertyName == nameof(MainWindowViewModel.IsHistoryVisible) && !viewModel.IsHistoryVisible) ||
             (args.PropertyName == nameof(MainWindowViewModel.IsSettingsVisible) && viewModel.IsSettingsVisible) ||
             (args.PropertyName == nameof(MainWindowViewModel.IsMemoryManagementVisible) && viewModel.IsMemoryManagementVisible) ||
             (args.PropertyName == nameof(MainWindowViewModel.IsInboxMode) && viewModel.IsInboxMode)))
            _chatNavigationVersion++;
    }

    private void ClearWorkspaceReturn()
    {
        _workspaceReturnThread = null;
        _workspacePageOpened = false;
    }

    private void OnSharedChatMaterialContentChanged(object? sender, EventArgs args)
    {
        foreach (var owner in Volatile.Read(ref _chatQuestionOwners))
            if (!ReferenceEquals(owner, sender)) owner.InvalidateSharedMaterialCaches();
        NotifyChatWindowAvailability(invalidateCleanupPlan: false);
    }

    private async Task RefreshAfterChatMaterialReadsAsync(Task[] reads)
    {
        try { await Task.WhenAll(reads); }
        catch { /* Each read retains its own status and failure notice. */ }
        if (!_chatShutdownStarted) NotifyChatWindowAvailability(invalidateCleanupPlan: false);
    }

    private void ObserveWorkspaceReturn(object? sender, string? propertyName)
    {
        if (_workspaceReturnThread is not { } returnTo || _primaryChatViewModel is not { } primary ||
            !ReferenceEquals(sender, primary) || !ReferenceEquals(_chatHostWindow?.DataContext, primary)) return;
        if ((propertyName == nameof(MainWindowViewModel.IsHistoryVisible) && primary.IsHistoryVisible) ||
            (propertyName == nameof(MainWindowViewModel.IsInboxMode) && primary.IsInboxMode))
        {
            ClearWorkspaceReturn();
            return;
        }
        if (propertyName is not (nameof(MainWindowViewModel.IsSettingsVisible) or nameof(MainWindowViewModel.IsMemoryManagementVisible))) return;
        if (primary.IsSettingsVisible || primary.IsMemoryManagementVisible)
        {
            _workspacePageOpened = true;
            return;
        }
        if (!_workspacePageOpened) return;
        // Global-page switches set several visibility flags synchronously. Wait until
        // that command settles so opening another page does not count as returning to chat.
        Dispatcher.BeginInvoke((Action)(() =>
        {
            if (_chatShutdownStarted || !ReferenceEquals(_workspaceReturnThread, returnTo) ||
                !ReferenceEquals(_chatHostWindow?.DataContext, primary) || primary.IsSettingsVisible ||
                primary.IsMemoryManagementVisible || primary.IsHistoryVisible || primary.IsInboxMode) return;
            _chatNavigationVersion++;
            ShowChatThread(returnTo);
        }));
    }

    private void PublishChatWindowSnapshot()
    {
        var open = _chatThreads.Select(entry => entry.ViewModel).ToArray();
        Volatile.Write(ref _openChatViewModels, open);
        Volatile.Write(ref _chatQuestionOwners, _primaryChatViewModel is { } primary && !open.Contains(primary)
            ? [primary, .. open] : open);
        NotifyChatWindowAvailability();
        PublishRunningChatSessions();
    }

    private void PublishRunningChatSessions()
    {
        var owners = Volatile.Read(ref _chatQuestionOwners);
        var running = owners.Where(owner => owner.HasActiveQuestion && owner.CurrentChatSessionId is not null)
            .Select(owner => owner.CurrentChatSessionId!).ToHashSet(StringComparer.Ordinal);
        var wasPublishing = _publishingChatHistory;
        _publishingChatHistory = true;
        try { foreach (var owner in owners) owner.SetRunningChatSessions(running); }
        finally { _publishingChatHistory = wasPublishing; }
    }

    private void OnChatHistorySessionsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (_chatShutdownStarted || _publishingChatHistory || args.NewItems is null) return;
        var owners = Volatile.Read(ref _chatQuestionOwners);
        var source = owners.FirstOrDefault(owner => ReferenceEquals(owner.HistorySessions, sender));
        if (source?.CurrentChatSessionId is not { } currentId) return;
        var updated = args.NewItems.OfType<ChatHistorySession>().FirstOrDefault(item => item.SessionId == currentId);
        if (updated is null) return;
        _publishingChatHistory = true;
        try
        {
            foreach (var owner in owners)
            {
                if (ReferenceEquals(owner, source)) continue;
                owner.MergeSharedHistorySession(updated);
            }
            // Apply row status after the source ObservableCollection finishes notifying.
            Dispatcher.BeginInvoke((Action)(() => { if (!_chatShutdownStarted) PublishRunningChatSessions(); }));
        }
        finally { _publishingChatHistory = false; }
    }

    private void NotifyChatWindowAvailability(bool invalidateCleanupPlan = true)
    {
        foreach (var owner in Volatile.Read(ref _chatQuestionOwners)) owner.NotifyOtherChatWindowsChanged(invalidateCleanupPlan);
    }

    private async Task WaitForAllChatQuestionsAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var active = Volatile.Read(ref _chatQuestionOwners).Where(owner => owner.HasActiveQuestion).ToArray();
            if (active.Length == 0) return;
            await Task.WhenAll(active.Select(owner => owner.WaitForActiveQuestionAsync(token))).ConfigureAwait(false);
            // Another thread may have started a question while the first group was finishing.
        }
    }

    private void OnApplicationChatWindowClosed(object? sender, EventArgs args)
    {
        if (sender is not MainWindow window || !ReferenceEquals(window, _chatHostWindow) || _chatShutdownStarted) return;
        FlushWorkspacePreferencesOnClose(window.DataContext as MainWindowViewModel);
        _chatShutdownStarted = true;
        _chatNavigationVersion++;
        window.Closed -= OnApplicationChatWindowClosed;
        _chatHostWindow = null;
        ClearWorkspaceReturn();
        _ = FinishLastChatWindowAsync();
    }

    private static async Task DrainChatThreadAsync(ChatThreadEntry entry)
    {
        try
        {
            await entry.ViewModel.DrainChatHistoryAsync();
            await entry.ViewModel.WaitForActiveQuestionAsync(CancellationToken.None);
            await entry.ViewModel.ChatHistorySaveTask;
            await entry.ViewModel.DiagnosticsPreferenceTask;
            await entry.ViewModel.PendingLearningIntervalSave;
        }
        catch
        {
            DiagnosticEvents.Record(DiagnosticOperation.UiFailure, DiagnosticOutcome.Failed, DiagnosticFailure.Unexpected);
        }
    }

    private async Task FinishLastChatWindowAsync()
    {
        _startupServicesCancellation?.Cancel();
        var entries = _chatThreads.ToArray();
        try
        {
            await Task.WhenAll(entries.Select(DrainChatThreadAsync));
        }
        catch { DiagnosticEvents.Record(DiagnosticOperation.UiFailure, DiagnosticOutcome.Failed, DiagnosticFailure.Unexpected); }
        finally
        {
            // All durable history is drained before any shared owner is disposed.
            foreach (var entry in entries.OrderBy(entry => ReferenceEquals(entry.ViewModel, _primaryChatViewModel)))
            {
                entry.ViewModel.PropertyChanged -= OnChatThreadStateChanged;
                entry.ViewModel.HistorySessions.CollectionChanged -= OnChatHistorySessionsChanged;
                entry.ViewModel.SharedMaterialContentChanged -= OnSharedChatMaterialContentChanged;
                try { entry.ViewModel.Dispose(); }
                catch { DiagnosticEvents.Record(DiagnosticOperation.UiFailure, DiagnosticOutcome.Failed, DiagnosticFailure.Unexpected); }
                finally
                {
                    try { if (entry.Scope is not null) _liveSession?.ReleaseChatScope(entry.Scope); }
                    catch { DiagnosticEvents.Record(DiagnosticOperation.UiFailure, DiagnosticOutcome.Failed, DiagnosticFailure.Unexpected); }
                }
            }
            try { await Task.WhenAll(entries.Select(entry => entry.Preparation)); }
            catch { /* Preparation is cancelled by each VM lifetime. */ }
            try { await Task.WhenAll(_openingChatThreads.Values.ToArray()); }
            catch { /* History navigation cannot switch a closed host. */ }
            try { await WaitForWorkspacePreferenceSavesAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { /* Best-effort preference flush must never block shutdown. */ }
            try { await DisposeSessionsAsync(); }
            finally { Shutdown(); }
        }
    }

    private void ClearChatWindowComposition()
    {
        if (_liveSession is { } session) session.CatalogChanged -= OnChatCatalogChanged;
        if (_primaryChatViewModel is { } primary)
        {
            primary.AcademicGroupsChanged -= BroadcastChatGrouping;
            primary.AutomaticAttachmentScopesChanged -= BroadcastChatGrouping;
            primary.PropertyChanged -= OnPrimaryChatPreferenceChanged;
            primary.PropertyChanged -= OnChatThreadStateChanged;
            primary.HistorySessions.CollectionChanged -= OnChatHistorySessionsChanged;
            primary.SharedMaterialContentChanged -= OnSharedChatMaterialContentChanged;
        }
        foreach (var entry in _chatThreads)
        {
            entry.ViewModel.PropertyChanged -= OnChatThreadStateChanged;
            entry.ViewModel.HistorySessions.CollectionChanged -= OnChatHistorySessionsChanged;
            entry.ViewModel.SharedMaterialContentChanged -= OnSharedChatMaterialContentChanged;
        }
        _chatThreads.Clear();
        _openingChatThreads.Clear();
        _chatHostWindow = null;
        ClearWorkspaceReturn();
        _primaryChatViewModel = null;
        _chatWindowConfiguration = null;
        _chatCatalog = [];
        Volatile.Write(ref _openChatViewModels, []);
        Volatile.Write(ref _chatQuestionOwners, []);
    }
}
