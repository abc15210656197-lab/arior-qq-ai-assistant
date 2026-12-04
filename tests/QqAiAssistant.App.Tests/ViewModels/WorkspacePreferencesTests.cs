using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class WorkspacePreferencesTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingAfterReturningToAnExistingChatRestoresThatChatsWorkspace(bool waitForOtherChatSave)
    {
        var directory = Path.Combine(@"D:\QQ-AI-Assistant\Temp\dev", $"workspace-preferences-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "client-preferences.json");
        var preferences = ClientPreferences.LoadFromDirectory(directory);
        using var first = Create(new Session());
        using var second = Create(new Session());
        first.PublicWebEnabled = false;
        first.AiModels.Add("gpt-6.1-sol");
        first.SelectedAiModel = "gpt-6.1-sol";
        first.TimeRange.SetRange(Start.AddDays(1), Start.AddDays(3));
        second.PublicWebEnabled = true;
        second.AiModels.Add("gpt-6.2-sol");
        second.SelectedAiModel = "gpt-6.2-sol";
        second.TimeRange.SetRange(Start.AddDays(2), Start.AddDays(7));
        var firstRange = Assert.IsType<TimeRangePreference>(first.TimeRange.CapturePreference());
        var secondRange = Assert.IsType<TimeRangePreference>(second.TimeRange.CapturePreference());
        Assert.NotEqual(firstRange, secondRange);

        try
        {
            await App.SaveVisibleWorkspacePreferencesAsync(preferences, first);
            var otherSave = App.SaveVisibleWorkspacePreferencesAsync(preferences, second);
            if (waitForOtherChatSave) await otherSave;
            var otherWorkspace = preferences.ReadEffectiveWorkspacePreferences();
            Assert.True(otherWorkspace.PublicWeb);
            Assert.Equal(second.SelectedAiModel, otherWorkspace.Model);
            Assert.Equal(secondRange, otherWorkspace.TimeRange);

            // Switching back changes the visible DataContext without editing its saved settings.
            var closeSave = App.SaveVisibleWorkspacePreferencesAsync(preferences, first);
            await preferences.DrainSavesAsync();
            await Task.WhenAll(otherSave, closeSave);

            var reopened = ClientPreferences.LoadFromDirectory(directory);
            Assert.False(reopened.PublicWebEnabled);
            Assert.Equal(first.SelectedAiModel, reopened.PreferredCodexModel);
            Assert.Equal(firstRange, reopened.LastTimeRange);
        }
        finally
        {
            await preferences.DrainSavesAsync();
            File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void ExistingPreferencesKeepReceptionStateAndDefaultToBrad()
    {
        var old = """{"schema":"qq-ai-client-preferences/v1","autoReceive":false}"""u8.ToArray();
        var updated = """{"schema":"qq-ai-client-preferences/v1","autoReceive":false,"displayName":"  林同学  "}"""u8.ToArray();
        Assert.Equal((false, "Brad"), ClientPreferences.Parse(old));
        Assert.Equal((false, "林同学"), ClientPreferences.Parse(updated));
    }

    [Fact]
    public void SavingANameUpdatesTheExistingGreetingAndRejectsAnEmptyName()
    {
        using var vm = Create(new Session());
        var saves = new List<string>();
        vm.ConfigureDisplayName("Brad", saves.Add);
        var morning = new DateTimeOffset(new DateTime(2026, 11, 5, 9, 0, 0));
        for (var index = 0; index < 5 && !vm.WorkspaceGreeting.Contains("Brad", StringComparison.Ordinal); index++)
            vm.RefreshGreeting(morning, force: true);
        var before = vm.WorkspaceGreeting;
        vm.DisplayNameDraft = "  林同学  ";
        vm.SaveDisplayNameCommand.Execute(null);
        Assert.Equal(before.Replace("Brad", "林同学", StringComparison.Ordinal), vm.WorkspaceGreeting);
        vm.DisplayNameDraft = " ";
        vm.SaveDisplayNameCommand.Execute(null);
        Assert.Equal(new[] { "林同学" }, saves);
        Assert.Contains("林同学", vm.WorkspaceGreeting);
    }

    [Fact]
    public void GreetingChangesEveryHalfHourAndImmediatelyOnANewChat()
    {
        using var vm = Create(new Session());
        var now = DateTimeOffset.Now;
        vm.RefreshGreeting(now, force: true);
        var first = vm.WorkspaceGreeting;
        vm.RefreshGreeting(now.AddMinutes(29));
        Assert.Equal(first, vm.WorkspaceGreeting);
        vm.RefreshGreeting(now.AddMinutes(30));
        Assert.NotEqual(first, vm.WorkspaceGreeting);
        var second = vm.WorkspaceGreeting;
        var notices = 0;
        vm.NewChatStarting += (_, _) => notices++;
        vm.NewChatCommand.Execute(null);
        Assert.Equal(1, notices);
        Assert.NotEqual(second, vm.WorkspaceGreeting);
        Assert.Empty(vm.ChatTurns);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    [InlineData(12, false)]
    [InlineData(17, false)]
    [InlineData(20, false)]
    [InlineData(21, true)]
    [InlineData(23, true)]
    public void NightOwlBelongsToTheOvernightWindow(int hour, bool expected)
    {
        var choices = MainWindowViewModel.GreetingChoices(new DateTime(2026, 11, 5, hour, 0, 0));
        Assert.Equal(expected, choices.Any(text => text.Contains("night owl", StringComparison.Ordinal)));
    }

    [Fact]
    public void MorningWeekdayGreetingsMatchTheDayAndAllAfternoonOptionsAppearBeforeRepeating()
    {
        var friday = MainWindowViewModel.GreetingChoices(new DateTime(2026, 11, 6, 9, 0, 0));
        Assert.Contains("Happy Friday, {name}", friday);
        Assert.Contains("That Friday feeling", friday);
        Assert.DoesNotContain("Happy Monday, {name}", friday);
        var sunday = MainWindowViewModel.GreetingChoices(new DateTime(2026, 11, 8, 9, 0, 0));
        Assert.Contains("Sunday session?", sunday);

        var afternoon = new DateTime(2026, 11, 5, 14, 0, 0);
        var seen = new HashSet<string>();
        var cycle = new HashSet<string>();
        string? last = null;
        for (var index = 0; index < 4; index++)
        {
            last = MainWindowViewModel.ChooseGreeting(afternoon, last, cycle);
            Assert.True(seen.Add(last));
        }
        Assert.NotEqual(last, MainWindowViewModel.ChooseGreeting(afternoon, last, cycle));
    }
    [Fact]
    public async Task SavedOffStaysOffWhenConnectingAndManuallyRefreshing()
    {
        var session = new Session();
        using var vm = Create(session);
        var saves = new List<bool>();
        vm.ConfigureReceptionPreference(false, saves.Add);
        vm.Groups[0].IsSelected = true;
        await Execute(vm.ConnectCommand);
        await Execute(vm.RefreshMessagesCommand);
        Assert.False(vm.AutoReceiveEnabled);
        Assert.Equal(0, session.StartCalls);
        Assert.Equal(1, session.RefreshCalls);
        Assert.Empty(saves);
    }

    [Fact]
    public void StartupSyncProgressShowsActualPagesAndClearsWhenTheCheckEnds()
    {
        using var vm = Create(new Session());
        Assert.False(vm.HasStartupSyncProgress);

        vm.UpdateStartupSyncProgress(new(StartupIncrementalSyncPhase.WaitingReception, 0));
        Assert.Equal("正在准备启动补查…", vm.StartupSyncProgressText);
        vm.UpdateStartupSyncProgress(new(StartupIncrementalSyncPhase.CheckingMessages, 9, 2, 20, 5));
        Assert.True(vm.HasStartupSyncProgress);
        Assert.Equal("启动补查 · 2/9 个会话 · 5 页", vm.StartupSyncProgressText);

        vm.UpdateStartupSyncProgress(null);
        Assert.False(vm.HasStartupSyncProgress);
        Assert.Empty(vm.StartupSyncProgressText);
    }
    [Fact]
    public async Task FullRecheckRequiresItsOwnButtonAndDoesNotChangeReception()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.ConfigureReceptionPreference(false, null);
        vm.Groups[0].IsSelected = true;

        await Execute(vm.RefreshMessagesCommand);
        Assert.Equal(1, session.RefreshCalls);
        Assert.Equal(0, session.RecheckCalls);

        await Execute(vm.RecheckMessagesCommand);
        Assert.Equal(1, session.RefreshCalls);
        Assert.Equal(1, session.RecheckCalls);
        Assert.Equal(0, session.ConnectCalls);
        Assert.Equal(0, session.StartCalls);
        Assert.Empty(vm.ChatTurns);
    }

    [Fact]
    public async Task NewDefaultStartsReceptionOnceAndSwitchOffIsPersisted()
    {
        var session = new Session();
        using var vm = Create(session);
        var saves = new List<bool>();
        vm.ConfigureReceptionPreference(true, saves.Add);
        await Execute(vm.ConnectCommand);
        Assert.Equal(1, session.StartCalls);
        vm.AutoReceiveEnabled = false;
        Assert.Equal(new[] { false }, saves);
        Assert.Equal(1, session.StopReceptionCalls);
        Assert.Contains("关闭", vm.WorkspaceStatus);
    }
    [Fact]
    public async Task TurningOffRejectsLateReceptionStartEvenIfSourceIgnoresCancellation()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.ConfigureReceptionPreference(false, null);
        await Execute(vm.ConnectCommand);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StartHandler = _ => release.Task;
        vm.AutoReceiveEnabled = true;
        var pending = vm.ReceptionPreferenceTask;
        vm.AutoReceiveEnabled = false;
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(vm.AutoReceiveEnabled);
        Assert.True(session.StopReceptionCalls >= 2);
    }
    [Fact]
    public async Task SavedOnDoesNotPretendReceiverIsHealthyBeforeTransportAcknowledgesConnection()
    {
        var session = new Session();
        using var vm = Create(session);
        await Execute(vm.ConnectCommand);
        Assert.True(vm.AutoReceiveEnabled);
        Assert.Equal(ReceptionHealthState.Starting, vm.ReceptionHealth.State);
        Assert.Contains("正在连接", vm.ReceptionHealthText);
        session.EmitHealth(new(ReceptionHealthState.Receiving), "QQ 收件通道已连接。");
        Assert.Equal(ReceptionHealthState.Receiving, vm.ReceptionHealth.State);
        Assert.Contains("已连接", vm.ReceptionHealthText);
    }
    [Fact]
    public async Task BackgroundFailureIsVisibleAndDoesNotChangeSavedPreferenceOrRestartItself()
    {
        var session = new Session();
        using var vm = Create(session);
        var saves = new List<bool>();
        vm.ConfigureReceptionPreference(true, saves.Add);
        await Execute(vm.ConnectCommand);
        session.EmitHealth(new(ReceptionHealthState.Failed, HasPotentialGap: true), "QQ 收件归档失败，已停止；请检查 D 盘。");
        Assert.True(vm.AutoReceiveEnabled);
        Assert.Empty(saves);
        Assert.True(vm.HasWorkspaceNotice);
        Assert.True(vm.WorkspaceNoticeIsError);
        Assert.True(vm.CanConnectFromNotice);
        Assert.Contains("失败", vm.WorkspaceStatus);
        session.EmitPlainStatus("历史补查已结束。");
        Assert.Equal(ReceptionHealthState.Failed, vm.ReceptionHealth.State);
        Assert.Contains("归档失败", vm.WorkspaceNoticeMessage);
        Assert.Equal(1, session.StartCalls);
    }
    [Fact]
    public void ReconnectAndUnknownConversationGapAreVisibleWithoutChangingTheReceiveSwitch()
    {
        var session = new Session();
        using var vm = Create(session);
        session.EmitHealth(new(ReceptionHealthState.Reconnecting, 3, true), "QQ 收件断开，第 3/5 次重连，期间请补查。");
        Assert.Contains("3/5", vm.ReceptionHealthText);
        Assert.True(vm.HasWorkspaceNotice);
        Assert.False(vm.WorkspaceNoticeIsError);
        session.EmitHealth(new(ReceptionHealthState.Receiving, HasPotentialGap: true), "QQ 新会话早期消息尚未归档，请手动补查。");
        Assert.Contains("补查", vm.WorkspaceNoticeMessage);
        Assert.Contains("全局", vm.ReceptionHealthText);
        Assert.Contains("待核对", vm.ReceptionHealthText);
        Assert.True(vm.AutoReceiveEnabled);
        Assert.Equal(0, session.StartCalls);
    }
    [Fact]
    public void LateHealthFromCancelledReceiverCannotReenableSavedOffState()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.AutoReceiveEnabled = false;
        session.EmitHealth(new(ReceptionHealthState.Receiving), "QQ 收件通道已连接。");
        Assert.Equal(ReceptionHealthState.Paused, vm.ReceptionHealth.State);
        Assert.False(vm.AutoReceiveEnabled);
        Assert.Contains("关闭", vm.ReceptionHealthText);
    }
    [Fact]
    public async Task StartupDoesNotTryLoginWhenPreferenceIsOff()
    {
        using var vm = Create(new Session());
        vm.ConfigureReceptionPreference(false, null);
        var called = false;
        await vm.StartAutomaticReceptionAsync(_ => { called = true; return Task.FromResult(true); });
        Assert.False(called);
    }

    [Fact]
    public async Task StartupReceptionKeepsOneConnectionWhileTheWorkspaceIsAvailable()
    {
        var session = new Session();
        using var vm = Create(session);
        var restore = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = vm.StartAutomaticReceptionAsync(_ => restore.Task);
        Assert.Equal(ReceptionHealthState.Starting, vm.ReceptionHealth.State);
        Assert.False(vm.ConnectCommand.CanExecute(null));
        Assert.False(vm.StartAllCollectionCommand.CanExecute(null));
        var duplicateCalled = false;
        await vm.StartAutomaticReceptionAsync(_ => { duplicateCalled = true; return Task.FromResult(true); });
        Assert.False(duplicateCalled);
        restore.SetResult(true);
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, session.ConnectCalls);
        Assert.Equal(1, session.StartCalls);
        Assert.True(vm.ConnectCommand.CanExecute(null));
    }
    [Fact]
    public async Task SilentRestoreBlockedByAFixedReasonShowsThatReasonInsteadOfAskingToLogInAgain()
    {
        var session = new Session();
        using var vm = Create(session);
        const string reason = "检测到已运行的 QQ 或其他登录后端。请先手动关闭后重试；助手不会注入、结束或接管它。";

        await vm.StartAutomaticReceptionAsync(_ => throw new NapCatLoginException(reason));

        Assert.Equal(reason, vm.LastLoginRestoreFailure);
        Assert.Contains(reason, vm.WorkspaceNoticeMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(vm.ApplicationNotices, item => item.Text == "QQ 需要重新登录");
        Assert.Equal(ReceptionHealthState.Paused, vm.ReceptionHealth.State);
        Assert.Equal(0, session.ConnectCalls);
    }

    [Fact]
    public void SplashAnimationFailureNeverReplacesAnExistingStartupBanner()
    {
        using var vm = Create(new Session());
        vm.ReportStartupSyncLimitations("启动新消息核对请求结束 · 1 个新会话仅核对最近 24 小时，更早历史未补查。");

        vm.ReportStartupAnimationFailure("开屏动画未能正常载入，已跳过；本地资料未受影响。");

        Assert.Contains("仅核对最近 24 小时", vm.WorkspaceNoticeMessage, StringComparison.Ordinal);
        Assert.Contains(vm.ApplicationNotices, item => item.Text.Contains("开屏动画", StringComparison.Ordinal));
        Assert.Contains(vm.ApplicationNotices, item => item.Text.Contains("仅核对最近 24 小时", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("启动新消息核对请求结束 · 42/57 个会话（不代表 QQ 历史完整）")]
    [InlineData("启动新消息核对尚未完成；已有归档保留，可重试或离线进入。\n未完成 1 个会话：测试课程群。")]
    public void StartupSyncResultExpiresWithoutClearingTheNoticeLogOrNewerPersistentBanner(string result)
    {
        using var vm = Create(new Session());
        const string warning = "QQ 后台清理未能确认，已按已有归档进入。";
        vm.ReportStartupSyncLimitations(result);

        Assert.True(vm.WorkspaceNoticeAutoDismiss);
        vm.DismissTransientWorkspaceNotice();
        Assert.False(vm.HasWorkspaceNotice);
        Assert.Contains(vm.ApplicationNotices, item => item.Text == result);

        vm.ReportStartupSyncLimitations(result);
        vm.ReportStartupSyncLimitations(warning, autoDismiss: false);
        vm.DismissTransientWorkspaceNotice();

        Assert.False(vm.WorkspaceNoticeAutoDismiss);
        Assert.Equal(warning, vm.WorkspaceNoticeMessage);
    }

    [Fact]
    public void RecordStartupNoticeLogsToSidebarOnlyAndClearsTransientStartupBanner()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.ConfigureReceptionPreference(true, _ => { });
        session.EmitHistory(new DesktopHistoryProgress(DesktopHistoryPhase.Failed, 1, 10, 1, HistoryFailureCode.SourceTimeout));
        Assert.True(vm.HasWorkspaceNotice);

        const string summary = "启动新消息核对请求结束 · 51/61 个会话（不代表 QQ 历史完整）";
        vm.RecordStartupNotice(summary);

        Assert.False(vm.HasWorkspaceNotice);
        Assert.Contains(vm.ApplicationNotices, item => item.Text == summary);
    }

    [Fact]
    public async Task StartupCloseCancelsSilentRestoreWithoutConnecting()
    {
        var session = new Session();
        using var vm = Create(session);
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = vm.StartAutomaticReceptionAsync(async token =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return true;
        }, cancellation.Token);
        await entered.Task;
        cancellation.Cancel();
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, session.ConnectCalls);
        Assert.Equal(0, session.StartCalls);
        Assert.True(vm.AutoReceiveEnabled);
    }
    [Fact]
    public async Task StartupCancellationAlsoReachesTheActualReceiverStartStage()
    {
        var session = new Session();
        using var vm = Create(session);
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StartHandler = async token =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        var pending = vm.StartAutomaticReceptionAsync(_ => Task.FromResult(true), cancellation.Token);
        await entered.Task;
        cancellation.Cancel();
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, session.ConnectCalls);
        Assert.Equal(1, session.StartCalls);
        Assert.True(vm.AutoReceiveEnabled);
    }
    [Fact]
    public void OfflineStartupPausesThisRunWithoutSavingTheReceivePreference()
    {
        var session = new Session();
        using var vm = Create(session);
        var saves = new List<bool>();
        vm.ConfigureReceptionPreference(true, saves.Add);
        vm.PauseReceptionForStartupOffline();
        Assert.True(vm.AutoReceiveEnabled);
        Assert.Empty(saves);
        Assert.Equal(1, session.StopReceptionCalls);
        Assert.Contains("已有归档", vm.WorkspaceNoticeMessage);
        session.EmitHealth(new(ReceptionHealthState.Receiving), "QQ 收件通道已连接。");
        Assert.Equal(ReceptionHealthState.Paused, vm.ReceptionHealth.State);
        Assert.Equal("○ QQ 未连接", vm.ConnectionStatus);
        session.EmitPlainStatus("先前队列中的连接成功");
        Assert.Equal("○ QQ 未连接", vm.ConnectionStatus);
    }
    [Fact]
    public async Task OfflineChoiceRejectsLateLoginEvenIfTheSourceIgnoresCancellation()
    {
        var session = new Session();
        using var vm = Create(session);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = vm.StartAutomaticReceptionAsync(_ => release.Task);
        vm.PauseReceptionForStartupOffline();
        release.SetResult(true);
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, session.ConnectCalls);
        Assert.Equal(0, session.StartCalls);
        Assert.True(vm.AutoReceiveEnabled);
    }
    [Fact]
    public async Task OldStartCannotStopANewerEnabledStart()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.ConfigureReceptionPreference(false, null);
        await Execute(vm.ConnectCommand);
        var old = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StartHandler = _ => session.StartCalls == 1 ? old.Task : newer.Task;
        vm.AutoReceiveEnabled = true;
        var oldTask = vm.ReceptionPreferenceTask;
        vm.AutoReceiveEnabled = false;
        vm.AutoReceiveEnabled = true;
        var newTask = vm.ReceptionPreferenceTask;
        newer.SetResult();
        await newTask.WaitAsync(TimeSpan.FromSeconds(3));
        var stops = session.StopReceptionCalls;
        old.SetResult();
        await oldTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.AutoReceiveEnabled);
        Assert.Equal(stops, session.StopReceptionCalls);
    }
    [Fact]
    public void PausingHistoryDoesNotDisableAutomaticReception()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.PauseHistoryCommand.Execute(null);
        Assert.True(vm.AutoReceiveEnabled);
        Assert.Equal(0, session.StopReceptionCalls);
    }
    [Fact]
    public async Task PartialStartupHistoryCanEnterWithoutDisconnectingHealthyReception()
    {
        var session = new Session();
        using var vm = Create(session);
        var saves = new List<bool>();
        vm.ConfigureReceptionPreference(true, saves.Add);
        await Execute(vm.ConnectCommand);
        session.EmitHealth(new(ReceptionHealthState.Receiving, HasPotentialGap: true), "QQ 收件通道已连接。");
        Assert.True(vm.HasWorkspaceNotice);
        Assert.True(vm.ContinueStartupWithLiveReception("合成历史区段待补查"));
        Assert.Equal(ReceptionHealthState.Receiving, vm.ReceptionHealth.State);
        Assert.True(vm.ReceptionHealth.HasPotentialGap);
        Assert.True(vm.AutoReceiveEnabled);
        Assert.Empty(saves);
        Assert.Equal(0, session.StopReceptionCalls);
        Assert.False(vm.HasWorkspaceNotice);
        Assert.False(vm.WorkspaceNoticeIsError);
        Assert.False(vm.CanRetrySyncFromNotice);
        Assert.Contains(vm.ApplicationNotices, notice => notice.Text.Contains("实时收件继续", StringComparison.Ordinal) &&
            notice.Text.Contains("合成历史区段待补查", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NewReceptionFailureStillShowsABannerAfterAcknowledgedStartupEntry()
    {
        var session = new Session();
        using var vm = Create(session);
        var saves = new List<bool>();
        vm.ConfigureReceptionPreference(true, saves.Add);
        await Execute(vm.ConnectCommand);
        session.EmitHealth(new(ReceptionHealthState.Receiving, HasPotentialGap: true), "QQ 已连接，合成启动缺口待补查。");
        Assert.True(vm.ContinueStartupWithLiveReception("已在开屏确认的历史缺口"));
        Assert.False(vm.HasWorkspaceNotice);

        session.EmitHealth(new(ReceptionHealthState.Failed, HasPotentialGap: true), "QQ 发生新的归档写入失败，请检查 D 盘。");

        Assert.True(vm.HasWorkspaceNotice);
        Assert.True(vm.WorkspaceNoticeIsError);
        Assert.Contains("新的归档写入失败", vm.WorkspaceNoticeMessage);
        Assert.Equal(ReceptionHealthState.Failed, vm.ReceptionHealth.State);
        Assert.True(vm.AutoReceiveEnabled);
        Assert.Empty(saves);
        Assert.Equal(0, session.StopReceptionCalls);
        Assert.Contains(vm.ApplicationNotices, notice => notice.Text.Contains("已在开屏确认的历史缺口", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AcknowledgedStartupHistoryFailureIsQuietButALaterHistoryFailureShowsAgain()
    {
        var session = new Session();
        using var vm = Create(session);
        var saves = new List<bool>();
        vm.ConfigureReceptionPreference(true, saves.Add);
        await Execute(vm.ConnectCommand);
        session.EmitHealth(new(ReceptionHealthState.Receiving), "QQ 收件通道已连接。");
        Assert.False(vm.HasWorkspaceNotice);
        var failed = new DesktopHistoryProgress(DesktopHistoryPhase.Failed, 31, 702, 3, HistoryFailureCode.SourceTimeout);
        session.EmitHistory(failed);
        var originalBanner = vm.WorkspaceNoticeMessage;
        Assert.True(vm.HasWorkspaceNotice);
        Assert.Contains("SourceTimeout", originalBanner);

        Assert.True(vm.ContinueStartupWithLiveReception("本次启动有三个历史区段未完成，已确认继续收件"));

        Assert.False(vm.HasWorkspaceNotice);
        Assert.False(vm.WorkspaceNoticeIsError);
        Assert.Same(failed, vm.HistoryProgress);
        Assert.Equal(ReceptionHealthState.Receiving, vm.ReceptionHealth.State);
        Assert.False(vm.ReceptionHealth.HasPotentialGap);
        Assert.Contains(vm.ApplicationNotices, notice => notice.Text == failed.DisplayText);
        Assert.Contains(vm.ApplicationNotices, notice => notice.Text.Contains("三个历史区段未完成", StringComparison.Ordinal));
        Assert.True(vm.AutoReceiveEnabled);
        Assert.Empty(saves);
        Assert.Equal(0, session.StopReceptionCalls);

        // A later manual source attempt publishes Starting before its own failure,
        // even when it reports the same page counts and typed code as startup did.
        session.EmitHistory(new(DesktopHistoryPhase.Starting));
        session.EmitHistory(failed);

        Assert.True(vm.HasWorkspaceNotice);
        Assert.True(vm.WorkspaceNoticeIsError);
        Assert.Equal(originalBanner, vm.WorkspaceNoticeMessage);
        Assert.Equal(ReceptionHealthState.Receiving, vm.ReceptionHealth.State);
        Assert.True(vm.AutoReceiveEnabled);
        Assert.Empty(saves);
        Assert.Equal(0, session.StopReceptionCalls);
    }

    [Fact]
    public async Task LaterConversationCompletionDoesNotPreventAcknowledgingTheEarlierFailureBanner()
    {
        var session = new Session();
        using var vm = Create(session);
        await Execute(vm.ConnectCommand);
        session.EmitHealth(new(ReceptionHealthState.Receiving), "QQ 收件通道已连接。");
        var failed = new DesktopHistoryProgress(DesktopHistoryPhase.Failed, 31, 702, 3, HistoryFailureCode.SourceTimeout);
        session.EmitHistory(failed);
        var originalBanner = vm.WorkspaceNoticeMessage;
        var completed = new DesktopHistoryProgress(DesktopHistoryPhase.Completed, 2, 50);
        session.EmitHistory(completed);
        Assert.Same(completed, vm.HistoryProgress);
        Assert.Equal(originalBanner, vm.WorkspaceNoticeMessage);

        Assert.True(vm.ContinueStartupWithLiveReception("先前会话的未完成区段已在开屏确认"));

        Assert.False(vm.HasWorkspaceNotice);
        Assert.Same(completed, vm.HistoryProgress);
        Assert.Contains(vm.ApplicationNotices, notice => notice.Text == failed.DisplayText);
        Assert.Contains(vm.ApplicationNotices, notice => notice.Text.Contains("先前会话的未完成区段", StringComparison.Ordinal));
        Assert.Equal(ReceptionHealthState.Receiving, vm.ReceptionHealth.State);
        Assert.Equal(0, session.StopReceptionCalls);

        session.EmitHistory(failed);
        Assert.True(vm.HasWorkspaceNotice);
        Assert.True(vm.WorkspaceNoticeIsError);
        Assert.Equal(originalBanner, vm.WorkspaceNoticeMessage);
    }

    [Fact]
    public async Task AcknowledgingStartupGapDoesNotClearANewerUnrelatedRuntimeError()
    {
        var session = new Session();
        using var vm = Create(session);
        await Execute(vm.ConnectCommand);
        session.EmitHealth(new(ReceptionHealthState.Receiving, HasPotentialGap: true), "QQ 已连接，启动历史待补查。");
        session.EmitHistory(new(DesktopHistoryPhase.Failed, 31, 702, 3, HistoryFailureCode.SourceTimeout));
        vm.ReportUnexpectedUiFailure(new InvalidOperationException("Synthetic detail must not be displayed."));
        var unrelatedError = vm.WorkspaceNoticeMessage;
        Assert.Contains("界面处理时发生意外错误", unrelatedError);

        Assert.True(vm.ContinueStartupWithLiveReception("仅确认历史缺口"));

        Assert.True(vm.HasWorkspaceNotice);
        Assert.True(vm.WorkspaceNoticeIsError);
        Assert.Equal(unrelatedError, vm.WorkspaceNoticeMessage);
        Assert.DoesNotContain("Synthetic", vm.WorkspaceNoticeMessage);
        Assert.Equal(0, session.StopReceptionCalls);
    }

    [Fact]
    public async Task PartialStartupEntryCannotPretendPausedReceptionIsConnected()
    {
        var session = new Session();
        using var vm = Create(session);
        await Execute(vm.ConnectCommand);
        session.EmitHealth(new(ReceptionHealthState.Paused), "合成暂停");
        Assert.False(vm.ContinueStartupWithLiveReception("缺口"));
        vm.AutoReceiveEnabled = false;
        Assert.False(vm.ContinueStartupWithLiveReception("缺口"));
        Assert.False(vm.AutoReceiveEnabled);
    }

    [Fact]
    public async Task TurningOffDuringSilentRestorePreventsLateConnection()
    {
        var session = new Session();
        using var vm = Create(session);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = vm.StartAutomaticReceptionAsync(_ => release.Task);
        vm.AutoReceiveEnabled = false;
        release.SetResult(true);
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, session.ConnectCalls);
        Assert.Equal(0, session.StartCalls);
    }
    [Fact]
    public async Task DisablingPreQuestionSyncOnlyUsesExistingAuthorizedArchive()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        vm.SyncBeforeAsk = false;
        Assert.True(await vm.EnsureArchiveReadyForQuestionAsync(CancellationToken.None));
        Assert.True(vm.QuestionUsedArchivedOnly);
        Assert.Equal(0, session.EnsureCalls);
    }
    [Fact]
    public void SettingsAndNoticeFeedHaveBoundedExplicitState()
    {
        using var vm = Create(new Session());
        vm.OpenSettingsCommand.Execute(null);
        Assert.True(vm.IsSettingsVisible);
        Assert.False(vm.IsWorkspaceVisible);
        vm.CloseSettingsCommand.Execute(null);
        Assert.True(vm.IsWorkspaceVisible);
        for (var i = 0; i < 20; i++) vm.AutoReceiveEnabled = !vm.AutoReceiveEnabled;
        Assert.InRange(vm.ApplicationNotices.Count, 1, 6);
    }
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void PersistedSwitchParsesWithoutChangingOtherConsent(bool enabled)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("{\"schema\":\"qq-ai-client-preferences/v1\",\"autoReceive\":" + (enabled ? "true" : "false") + "}");
        Assert.Equal(enabled, ClientPreferences.ParseAutoReceive(bytes));
    }
    [Fact]
    public void DuplicatePreferenceCannotSilentlyEnableReception()
    {
        var bytes = """{"schema":"qq-ai-client-preferences/v1","autoReceive":false,"autoReceive":true}"""u8.ToArray();
        Assert.Throws<InvalidDataException>(() => ClientPreferences.ParseAutoReceive(bytes));
    }
    private static MainWindowViewModel Create(Session session) => new(new LocalMessageQueryService(new Store()),
        session.Catalog.Select(item => new GroupOptionViewModel(item)),
        new TimeRangeViewModel(Start, Start.AddDays(10), TimeZoneInfo.Utc, allowSampleFallback: false),
        liveSession: session, autoAuthorizeSelectedScope: true);
    private static async Task Execute(AsyncRelayCommand command)
    {
        Assert.True(command.CanExecute(null));
        command.Execute(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!command.CanExecute(null)) await Task.Delay(1, timeout.Token);
    }
    private sealed class Store : IMessageQueryStore { public IReadOnlyList<CanonicalMessage> SnapshotMessages() => []; }
    private sealed class Session : IConversationDesktopSession, IAutomaticReceptionSession, IArchiveFullRecheckSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public IReadOnlyList<DesktopGroup> Catalog { get; } = [new("10001", "合成课程群")];
        public event Action<DesktopSessionStatus>? StatusChanged;
        public void EmitHealth(DesktopReceptionHealth health, string message) =>
            StatusChanged?.Invoke(new(true, message, "合成收件状态", ReceptionHealth: health));
        public void EmitPlainStatus(string message) => StatusChanged?.Invoke(new(true, message, "合成历史状态"));
        public void EmitHistory(DesktopHistoryProgress history) =>
            StatusChanged?.Invoke(new(true, "合成历史任务状态", "收件继续", HistoryProgress: history));
        public event Action<IReadOnlyList<DesktopGroup>>? CatalogChanged { add { } remove { } }
        public int StartCalls { get; private set; }
        public int StopReceptionCalls { get; private set; }
        public int ConnectCalls { get; private set; }
        public int RefreshCalls { get; private set; }
        public int RecheckCalls { get; private set; }
        public int EnsureCalls { get; private set; }
        public Func<CancellationToken, Task> StartHandler { get; set; } = _ => Task.CompletedTask;
        public IReadOnlyList<DesktopGroup> GetCachedConversations() => Catalog;
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken token)
        { ConnectCalls++; StatusChanged?.Invoke(new(true, "已连接", "待收件")); return Task.FromResult(Catalog); }
        public Task StartAllCollectionAsync(CancellationToken token) { StartCalls++; return StartHandler(token); }
        public void StopAutomaticReception() => StopReceptionCalls++;
        public void StopCollection() => StopReceptionCalls++;
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset start, DateTimeOffset end, CancellationToken token) => Task.CompletedTask;
        public Task<DesktopInboxPage> ReadInboxPageAsync(string key, string? cursor, CancellationToken token) => Task.FromResult(new DesktopInboxPage([], null));
        public Task<ArchiveRangeReadiness> EnsureArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset start, DateTimeOffset end, CancellationToken token)
        { EnsureCalls++; return Task.FromResult(ArchiveRangeReadiness.Ready); }
        public Task<ArchiveRangeReadiness> RefreshArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset start, DateTimeOffset end, CancellationToken token)
        { RefreshCalls++; return Task.FromResult(ArchiveRangeReadiness.Ready); }
        public Task<ArchiveRangeReadiness> RecheckArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset start, DateTimeOffset end, CancellationToken token)
        { RecheckCalls++; return Task.FromResult(ArchiveRangeReadiness.Ready); }
    }
}
