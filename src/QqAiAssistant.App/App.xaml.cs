using System.Windows;
using System.Windows.Threading;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.SecurityPolicy;

namespace QqAiAssistant.App;

public partial class App : Application
{
    private LiveDesktopSession? _liveSession;
    private IQqLoginSession? _loginSession;
    private CliProxyRuntime? _aiRuntime;
    private LocalAiClient? _aiClient;
    private QwenAiClient? _qwenClient;
    private QwenProtectedCredentialStore? _qwenCredentials;
    private HarnessProviderGateway? _harnessGateway;
    private HarnessMaterialMcpServer? _harnessMaterials;
    private LocalDiagnosticLog? _diagnostics;
    private readonly SemaphoreSlim _qqLoginOperation = new(1, 1);
    private CancellationTokenSource? _silentLogin;
    private Task _receptionStartup = Task.CompletedTask;
    private Task _defaultAiStartup = Task.CompletedTask;
    private Mutex? _runtimeLease;
    private bool _ownsRuntimeLease;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            _runtimeLease = new Mutex(false, ManagedChildAclInspector.RuntimeMutexName);
            try { _ownsRuntimeLease = _runtimeLease.WaitOne(0); }
            catch (AbandonedMutexException) { _ownsRuntimeLease = true; }
        }
        catch (Exception)
        {
            MessageBox.Show("无法取得应用启动保护，请稍后重试。现有资料未被修改。",
                "南大学业助手", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        if (!_ownsRuntimeLease)
        {
            MessageBox.Show("助手已经打开，或正在维护开屏缓存。请使用已打开的窗口，稍后再试。",
                "南大学业助手", MessageBoxButton.OK, MessageBoxImage.Information);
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
            preview.Closed += async (_, _) => { await preview.StopAnimationAsync(); Shutdown(); };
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
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
            // This small, stable boundary check precedes the browser. The much
            // larger full-tree preflight then runs while the original v6 loops.
            while (true)
            {
                try
                {
                    await Task.Run(() => WindowsStorageProbe.ValidateSplashCache(startupCancellation.Token),
                        startupCancellation.Token);
                    break;
                }
                catch (Exception) when (!startupCancellation.IsCancellationRequested)
                {
                    var choice = await loading.PromptAsync(new StartupPromptOptions(
                        "开屏缓存的路径或权限尚未通过检查。现有资料未被修改；请修复后重试，或关闭助手。",
                        CanOffline: false), startupCancellation.Token);
                    if (choice != StartupPromptChoice.Retry) throw new OperationCanceledException(startupCancellation.Token);
                }
            }
            loading.StartAnimation();
            // Do not hold up the animation until archive or account work is done.
            // Core initialization starts immediately; browser readiness is bounded.
            localPreparation = PrepareLocalStartupAsync(e.Args, loading,
                startupCancellation.Token, ReportStartupStage);
            await loading.WaitForAnimationReadyAsync(startupCancellation.Token);
            var viewModel = preparedViewModel = await localPreparation;
            startupCancellation.Token.ThrowIfCancellationRequested();
            var onlinePrepared = await PrepareStartupServicesOrSkipAsync(viewModel, loading, startupCancellation.Token);

            ReportStartupStage("准备就绪");
            await loading.FinishAnimationAsync(startupCancellation.Token);
            while (!loading.BrowserResourcesReleased)
            {
                var choice = await loading.PromptAsync(new StartupPromptOptions(
                    "开屏浏览器仍在退出，暂不能确认缓存已经稳定。请稍候重试或关闭助手。",
                    CanOffline: false), startupCancellation.Token);
                if (choice != StartupPromptChoice.Retry) throw new OperationCanceledException(startupCancellation.Token);
                await loading.RetryBrowserShutdownAsync(startupCancellation.Token);
            }
            while (true)
            {
                try
                {
                    await Task.Run(() => WindowsStorageProbe.ValidateSplashCache(startupCancellation.Token),
                        startupCancellation.Token);
                    break;
                }
                catch (Exception) when (!startupCancellation.IsCancellationRequested)
                {
                    var choice = await loading.PromptAsync(new StartupPromptOptions(
                        "动画缓存的最终检查未通过，不能跳过这项安全检查。请修复后重试，或关闭助手。",
                        CanOffline: false), startupCancellation.Token);
                    if (choice != StartupPromptChoice.Retry) throw new OperationCanceledException(startupCancellation.Token);
                }
            }
            startupCancellation.Token.ThrowIfCancellationRequested();
            while (onlinePrepared && viewModel.ReceptionHealth.State != ReceptionHealthState.Receiving)
            {
                StartupPromptChoice action;
                using var handoff = CancellationTokenSource.CreateLinkedTokenSource(
                    startupCancellation.Token, loading.SkipOnlinePreparationToken);
                try
                {
                    action = await loading.PromptAsync(new StartupPromptOptions(
                        "QQ 收件通道在交接前断开，暂不能显示在线就绪。可重新准备，或明确按已有归档进入。"),
                        handoff.Token);
                }
                catch (OperationCanceledException) when (loading.SkipOnlinePreparationRequested && !startupCancellation.IsCancellationRequested)
                { action = StartupPromptChoice.Offline; }
                if (action == StartupPromptChoice.Retry)
                    onlinePrepared = await PrepareStartupServicesOrSkipAsync(viewModel, loading, startupCancellation.Token);
                else if (action == StartupPromptChoice.Offline)
                {
                    await EnterStartupOfflineAsync(viewModel, startupCancellation.Token);
                    onlinePrepared = false;
                }
                else throw new OperationCanceledException(startupCancellation.Token);
            }
            startupCancellation.Token.ThrowIfCancellationRequested();
            if (onlinePrepared && loading.SkipOnlinePreparationRequested)
            {
                await EnterStartupOfflineAsync(viewModel, startupCancellation.Token);
                onlinePrepared = false;
            }
            var window = new MainWindow { DataContext = viewModel };
            MainWindow = window;
            startupCompleted = true;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            window.Closed += async (_, _) =>
            {
                try
                {
                    await viewModel.DrainChatHistoryAsync();
                    await viewModel.DiagnosticsPreferenceTask;
                    viewModel.Dispose();
                }
                finally { try { await DisposeSessionsAsync(); } finally { Shutdown(); } }
            };
            window.Show();
            preparedViewModel = null; // Ownership passes to the main-window close handler.
            loading.Close();
            if (loading.AnimationFailure is not null)
                viewModel.ReportStartupAnimationFailure(loading.AnimationFailure);
        }
        catch (OperationCanceledException)
        {
            startupCancellation.Cancel();
            await loading.StopAnimationAsync();
            await DrainUnshownViewModelAsync();
            await DisposeSessionsAsync();
            Shutdown();
        }
        catch (Exception) when (startupCancellation.IsCancellationRequested)
        {
            await loading.StopAnimationAsync();
            await DrainUnshownViewModelAsync();
            await DisposeSessionsAsync();
            Shutdown();
        }
        catch (Exception exception)
        {
            startupCancellation.Cancel();
            await loading.StopAnimationAsync();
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
        try
        {
            if (_ownsRuntimeLease) { _runtimeLease?.ReleaseMutex(); _ownsRuntimeLease = false; }
        }
        finally { _runtimeLease?.Dispose(); _runtimeLease = null; base.OnExit(e); }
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

    private async Task DisposeSessionsAsync()
    {
        var cleanupFailed = false;
        _silentLogin?.Cancel();
        try { await _defaultAiStartup; }
        catch { cleanupFailed = true; }
        try { await _receptionStartup; }
        catch { cleanupFailed = true; }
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
            }
        }
        if (cleanupFailed)
            MessageBox.Show("本次助手会话清理未能全部确认，请手动检查 QQ 与本机 AI 代理。助手没有按名称结束或接管其他进程。",
                "会话关闭提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        DiagnosticEvents.Current = null;
        try { if (_diagnostics is not null) await _diagnostics.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); }
        catch { /* Optional diagnostics never delays QQ/AI session cleanup. */ }
    }

    private async Task<MainWindowViewModel> CreateViewModelAsync(string[] arguments,
        CancellationToken cancellationToken, Action<string>? reportStage = null)
    {
        if (arguments.Length > 1 || arguments.Any(argument => argument is not "--demo" and not "--live"))
            throw new ArgumentException("Only --demo or --live is accepted.");
#if DEBUG
        var demo = arguments.Length == 0 || arguments[0] == "--demo";
#else
        if (arguments.Contains("--demo", StringComparer.Ordinal)) throw new InvalidOperationException("Demonstration data is unavailable in Release.");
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
            AppContext.BaseDirectory, cancellationToken), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        reportStage?.Invoke("正在打开加密归档与会话目录");
        _diagnostics = await Task.Run(() => new LocalDiagnosticLog(runtime), cancellationToken);
        DiagnosticEvents.Current = _diagnostics;
        DiagnosticEvents.Record(DiagnosticOperation.Startup, DiagnosticOutcome.Started);
        _liveSession = await LiveDesktopSession.CreateAsync(runtime, action =>
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(action);
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        reportStage?.Invoke("正在载入本机设置");
        var now = TimeProvider.System.GetUtcNow();
        var timeRange = new TimeRangeViewModel(now.AddYears(-10), now.AddYears(1), now.AddDays(-7), now.AddMinutes(1),
            allowSampleFallback: false);
        timeRange.LastSevenDaysCommand.Execute(null);
        timeRange.FollowNow = true;
        var aiDefaults = await Task.Run(AiScopeDefaultPolicy.Load, cancellationToken);
        var clientPreferences = await Task.Run(ClientPreferences.Load, cancellationToken);
        var budgetPreferences = await Task.Run(AiQuestionBudgetPreferences.Load, cancellationToken);
        var reasoningPreferences = await Task.Run(AiReasoningPreferences.Load, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        _aiRuntime = new CliProxyRuntime();
        _aiClient = new LocalAiClient(LocalProxyCredentialStore.ReadClientKey);
        _qwenCredentials = new QwenProtectedCredentialStore(runtime);
        _qwenClient = new QwenAiClient(_qwenCredentials.ReadApiKey);
        bool ScopeIsActive(Guid generation)
        {
            try { _liveSession.ScopeManager.GetActive(generation); return true; }
            catch { return false; }
        }
        var dummy = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var materialToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        _harnessGateway = new HarnessProviderGateway(ScopeIsActive, _qwenCredentials.ReadApiKey,
            LocalProxyCredentialStore.ReadClientKey, dummy);
        _harnessMaterials = new HarnessMaterialMcpServer(ScopeIsActive, materialToken);
        var harnessHost = new HarnessRuntimeHost(runtime, HarnessEngineArtifact.ExecutablePath, HarnessEngineArtifact.Sha256);
        var codexHarness = new HarnessLocalAiClient("codex", _aiClient, _harnessGateway, _harnessMaterials,
            harnessHost, dummy, materialToken, ScopeIsActive, () => true);
        var qwenHarness = new HarnessLocalAiClient("qwen", _qwenClient, _harnessGateway, _harnessMaterials,
            harnessHost, dummy, materialToken, ScopeIsActive, () => _qwenCredentials.IsConfigured);
        var viewModel = new MainWindowViewModel(_liveSession.QueryService,
            _liveSession.InitialGroups.Select(group => new GroupOptionViewModel(group)),
            timeRange, liveSession: _liveSession, confirmAiScope: ConfirmAiScope,
            autoAuthorizeSelectedScope: aiDefaults.Enabled,
            persistAutoAuthorizeSelectedScope: aiDefaults.SaveEnabled,
            ensureQqLogin: EnsureQqLoginAsync,
            aiClient: codexHarness, aiEvidenceBuilder: _liveSession.AiEvidenceBuilder,
            ensureAiRuntime: _aiRuntime.EnsureRunningAsync,
            loginAiSubscription: LoginAiSubscriptionAsync,
            readArchiveSnapshot: _liveSession.ReadLocalArchiveSnapshot,
            fullReadAiService: new FullReadAiService(codexHarness, _liveSession.FullReadPlanner, _aiRuntime.EnsureRunningAsync));
        viewModel.ConfigureQwenProvider(qwenHarness,
            new FullReadAiService(qwenHarness, _liveSession.FullReadPlanner.ForProvider(QwenAiDefaults.InputByteBudget, "阿里云千问", stableMaterialPacking: true)),
            ConfigureQwenKeyAsync);
        viewModel.ConfigureReceptionPreference(clientPreferences.AutoReceiveEnabled, clientPreferences.SaveAutoReceive);
        var groupingPreferences = new ConversationGroupingPreferences();
        string? groupingAccount = null;
        void ConfigureGroupingAccount()
        {
            if (_liveSession.ConversationGroupingAccountKey is not { } account || account == groupingAccount) return;
            groupingAccount = account;
            viewModel.ConfigureConversationGrouping(account, groupingPreferences);
        }
        ConfigureGroupingAccount();
        _liveSession.CatalogChanged += _ => ConfigureGroupingAccount();
        viewModel.ConfigureAiBudgetPreferences(budgetPreferences.TokenLimit, budgetPreferences.SaveTokenLimit, budgetPreferences.LoadNotice);
        viewModel.ConfigureAiReasoningPreferences(reasoningPreferences.State, reasoningPreferences.Save, reasoningPreferences.LoadNotice);
        viewModel.ConfigureDiagnostics(_diagnostics);
        viewModel.ConfigureAttachmentWorkspace(_liveSession.AttachmentWorkspace);
        viewModel.ConfigureFileLibrary(_liveSession.FileLibrary);
        viewModel.ConfigureStorageManagement(_liveSession.StorageManagement);
        viewModel.ConfigureHarnessImagePreparation(((QqAiAssistant.App.Services.Attachments.FileLibraryService)_liveSession.FileLibrary).PrepareImageAssetsAsync);
        viewModel.ConfigureHarnessImageMaterials(_liveSession.CreateHarnessImageMaterialsAsync);
        viewModel.ConfigureHarnessFileMaterials(_liveSession.CreateHarnessFileMaterialsAsync);
        viewModel.ConfigureChatHistory(_liveSession.ChatHistoryStore);
        viewModel.ConfigureCoverageTimeline(_liveSession);
        try { await viewModel.HistoryRefreshTask; }
        catch { viewModel.Dispose(); throw; }
        return viewModel;
    }

    private Task<bool> ConfigureQwenKeyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_qwenCredentials is null) return Task.FromResult(false);
        var window = new QwenKeyWindow(_qwenCredentials) { Owner = MainWindow };
        return Task.FromResult(window.ShowDialog() == true);
    }

    private Task<bool> LoginAiSubscriptionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_aiRuntime is null) return Task.FromResult(false);
        var window = new ProxySubscriptionLoginWindow(_aiRuntime, cancellationToken) { Owner = MainWindow };
        return Task.FromResult(window.ShowDialog() == true && window.IsLoginSuccessful);
    }

    private async Task EnsureQqLoginAsync(CancellationToken cancellationToken)
    {
        _silentLogin?.Cancel();
        await _qqLoginOperation.WaitAsync(cancellationToken);
        try { await EnsureQqLoginCoreAsync(cancellationToken); }
        finally { _qqLoginOperation.Release(); }
    }

    private async Task<bool> TryRestoreQqLoginAsync(CancellationToken cancellationToken)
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
            candidate = await QqLoginSessions.CreateAsync(token);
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

        var loginWindow = new LoginWindow(cancellationToken,
            MainWindow is StartupWindow startup ? startup.RequestSkipOnlinePreparation : null) { Owner = MainWindow };
        IQqLoginSession? candidate = null;
        var preparationViewModel = MainWindow?.DataContext as MainWindowViewModel;
        void ReportPreparation(string message)
        {
            if (MainWindow is StartupWindow preparingStartup) preparingStartup.SetStage(message);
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

    private static bool ConfirmAiScope(QueryScope scope) => MessageBox.Show(
        "允许 Codex 查询这次选定的 " + scope.GroupIds.Count + " 个会话及时间区段吗？\n\n" +
        "开始（UTC）：" + scope.StartUtcInclusive.ToString("u") + "\n结束（UTC，不包含）：" + scope.EndUtcExclusive.ToString("u") +
        (scope.AllowContext ? "\n允许范围内的有限前后文（可能含其他成员）。" : "\n不允许前后文扩展。") +
        "\n\n本地搜索不会上传内容。授权后，MCP 返回的命中原文 / 附件片段会进入 Codex 会话并发送给 OpenAI。" +
        "群聊和好友私聊包含他人资料，请确认你有适当授权或合法依据，不得对外分享归档。\n\n" +
        "更改会话、时间或上下文会撤销这次授权；之后可以随时点击撤销。",
        "授权本次 Codex 查询范围", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
}
