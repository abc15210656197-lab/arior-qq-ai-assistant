using QqAiAssistant.App.Presentation;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class App
{
    // Set when the user chose 受限进入 at a low-space startup; the 5 GiB requirement is waived for this run only.
    private bool _limitedStorageEntry;

    private static long AvailableDriveBytes()
    {
        try { return new System.IO.DriveInfo("D").AvailableFreeSpace; }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException or ArgumentException) { return 0; }
    }

    private static Task ShowLowSpaceCleanupAsync(StartupWindow loading)
    {
        if (!loading.Dispatcher.CheckAccess()) return loading.Dispatcher.InvokeAsync(() => ShowLowSpaceCleanupAsync(loading)).Task.Unwrap();
        var window = new LowSpaceCleanupWindow(AppContext.BaseDirectory) { Owner = loading.IsVisible ? loading : null };
        window.ShowDialog();
        return Task.CompletedTask;
    }

    private async Task<bool> PrepareStartupServicesOrSkipAsync(MainWindowViewModel viewModel,
        StartupWindow loading, CancellationToken token)
    {
        if (_limitedStorageEntry && AvailableDriveBytes() < StoragePressurePolicy.InstallationMinimumBytes)
        {
            // Limited entry: no QQ connection, attachment download or backfill; open straight to storage cleanup.
            viewModel.EnterLimitedStorageMode();
            return false;
        }
        _startupServicesCancellation ??= CancellationTokenSource.CreateLinkedTokenSource(token);
        var preparation = PrepareStartupServicesAsync(viewModel, loading, _startupServicesCancellation.Token);
        _startupServices = preparation;
        try { return await preparation.WaitAsync(loading.SkipForegroundWaitToken); }
        catch (OperationCanceledException) when (loading.SkipForegroundWaitRequested && !token.IsCancellationRequested)
        {
            // Detach the splash wait only. The workspace owns the same preparation until it closes.
            return false;
        }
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
                // The opening animation is independent of the archive composition and
                // keeps looping while a failed local preparation is retried.
                await DisposeSessionsAsync();
                ResetStartupComposition();
                // Short of space: the user is offered cleanup instead of being left outside the program.
                var lowSpace = StoragePreparationFailure.IsCapacity(exception);
                var available = lowSpace ? AvailableDriveBytes() : 0;
                var canEnterLimited = lowSpace && !_limitedStorageEntry && available >= StoragePressurePolicy.ReadOnlyFloorBytes;
                var choice = await loading.PromptAsync(new StartupPromptOptions(
                    StoragePreparationFailure.Describe(exception) + (lowSpace
                        ? " 已有归档保留。可先清理旧版本程序和临时文件" +
                          (canEnterLimited ? "，或受限进入后在“设置 → 存储管理”中清理数据（期间不连接 QQ、不下载附件、不补查）。" : "。")
                        : " 已有归档保留；处理后可重试。"),
                    CanOffline: false, CanFreeSpace: lowSpace, CanEnterLimited: canEnterLimited), token);
                if (choice == StartupPromptChoice.FreeSpace) { await ShowLowSpaceCleanupAsync(loading); continue; }
                if (choice == StartupPromptChoice.LimitedEntry) { _limitedStorageEntry = true; continue; }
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
        _qwenTokenPlanCredentials = null;
        _harnessGateway = null;
        _harnessMaterials = null;
        _diagnostics = null;
        _silentLogin?.Dispose();
        _silentLogin = null;
        _startupServices = Task.CompletedTask;
        _defaultAiStartup = Task.CompletedTask;
    }

    private async Task<bool> PrepareStartupServicesAsync(MainWindowViewModel viewModel,
        StartupWindow loading, CancellationToken token)
    {
        try { return await PrepareStartupServicesCoreAsync(viewModel, loading, token); }
        catch (Exception exception) when (loading.SkipForegroundWaitRequested && !token.IsCancellationRequested &&
            exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            viewModel.ReportBackgroundStartupReceptionIncomplete();
            return false;
        }
    }

    private static async Task<StartupPromptChoice?> PromptForegroundAsync(StartupWindow loading,
        StartupPromptOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (loading.SkipForegroundWaitRequested) return null;
        using var foreground = CancellationTokenSource.CreateLinkedTokenSource(token, loading.SkipForegroundWaitToken);
        try { return await loading.PromptAsync(options, foreground.Token); }
        catch (OperationCanceledException) when (loading.SkipForegroundWaitRequested && !token.IsCancellationRequested)
        { return null; }
    }

    private async Task<bool> PrepareStartupServicesCoreAsync(MainWindowViewModel viewModel,
        StartupWindow loading, CancellationToken token)
    {
        if (!viewModel.IsLive) return false;
        while (true)
        {
            var useQwen = viewModel.IsQwenProvider;
            loading.SetStage(useQwen ? "正在检测千问连接" : "正在检测 Codex 连接");
            _defaultAiStartup = viewModel.InitializeActiveAiProviderAsync(token);
            // Skipping can release the model readiness gate too, so QQ can begin while
            // the existing model discovery is still running.
            try { await _defaultAiStartup.WaitAsync(loading.SkipForegroundWaitToken); }
            catch (OperationCanceledException) when (loading.SkipForegroundWaitRequested && !token.IsCancellationRequested)
            { break; }
            token.ThrowIfCancellationRequested();
            if (viewModel.SelectedAiModel is { } model && viewModel.AiModels.Contains(model)) break;
            var choice = await PromptForegroundAsync(loading, new StartupPromptOptions(
                useQwen ? "千问尚未连接。可重试，或先进入应用，再在「模型」设置里检查 API Key。" :
                    "Codex 尚未连接。可重试，或先进入应用，再在「模型」设置里登录 Codex。"), token);
            if (choice is null) break;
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
            if (!viewModel.AutoReceiveEnabled) return false;
            loading.SetStage("正在恢复 QQ 登录并连接收件通道");
            // The 2-minute budget bounds only the login restore. Connecting and starting the
            // inbox keep the session token (cancellable by close); covering them too
            // cancelled a slow catalog read after get_friend_list, so no receiver ever started.
            await viewModel.StartAutomaticReceptionAsync(async restoreToken =>
            {
                using var restoreBudget = CancellationTokenSource.CreateLinkedTokenSource(restoreToken);
                restoreBudget.CancelAfter(TimeSpan.FromMinutes(2));
                return await TryRestoreQqLoginAsync(restoreBudget.Token);
            }, token);
            token.ThrowIfCancellationRequested();
            if (!viewModel.AutoReceiveEnabled) return false;
            var readiness = await inbox.WaitForReceptionReadyAsync(token);
            if (!readiness.IsReady)
            {
                var choice = await PromptForegroundAsync(loading, new StartupPromptOptions(
                    (viewModel.LastLoginRestoreFailure is { } reason
                        ? "QQ 登录未恢复：" + reason + " 处理后可重试；"
                        : "QQ 登录或收件通道尚未确认就绪。可重试；需要扫码时，请选择“本人登录 QQ”。") +
                    "也可按已有归档离线进入。",
                    CanSignIn: true), token);
                if (choice is null)
                {
                    viewModel.ReportBackgroundStartupReceptionIncomplete();
                    return false;
                }
                if (choice == StartupPromptChoice.Offline) { await EnterStartupOfflineAsync(viewModel, token); return false; }
                if (choice == StartupPromptChoice.Cancel) throw new OperationCanceledException(token);
                if (choice == StartupPromptChoice.SignIn)
                {
                    loading.SetStage("请在 QQ 登录窗口本人扫码并确认");
                    using var interactive = CancellationTokenSource.CreateLinkedTokenSource(token, loading.SkipForegroundWaitToken);
                    try { await EnsureQqLoginAsync(interactive.Token); }
                    catch (OperationCanceledException) when (loading.SkipForegroundWaitRequested && !token.IsCancellationRequested)
                    { continue; }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception)
                    {
                        // A cancelled/failed login is not a successful startup.
                        // Return to explicit choices, without automatically
                        // opening another authentication window.
                        var next = await PromptForegroundAsync(loading, new StartupPromptOptions(
                            "QQ 登录尚未完成。可重试恢复，或按已有归档进入；没有替你确认登录。"), token);
                        if (next is null) continue;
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
                if (acceptingProgress && !loading.SkipForegroundWaitRequested && !token.IsCancellationRequested)
                    loading.SetStage(value.DisplayText, isProgressUpdate: true);
            });
            StartupIncrementalSyncResult sync;
            try { sync = await inbox.SyncStartupIncrementAsync(progress, token); }
            finally { acceptingProgress = false; }
            token.ThrowIfCancellationRequested();
            if (!viewModel.AutoReceiveEnabled) return false;
            if (sync.RequestsFinished)
            {
                // Source request completion never certifies QQ retained every
                // historical message. Record limitations quietly in the left-bottom
                // notice log without popping a top-right floating banner on launch.
                if (sync.LimitedNewConversations > 0 || sync.Warnings.Count > 0 || sync.RejectedEmptyConversations.Count > 0 ||
                    sync.AnchorUnavailableConversations.Count > 0 || sync.DeferredConversations.Count > 0 ||
                    sync.TimedOutConversations.Count > 0)
                    viewModel.RecordStartupNotice(sync.DisplayText + StartupSyncIssueSummary(viewModel, sync.TimedOutConversations, "已跳过超时"));
                else
                    viewModel.ClearStartupTransientBanner();
                loading.SetStage(sync.DisplayText);
                return true;
            }
            loading.SetStage(sync.TimedOut ? "启动核对等待超时" : "启动新消息核对尚未完成");
            var issueSummary = StartupSyncIssueSummary(viewModel, sync.Issues, "未完成");
            var action = await PromptForegroundAsync(loading, new StartupPromptOptions(
                (issueSummary.Length > 0 ? issueSummary.TrimStart('\n') + "\n" : string.Empty) +
                "部分区段尚未核对完。可以重试，或进入工作台并保持实时收件。\n" + sync.DisplayText,
                ArchiveEntryLabel: "进入并继续收件"), token);
            if (action is null)
            {
                viewModel.RecordStartupNotice(sync.DisplayText + issueSummary);
                return viewModel.ReceptionHealth.State == ReceptionHealthState.Receiving;
            }
            if (action == StartupPromptChoice.Retry) continue;
            if (action == StartupPromptChoice.Offline)
            {
                if (viewModel.ContinueStartupWithLiveReception(sync.DisplayText + issueSummary)) return true;
                // The channel is not receiving right now (e.g. reconnecting). Never turn a
                // "continue receiving" choice silently into offline entry that also ends QQ.
                var next = await PromptForegroundAsync(loading, new StartupPromptOptions(
                    "QQ 收件通道当前未连接，不能保持实时收件进入。可以重试，或明确按已有归档离线进入（会停止本次收件）。"), token);
                if (next is null) return false;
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

    private static string StartupSyncIssueSummary(MainWindowViewModel viewModel,
        IReadOnlyList<ArchiveSyncIssue> issues, string label)
    {
        if (issues.Count == 0) return string.Empty;
        var names = issues.Select(issue => viewModel.Groups.FirstOrDefault(group => group.GroupId == issue.ScopeKey)?.DisplayName)
            .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.Ordinal).Take(6)
            .Select(name => StartupPromptOptions.ToDisplayText(name, 48)).ToArray();
        return $"\n{label} {issues.Count} 个会话" + (names.Length == 0 ? "。" :
            "：" + string.Join("、", names) + (issues.Count > names.Length ? " 等。" : "。"));
    }

    private async Task EnterStartupOfflineAsync(MainWindowViewModel viewModel, CancellationToken token)
    {
        viewModel.PauseReceptionForStartupOffline();
        viewModel.ShowOfflineDefaultCodex();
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
                viewModel.RecordStartupNotice("QQ 后台清理未能确认：" + exception.Message + " 已按已有归档进入。");
            }
        }
    }
}
