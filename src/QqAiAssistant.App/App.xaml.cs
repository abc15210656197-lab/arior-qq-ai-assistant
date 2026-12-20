using System.Security.Cryptography;
using System.Windows;
using System.Windows.Threading;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.SecurityPolicy;

namespace QqAiAssistant.App;

public partial class App : Application
{
    private LiveDesktopSession? _liveSession;
    private VerifiedRuntimeLayout? _startupRuntime;
    private ClientPreferences? _clientPreferences;
    private ConversationGroupingPreferences? _conversationGroupingPreferences;
    private IQqLoginSession? _loginSession;
    private CliProxyRuntime? _aiRuntime;
    private LocalAiClient? _aiClient;
    private QwenAiClient? _qwenClient;
    private QwenProtectedCredentialStore? _qwenCredentials;
    private QwenProtectedCredentialStore? _qwenTokenPlanCredentials;
    private HarnessProviderGateway? _harnessGateway;
    private HarnessMaterialMcpServer? _harnessMaterials;
    private LocalDiagnosticLog? _diagnostics;
    private LocalTokenAuditLog? _tokenAudit;
    private LocalModelUsageLedger? _modelUsageLedger;
    private ModelActivityHub? _modelActivityHub;
    private UiStallMonitor? _uiStallMonitor;
    private readonly SemaphoreSlim _qqLoginOperation = new(1, 1);
    private CancellationTokenSource? _silentLogin;
    private CancellationTokenSource? _startupServicesCancellation;
    private Task _startupServices = Task.CompletedTask;
    private Task _defaultAiStartup = Task.CompletedTask;
    private Mutex? _runtimeLease;
    private bool _ownsRuntimeLease;

    protected override async void OnStartup(StartupEventArgs e)
    {
        ScrollEdgeFade.Register();
        base.OnStartup(e);
        if (e.Args is [AcademicReplayArgument, ..])
        {
            await OpenAcademicReplayAsync(e.Args);
            return;
        }
        try
        {
            _runtimeLease = new Mutex(false, ManagedChildAclInspector.RuntimeMutexName);
            try { _ownsRuntimeLease = _runtimeLease.WaitOne(0); }
            catch (AbandonedMutexException) { _ownsRuntimeLease = true; }
        }
        catch (Exception)
        {
            MessageBox.Show("无法取得应用启动保护，请稍后重试。现有资料未被修改。",
                "Arior", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        if (!_ownsRuntimeLease)
        {
            MessageBox.Show("助手已经打开，或正在进行本地维护。请使用已打开的窗口，稍后再试。",
                "Arior", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        DispatcherUnhandledException += OnDispatcherUnhandledException;
#if DEBUG
        // Isolated visual smoke test: no archive, account, AI client or background
        // reception is initialized. This entry point is absent from Release builds.
        if (e.Args.Length == 0 || (e.Args.Length == 1 && e.Args[0] == "--startup-preview"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var preview = new StartupWindow();
            MainWindow = preview;
            preview.Closed += (_, _) => Shutdown();
            preview.Show();
            preview.StartAnimation();
            var previewTimer = new DispatcherTimer(DispatcherPriority.Background)
            { Interval = TimeSpan.FromSeconds(60) };
            previewTimer.Tick += (_, _) =>
            {
                previewTimer.Stop();
                if (preview.IsVisible) preview.Close();
            };
            previewTimer.Start();
            return;
        }
#endif
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        using var startupCancellation = new CancellationTokenSource();
        var loading = new StartupWindow();
        MainWindowViewModel? preparedViewModel = null;
        Task<MainWindowViewModel>? localPreparation = null;
        var startupCompleted = false;
        void ReportStartupStage(string stage)
        {
            loading.SetStage(stage);
        }
        loading.Closed += (_, _) => { if (!startupCompleted) startupCancellation.Cancel(); };
        async Task DrainUnshownViewModelAsync()
        {
            if (startupCompleted) return;
            if (preparedViewModel is null && localPreparation is not null)
            {
                try { preparedViewModel = await localPreparation; }
                catch { /* Observe cancelled/failed local initialization before disposing its sessions. */ }
            }
            if (preparedViewModel is null) return;
            try { await preparedViewModel.DrainChatHistoryAsync(); }
            finally { preparedViewModel.Dispose(); preparedViewModel = null; }
        }

        try
        {
            MainWindow = loading;
            loading.Show();
            loading.StartAnimation();
            var workspaceLandmark = Task.Run(Presentation.WorkspaceLandmarkFrames.LoadRandom, startupCancellation.Token);
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
            localPreparation = PrepareLocalStartupAsync(e.Args, loading,
                startupCancellation.Token, ReportStartupStage);
            var viewModel = preparedViewModel = await localPreparation;
            startupCancellation.Token.ThrowIfCancellationRequested();
            var window = new MainWindow { DataContext = viewModel };
            if (_academicWorkflow is not null) window.ConfigureAcademicDrawer(_academicWorkflow, _clientPreferences);
            _modelActivityHub ??= new ModelActivityHub();
            ModelActivityHub.Current = _modelActivityHub;
            window.ConfigureModelMonitor(_modelActivityHub);
            window.PrepareWorkspaceLandmark(workspaceLandmark);
            window.HoldWorkspaceEntrance();
            if (loading.WindowState == WindowState.Normal)
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = loading.Left;
                window.Top = loading.Top;
                if (SystemParameters.ClientAreaAnimation && loading.Content is FrameworkElement openingSurface)
                {
                    try { window.PrepareWorkspaceEntranceCover(openingSurface); }
                    catch (InvalidOperationException) { /* A startup scene rebuilding its layout can omit the frozen cover. */ }
                }
            }
            window.ShowActivated = false;
            MainWindow = window;
            startupCompleted = true;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            RegisterChatWindow(window, viewModel);
            // A newly shown WPF HWND can precede its first composed frame. Keep
            // the startup cover above it through layout/render warmup.
            loading.Topmost = true;
            window.Show();
            await window.FirstWorkspaceFrame.WaitAsync(startupCancellation.Token);
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
            WindowMaterial.FlushCompositor();
            preparedViewModel = null; // Ownership passes to the single host's chat-thread lifetime.
            window.ShowActivated = true;
            window.Activate();
            loading.Close();
            window.ReleaseWorkspaceEntrance();
            // Closed numeric evidence of UI-thread stalls once the workspace is interactive (never in the preview).
            _uiStallMonitor ??= UiStallMonitor.Start(Dispatcher, ReadUiStallContext);
            StartBackgroundStartupServices(viewModel, startupCancellation.Token);
            _academicWorkflow?.StartBackgroundWorkers();
            if (loading.AnimationFailure is not null)
                viewModel.AddApplicationNotice(loading.AnimationFailure);
            QueueRequestedMemoryInitialization(window, viewModel);
        }
        catch (OperationCanceledException)
        {
            startupCancellation.Cancel();
            loading.StopAnimation();
            await DrainUnshownViewModelAsync();
            await DisposeSessionsAsync();
            Shutdown();
        }
        catch (Exception) when (startupCancellation.IsCancellationRequested)
        {
            loading.StopAnimation();
            await DrainUnshownViewModelAsync();
            await DisposeSessionsAsync();
            Shutdown();
        }
        catch (Exception exception)
        {
            startupCancellation.Cancel();
            loading.StopAnimation();
            await DrainUnshownViewModelAsync();
            await DisposeSessionsAsync();
            DiagnosticEvents.Record(DiagnosticOperation.Startup, DiagnosticOutcome.Failed,
                exception is StoragePreflightException ? DiagnosticFailure.StorageDenied : DiagnosticFailure.Unexpected);
            if (loading.IsVisible)
                await loading.PromptAsync(new StartupPromptOptions(
                    "启动准备未能完成。已保存归档与授权保留；没有自动发送 QQ 或 AI 问题。请关闭后重试。",
                    CanRetry: false, CanOffline: false), CancellationToken.None);
            Shutdown(exitCode: 1);
        }
        finally
        {
            startupCompleted = true;
            if (loading.IsVisible) loading.Close();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        StopUiStallMonitor();
        try
        {
            // WPF's Exit hook is synchronous. Normal closes already await both writers.
            if (!_chatShutdownStarted) FlushWorkspacePreferencesOnClose(MainWindow?.DataContext as MainWindowViewModel);
            DrainPreferenceWritesAsync().GetAwaiter().GetResult();
        }
        finally
        {
            if (_ownsRuntimeLease) { _runtimeLease?.ReleaseMutex(); _ownsRuntimeLease = false; }
            _runtimeLease?.Dispose();
            _runtimeLease = null;
            base.OnExit(e);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (e.Exception is OutOfMemoryException or StackOverflowException or AccessViolationException ||
            MainWindow?.DataContext is not MainWindowViewModel viewModel)
            return;

        viewModel.ReportUnexpectedUiFailure(e.Exception);
        DiagnosticEvents.Record(DiagnosticOperation.UiFailure, DiagnosticOutcome.Failed, DiagnosticFailure.Unexpected);
        e.Handled = true;
    }

    /// <summary>
    /// Context bits of <see cref="UiStallMonitor"/>, read on the UI thread at each dispatcher operation start:
    /// settings visible on the primary window (1), history backfill starting or reading (4), an AI question running (8).
    /// </summary>
    private int ReadUiStallContext()
    {
        var bits = 0;
        if (_chatHostWindow?.DataContext is MainWindowViewModel { IsSettingsVisible: true }) bits |= UiStallMonitor.SettingsVisible;
        if (_primaryChatViewModel?.HistoryProgress is { Phase: DesktopHistoryPhase.Starting or DesktopHistoryPhase.Reading })
            bits |= UiStallMonitor.HistoryBackfill;
        foreach (var owner in Volatile.Read(ref _chatQuestionOwners))
        {
            if (!owner.HasActiveQuestion) continue;
            bits |= UiStallMonitor.AiQuestion;
            break;
        }
        return bits;
    }

    private void StopUiStallMonitor()
    {
        _uiStallMonitor?.Stop();
        _uiStallMonitor = null;
    }

    private Task DisposeSessionsAsync() => _sessionDisposalTask ??= DisposeSessionsCoreAsync();

    private Task DrainPreferenceWritesAsync() => Task.WhenAll(
        _clientPreferences?.DrainSavesAsync() ?? Task.CompletedTask,
        _conversationGroupingPreferences?.DrainSavesAsync() ?? Task.CompletedTask);

    private async Task DisposeSessionsCoreAsync()
    {
        StopUiStallMonitor();
        _chatWindowConfiguration = null;
        var cleanupFailed = false;
        try { await DisposeMemoryControlAsync(); }
        catch { cleanupFailed = true; }
        _memoryInitializationCancellation?.Cancel();
        var startupServicesCancellation = _startupServicesCancellation;
        startupServicesCancellation?.Cancel();
        _silentLogin?.Cancel();
        try { await _startupServices; }
        catch (OperationCanceledException) when (startupServicesCancellation?.IsCancellationRequested == true) { }
        catch { cleanupFailed = true; }
        finally
        {
            startupServicesCancellation?.Dispose();
            _startupServicesCancellation = null;
        }
        try { await _defaultAiStartup; }
        catch { cleanupFailed = true; }
        try { if (_academicWorkflow is not null) await _academicWorkflow.DisposeAsync(); }
        catch { cleanupFailed = true; }
        finally { _academicWorkflow = null; }
        try { await _memoryInitializationTask; }
        catch { cleanupFailed = true; }
        _memoryInitializationCancellation?.Dispose();
        _memoryInitializationCancellation = null;
        try { if (_liveSession is not null) await _liveSession.DisposeAsync(); }
        catch (Exception) { cleanupFailed = true; }
        finally
        {
            try { if (_loginSession is not null) await _loginSession.DisposeAsync(); }
            catch (Exception) { cleanupFailed = true; }
            finally
            {
                try { if (_harnessMaterials is not null) await _harnessMaterials.DisposeAsync(); }
                catch (Exception) { cleanupFailed = true; }
                try { if (_harnessGateway is not null) await _harnessGateway.DisposeAsync(); }
                catch (Exception) { cleanupFailed = true; }
                try { _qwenClient?.Dispose(); }
                catch (Exception) { cleanupFailed = true; }
                try { _aiClient?.Dispose(); }
                catch (Exception) { cleanupFailed = true; }
                try { if (_aiRuntime is not null) await _aiRuntime.DisposeAsync(); }
                catch (Exception) { cleanupFailed = true; }
                try { await CodexCliAppServerPool.Shared.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (Exception) { cleanupFailed = true; }
            }
        }
        if (cleanupFailed)
            MessageBox.Show("本次助手会话清理未能全部确认，请手动检查 QQ 与本机 AI 代理。助手没有按名称结束或接管其他进程。",
                "会话关闭提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        TokenAuditEvents.Current = null;
        TokenAuditEvents.Ledger = null;
        ModelActivityHub.Current = null;
        _modelActivityHub = null;
        try { if (_tokenAudit is not null) await _tokenAudit.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); }
        catch { /* Optional token audit never delays QQ/AI session cleanup. */ }
        try { if (_modelUsageLedger is not null) await _modelUsageLedger.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); }
        catch { /* Persistent usage ledger never delays QQ/AI session cleanup. */ }
        DiagnosticEvents.Current = null;
        try { if (_diagnostics is not null) await _diagnostics.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); }
        catch { /* Optional diagnostics never delays QQ/AI session cleanup. */ }
        ClearChatWindowComposition();
        await DrainPreferenceWritesAsync();
    }

    private async Task<MainWindowViewModel> CreateViewModelAsync(string[] arguments,
        CancellationToken cancellationToken, Action<string>? reportStage = null)
    {
        _sessionDisposalTask = null;
        var launch = MemoryInitializationStartupArguments.Parse(arguments);
        _initializeMemoryRequested = launch.InitializeMemory;
        _retryFailedMemoryWeekRequested = launch.RetryFailedRecentWeek;
#if DEBUG
        var demo = arguments.Length == 0 || launch.Demo;
#else
        if (launch.Demo) throw new InvalidOperationException("Demonstration data is unavailable in Release.");
        var demo = false;
#endif
        if (demo)
        {
            // Debug demonstration stays read-only and never opens the real archive.
            await Task.Run(() => WindowsStorageProbe.ValidateReadOnlyManagedPath(
                AppContext.BaseDirectory), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var session = await SanitizedDemoSession.LoadAsync();
            cancellationToken.ThrowIfCancellationRequested();
            return new MainWindowViewModel(session.QueryService,
                session.Groups.Select(group => new GroupOptionViewModel(group.GroupId, group.DisplayName)),
                new TimeRangeViewModel(session.AvailableStartUtcInclusive, session.AvailableEndUtcExclusive));
        }
        // Reading the local archive does not require QQ. Authentication and
        // the existing path-acceptance gate apply only to explicit connection.
        // One complete preflight on a worker thread, not two full-tree scans
        // before the first visible window. All later archive writes retain the
        // live capacity/volume/ACL gate attached to this capability.
        reportStage?.Invoke("正在核验 D 盘存放与权限");
        var runtime = await Task.Run(() => WindowsStorageProbe.RunForManagedApplication(
            AppContext.BaseDirectory, cancellationToken, limitedEntry: _limitedStorageEntry), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        _startupRuntime = runtime;
        reportStage?.Invoke("正在打开加密归档与会话目录");
        _diagnostics = await Task.Run(() => new LocalDiagnosticLog(runtime), cancellationToken);
        DiagnosticEvents.Current = _diagnostics;
        _modelActivityHub = new ModelActivityHub();
        ModelActivityHub.Current = _modelActivityHub;
        _tokenAudit = await Task.Run(() => new LocalTokenAuditLog(runtime, () => _diagnostics?.Enabled ?? false), cancellationToken);
        TokenAuditEvents.Current = _tokenAudit;
        DiagnosticEvents.Record(DiagnosticOperation.Startup, DiagnosticOutcome.Started);
        try
        {
            _liveSession = await LiveDesktopSession.CreateAsync(runtime, action =>
            {
                if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(action);
            }, cancellationToken);
        }
        catch (CryptographicException) when (ArchiveKeyRecovery.HasExistingDatabase(runtime))
        {
            var loadingOwner = Current?.Windows.OfType<StartupWindow>().FirstOrDefault(window => window.IsVisible);
            if (loadingOwner is not null) loadingOwner.Topmost = false;
            var recovered = ArchiveKeyPassphraseWindow.ShowStartupRecoveryDialog(loadingOwner, runtime);
            if (!recovered) throw;
            _liveSession = await LiveDesktopSession.CreateAsync(runtime, action =>
            {
                if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(action);
            }, cancellationToken);
        }
        // Open the optional usage ledger after archive startup/recovery so restored keys take effect immediately.
        try
        {
            _modelUsageLedger = await Task.Run(() => LocalModelUsageLedger.Open(runtime), cancellationToken);
            TokenAuditEvents.Ledger = _modelUsageLedger;
            var ledger = _modelUsageLedger;
            _ = Task.Run(() => ledger.ImportLegacyAuditLogs());
        }
        catch
        {
            /* Persistent model usage ledger is best-effort and must never block startup. */
        }
        cancellationToken.ThrowIfCancellationRequested();
        reportStage?.Invoke("正在载入本机设置");
        var aiDefaults = await Task.Run(AiScopeDefaultPolicy.Load, cancellationToken);
        var clientPreferences = _clientPreferences = await Task.Run(ClientPreferences.Load, cancellationToken);
        _liveSession.SetQqRequestIntensity(clientPreferences.QqRequestIntensity);
        _liveSession.ConfigureAttachmentAiReading(clientPreferences);
        var now = TimeProvider.System.GetUtcNow();
        var timeRange = new TimeRangeViewModel(now.AddYears(-10), now.AddYears(1), now.AddDays(-7), now.AddMinutes(1),
            allowSampleFallback: false);
        timeRange.ApplyPreference(clientPreferences.LastTimeRange);
        var memoryDocument = new AriorMemoryDocument();
        try { await Task.Run(() => memoryDocument.EnsureCreated(AriorMemoryDocument.DefaultTemplate), cancellationToken); }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
        { /* The memory editor reports inaccessible documents without blocking startup. */ }
        var budgetPreferences = await Task.Run(AiQuestionBudgetPreferences.Load, cancellationToken);
        var reasoningPreferences = await Task.Run(AiReasoningPreferences.Load, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        _aiRuntime = new CliProxyRuntime();
        _aiClient = new LocalAiClient(LocalProxyCredentialStore.ReadClientKey);
        _qwenCredentials = new QwenProtectedCredentialStore(runtime);
        _qwenTokenPlanCredentials = new QwenProtectedCredentialStore(runtime, tokenPlan: true);
        _qwenClient = new QwenAiClient(_qwenCredentials.ReadApiKey);
        LoadApiConnection();
        bool ScopeIsActive(Guid generation)
        {
            return _liveSession.IsChatScopeActive(generation);
        }
        var dummy = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var materialToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        _harnessGateway = new HarnessProviderGateway(ScopeIsActive, _qwenCredentials.ReadApiKey,
            LocalProxyCredentialStore.ReadClientKey, dummy, readQwenTokenPlanKey: () => QwenAiDefaults.IsTokenPlanPreviewActive
                ? _qwenTokenPlanCredentials?.ReadApiKey() : null);
        _harnessMaterials = new HarnessMaterialMcpServer(ScopeIsActive, materialToken);
        var harnessHost = new HarnessRuntimeHost(runtime, HarnessEngineArtifact.ExecutablePath, HarnessEngineArtifact.Sha256);
        var ai = CreateChatAiServices(_liveSession.FullReadPlanner, ScopeIsActive, harnessHost, dummy, materialToken);
        var viewModel = new MainWindowViewModel(_liveSession.QueryService,
            _liveSession.InitialGroups.Select(group => new GroupOptionViewModel(group)),
            timeRange, liveSession: _liveSession, confirmAiScope: ConfirmAiScope,
            autoAuthorizeSelectedScope: aiDefaults.Enabled,
            persistAutoAuthorizeSelectedScope: aiDefaults.SaveEnabled,
            ensureQqLogin: EnsureQqLoginAsync,
            aiClient: ai.Codex, aiEvidenceBuilder: _liveSession.AiEvidenceBuilder,
            ensureAiRuntime: ai.EnsureRuntime,
            loginAiSubscription: LoginAiSubscriptionAsync,
            readArchiveSnapshot: _liveSession.ReadLocalArchiveSnapshot,
            fullReadAiService: ai.FullRead);
        ConfigurePrimaryChatOwner(viewModel);
        viewModel.EnableAutomaticChatRouting();
        viewModel.PublicWebEnabled = clientPreferences.PublicWebEnabled;
        var directCodex = new CodexCliAiClient();
        ai.ConfigureAlternateProviders(viewModel, directCodex);
        ConfigureChatAiProvider(viewModel, clientPreferences);
        viewModel.ConfigureChatRoleModelPersistence(clientPreferences.ChatRoutingModel, clientPreferences.ChatAcademicImportModel,
            clientPreferences.SaveChatRoleModelsAsync);
        viewModel.ConfigureReceptionPreferencePersistence(clientPreferences.AutoReceiveEnabled, clientPreferences.SaveAutoReceiveAsync);
        viewModel.ConfigureQqRequestIntensityPersistence(clientPreferences.QqRequestIntensity, clientPreferences.SaveQqRequestIntensityAsync,
            _liveSession.SetQqRequestIntensity);
        viewModel.ConfigureDisplayNamePersistence(clientPreferences.DisplayName, clientPreferences.SaveDisplayNameAsync);
        viewModel.QuestionPlacement = new(clientPreferences.QuestionAfterMaterials, clientPreferences.SaveQuestionAfterMaterialsAsync,
            () => clientPreferences.QuestionAfterMaterials);
        viewModel.AttachmentAiReading = new(clientPreferences);
        viewModel.ConfigureWorkspaceMemory(memoryDocument.Read);
        var academicCodex = new BackgroundLocalAiClient(directCodex, WaitForAllChatQuestionsAsync);
        var academicQwen = new BackgroundLocalAiClient(_qwenClient, WaitForAllChatQuestionsAsync);
        _academicWorkflow = new(_liveSession, academicCodex, ShowAcademicEvidenceAsync, () => clientPreferences.DisplayName, memoryDocument.Read,
            () => AcademicGroupBackgroundModelSelection.Capture(false,
                viewModel.IsQwenProvider ? LocalAiDefaults.PreferredModelId : viewModel.SelectedAiModel,
                viewModel.IsQwenProvider ? null : viewModel.SelectedAiReasoningOption?.Value, academicCodex, academicQwen),
            groupMemoryParallelism: () => clientPreferences.GroupMemoryParallelism,
            // With the API connection, background work uses the model last chosen for it, at the service default.
            captureProviderOverride: () => AcademicGroupBackgroundModelSelection.Capture(true,
                ApiConnection.Current?.Model, effort: null, academicCodex, academicQwen),
            deferBackgroundWorkers: true)
        {
            ReadServiceIdentity = (qwen, token) => qwen ? Task.FromResult(_qwenCredentials?.ReadConnectionRevision(ApiConnection.Current?.BaseUri))
                : directCodex.ReadAccountStampAsync(token)
        };
        _academicWorkflow.SelectProviderRecipient(clientPreferences.GlobalAiProvider == MainWindowViewModel.QwenProvider,
            authorizeExistingScope: clientPreferences.GlobalAiProvider == MainWindowViewModel.QwenProvider);
        viewModel.ConfigureMemoryDocument(memoryDocument, _academicWorkflow.NotifyWorkspaceMemoryChanged);
        StartMemoryControl(_academicWorkflow);
        viewModel.ConfigureAcademicFeedback(_academicWorkflow);
        void UpdateAcademicGroups()
        {
            var account = _liveSession.ConversationGroupingAccountKey;
            _academicWorkflow?.SetContext(account, viewModel.GetAcademicGroups(), viewModel.GetCommunityAcademicGroups(),
                viewModel.GetBackgroundGroups(), viewModel.GetReadingCandidates(), viewModel.GetIgnoredAcademicGroups());
            if (account is not null && _academicWorkflow is { } workflow && _timetableInboxAttempts.TryAdd(account, 0))
                _ = ImportStagedAcademicDataAsync(workflow, account, viewModel, memoryDocument);
        }
        viewModel.AcademicGroupsChanged += UpdateAcademicGroups;
        // Category, visibility, catalog and option changes all decide which conversations save QQ media in the background.
        void UpdateAutomaticAttachmentScopes() => _liveSession.SetAutomaticAttachmentPolicy(
            viewModel.GetAutomaticAttachmentScopes(), viewModel.GetProtectedAttachmentScopes());
        viewModel.AcademicGroupsChanged += UpdateAutomaticAttachmentScopes;
        viewModel.AutomaticAttachmentScopesChanged += UpdateAutomaticAttachmentScopes;
        UpdateAutomaticAttachmentScopes();
        var groupingPreferences = _conversationGroupingPreferences = new ConversationGroupingPreferences();
        string? groupingAccount = null;
        void ConfigureGroupingAccount()
        {
            if (_liveSession.ConversationGroupingAccountKey is not { } account || account == groupingAccount) return;
            groupingAccount = account;
            viewModel.ConfigureConversationGrouping(account, groupingPreferences);
        }
        ConfigureGroupingAccount();
        UpdateAcademicGroups();
        _liveSession.CatalogChanged += _ => ConfigureGroupingAccount();
        viewModel.ConfigureAiBudgetPreferences(budgetPreferences.TokenLimit, budgetPreferences.SaveTokenLimit, budgetPreferences.LoadNotice);
        viewModel.ConfigureAiReasoningPreferences(reasoningPreferences.State, reasoningPreferences.Save, reasoningPreferences.LoadNotice);
        viewModel.ConfigureDiagnostics(_diagnostics);
        viewModel.ConfigureModelUsageLedger(_modelUsageLedger);
        viewModel.ConfigureAttachmentWorkspace(_liveSession.AttachmentWorkspace);
        viewModel.ConfigureFileLibrary(_liveSession.FileLibrary);
        viewModel.ConfigureStorageManagement(_liveSession.StorageManagement);
        viewModel.ConfigureHarnessImagePreparation(((QqAiAssistant.App.Services.Attachments.FileLibraryService)_liveSession.FileLibrary).PrepareImageAssetsAsync);
        viewModel.ConfigureSelectedPdfVisualOpen(_liveSession.OpenSelectedPdfVisualAsync);
        viewModel.ConfigureHarnessImageMaterials(_liveSession.CreateHarnessImageMaterialsAsync);
        viewModel.ConfigureHarnessFileMaterials(_liveSession.CreateHarnessQuestionFileMaterialsAsync);
        viewModel.ConfigureChatHistory(_liveSession.ChatHistoryStore);
        viewModel.ConfigureCoverageTimeline(_liveSession);
        _chatCatalog = _liveSession.InitialGroups.ToArray();
        _liveSession.CatalogChanged += OnChatCatalogChanged;
        _chatWindowConfiguration = new(clientPreferences, memoryDocument, reasoningPreferences,
            harnessHost, dummy, materialToken, directCodex);
        try { await viewModel.HistoryRefreshTask; }
        catch { viewModel.Dispose(); throw; }
        return viewModel;
    }

    private Task<bool> ConfigureQwenKeyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_qwenCredentials is null || _qwenTokenPlanCredentials is null) return Task.FromResult(false);
        var window = new ApiKeyWindow(_qwenCredentials, HasQwenWorkspaceCredential()) { Owner = GetActiveChatDialogOwner() };
        return Task.FromResult(window.ShowDialog() == true);
    }

    private Task<IReadOnlyList<AiModel>> GetQwenChatModelsAsync(CancellationToken token) =>
        _qwenClient!.GetInteractiveModelsAsync(IsQwenTokenPlanConfigured(), token);

    private bool IsQwenChatConfigured() => ApiConnection.Current is not null && HasQwenWorkspaceCredential();

    /// <summary>The saved API connection; a key from before generic connections is carried over once.</summary>
    private void LoadApiConnection()
    {
        var settings = ApiConnection.Load(HasQwenWorkspaceCredential());
        ApiConnection.Set(settings);
        if (settings is null) return;
        try { ApiConnection.Save(settings); }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Remembers the model chosen for the API connection; background work uses it too.</summary>
    private static void RememberApiModel(MainWindowViewModel viewModel)
    {
        if (!viewModel.IsQwenProvider || viewModel.SelectedAiModel is not { } model || !viewModel.AiModels.Contains(model) ||
            ApiConnection.Current is not { } current || current.Model == model) return;
        var updated = current with { Model = model };
        ApiConnection.Set(updated);
        try { ApiConnection.Save(updated); }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException) { }
    }

    private bool IsQwenTokenPlanConfigured()
    {
        try { return QwenAiDefaults.IsTokenPlanPreviewActive && _qwenTokenPlanCredentials?.IsConfigured == true; }
        catch (QwenCredentialException) { return false; }
    }

    private Task<bool> LoginAiSubscriptionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_aiRuntime is null) return Task.FromResult(false);
        var window = new ProxySubscriptionLoginWindow(_aiRuntime, cancellationToken) { Owner = GetActiveChatDialogOwner() };
        return Task.FromResult(window.ShowDialog() == true && window.IsLoginSuccessful);
    }

    private async Task EnsureQqLoginAsync(CancellationToken cancellationToken)
    {
        _silentLogin?.Cancel();
        await _qqLoginOperation.WaitAsync(cancellationToken);
        try { await EnsureQqLoginCoreAsync(cancellationToken); }
        finally { _qqLoginOperation.Release(); }
    }

    private async Task<bool> TryRestoreQqLoginAsync(VerifiedRuntimeLayout runtime, CancellationToken cancellationToken)
    {
        _silentLogin?.Dispose();
        _silentLogin = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _silentLogin.Token;
        await _qqLoginOperation.WaitAsync(token);
        IQqLoginSession? candidate = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (_loginSession is not null)
            {
                if (await _loginSession.IsReadyAsync(token)) return true;
                await _loginSession.DisposeAsync();
                _loginSession = null;
            }
            if (RememberedQqAccount.Load() is not { Enabled: true }) return false;
            candidate = await QqLoginSessions.CreateAsync(runtime, token);
            await candidate.LoginAsync(new SilentLoginProgress(), token, interactive: false);
            token.ThrowIfCancellationRequested();
            _loginSession = candidate;
            candidate = null;
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        // Fixed, content-free reasons (own QQ already running, D: space, port in use...).
        // Reporting all of them as "log in again" sent users to a QR code that cannot help.
        catch (NapCatLoginException) { throw; }
        catch { return false; }
        finally
        {
            try { if (candidate is not null) await candidate.DisposeAsync(); }
            finally { _qqLoginOperation.Release(); }
        }
    }

    private sealed class SilentLoginProgress : IProgress<NapCatLoginProgress>
    {
        public void Report(NapCatLoginProgress value) { }
    }

    private async Task EnsureQqLoginCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_loginSession is not null)
        {
            if (await _loginSession.IsReadyAsync(cancellationToken)) return;
            await _loginSession.DisposeAsync();
            _loginSession = null;
        }

        var owner = GetActiveChatDialogOwner();
        var loginWindow = new LoginWindow(cancellationToken,
            owner is StartupWindow startup ? startup.RequestSkipForegroundWait : null) { Owner = owner };
        IQqLoginSession? candidate = null;
        var preparationViewModel = owner?.DataContext as MainWindowViewModel;
        void ReportPreparation(string message)
        {
            if (owner is StartupWindow preparingStartup) preparingStartup.SetStage(message);
            else preparationViewModel?.ReportLoginPreparation(message);
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await loginWindow.RunUntilCompletedAsync(ReportPreparation))
                throw new OperationCanceledException(cancellationToken);
            candidate = loginWindow.TakeCompletedSession() ??
                throw new NapCatLoginException("本次登录尚未就绪，请重新连接。");
            cancellationToken.ThrowIfCancellationRequested();
            _loginSession = candidate;
            candidate = null;
        }
        finally
        {
            preparationViewModel?.ReportLoginPreparation(string.Empty);
            // Includes a close/exception between dialog success and ownership transfer.
            candidate ??= loginWindow.TakeCompletedSession();
            if (candidate is not null) await candidate.DisposeAsync();
        }
    }

    private bool ConfirmAiScope(QueryScope scope)
    {
        var recipient = (_chatHostWindow?.DataContext as MainWindowViewModel ?? _primaryChatViewModel)?.AiRecipient ?? "OpenAI";
        var message = "允许 AI 查询这次选定的 " + scope.GroupIds.Count + " 个会话及时间区段吗？\n\n" +
        "开始（UTC）：" + scope.StartUtcInclusive.ToString("u") + "\n结束（UTC，不包含）：" + scope.EndUtcExclusive.ToString("u") +
        (scope.AllowContext ? "\n允许范围内的有限前后文（可能含其他成员）。" : "\n不允许前后文扩展。") +
        $"\n\n本地搜索不会上传内容。Arior 提问时，选定范围内的材料会发送给 {recipient}。调用独立 Codex MCP 工具时，返回的片段仍会进入该 Codex 会话。" +
        "群聊和好友私聊包含他人资料，请确认你有适当授权或合法依据，不得对外分享归档。\n\n" +
        "更改会话、时间或上下文会撤销这次授权；之后可以随时点击撤销。";
        const string title = "授权本次 AI 查询范围";
        var answer = GetActiveChatDialogOwner() is { } owner
            ? MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return answer == MessageBoxResult.Yes;
    }
}
