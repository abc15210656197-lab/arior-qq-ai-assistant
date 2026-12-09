using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class LedgerOptimizationTests
{
    // Run from GroupMemoryManagementRenderTests, which owns the one WPF Application and its resources.
    internal static void AssertLedgerHeadingAndHeroMessages()
    {
        var now = new DateTimeOffset(2026, 11, 27, 4, 0, 0, TimeSpan.Zero);
        var activeMsg1 = new AcademicProcessingLiveMessage("m-live-1", "g1", "线代课程群", now.AddMinutes(-2), "王老师", "本周五晚 7 点交第六章习题", 1);
        var activeMsg2 = new AcademicProcessingLiveMessage("m-live-2", "g1", "线代课程群", now.AddMinutes(-1), "助教", "提交到教学立方", 0);
        var failedRun = new AcademicProcessingRunRecord("run-fail", now.AddMinutes(-20), now.AddMinutes(-19),
            AcademicProcessingRunMode.Official, "g1", "线代课程群", "gpt-6.1-terra", AcademicProcessingRunStatus.Failed,
            1, 0, 0, 0, 0, "请求超时",
            [new AcademicProcessingRunEntry("m-f1", now.AddMinutes(-21), "老师", "原文", AcademicProcessingEntryOutcome.Failed, "超时", [])]);
        var okRun = new AcademicProcessingRunRecord("run-ok", now.AddMinutes(-10), now.AddMinutes(-9),
            AcademicProcessingRunMode.Official, "g1", "线代课程群", "gpt-6.1-terra", AcademicProcessingRunStatus.Succeeded,
            1, 1, 0, 0, 0, null,
            [new AcademicProcessingRunEntry("m-o1", now.AddMinutes(-11), "老师", "下周一小测", AcademicProcessingEntryOutcome.Created, null, ["小测"])]);
        var assistedRun = okRun with { Id = "run-assisted", ReviewRequestCount = 1 };

        var workflow = new AcademicWorkflowSnapshot(true, DateTimeOffset.UnixEpoch, ["g1"], [], 2, 0, true, true, null, 1);
        var source = new StaticDrawerSource(new AcademicDrawerSnapshot(workflow, [new("g1", "线代课程群")], "整理中", false)
        {
            ProcessingLedger = [okRun, assistedRun, failedRun],
            ProcessingLiveState = new AcademicProcessingLiveState(true, "线代课程群", "模型正在提炼并核对本批 2 条通知", now.AddSeconds(-12), 2, [])
            {
                ActiveMessages = [activeMsg1, activeMsg2],
                ActiveMessageTotalCount = 2
            }
        });

        var drawer = new AcademicDrawer(source);
        var window = new Window
        {
            Content = drawer, Width = 960, Height = 760,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Left = -10000, Top = -10000
        };
        try
        {
            window.Show();
            Drain(drawer.SnapshotRefreshTask);

            var ledgerTab = Assert.IsType<ToggleButton>(drawer.FindName("LedgerTab"));
            ledgerTab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, ledgerTab));
            Flush();

            // Header must NOT include "(N 批失败)".
            var heading = Assert.IsType<TextBlock>(drawer.FindName("ChecklistHeading"));
            Assert.Equal("整理流水 · 3 批", heading.Text);
            Assert.DoesNotContain("失败", heading.Text, StringComparison.Ordinal);

            // Verify WPF data binding actually applies green / orange / red left halos to rendered run cards!
            var ledgerList = Assert.IsType<ListBox>(drawer.FindName("LedgerList"));
            ledgerList.UpdateLayout();
            Flush();
            var halos = FindDescendants<AcademicCardHaloSurface>(ledgerList).ToArray();
            Assert.True(halos.Length >= 3, $"Expected at least 3 rendered halo surfaces, got {halos.Length}.");
            Assert.Equal(AcademicCardTone.LedgerSuccess, halos[0].Tone);
            Assert.Equal(AcademicCardTone.LedgerAssisted, halos[1].Tone);
            Assert.Equal(AcademicCardTone.LedgerFailed, halos[2].Tone);
            var greenCore = Assert.IsType<RadialGradientBrush>(halos[0].Background).GradientStops[0].Color;
            var orangeCore = Assert.IsType<RadialGradientBrush>(halos[1].Background).GradientStops[0].Color;
            var redCore = Assert.IsType<RadialGradientBrush>(halos[2].Background).GradientStops[0].Color;
            Assert.True(greenCore.G > greenCore.R && greenCore.G > greenCore.B, $"Expected green core, got {greenCore}");
            Assert.True(orangeCore.R > orangeCore.G && orangeCore.G > orangeCore.B, $"Expected orange core, got {orangeCore}");
            Assert.True(redCore.R > redCore.G + 40 && redCore.R > redCore.B + 40, $"Expected red core, got {redCore}");

            // Active hero card displays the concrete messages currently being summarized (collapsed by default) and uses breathing blue halo.
            var heroHalo = Assert.IsType<AcademicCardHaloSurface>(drawer.FindName("LedgerHeroHalo"));
            Assert.Equal(AcademicCardTone.LedgerProcessing, heroHalo.Tone);
            var heroPanel = Assert.IsType<StackPanel>(drawer.FindName("LedgerHeroMessagesPanel"));
            var heroExpander = Assert.IsType<Expander>(drawer.FindName("LedgerHeroMessagesExpander"));
            var heroHeader = Assert.IsType<TextBlock>(drawer.FindName("LedgerHeroMessagesHeader"));
            var heroList = Assert.IsType<ItemsControl>(drawer.FindName("LedgerHeroMessageList"));
            Assert.Equal(Visibility.Visible, heroPanel.Visibility);
            Assert.False(heroExpander.IsExpanded);
            Assert.Contains("2 条", heroHeader.Text, StringComparison.Ordinal);
            Assert.Equal(2, heroList.Items.Count);
            var firstLive = Assert.IsType<AcademicDrawer.LedgerLiveMessageViewModel>(heroList.Items[0]);
            Assert.Contains("王老师", firstLive.HeaderLabel, StringComparison.Ordinal);
            Assert.Contains("本周五晚 7 点交第六章习题", firstLive.TextPreview, StringComparison.Ordinal);
            heroExpander.IsExpanded = true;

            // Quiet waiting state displays buffered waiting messages (with group name when multiple groups wait).
            var liveNow = DateTimeOffset.UtcNow;
            var waitMsg1 = new AcademicProcessingLiveMessage("m-w1", "g1", "线代课程群", liveNow.AddSeconds(-30), "助教", "课件已更新", 0);
            var waitMsg2 = new AcademicProcessingLiveMessage("m-w2", "g2", "大物通知群", liveNow.AddSeconds(-20), "班长", "实验报告周五交", 0);
            source.Snapshot = new AcademicDrawerSnapshot(workflow, [new("g1", "线代课程群"), new("g2", "大物通知群")], "静默等待", false)
            {
                ProcessingLedger = [okRun, failedRun],
                ProcessingLiveState = new AcademicProcessingLiveState(false, null, null, null, 2,
                    [
                        new AcademicQuietWaitingGroup("g1", "线代课程群", 1, liveNow.AddMinutes(8)),
                        new AcademicQuietWaitingGroup("g2", "大物通知群", 1, liveNow.AddMinutes(8))
                    ])
                {
                    QuietWaitingMessages = [waitMsg1, waitMsg2],
                    OfficialBuffer = new AcademicOfficialBufferState(2, 2, liveNow.AddMinutes(-2), liveNow.AddSeconds(-20),
                        liveNow.AddMinutes(8), liveNow.AddMinutes(18), liveNow.AddMinutes(8), 60)
                }
            };
            source.RaiseChanged();
            Flush();
            Drain(drawer.SnapshotRefreshTask);

            var heroTitle = Assert.IsType<TextBlock>(drawer.FindName("LedgerHeroTitle"));
            var heroMeta = Assert.IsType<TextBlock>(drawer.FindName("LedgerHeroMeta"));
            var heroSubtitle = Assert.IsType<TextBlock>(drawer.FindName("LedgerHeroSubtitle"));
            Assert.Equal("官方群缓冲区等待中", heroTitle.Text);
            Assert.Contains("缓冲区 2 条 · 来自 2 个群 · 冷静期中", heroMeta.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("当前状态：", heroMeta.Text, StringComparison.Ordinal);
            Assert.Equal(Visibility.Visible, heroPanel.Visibility);
            Assert.True(heroExpander.IsExpanded);
            Assert.Contains("静默缓冲中的 2 条消息", heroHeader.Text, StringComparison.Ordinal);
            Assert.Equal(2, heroList.Items.Count);
            var firstWait = Assert.IsType<AcademicDrawer.LedgerLiveMessageViewModel>(heroList.Items[0]);
            Assert.Contains("线代课程群", firstWait.HeaderLabel, StringComparison.Ordinal);

            // Deferred startup backfill state matches sidebar phrasing without countdown bar noise.
            source.Snapshot = new AcademicDrawerSnapshot(workflow, [new("g1", "线代课程群"), new("g2", "大物通知群")], "补查中", false)
            {
                ProcessingLedger = [okRun, failedRun],
                ProcessingLiveState = new AcademicProcessingLiveState(false, null, null, null, 2,
                    [new AcademicQuietWaitingGroup("g1", "线代课程群", 2, liveNow.AddMinutes(8))])
                {
                    OfficialBuffer = new AcademicOfficialBufferState(2, 1, liveNow.AddMinutes(-2), liveNow.AddSeconds(-20),
                        liveNow.AddMinutes(8), liveNow.AddMinutes(18), liveNow.AddMinutes(8), 60, IsDeferred: true)
                }
            };
            source.RaiseChanged();
            Flush();
            Drain(drawer.SnapshotRefreshTask);
            Assert.Equal("启动补查中", heroTitle.Text);
            Assert.Contains("启动补查中，补查完成后一起打包", heroMeta.Text, StringComparison.Ordinal);
            Assert.Contains("补查期间不打包，也不按最长跨度截断", heroSubtitle.Text, StringComparison.Ordinal);

            // Sealed batch state syncs pack reason and next-buffer explanation.
            source.Snapshot = new AcademicDrawerSnapshot(workflow, [new("g1", "线代课程群")], "已打包", false)
            {
                ProcessingLedger = [okRun, failedRun],
                ProcessingLiveState = new AcademicProcessingLiveState(false, null, null, null, 3, [])
                {
                    SealedWaitingGroups = [new AcademicSealedWaitingGroup("g1", "线代课程群", 3)],
                    OfficialSealed = new AcademicOfficialSealedState(3, 1, liveNow.AddSeconds(-2),
                        AcademicOfficialSealReason.QuietSettled, 60)
                }
            };
            source.RaiseChanged();
            Flush();
            Drain(drawer.SnapshotRefreshTask);
            Assert.Equal("已打包，正在送去整理", heroTitle.Text);
            Assert.Equal("已打包 3 条 · 来自 1 个群", heroMeta.Text);
            Assert.Contains("打包（安静满 1 分钟）", heroSubtitle.Text, StringComparison.Ordinal);
            Assert.Contains("之后来的消息会进入新的缓冲区", heroSubtitle.Text, StringComparison.Ordinal);

            // Rate-limited / stalled pending state (Latest notice run Failed, IsActive = false):
            // Both hero halo and all failed cards below MUST stay static RED, never false breathing blue!
            var stalledWorkflow = new AcademicWorkflowSnapshot(true, DateTimeOffset.UnixEpoch, ["g1"], [], 12, 0, true, true, now.AddMinutes(10), 1);
            source.Snapshot = new AcademicDrawerSnapshot(stalledWorkflow, [new("g1", "线代课程群")], "受限等待重试", false)
            {
                ProcessingLedger = [failedRun, okRun],
                ProcessingLiveState = new AcademicProcessingLiveState(false, null, null, null, 12, [])
                {
                    QueuedMessageIds = ["m-f1"]
                }
            };
            source.RaiseChanged();
            Flush();
            Drain(drawer.SnapshotRefreshTask);

            Assert.Equal(AcademicCardTone.LedgerFailed, heroHalo.Tone);
            Assert.Equal(Visibility.Collapsed, heroPanel.Visibility);
            Assert.False(heroExpander.IsExpanded);
            ledgerList.UpdateLayout();
            Flush();
            var stalledHalos = FindDescendants<AcademicCardHaloSurface>(ledgerList).ToArray();
            Assert.Equal(AcademicCardTone.LedgerFailed, stalledHalos[0].Tone);
            Assert.DoesNotContain(stalledHalos, h => h.Tone == AcademicCardTone.LedgerProcessing);

            var retryFailed = Assert.IsType<Button>(drawer.FindName("LedgerHeroRetryFailedButton"));
            Assert.Equal(Visibility.Collapsed, retryFailed.Visibility);
            var failures = workflow with { Pending = 4, Failed = 4 };
            source.Snapshot = new AcademicDrawerSnapshot(failures, [new("g1", "线代课程群")], "等待手动重试", false)
            {
                ProcessingLedger = [okRun, failedRun],
                ProcessingLiveState = new AcademicProcessingLiveState(false, null, null, null, 4, [])
            };
            source.RaiseChanged();
            Flush();
            Drain(drawer.SnapshotRefreshTask);

            Assert.True(retryFailed.IsVisible && retryFailed.IsEnabled);
            Assert.Equal("重试失败通知", retryFailed.Content);
            retryFailed.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, retryFailed));
            Flush();
            Assert.Equal(1, source.TargetedRetries);
            Assert.Equal(0, source.Refreshes);

            // Idle state keeps hero compact (no duplicate message list, since latest run is right below).
            source.Snapshot = new AcademicDrawerSnapshot(
                workflow with { Pending = 0 }, [new("g1", "线代课程群")], "空闲", false)
            {
                ProcessingLedger = [okRun, failedRun],
                ProcessingLiveState = new AcademicProcessingLiveState(false, null, null, null, 0, [])
            };
            source.RaiseChanged();
            Flush();
            Drain(drawer.SnapshotRefreshTask);

            Assert.Equal(Visibility.Collapsed, heroPanel.Visibility);
            Assert.False(heroExpander.IsExpanded);
            Assert.Empty(heroList.Items);
            Assert.Equal("空闲", heroTitle.Text);
            Assert.Empty(heroMeta.Text);
            Assert.Empty(heroSubtitle.Text);
            Assert.Equal(Visibility.Collapsed, heroMeta.Visibility);
            Assert.Equal(Visibility.Collapsed, heroSubtitle.Visibility);
            Assert.Equal(Visibility.Collapsed, retryFailed.Visibility);
            Assert.Equal(2, ledgerList.Items.Count);
        }
        finally
        {
            drawer.Detach();
            window.Close();
        }
    }

    [Fact]
    public void Ledger_run_view_model_classifies_green_orange_red_tones_and_status_labels()
    {
        var now = new DateTimeOffset(2026, 11, 27, 4, 0, 0, TimeSpan.Zero);
        AcademicProcessingRunEntry Entry(string id, AcademicProcessingEntryOutcome outcome) =>
            new(id, now.AddMinutes(-5), "老师", "通知正文", outcome, null, []);

        // 1. Clean single-pass succeeded -> Green
        var clean = new AcademicProcessingRunRecord("r-clean", now, now.AddSeconds(4), AcademicProcessingRunMode.Official,
            "g1", "课程群", "gpt-6.1-terra", AcademicProcessingRunStatus.Succeeded, 1, 1, 0, 0, 0, null,
            [Entry("m1", AcademicProcessingEntryOutcome.Created)])
        { TokenUsage = new AcademicRunTokenUsage(1, 100, 20, 1, 0) };
        var cleanVm = new AcademicDrawer.LedgerRunViewModel(clean);
        Assert.Equal(AcademicCardTone.LedgerSuccess, cleanVm.CardTone);
        Assert.False(cleanVm.IsAssisted);
        Assert.False(cleanVm.IsFailed);
        Assert.Equal("已消化", cleanVm.StatusLabel);

        // 2. Repaired by program -> Orange
        var repaired = clean with { Id = "r-repair", RepairRequested = 1, RepairFixed = 1 };
        var repairedVm = new AcademicDrawer.LedgerRunViewModel(repaired);
        Assert.Equal(AcademicCardTone.LedgerAssisted, repairedVm.CardTone);
        Assert.True(repairedVm.IsAssisted);
        Assert.False(repairedVm.IsFailed);
        Assert.Equal("修复后已消化", repairedVm.StatusLabel);

        // 3. AI schedule/knowledge review -> Orange + summary includes AI复核
        var reviewed = clean with { Id = "r-review", ReviewRequestCount = 1 };
        var reviewedVm = new AcademicDrawer.LedgerRunViewModel(reviewed);
        Assert.Equal(AcademicCardTone.LedgerAssisted, reviewedVm.CardTone);
        Assert.True(reviewedVm.IsAssisted);
        Assert.Equal("复核后已消化", reviewedVm.StatusLabel);
        Assert.Contains("AI复核 1 次", reviewedVm.SummaryLabel, StringComparison.Ordinal);

        // 4. Context lookup rounds -> Orange
        var lookup = clean with { Id = "r-lookup", LookupRounds = 1 };
        var lookupVm = new AcademicDrawer.LedgerRunViewModel(lookup);
        Assert.Equal(AcademicCardTone.LedgerAssisted, lookupVm.CardTone);
        Assert.Equal("补查后已消化", lookupVm.StatusLabel);

        // 5. Partial held-back retry -> Orange
        var partialHeldBack = clean with
        {
            Id = "r-partial",
            MessageCount = 2,
            Entries = [Entry("m1", AcademicProcessingEntryOutcome.Created), Entry("m2", AcademicProcessingEntryOutcome.Failed)]
        };
        var partialVm = new AcademicDrawer.LedgerRunViewModel(partialHeldBack);
        Assert.Equal(AcademicCardTone.LedgerAssisted, partialVm.CardTone);
        Assert.True(partialVm.IsAssisted);
        Assert.False(partialVm.IsFailed);
        Assert.Equal("部分退回重试", partialVm.StatusLabel);

        // 6. All entries held back (0 succeeded) -> Red, collapsed by default
        var allHeldBack = clean with
        {
            Id = "r-all-held",
            CreatedCount = 0,
            Entries = [Entry("m1", AcademicProcessingEntryOutcome.Failed)]
        };
        var allHeldVm = new AcademicDrawer.LedgerRunViewModel(allHeldBack);
        Assert.Equal(AcademicCardTone.LedgerFailed, allHeldVm.CardTone);
        Assert.True(allHeldVm.IsFailed);
        Assert.False(allHeldVm.IsAssisted);
        Assert.False(allHeldVm.IsExpanded);
        Assert.Equal("全部退回重试", allHeldVm.StatusLabel);

        // 7. Rejected / Failed -> Red
        var rejected = clean with { Id = "r-rej", Status = AcademicProcessingRunStatus.Rejected };
        var rejectedVm = new AcademicDrawer.LedgerRunViewModel(rejected);
        Assert.Equal(AcademicCardTone.LedgerFailed, rejectedVm.CardTone);
        Assert.True(rejectedVm.IsFailed);
        Assert.Equal("未通过核验", rejectedVm.StatusLabel);
        Assert.False(rejectedVm.IsExpanded);

        var failed = clean with { Id = "r-fail", Status = AcademicProcessingRunStatus.Failed };
        var failedVm = new AcademicDrawer.LedgerRunViewModel(failed);
        Assert.Equal(AcademicCardTone.LedgerFailed, failedVm.CardTone);
        Assert.True(failedVm.IsFailed);
        Assert.Equal("未处理", failedVm.StatusLabel);
        Assert.False(failedVm.IsExpanded);
    }

    [Theory]
    [InlineData((int)AcademicCardTone.LedgerSuccess, 0x7B, 0xC0, 0x90)]
    [InlineData((int)AcademicCardTone.LedgerAssisted, 0xE5, 0xA4, 0x54)]
    [InlineData((int)AcademicCardTone.LedgerFailed, 0xDF, 0x88, 0x82)]
    public void Ledger_halo_surface_renders_expected_left_vignette_fading_into_paper_light(
        int toneValue, byte coreR, byte coreG, byte coreB)
    {
        var tone = (AcademicCardTone)toneValue;
        InSta(() =>
        {
            var surface = new AcademicCardHaloSurface { Tone = tone, Width = 520, Height = 110 };
            surface.Measure(new Size(520, 110));
            surface.Arrange(new Rect(0, 0, 520, 110));
            surface.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

            var brush = Assert.IsType<RadialGradientBrush>(surface.Background);
            Assert.True(brush.IsFrozen);
            Assert.Equal(BrushMappingMode.Absolute, brush.MappingMode);
            Assert.Equal(Color.FromRgb(coreR, coreG, coreB), brush.GradientStops[0].Color);
            Assert.Equal(Color.FromRgb(0xFF, 0xFC, 0xF6), brush.GradientStops[^1].Color);
        });
    }

    [Fact]
    public void Ledger_halo_surface_renders_breathing_blue_for_processing_tone()
    {
        InSta(() =>
        {
            var surface = new AcademicCardHaloSurface { Tone = AcademicCardTone.LedgerProcessing, Width = 520, Height = 110 };
            surface.Measure(new Size(520, 110));
            surface.Arrange(new Rect(0, 0, 520, 110));
            surface.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

            var brush = Assert.IsType<RadialGradientBrush>(surface.Background);
            Assert.Equal(BrushMappingMode.Absolute, brush.MappingMode);
            var core = brush.GradientStops[0].Color;
            Assert.True(core.B > core.R && core.B > core.G, $"Expected blue core, got {core}");
            Assert.Equal(0, brush.GradientStops[^1].Color.A);
        });
    }

    [Fact]
    public void Ledger_run_view_model_shows_breathing_blue_for_active_and_queued_retries_and_claims_newest_only()
    {
        var now = new DateTimeOffset(2026, 11, 27, 14, 0, 0, TimeSpan.Zero);
        var entry = new AcademicProcessingRunEntry("m-retry", now.AddMinutes(-10), "老师", "通知原文",
            AcademicProcessingEntryOutcome.Failed, "频率受限", []);
        var newerFailed = new AcademicProcessingRunRecord("run-new", now.AddMinutes(-2), now.AddMinutes(-1),
            AcademicProcessingRunMode.Official, "g1", "课程群", "gpt-6.1-terra", AcademicProcessingRunStatus.Failed,
            1, 0, 0, 0, 0, "429", [entry]);
        var olderDuplicate = newerFailed with { Id = "run-old", StartedAtUtc = now.AddMinutes(-20), FinishedAtUtc = now.AddMinutes(-19) };

        var processingVm = new AcademicDrawer.LedgerRunViewModel(newerFailed, AcademicDrawer.LedgerLiveRunState.Processing);
        Assert.Equal(AcademicCardTone.LedgerProcessing, processingVm.CardTone);
        Assert.True(processingVm.IsProcessing);
        Assert.Equal("重新整理中", processingVm.StatusLabel);

        var queuedVm = new AcademicDrawer.LedgerRunViewModel(newerFailed, AcademicDrawer.LedgerLiveRunState.Queued);
        Assert.Equal(AcademicCardTone.LedgerProcessing, queuedVm.CardTone);
        Assert.True(queuedVm.IsProcessing);
        Assert.Equal("排队等待中", queuedVm.StatusLabel);

        var waitingLive = new AcademicProcessingLiveState(false, null, null, null, 1, [])
        {
            QueuedMessageIds = ["m-retry"]
        };
        Assert.Empty(AcademicDrawer.ComputeRunLiveStates([newerFailed, olderDuplicate], waitingLive));

        var activeLive = new AcademicProcessingLiveState(true, "课程群", "正在整理", now, 1, [])
        {
            ActiveMessages = [new AcademicProcessingLiveMessage("m-retry", "g1", "课程群", now.AddMinutes(-10), "老师", "通知原文")]
        };
        var liveStates = AcademicDrawer.ComputeRunLiveStates([newerFailed, olderDuplicate], activeLive);
        Assert.Equal(AcademicDrawer.LedgerLiveRunState.Processing, liveStates["run-new"]);
        Assert.False(liveStates.ContainsKey("run-old"));
    }

    private static void Flush()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in FindDescendants<T>(child)) yield return nested;
        }
    }

    private static void Drain(Task task)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(5) };
        var deadline = DateTime.UtcNow.AddSeconds(10);
        timer.Tick += (_, _) => { if (task.IsCompleted || DateTime.UtcNow >= deadline) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(task.IsCompleted);
        Flush();
    }

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try { action(); }
            catch (Exception failure) { error = ExceptionDispatchInfo.Capture(failure); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA UI test timed out.");
        error?.Throw();
    }

    private sealed class StaticDrawerSource(AcademicDrawerSnapshot snapshot) : IAcademicDrawerSource
    {
        public event Action? Changed;
        internal AcademicDrawerSnapshot Snapshot { get; set; } = snapshot;
        internal int TargetedRetries { get; private set; }
        internal int Refreshes { get; private set; }
        internal void RaiseChanged() => Changed?.Invoke();
        public AcademicDrawerSnapshot GetSnapshot() => Snapshot;
        public Task EnableAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
        public Task EnableCommunityAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
        public Task SetPausedAsync(bool paused) => Task.CompletedTask;
        public Task ImportPreviewAsync() => Task.CompletedTask;
        public Task RetryAsync() => Task.CompletedTask;
        public Task RetryFailedNotificationsAsync()
        {
            TargetedRetries++;
            return Task.CompletedTask;
        }
        public Task RefreshAsync()
        {
            Refreshes++;
            return Task.CompletedTask;
        }
        public Task RecheckItemAsync(string itemId) => Task.CompletedTask;
        public Task SaveAsync(AcademicDrawerDraft draft) => Task.CompletedTask;
        public Task SetCompletedAsync(string itemId, bool completed) => Task.CompletedTask;
        public Task ResolveReviewAsync(string itemId, bool accept) => Task.CompletedTask;
        public Task OpenEvidenceAsync(AcademicSource evidence) => Task.CompletedTask;
        public Task<AcademicProfileDiscovery?> DiscoverProfileAsync() => Task.FromResult<AcademicProfileDiscovery?>(null);
        public Task SaveProfileAsync(AcademicProfile profile) => Task.CompletedTask;
        public Task KeepItemAsync(string itemId) => Task.CompletedTask;
    }
}
