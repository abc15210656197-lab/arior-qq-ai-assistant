using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelMonitorTests
{
    [Fact]
    public void ModelActivityHub_tracks_concurrent_calls_materials_streaming_abort_and_rate_limits()
    {
        var hub = new ModelActivityHub();
        var acadReq = new AiRequest(
            "gpt-6.1-terra",
            "整理学业通知并提取日程待办。",
            [new AiEvidence("m1", "明晚18:30在新教202开展健雄自习室答疑。", "2026级健雄书院通知群 · 赵老师")])
        {
            IsAcademicExtraction = true,
            AcademicGroupName = "2026级健雄书院通知群",
            WorkspaceMemory = "南京大学 2026 级技术科学试验班。",
            DynamicContextMemory = "群聊背景用于理解当前消息\n{\"knowledge_card\":\"健雄自习室=新教202/204\"}",
            AcademicExistingItems = [new AiAcademicExistingItem("m0", "item-1", "m0", "微积分作业", "Task", "微积分", null, null)]
        };
        var memReq = new AiRequest(
            "gpt-6.1-terra",
            "提炼群聊背景与知识卡。",
            [new AiEvidence("m1", "明晚18:30在新教202开展健雄自习室答疑。", "2026级健雄书院通知群 · 赵老师")])
        {
            IsAcademicMemoryLearning = true,
            IsAcademicGroupBackground = true,
            AcademicGroupName = "2026级健雄书院通知群",
            WorkspaceMemory = "南京大学 2026 级技术科学试验班。",
            DynamicContextMemory = "群聊背景用于理解当前消息\n{\"derived_group_background\":\"官方通知群\"}"
        };

        using var acadLease = hub.BeginCall(TokenAuditProvider.CodexCli, acadReq, "gpt-6.1-terra", "medium",
            4200, 1800, 600, null, false, true, CancellationToken.None, out var acadToken);
        using var memLease = hub.BeginCall(TokenAuditProvider.CodexCli, memReq, "gpt-6.1-terra", "low",
            2800, 1200, 400, null, false, true, CancellationToken.None, out var memToken);

        var activeSnap = hub.GetSnapshot();
        Assert.Equal(2, activeSnap.ActiveCallCount);
        Assert.Contains(activeSnap.ActiveCalls, c => c.Planet == ModelPlanetKind.Academic && c.Materials.Any(m => m.Kind == ModelMaterialKind.Dedup));
        Assert.Contains(activeSnap.ActiveCalls, c => c.Planet == ModelPlanetKind.Memory && c.Materials.Any(m => m.Kind == ModelMaterialKind.Profile));

        acadLease.ReportProgress(new AiStreamingProgress(0, "") { Stage = "模型正在思考", ReasoningDelta = "正在核对时间地点…" });
        acadLease.ReportProgress(new AiStreamingProgress(14, "{\"items\":[{}]}"));

        // Per-call abort cancels ONLY the targeted call's effective token.
        Assert.True(hub.AbortCall(memLease.CallId));
        Assert.True(memToken.IsCancellationRequested);
        Assert.False(acadToken.IsCancellationRequested);
        memLease.CompleteCancelled();

        var afterAbort = hub.GetSnapshot();
        Assert.Single(afterAbort.ActiveCalls);
        Assert.Contains("正在核对时间地点", afterAbort.ActiveCalls[0].ReasoningText, StringComparison.Ordinal);
        Assert.Contains("{\"items\"}".Replace("}", ""), afterAbort.ActiveCalls[0].OutputText, StringComparison.Ordinal);

        // Rate-limit failure flips top Star health to rate-limited, then a succeeding call clears it.
        var retryAt = DateTimeOffset.UtcNow.AddMinutes(15);
        acadLease.CompleteFailed(new LocalAiException("rate_limited", "请求频率或额度受限") { RetryAtUtc = retryAt, IsAccountQuota = true });
        var limited = hub.GetSnapshot();
        Assert.Empty(limited.ActiveCalls);
        Assert.True(limited.IsRateLimited);
        Assert.Equal(retryAt, limited.RateLimitRetryAtUtc);
        Assert.Equal(2, limited.RecentCalls.Count);

        using var recoveryLease = hub.BeginCall(TokenAuditProvider.CodexCli, acadReq, "gpt-6.1-terra", "medium",
            1000, 500, 200, null, false, false, CancellationToken.None, out _);
        recoveryLease.CompleteSucceeded(new AiCompletion("{\"ok\":true}", AiCompletionStatus.Completed, "stop")
        {
            Usage = new AiTokenUsage(500, 80, 580) { CachedInputTokens = 300 }
        });
        var recovered = hub.GetSnapshot();
        Assert.False(recovered.IsRateLimited);
        Assert.Equal(3, recovered.RecentCalls.Count);
        Assert.Equal("{\"ok\":true}", recovered.RecentCalls[0].OutputText);
    }

    [Fact]
    public void ModelActivityHub_bounds_recent_history_to_80_calls()
    {
        var hub = new ModelActivityHub();
        var req = new AiRequest("gpt-6.1-terra", "测试", [new AiEvidence("m1", "内容", "测试群")]);
        for (var i = 0; i < 95; i++)
        {
            using var lease = hub.BeginCall(TokenAuditProvider.CodexCli, req, "gpt-6.1-terra", null,
                400, 200, 100, null, false, false, CancellationToken.None, out _);
            lease.CompleteSucceeded(new AiCompletion($"ok-{i}", AiCompletionStatus.Completed, "stop"));
        }
        var snap = hub.GetSnapshot();
        Assert.Equal(ModelActivityHub.MaximumRecentCalls, snap.RecentCalls.Count);
        Assert.Equal("ok-94", snap.RecentCalls[0].OutputText);
    }

    // Invoked inside GroupMemoryManagementRenderTests.WpfHost so Application resources are loaded.
    internal static void AssertModelMonitorWindowRendersAndControls()
    {
        var now = DateTimeOffset.UtcNow;
        var hub = new ModelActivityHub();
        var acadReq = new AiRequest(
            "gpt-6.1-terra",
            "整理学业通知并核对查重清单。",
            [
                new AiEvidence("m1", "【健雄自习室预告】明晚 18:30-20:30 在新教202与204开放，设微积分/线代/智c/信物答疑。", "2026级健雄书院通知群 · 赵老师"),
                new AiEvidence("m2", "以上同学成功报名秋游活动，请尽快加入活动QQ群。", "2026级健雄书院通知群 · 杜元丰")
            ])
        {
            IsAcademicExtraction = true,
            AcademicGroupName = "2026级健雄书院通知群",
            WorkspaceMemory = "南京大学 2026 级技术科学试验班，健雄书院。",
            DynamicContextMemory = "群聊背景用于理解当前消息\n{\"knowledge_card\":\"健雄自习室=新教202/204\"}",
            AcademicExistingItems = [new AiAcademicExistingItem("m0", "i1", "m0", "微积分第六章作业", "Task", "微积分", null, null)]
        };
        var memReq = new AiRequest(
            "gpt-6.1-terra",
            "增量提炼群聊背景与知识卡。",
            [new AiEvidence("m1", "【健雄自习室预告】明晚 18:30-20:30 在新教202与204开放。", "2026级健雄书院通知群 · 赵老师")])
        {
            IsAcademicMemoryLearning = true,
            IsAcademicGroupBackground = true,
            AcademicGroupName = "2026级健雄书院通知群",
            WorkspaceMemory = "南京大学 2026 级技术科学试验班，健雄书院。",
            DynamicContextMemory = "群聊背景用于理解当前消息\n{\"derived_group_background\":\"官方通知群\"}"
        };

        var mergedRateLimit = new AcademicProcessingRunRecord(
            "run-rl-1", now.AddMinutes(-25), now.AddMinutes(-4),
            AcademicProcessingRunMode.Official, "g1", "2026级健雄书院通知群", "gpt-6.1-terra",
            AcademicProcessingRunStatus.Failed, 2, 0, 0, 0, 0, "模型请求频率或额度受限，稍后自动重试。",
            [new AcademicProcessingRunEntry("m1", now.AddMinutes(-30), "赵老师", "自习室通知", AcademicProcessingEntryOutcome.Failed, "额度受限", [])])
        {
            ConsecutiveRepeatCount = 5
        };

        var workflow = new AcademicWorkflowSnapshot(true, DateTimeOffset.UnixEpoch, ["g1"], [], 2, 0, true, true, null, 1);
        var source = new MonitorTestDrawerSource(new AcademicDrawerSnapshot(workflow, [new("g1", "2026级健雄书院通知群")], "整理中", false)
        {
            ProcessingLedger = [mergedRateLimit],
            ProcessingLiveState = new AcademicProcessingLiveState(true, "2026级健雄书院通知群", "模型核对中", now.AddSeconds(-15), 2, [])
        });

        // 1. AcademicDrawer hides the retired LedgerTab from user navigation.
        var drawer = new AcademicDrawer(source);
        var ledgerTab = Assert.IsType<ToggleButton>(drawer.FindName("LedgerTab"));
        Assert.Equal(Visibility.Collapsed, ledgerTab.Visibility);
        drawer.Detach();

        // 2. MainWindow embeds ModelMonitorView directly inside the purple shell and updates capsule state.
        using var mainVm = new MainWindowViewModel(
            new LocalMessageQueryService(new InMemoryMessageCatalog()), [],
            new(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(7), TimeZoneInfo.Utc));
        var mainWindow = new MainWindow
        {
            DataContext = mainVm,
            Width = 1280,
            Height = 800,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        try
        {
            mainWindow.ConfigureAcademicDrawer(source);
            mainWindow.ConfigureModelMonitor(hub);
            mainWindow.Show();
            FlushDispatcher();

            var capsuleText = Assert.IsType<TextBlock>(mainWindow.FindName("ModelMonitorCapsuleText"));
            Assert.Equal("监控", capsuleText.Text);
            Assert.False(mainWindow.IsModelMonitorOpen);

            using var l1 = hub.BeginCall(TokenAuditProvider.CodexCli, acadReq, "gpt-6.1-terra", "medium",
                12400, 6200, 2100, null, false, true, CancellationToken.None, out var t1);
            using var l2 = hub.BeginCall(TokenAuditProvider.CodexCli, memReq, "gpt-6.1-terra", "low",
                7800, 3100, 1100, null, false, true, CancellationToken.None, out _);
            l1.ReportProgress(new AiStreamingProgress(0, "") { Stage = "模型核对中", ReasoningDelta = "正在识别自习室时间与地点，并与 1 项已存作业比对去重…" });
            l1.ReportProgress(new AiStreamingProgress(38, "{\"decisions\":[{\"action\":\"create\"}]}"));
            FlushDispatcher();
            Assert.Equal("监控 · 2", capsuleText.Text);

            // 3. Open embedded ModelMonitorView inside MainWindow and verify rendering, demo scenarios, tabs, and live abort.
            mainWindow.OpenModelMonitor();
            FlushDispatcher();
            mainWindow.UpdateLayout();
            FlushDispatcher();
            Assert.True(mainWindow.IsModelMonitorOpen);

            var monitor = Assert.IsType<ModelMonitorView>(mainWindow.FindName("ModelMonitorPanel"));
            var headerSummary = Assert.IsType<TextBlock>(monitor.FindName("HeaderSummaryText"));
            Assert.Contains("进行中 2", headerSummary.Text, StringComparison.Ordinal);

            // Switch through built-in debug demo scenarios without mutating live ModelActivityHub.
            monitor.SelectDemoScenario("dual");
            FlushDispatcher();
            monitor.UpdateLayout();
            FlushDispatcher();
            Assert.True(monitor.IsDemoMode);
            Assert.Equal(2, hub.GetSnapshot().ActiveCallCount);

            // Optional real WPF visual capture of MainWindow + embedded ModelMonitorView in dual mode.
            var capturePath = Environment.GetEnvironmentVariable("ARIOR_CAPTURE_MONITOR_PNG");
            if (!string.IsNullOrWhiteSpace(capturePath) && mainWindow.Content is FrameworkElement rootElement)
            {
                var dir = Path.GetDirectoryName(capturePath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                var rtb = new RenderTargetBitmap(
                    Math.Max(1, (int)Math.Ceiling(rootElement.ActualWidth)),
                    Math.Max(1, (int)Math.Ceiling(rootElement.ActualHeight)),
                    96, 96, PixelFormats.Pbgra32);
                rtb.Render(rootElement);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                using var fs = File.Create(capturePath);
                encoder.Save(fs);
            }

            monitor.SelectDemoScenario("triple");
            FlushDispatcher();
            Assert.Contains("进行中 3", headerSummary.Text, StringComparison.Ordinal);

            monitor.SelectDemoScenario("ratelimit");
            FlushDispatcher();
            var focusTitle = Assert.IsType<TextBlock>(monitor.FindName("FocusTitleText"));
            Assert.DoesNotContain("恒星", focusTitle.Text, StringComparison.Ordinal);

            // Return to live data and test History/Control tabs + real abort.
            monitor.SelectDemoScenario("live");
            FlushDispatcher();
            Assert.False(monitor.IsDemoMode);

            var historyTab = Assert.IsType<RadioButton>(monitor.FindName("HistoryTabButton"));
            historyTab.IsChecked = true;
            FlushDispatcher();
            var historyHost = Assert.IsType<StackPanel>(monitor.FindName("HistoryListHost"));
            Assert.NotEmpty(historyHost.Children);

            var controlTab = Assert.IsType<RadioButton>(monitor.FindName("ControlTabButton"));
            controlTab.IsChecked = true;
            FlushDispatcher();
            Assert.Equal(Visibility.Visible, Assert.IsType<StackPanel>(monitor.FindName("ControlPanel")).Visibility);

            var liveTab = Assert.IsType<RadioButton>(monitor.FindName("LiveTabButton"));
            liveTab.IsChecked = true;
            FlushDispatcher();
            var abortBtn = Assert.IsType<Button>(monitor.FindName("FocusPrimaryActionButton"));
            Assert.Equal("中止调用", abortBtn.Content);
            abortBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, abortBtn));
            Assert.True(t1.IsCancellationRequested);

            // Close button returns cleanly to MainWindow workspace.
            var closeBtn = Assert.IsType<Button>(monitor.FindName("HeaderCloseButton"));
            closeBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, closeBtn));
            Assert.False(mainWindow.IsModelMonitorOpen);
        }
        finally
        {
            mainWindow.Close();
        }
    }

    private static void FlushDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private sealed class MonitorTestDrawerSource(AcademicDrawerSnapshot snapshot) : IAcademicDrawerSource
    {
        public event Action? Changed;
        public AcademicDrawerSnapshot GetSnapshot() => snapshot;
        public Task EnableAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
        public Task EnableCommunityAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
        public Task SetPausedAsync(bool paused) { Changed?.Invoke(); return Task.CompletedTask; }
        public Task ImportPreviewAsync() => Task.CompletedTask;
        public Task RetryAsync() => Task.CompletedTask;
        public Task RefreshAsync() => Task.CompletedTask;
        public Task RecheckItemAsync(string itemId) => Task.CompletedTask;
        public Task SaveAsync(AcademicDrawerDraft draft) => Task.CompletedTask;
        public Task SetCompletedAsync(string itemId, bool completed) => Task.CompletedTask;
        public Task ResolveReviewAsync(string itemId, bool accept) => Task.CompletedTask;
        public Task OpenEvidenceAsync(AcademicSource source) => Task.CompletedTask;
        public Task<AcademicProfileDiscovery?> DiscoverProfileAsync() => Task.FromResult<AcademicProfileDiscovery?>(null);
        public Task SaveProfileAsync(AcademicProfile profile) => Task.CompletedTask;
        public Task KeepItemAsync(string itemId) => Task.CompletedTask;
    }
}
