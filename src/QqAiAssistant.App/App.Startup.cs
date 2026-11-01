using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class App
{
    private async Task<bool> PrepareStartupServicesOrSkipAsync(MainWindowViewModel viewModel,
        StartupWindow loading, CancellationToken token)
    {
        using var online = CancellationTokenSource.CreateLinkedTokenSource(token, loading.SkipOnlinePreparationToken);
        if (!loading.SkipOnlinePreparationRequested)
        {
            try { return await PrepareStartupServicesAsync(viewModel, loading, online.Token); }
            catch (OperationCanceledException) when (loading.SkipOnlinePreparationRequested && !token.IsCancellationRequested)
            { /* The online operation has unwound; local preparation was never cancelled. */ }
        }
        token.ThrowIfCancellationRequested();
        loading.SetStage("正在停止联网准备，随后按已有归档进入");
        await EnterStartupOfflineAsync(viewModel, token);
        // Selecting the default Qwen model only reads local configuration; skipping
        // online preparation must not leave the workspace on another AI service.
        // (A skip during the online step may have cancelled the model load midway.)
        if (!(viewModel.IsQwenProvider && viewModel.SelectedAiModel == QwenAiDefaults.ModelId))
            await viewModel.InitializeDefaultQwenAsync(token);
        loading.SetStage("已跳过联网准备 · 使用本地归档");
        return false;
    }

    private async Task<MainWindowViewModel> PrepareLocalStartupAsync(string[] arguments,
        StartupWindow loading, CancellationToken token, Action<string> reportStage)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return await CreateViewModelAsync(arguments, token, reportStage); }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                // The browser is independent of the archive composition and
                // keeps looping while a failed local preparation is retried.
                await DisposeSessionsAsync();
                ResetStartupComposition();
                var choice = await loading.PromptAsync(new StartupPromptOptions(
                    StoragePreparationFailure.Describe(exception) + " 已有归档保留；处理后可重试。",
                    CanOffline: false), token);
                if (choice != StartupPromptChoice.Retry) throw new OperationCanceledException(token);
            }
        }
    }

    private void ResetStartupComposition()
    {
        _liveSession = null;
        _loginSession = null;
        _aiRuntime = null;
        _aiClient = null;
        _qwenClient = null;
        _qwenCredentials = null;
        _harnessGateway = null;
        _harnessMaterials = null;
        _diagnostics = null;
        _silentLogin?.Dispose();
        _silentLogin = null;
        _receptionStartup = Task.CompletedTask;
        _defaultAiStartup = Task.CompletedTask;
    }

    private async Task<bool> PrepareStartupServicesAsync(MainWindowViewModel viewModel,
        StartupWindow loading, CancellationToken token)
    {
        if (!viewModel.IsLive) return false;
        while (true)
        {
            loading.SetStage("正在载入千问模型配置");
            _defaultAiStartup = viewModel.InitializeDefaultQwenAsync(token);
            await _defaultAiStartup;
            token.ThrowIfCancellationRequested();
            if (viewModel.IsQwenProvider && viewModel.SelectedAiModel == QwenAiDefaults.ModelId) break;
            var choice = await loading.PromptAsync(new StartupPromptOptions(
                "千问本机配置未就绪。可重试，或按已有归档进入后配置 Key；开屏不会自动试发 AI 请求。"), token);
            if (choice == StartupPromptChoice.Retry) continue;
            if (choice == StartupPromptChoice.Offline) { await EnterStartupOfflineAsync(viewModel, token); return false; }
            throw new OperationCanceledException(token);
        }

        // An explicit saved-off preference wins over the startup online flow.
        if (!viewModel.AutoReceiveEnabled)
        {
            loading.SetStage("本地准备完成 · 自动收件保持关闭");
            return false;
        }
        if (_liveSession is not IStartupInboxPreparationSession inbox)
            throw new InvalidOperationException("Startup inbox preparation is unavailable.");

        while (true)
        {
            token.ThrowIfCancellationRequested();
            loading.SetStage("正在恢复 QQ 登录并连接收件通道");
            // The 2-minute budget bounds only the login restore. Connecting and starting the
            // inbox keep the startup token (still cancellable by skip/close); covering them too
            // cancelled a slow catalog read after get_friend_list, so no receiver ever started.
            _receptionStartup = viewModel.StartAutomaticReceptionAsync(async restoreToken =>
            {
                using var restoreBudget = CancellationTokenSource.CreateLinkedTokenSource(restoreToken);
                restoreBudget.CancelAfter(TimeSpan.FromMinutes(2));
                return await TryRestoreQqLoginAsync(restoreBudget.Token);
            }, token);
            await _receptionStartup;
            token.ThrowIfCancellationRequested();
            var readiness = await inbox.WaitForReceptionReadyAsync(token);
            if (!readiness.IsReady)
            {
                var choice = await loading.PromptAsync(new StartupPromptOptions(
                    (viewModel.LastLoginRestoreFailure is { } reason
                        ? "QQ 登录未恢复：" + reason + " 处理后可重试；"
                        : "QQ 登录或收件通道尚未确认就绪。可重试；需要扫码时，请选择“本人登录 QQ”。") +
                    "也可按已有归档离线进入。",
                    CanSignIn: true), token);
                if (choice == StartupPromptChoice.Offline) { await EnterStartupOfflineAsync(viewModel, token); return false; }
                if (choice == StartupPromptChoice.Cancel) throw new OperationCanceledException(token);
                if (choice == StartupPromptChoice.SignIn)
                {
                    loading.SetStage("请在 QQ 登录窗口本人扫码并确认");
                    try { await EnsureQqLoginAsync(token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception)
                    {
                        // A cancelled/failed login is not a successful startup.
                        // Return to explicit choices, without automatically
                        // opening another authentication window.
                        var next = await loading.PromptAsync(new StartupPromptOptions(
                            "QQ 登录尚未完成。可重试恢复，或按已有归档进入；没有替你确认登录。"), token);
                        if (next == StartupPromptChoice.Offline) { await EnterStartupOfflineAsync(viewModel, token); return false; }
                        if (next != StartupPromptChoice.Retry) throw new OperationCanceledException(token);
                    }
                }
                continue;
            }

            loading.SetStage("收件通道已连接，正在核对启动前的新消息");
            var acceptingProgress = true;
            var progress = new Progress<StartupIncrementalSyncProgress>(value =>
            {
                if (acceptingProgress && !token.IsCancellationRequested) loading.SetStage(value.DisplayText);
            });
            StartupIncrementalSyncResult sync;
            try { sync = await inbox.SyncStartupIncrementAsync(progress, token); }
            finally { acceptingProgress = false; }
            token.ThrowIfCancellationRequested();
            if (sync.RequestsFinished)
            {
                // Source request completion never certifies QQ retained every
                // historical message. Preserve limitations in the workspace.
                if (sync.LimitedNewConversations > 0 || sync.Warnings.Count > 0 || sync.RejectedEmptyConversations.Count > 0 ||
                    sync.AnchorUnavailableConversations.Count > 0 || sync.DeferredConversations.Count > 0)
                    viewModel.ReportStartupSyncLimitations(sync.DisplayText);
                loading.SetStage(sync.DisplayText);
                return true;
            }
            var action = await loading.PromptAsync(new StartupPromptOptions(
                sync.DisplayText + StartupSyncIssueSummary(viewModel, sync) +
                "\n部分区段尚未核对完。可以重试，或进入工作台并保持实时收件。",
                ArchiveEntryLabel: "进入并继续收件"), token);
            if (action == StartupPromptChoice.Retry) continue;
            if (action == StartupPromptChoice.Offline)
            {
                if (viewModel.ContinueStartupWithLiveReception(sync.DisplayText + StartupSyncIssueSummary(viewModel, sync))) return true;
                // The channel is not receiving right now (e.g. reconnecting). Never turn a
                // "continue receiving" choice silently into offline entry that also ends QQ.
                var next = await loading.PromptAsync(new StartupPromptOptions(
                    "QQ 收件通道当前未连接，不能保持实时收件进入。可以重试，或明确按已有归档离线进入（会停止本次收件）。"), token);
                if (next == StartupPromptChoice.Retry) continue;
                if (next == StartupPromptChoice.Offline)
                {
                    await EnterStartupOfflineAsync(viewModel, token);
                    return false;
                }
            }
            throw new OperationCanceledException(token);
        }
    }

    private static string StartupSyncIssueSummary(MainWindowViewModel viewModel, StartupIncrementalSyncResult result)
    {
        if (result.Issues.Count == 0) return string.Empty;
        var names = result.Issues.Select(issue => viewModel.Groups.FirstOrDefault(group => group.GroupId == issue.ScopeKey)?.DisplayName)
            .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal).Take(6)
            .Select(name => StartupPromptOptions.ToDisplayText(name, 48)).ToArray();
        return $"\n未完成 {result.Issues.Count} 个会话" + (names.Length == 0 ? "。" :
            "：" + string.Join("、", names) + (result.Issues.Count > names.Length ? " 等。" : "。"));
    }

    private async Task EnterStartupOfflineAsync(MainWindowViewModel viewModel, CancellationToken token)
    {
        viewModel.PauseReceptionForStartupOffline();
        await viewModel.DrainStartupRangeSynchronizationAsync(token);
        if (_liveSession is IStartupInboxPreparationSession inbox)
            await inbox.PauseStartupReceptionAsync(token);
        _silentLogin?.Cancel();
        if (_loginSession is not null)
        {
            // Dispose only the backend owned by this assistant; never a user's
            // ordinary QQ process or another WebView2 environment.
            try
            {
                await _loginSession.DisposeAsync();
                _loginSession = null;
            }
            catch (NapCatLoginException exception)
            {
                // The session stays as a "cleanup failed" marker: it is never ready and
                // refuses a second backend. A slow QQ exit must not block opening the archive.
                viewModel.ReportStartupSyncLimitations("QQ 后台清理未能确认：" + exception.Message + " 已按已有归档进入。");
            }
        }
    }
}
