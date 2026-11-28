using QqAiAssistant.App.Presentation;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.App.Services;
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

    private void StartBackgroundStartupServices(MainWindowViewModel viewModel, CancellationToken token)
    {
        if (!viewModel.IsLive) return;
        if (_limitedStorageEntry && AvailableDriveBytes() < StoragePressurePolicy.InstallationMinimumBytes)
        {
            viewModel.EnterLimitedStorageMode();
            return;
        }

        _startupServicesCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var backgroundToken = _startupServicesCancellation.Token;
        _defaultAiStartup = viewModel.InitializeActiveAiProviderAsync(backgroundToken);
        if (viewModel.AutoReceiveEnabled)
            _startupServices = PrepareStartupReceptionAsync(viewModel, backgroundToken);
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
        _startupRuntime = null;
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

    private async Task PrepareStartupReceptionAsync(MainWindowViewModel viewModel, CancellationToken token)
    {
        try
        {
            if (_liveSession is not IStartupInboxPreparationSession inbox || _startupRuntime is not { } runtime)
                throw new InvalidOperationException("Startup inbox preparation is unavailable.");

            // Bound only login restore. The receiver and its incremental check may take longer.
            await viewModel.StartAutomaticReceptionAsync(async restoreToken =>
            {
                using var restoreBudget = CancellationTokenSource.CreateLinkedTokenSource(restoreToken);
                restoreBudget.CancelAfter(TimeSpan.FromMinutes(2));
                return await TryRestoreQqLoginAsync(runtime, restoreBudget.Token);
            }, token);
            token.ThrowIfCancellationRequested();
            if (!viewModel.AutoReceiveEnabled) return;
            if (!(await inbox.WaitForReceptionReadyAsync(token)).IsReady)
            {
                viewModel.ReportBackgroundStartupReceptionIncomplete();
                return;
            }

            var acceptingProgress = true;
            viewModel.UpdateStartupSyncProgress(new(StartupIncrementalSyncPhase.WaitingReception, 0));
            var progress = new Progress<StartupIncrementalSyncProgress>(update =>
            {
                if (acceptingProgress && !token.IsCancellationRequested)
                    viewModel.UpdateStartupSyncProgress(update);
            });
            StartupIncrementalSyncResult sync;
            try { sync = await inbox.SyncStartupIncrementAsync(progress, token); }
            finally
            {
                acceptingProgress = false;
                viewModel.UpdateStartupSyncProgress(null);
            }
            token.ThrowIfCancellationRequested();
            if (!viewModel.AutoReceiveEnabled) return;
            if (!sync.RequestsFinished)
                viewModel.RecordStartupNotice(sync.DisplayText + StartupSyncIssueSummary(viewModel, sync.Issues, "未完成"));
            else if (sync.LimitedNewConversations > 0 || sync.Warnings.Count > 0 || sync.RejectedEmptyConversations.Count > 0 ||
                sync.AnchorUnavailableConversations.Count > 0 || sync.DeferredConversations.Count > 0 ||
                sync.TimedOutConversations.Count > 0)
                viewModel.RecordStartupNotice(sync.DisplayText + StartupSyncIssueSummary(viewModel, sync.TimedOutConversations, "已跳过超时"));
            else
                viewModel.RecordStartupNotice(sync.TotalConversations == 0 ? "启动补查结束 · 无待核对会话" :
                    $"启动补查结束 · 核对 {sync.CompletedConversations}/{sync.TotalConversations} 个会话 · 翻 {sync.Pages} 页");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            if (viewModel.ReceptionHealth.State == ReceptionHealthState.Receiving)
                viewModel.RecordStartupNotice("实时收件已连接，启动新消息核对未完成。");
            else
                viewModel.ReportBackgroundStartupReceptionIncomplete();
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


}
