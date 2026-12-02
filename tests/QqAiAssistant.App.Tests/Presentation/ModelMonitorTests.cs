using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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
    public void Planet_spring_settles_without_overshoot_at_different_frame_rates()
    {
        static (double Position, double Velocity) Travel(int frames)
        {
            var position = 0.0;
            var velocity = 0.0;
            for (var i = 0; i < frames; i++)
            {
                var next = ModelMonitorCanvas.AdvanceSpring(position, velocity, 150.0, 17.0, 0.5 / frames);
                Assert.InRange(next.Position, position, 150.0);
                (position, velocity) = next;
            }
            return (position, velocity);
        }

        var at60Hz = Travel(30);
        var at120Hz = Travel(60);
        Assert.Equal(at60Hz.Position, at120Hz.Position, 8);
        Assert.Equal(at60Hz.Velocity, at120Hz.Velocity, 8);
        Assert.InRange(at60Hz.Position, 149.5, 150.0);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(880)]
    public void Detail_stays_near_its_ball_on_either_side(int x)
    {
        var anchor = new Point(x, 300);
        var viewport = new Rect(12, 12, 976, 676);
        var bounds = Assert.IsType<Rect>(ModelMonitorView.FindNearbyBounds(anchor, 26, viewport, new Size(320, 270), []));
        Assert.True(viewport.Contains(bounds));
        AssertNearAnchor(bounds, anchor);
        Assert.Equal(x < 500, bounds.Left + bounds.Width / 2 < 500);
    }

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

    [Fact]
    public void ModelActivityHub_extracts_group_name_from_learning_context_and_builds_plain_summaries()
    {
        var hub = new ModelActivityHub();
        var req = new AiRequest(
            "gpt-6.1-terra",
            "提炼群聊背景。",
            [
                new AiEvidence("r1", "请问转专业笔试大纲什么时候发？",
                    "{\"record_kind\":\"message\",\"record_scope\":\"current\",\"sent_at\":\"2026-12-01T10:15:00Z\"}")
                {
                    QqMessageSources = [new("g9", "2026级转专业交流群", "m1")],
                    AcademicLearningContext = "{\"original_sources\":[{\"group_id\":\"g9\",\"group_name\":\"2026级转专业交流群\",\"sender\":\"张三\",\"source_sent_at\":\"2026-12-01T10:15:00Z\"}]}"
                }
            ])
        {
            IsAcademicMemoryLearning = true,
            IsAcademicGroupBackground = true,
            DynamicContextMemory = "{\"user_confirmed_clarifications\":null,\"user_group_note\":null}"
        };

        using var lease = hub.BeginCall(TokenAuditProvider.CodexCli, req, "gpt-6.1-terra", "medium",
            3200, 1200, 400, null, false, true, CancellationToken.None, out _);

        var active = Assert.Single(hub.GetSnapshot().ActiveCalls);
        Assert.Equal("2026级转专业交流群", active.Title);

        var bgMat = Assert.Single(active.Materials, m => m.Kind == ModelMaterialKind.GroupBackground);
        Assert.Contains("空模板", bgMat.EffectivePlainSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("user_confirmed_clarifications", bgMat.EffectivePlainSummary, StringComparison.Ordinal);
        Assert.Contains("user_confirmed_clarifications", bgMat.PreviewText, StringComparison.Ordinal);

        var msgMat = Assert.Single(active.Materials, m => m.Kind == ModelMaterialKind.QqMessages);
        Assert.Contains("2026级转专业交流群", msgMat.EffectivePlainSummary, StringComparison.Ordinal);
        Assert.Equal(["m1"], Assert.Single(msgMat.QqMessageGroups).MessageIds);
        Assert.DoesNotContain("record_scope", msgMat.EffectivePlainSummary, StringComparison.Ordinal);

        var plainLive = ModelActivityHub.FormatPlainLiveOutput(
            "[{\"topic\":\"用途\",\"summary\":\"群内交流转专业与大类分流\",\"kind\":\"context\"");
        Assert.NotNull(plainLive);
        Assert.Contains("【用途】群内交流转专业与大类分流", plainLive!, StringComparison.Ordinal);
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
            var monitorHost = Assert.IsType<Grid>(mainWindow.FindName("ModelMonitorHost"));
            var canvas = Assert.IsType<ModelMonitorCanvas>(monitor.FindName("OrbitCanvas"));
            var detailHost = Assert.IsType<Canvas>(monitor.FindName("OrbitDetailHost"));
            var headerSummary = Assert.IsType<TextBlock>(monitor.FindName("HeaderSummaryText"));
            Assert.Contains("进行中 2", headerSummary.Text, StringComparison.Ordinal);

            var pageTabs = Assert.IsType<StackPanel>(monitor.FindName("MonitorPageTabs"));
            Assert.Equal(new[] { "实时监控", "整理流水" }, pageTabs.Children.OfType<RadioButton>().Select(tab => (string)tab.Content));
            var simulationBar = Assert.IsType<Border>(monitor.FindName("DemoScenarioBar"));
            var testMode = Assert.IsType<Button>(monitor.FindName("TestModeButton"));
            Assert.False(simulationBar.IsVisible);
            Assert.True(testMode.IsVisible);
            Assert.Equal("测试模式", testMode.Content);
            var shortcut = Assert.IsType<Button>(monitor.FindName("MemoryLane"));
            var memoryLaneStatus = Assert.IsType<TextBlock>(monitor.FindName("MemoryStatusSummary"));
            Assert.Empty(detailHost.Children);
            Assert.Null(monitor.FindName("FocusTitleText"));
            canvas.SettleLayoutForTest();
            var academicSelection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic, CallId: l1.CallId);
            var memorySelection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Memory, CallId: l2.CallId);
            var originalPlanet = canvas.GetSelectionAnchor(academicSelection).Center;
            var distantPlanet = canvas.GetSelectionAnchor(memorySelection).Center;
            var academic = monitor.OpenDetail(academicSelection);
            canvas.SettleLayoutForTest();
            mainWindow.UpdateLayout();
            AssertNearAnchor(DetailBounds(academic), originalPlanet);
            Assert.Equal(originalPlanet, canvas.GetSelectionAnchor(academicSelection).Center);
            var stream = Assert.IsType<Expander>(academic.FindName("StreamExpander"));
            var preview = Assert.IsType<TextBlock>(academic.FindName("StreamPreviewText"));
            var streamBody = Assert.IsType<TextBox>(academic.FindName("StreamBodyText"));
            Assert.NotEmpty(memoryLaneStatus.Text);
            Assert.False(stream.IsExpanded);
            Assert.True(preview.IsVisible);
            Assert.Contains("已收到模型返回", preview.Text, StringComparison.Ordinal);
            Assert.StartsWith("【实时输出】", streamBody.Text, StringComparison.Ordinal);

            var materialRows = Assert.IsType<StackPanel>(academic.FindName("MaterialsListHost"));
            var materialRow = Assert.IsType<Border>(materialRows.Children[0]);
            var materialStack = Assert.IsType<StackPanel>(materialRow.Child);
            var materialHeader = Assert.IsType<DockPanel>(materialStack.Children[0]);
            var details = Assert.IsType<Border>(materialStack.Children[1]);
            materialHeader.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            Assert.True(details.IsVisible);
            var detailsBody = Assert.IsType<StackPanel>(details.Child);
            var rawButton = Assert.IsType<Button>(detailsBody.Children[1]);
            rawButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, rawButton));
            var raw = Assert.IsType<Border>(detailsBody.Children[2]);
            Assert.True(raw.IsVisible);
            mainWindow.UpdateLayout();
            FlushDispatcher();
            var scroll = Assert.IsType<ScrollViewer>(academic.FindName("MonitorInspectorScroll"));
            var offset = scroll.VerticalOffset;
            l1.ReportProgress(new AiStreamingProgress(0, "") { Stage = "模型核对输出中", ReasoningDelta = "继续核对地点。" });
            FlushDispatcher();
            Assert.Same(materialRow, materialRows.Children[0]);
            Assert.True(raw.IsVisible);
            Assert.Equal(offset, scroll.VerticalOffset);
            rawButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, rawButton));
            materialHeader.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            Assert.False(details.IsVisible);

            l2.ReportProgress(new AiStreamingProgress(26, "已找到自习室的群聊背景。"));
            FlushDispatcher();
            Assert.Equal("已有输出", memoryLaneStatus.Text);
            var memoryAnchor = canvas.GetSelectionAnchor(memorySelection).Center;
            shortcut.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, shortcut));
            var memory = monitor.OpenDetail(memorySelection);
            mainWindow.UpdateLayout();
            FlushDispatcher();
            Assert.Equal("群聊记忆", Assert.IsType<TextBlock>(memory.FindName("FocusTitleText")).Text);
            var memoryPreview = Assert.IsType<TextBlock>(memory.FindName("StreamPreviewText"));
            var memoryStream = Assert.IsType<Expander>(memory.FindName("StreamExpander"));
            Assert.True(memoryPreview.IsVisible);
            Assert.Equal("已找到自习室的群聊背景。", memoryPreview.Text);
            memoryStream.IsExpanded = true;
            FlushDispatcher();
            Assert.False(memoryPreview.IsVisible);
            Assert.True(preview.IsVisible);
            memoryStream.IsExpanded = false;
            Assert.Equal(2, detailHost.Children.Count);
            AssertNearAnchor(DetailBounds(memory), memoryAnchor);
            Assert.False(DetailBounds(academic).IntersectsWith(DetailBounds(memory)));
            canvas.SettleLayoutForTest();
            Assert.Equal(originalPlanet, canvas.GetSelectionAnchor(academicSelection).Center);
            Assert.Equal(distantPlanet, canvas.GetSelectionAnchor(memorySelection).Center);
            foreach (var box in new[] { DetailBounds(academic), DetailBounds(memory) })
            {
                foreach (var selection in new[] { academicSelection, memorySelection })
                {
                    var node = canvas.GetSelectionAnchor(selection);
                    var nearestX = Math.Clamp(node.Center.X, box.Left, box.Right);
                    var nearestY = Math.Clamp(node.Center.Y, box.Top, box.Bottom);
                    Assert.True((node.Center - new Point(nearestX, nearestY)).Length >= node.Radius);
                }
            }
            var panelCapturePath = Environment.GetEnvironmentVariable("ARIOR_CAPTURE_MONITOR_PNG");
            if (!string.IsNullOrWhiteSpace(panelCapturePath) && mainWindow.Content is FrameworkElement rootForPanels)
            {
                WaitForMonitorMotion();
                SaveElementPng(rootForPanels, Path.Combine(Path.GetDirectoryName(panelCapturePath)!, "wpf-monitor-overlay.png"));
            }
            var orbitHost = Assert.IsType<Grid>(monitor.FindName("OrbitHost"));
            orbitHost.Width = 345;
            orbitHost.Height = 370;
            mainWindow.UpdateLayout();
            FlushDispatcher();
            WaitForMonitorMotion();
            Assert.Same(memory.Parent, Assert.Single(detailHost.Children.Cast<UIElement>()));
            Assert.Null(VisualTreeHelper.GetParent(Assert.IsType<Border>(academic.Parent)));
            var closeDetail = Assert.IsType<Button>(memory.FindName("CloseDetailButton"));
            closeDetail.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, closeDetail));
            WaitForMonitorMotion();
            Assert.Empty(detailHost.Children);
            orbitHost.ClearValue(FrameworkElement.WidthProperty);
            orbitHost.ClearValue(FrameworkElement.HeightProperty);
            mainWindow.UpdateLayout();

            // Verify 16px top-left geometric clip is applied cleanly to the right galaxy host.
            var galaxyClipHost = Assert.IsType<Grid>(monitor.FindName("GalaxyClipHost"));
            Assert.NotNull(galaxyClipHost.Clip);

            testMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, testMode));
            Assert.True(simulationBar.IsVisible);
            Assert.Equal("退出测试", testMode.Content);
            Assert.Equal(0, canvas.ActivePlanetNodeCount);
            monitor.ExecuteFocusAction(("refresh", "", ModelPlanetKind.Academic));
            Assert.Equal(0, source.RefreshCalls);
            Assert.IsType<RadioButton>(monitor.FindName("DemoDualRadio")).IsChecked = true;
            FlushDispatcher();
            monitor.UpdateLayout();
            FlushDispatcher();
            Assert.True(monitor.IsDemoMode);
            Assert.Equal(2, hub.GetSnapshot().ActiveCallCount);

            // Verify window resize snaps planet/material positions immediately on the same layout pass (zero lag).
            // The demo change just closed the open panes. Start the resize check from the settled full width.
            canvas.SettleLayoutForTest();
            var beforePos = canvas.GetNodePositions(ModelPlanetKind.Academic, ModelMaterialKind.GroupBackground);
            mainWindow.Width = 1020;
            mainWindow.Height = 680;
            mainWindow.UpdateLayout();
            FlushDispatcher();
            var shrunkPos = canvas.GetNodePositions(ModelPlanetKind.Academic, ModelMaterialKind.GroupBackground);
            Assert.NotEqual(beforePos.Planet.X, shrunkPos.Planet.X);
            Assert.True(shrunkPos.Planet.X < beforePos.Planet.X, "Planet should immediately snap left when window narrows.");
            mainWindow.Width = 1280;
            mainWindow.Height = 800;
            mainWindow.UpdateLayout();
            FlushDispatcher();

            // Optional real WPF visual capture of MainWindow + embedded ModelMonitorView in dual mode.
            var capturePath = Environment.GetEnvironmentVariable("ARIOR_CAPTURE_MONITOR_PNG");
            if (!string.IsNullOrWhiteSpace(capturePath) && mainWindow.Content is FrameworkElement rootElement)
            {
                SaveElementPng(rootElement, capturePath);
            }

            // Inspect a Material Planet directly: verifies plain-language Layer 1 card + collapsed Layer 2 raw expander.
            var material = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Material, Material: ModelMaterialKind.GroupBackground));
            FlushDispatcher();
            monitor.UpdateLayout();
            FlushDispatcher();
            var matPanel = Assert.IsType<StackPanel>(material.FindName("MaterialFocusPanel"));
            var matPlain = Assert.IsType<TextBlock>(material.FindName("MaterialPlainSummaryText"));
            var matRawExpander = Assert.IsType<Expander>(material.FindName("MaterialRawExpander"));
            Assert.Equal(Visibility.Visible, matPanel.Visibility);
            Assert.Contains("健雄书院", matPlain.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("derived_group_background", matPlain.Text, StringComparison.Ordinal);
            Assert.False(matRawExpander.IsExpanded);
            AssertInspectorKeepsTextWidth(material, matPlain, matRawExpander);

            if (!string.IsNullOrWhiteSpace(capturePath) && mainWindow.Content is FrameworkElement rootForMaterial)
            {
                var matCapturePath = Path.Combine(Path.GetDirectoryName(capturePath)!, "wpf-monitor-material.png");
                SaveElementPng(rootForMaterial, matCapturePath);
            }

            monitor.SelectDemoScenario("split3");
            canvas.SettleLayoutForTest();
            FlushDispatcher();
            monitor.UpdateLayout();
            FlushDispatcher();
            Assert.Equal(3, canvas.ActivePlanetNodeCount);
            Assert.Equal(5, canvas.PlanetNodeCount);
            var splitCoords = canvas.GetActivePlanetPositions();
            Assert.Equal(3, splitCoords.Length);
            Assert.True(splitCoords[1].X - splitCoords[0].X > 140, "Split planets 1 & 2 should separate cleanly across the galaxy.");
            Assert.True(splitCoords[2].X - splitCoords[1].X > 140, "Split planets 2 & 3 should separate cleanly across the galaxy.");
            var parallel = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Memory));
            var splitHost = Assert.IsType<StackPanel>(parallel.FindName("SplitCallsHost"));
            Assert.Equal(Visibility.Visible, splitHost.Visibility);
            Assert.Equal(3, splitHost.Children.Count);
            var splitCard = splitHost.Children[0];
            monitor.RefreshInspectors();
            Assert.Same(splitCard, splitHost.Children[0]);
            if (!string.IsNullOrWhiteSpace(capturePath) && mainWindow.Content is FrameworkElement rootForSplit)
            {
                var splitCapturePath = Path.Combine(Path.GetDirectoryName(capturePath)!, "wpf-monitor-split3.png");
                SaveElementPng(rootForSplit, splitCapturePath);
            }

            var splitClose = Assert.IsType<Button>(parallel.FindName("CloseDetailButton"));
            splitClose.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, splitClose));
            WaitForMonitorMotion();
            var qq = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Material, Material: ModelMaterialKind.QqMessages));
            mainWindow.UpdateLayout();
            WaitForMonitorMotion();
            var qqRows = Assert.IsType<StackPanel>(qq.FindName("MaterialQqGroupsHost"));
            Assert.Equal(3, qqRows.Children.Count);
            Assert.All(qqRows.Children.Cast<FrameworkElement>(), row => Assert.IsType<Button>(row));
            Assert.All(qqRows.Children.Cast<FrameworkElement>(), ModelMonitorSourceRowsTests.AssertQqGroupRowIsReadable);
            Assert.InRange(DetailBounds(qq).Height, 100, 185);
            Assert.False(Assert.IsType<TextBlock>(qq.FindName("FocusMetaText")).IsVisible);
            Assert.False(Assert.IsType<Button>(qq.FindName("MaterialBackToPlanetButton")).IsVisible);
            if (!string.IsNullOrWhiteSpace(capturePath) && mainWindow.Content is FrameworkElement rootForQq)
                SaveElementPng(rootForQq, Path.Combine(Path.GetDirectoryName(capturePath)!, "monitor-qq-groups.png"));

            monitor.SelectDemoScenario("triple");
            FlushDispatcher();
            Assert.Contains("进行中 3", headerSummary.Text, StringComparison.Ordinal);

            monitor.SelectDemoScenario("ratelimit");
            FlushDispatcher();
            var star = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Star));
            var focusTitle = Assert.IsType<TextBlock>(star.FindName("FocusTitleText"));
            Assert.DoesNotContain("恒星", focusTitle.Text, StringComparison.Ordinal);
            var starRows = Assert.IsType<StackPanel>(star.FindName("StarPlanetsList"));
            var firstStar = starRows.Children[0];
            monitor.RefreshInspectors();
            Assert.Same(firstStar, starRows.Children[0]);

            // Return to live data and test History/Control tabs + real abort.
            testMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, testMode));
            FlushDispatcher();
            Assert.False(monitor.IsDemoMode);
            Assert.False(simulationBar.IsVisible);
            Assert.Equal("测试模式", testMode.Content);

            Assert.Null(monitor.FindName("HistoryTabButton"));
            Assert.Null(monitor.FindName("ControlTabButton"));
            Assert.True(Assert.IsType<StackPanel>(monitor.FindName("ControlPanel")).IsVisible);
            Assert.True(shortcut.IsVisible);
            // Group memory must be an explicit action button, NOT a misleading persistent toggle switch.
            Assert.Null(monitor.FindName("GroupMemoryRunningToggle"));
            var memActionBtn = Assert.IsType<Button>(monitor.FindName("GroupMemoryActionButton"));
            Assert.Equal("立即更新群记忆", memActionBtn.Content);
            if (!string.IsNullOrWhiteSpace(capturePath) && mainWindow.Content is FrameworkElement rootForControl)
            {
                var ctrlCapturePath = Path.Combine(Path.GetDirectoryName(capturePath)!, "wpf-monitor-control.png");
                SaveElementPng(rootForControl, ctrlCapturePath);
            }

            var liveDetail = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Planet,
                Planet: ModelPlanetKind.Academic, CallId: l1.CallId));
            var abortBtn = Assert.IsType<Button>(liveDetail.FindName("FocusPrimaryActionButton"));
            Assert.Equal("中止调用", abortBtn.Content);
            abortBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, abortBtn));
            Assert.True(t1.IsCancellationRequested);

            var ledgerTabButton = Assert.IsType<RadioButton>(monitor.FindName("MonitorLedgerPageTab"));
            var livePageButton = Assert.IsType<RadioButton>(monitor.FindName("MonitorLivePageTab"));
            ledgerTabButton.IsChecked = true;
            mainWindow.UpdateLayout();
            var ledgerHost = Assert.IsType<ContentControl>(monitor.FindName("MonitorLedgerHost"));
            Assert.True(ledgerHost.RenderTransform.Value.IsIdentity);
            var legacyLedger = Assert.IsType<AcademicDrawer>(ledgerHost.Content);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                FlushDispatcher();
                return legacyLedger.SnapshotRefreshTask.IsCompleted;
            }, TimeSpan.FromSeconds(5)));
            mainWindow.UpdateLayout();
            Assert.True(legacyLedger.IsVisible);
            Assert.False(canvas.IsVisible);
            var ledgerList = Assert.IsAssignableFrom<ItemsControl>(legacyLedger.FindName("LedgerList"));
            Assert.Single(ledgerList.Items.Cast<object>());
            var memoryFilter = Assert.IsType<ToggleButton>(legacyLedger.FindName("LedgerFilterGroupMemoryButton"));
            memoryFilter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, memoryFilter));
            Assert.Empty(ledgerList.Items.Cast<object>());
            var failedFilter = Assert.IsType<ToggleButton>(legacyLedger.FindName("LedgerFilterFailedButton"));
            failedFilter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, failedFilter));
            Assert.Single(ledgerList.Items.Cast<object>());
            livePageButton.IsChecked = true;
            Assert.False(legacyLedger.IsVisible);
            Assert.True(canvas.IsVisible);
            Assert.True(Assert.IsType<Grid>(monitor.FindName("LiveGalaxyPanel")).RenderTransform.Value.IsIdentity);
            ledgerTabButton.IsChecked = true;
            Assert.Same(legacyLedger, ledgerHost.Content);
            Assert.True(failedFilter.IsChecked == true);
            if (!string.IsNullOrWhiteSpace(capturePath) && mainWindow.Content is FrameworkElement rootForLedger)
            {
                WaitForMonitorMotion();
                mainWindow.UpdateLayout();
                FlushDispatcher();
                SaveElementPng(rootForLedger, Path.Combine(Path.GetDirectoryName(capturePath)!, "wpf-monitor-legacy-ledger.png"));
            }
            var closeLedger = Assert.IsType<Button>(legacyLedger.FindName("CloseDrawerButton"));
            closeLedger.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, closeLedger));
            Assert.False(mainWindow.IsModelMonitorOpen);
            if (SystemParameters.ClientAreaAnimation) Assert.False(monitorHost.IsHitTestVisible);
            mainWindow.OpenModelMonitor();
            WaitForMonitorMotion(() => monitor.MonitorSidebarRail.OpacityMask is null);
            Assert.True(mainWindow.IsModelMonitorOpen);
            Assert.True(monitorHost.IsHitTestVisible);
            Assert.Equal(1.0, monitorHost.Opacity);
            Assert.Same(legacyLedger, ledgerHost.Content);

            // Close button returns cleanly to MainWindow workspace.
            var closeBtn = Assert.IsType<Button>(monitor.FindName("HeaderCloseButton"));
            closeBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, closeBtn));
            Assert.False(mainWindow.IsModelMonitorOpen);
            WaitForMonitorMotion(() => monitorHost.Visibility == Visibility.Collapsed);
            Assert.Equal(Visibility.Collapsed, monitorHost.Visibility);
            Assert.Equal(1.0, monitorHost.Opacity);
        }
        finally
        {
            mainWindow.Close();
        }
    }

    private static void AssertInspectorKeepsTextWidth(ModelMonitorDetails detail, TextBlock summary, Expander raw)
    {
        var scroll = Assert.IsType<ScrollViewer>(detail.FindName("MonitorInspectorScroll"));
        var surface = Assert.IsType<Border>(detail.Parent);
        var height = surface.Height;
        var maxHeight = scroll.MaxHeight;
        try
        {
            // Start with room for the summary, then cross the scrollbar threshold by opening the actual raw input.
            surface.Height = 640;
            surface.UpdateLayout();
            scroll.MaxHeight = Math.Ceiling(scroll.ExtentHeight + scroll.Padding.Top + scroll.Padding.Bottom) + 2;
            surface.UpdateLayout();
            Assert.Equal(0, scroll.ScrollableHeight);
            var textWidth = summary.ActualWidth;
            var textHeight = summary.ActualHeight;
            var viewportWidth = scroll.ViewportWidth;
            Assert.True(textWidth > 0);
            var bar = Assert.IsType<ScrollBar>(scroll.Template.FindName("PART_VerticalScrollBar", scroll));
            Assert.False(bar.IsHitTestVisible);
            raw.IsExpanded = true;
            surface.UpdateLayout();
            Assert.True(scroll.ScrollableHeight > 0);
            Assert.True(bar.IsHitTestVisible);
            Assert.Equal(viewportWidth, scroll.ViewportWidth, 2);
            Assert.Equal(textWidth, summary.ActualWidth, 2);
            Assert.Equal(textHeight, summary.ActualHeight, 2);
            scroll.ScrollToEnd();
            surface.UpdateLayout();
            Assert.True(scroll.VerticalOffset > 0);
            Assert.Equal(textWidth, summary.ActualWidth, 2);
            raw.IsExpanded = false;
            surface.UpdateLayout();
            Assert.Equal(0, scroll.ScrollableHeight);
            Assert.Equal(textWidth, summary.ActualWidth, 2);
        }
        finally
        {
            raw.IsExpanded = false;
            scroll.MaxHeight = maxHeight;
            surface.Height = height;
            surface.UpdateLayout();
        }
    }

    private static Rect DetailBounds(ModelMonitorDetails detail)
    {
        var surface = Assert.IsType<Border>(detail.Parent);
        return new Rect(Canvas.GetLeft(surface), Canvas.GetTop(surface), surface.Width, surface.Height);
    }

    private static void AssertNearAnchor(Rect bounds, Point anchor)
    {
        var nearest = new Point(Math.Clamp(anchor.X, bounds.Left, bounds.Right), Math.Clamp(anchor.Y, bounds.Top, bounds.Bottom));
        Assert.InRange((nearest - anchor).Length, 0.1, 100);
    }

    private static void SaveElementPng(FrameworkElement element, string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var rtb = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(element.ActualWidth)),
            Math.Max(1, (int)Math.Ceiling(element.ActualHeight)),
            96, 96, PixelFormats.Pbgra32);
        rtb.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    private static void FlushDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void WaitForMonitorMotion(Func<bool>? until = null)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var frame = new DispatcherFrame();
        var deadline = Environment.TickCount64 + 3000;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(until is null ? 520 : 10) };
        timer.Tick += (_, _) =>
        {
            if (until is not null && !until() && Environment.TickCount64 < deadline) return;
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        if (until is not null) Assert.True(until(), "监控页面过渡未结束。");
    }

    private sealed class MonitorTestDrawerSource(AcademicDrawerSnapshot snapshot) : IAcademicDrawerSource
    {
        public event Action? Changed;
        public int RefreshCalls { get; private set; }
        public AcademicDrawerSnapshot GetSnapshot() => snapshot;
        public Task EnableAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
        public Task EnableCommunityAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
        public Task SetPausedAsync(bool paused) { Changed?.Invoke(); return Task.CompletedTask; }
        public Task ImportPreviewAsync() => Task.CompletedTask;
        public Task RetryAsync() => Task.CompletedTask;
        public Task RefreshAsync() { RefreshCalls++; return Task.CompletedTask; }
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
