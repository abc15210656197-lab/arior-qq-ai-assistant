using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

/// <summary>
/// IAcademicDrawerSource.GetSnapshot runs inside the workflow controller's lock. Called on the UI thread it froze the
/// window for seconds while a background reader held that lock. These checks stand a gate in for the lock.
/// </summary>
public sealed class AcademicSnapshotOffUiThreadTests
{
    [Fact]
    public void Schedule_peek_reads_off_the_ui_thread_and_applies_only_the_latest_current_rows() => InSta(() =>
    {
        var uiThread = Environment.CurrentManagedThreadId;
        var first = new GatedSource(Unconnected("合成"));
        var second = new GatedSource(new AcademicDrawerSnapshot(new(true, DateTimeOffset.UnixEpoch, [], [TomorrowNotice()],
            0, 0, true, true, null, 1), [], "合成", false));
        IAcademicDrawerSource? current = null;
        var applied = new List<MainWindow.AcademicSchedulePeekRow[]>();
        var peek = new MainWindow.AcademicSchedulePeekRefresh(Dispatcher.CurrentDispatcher, () => current, () => true, applied.Add);

        // Hidden peek, or a drawer covering it: nothing is read.
        peek.Request();
        Assert.Equal(0, first.Reads);

        current = first;
        peek.Request();
        Drain(peek.Pending);
        Assert.Equal(7, Assert.Single(applied).Length);

        // A burst during a blocked read causes one more read and one apply; the dispatcher stays free meanwhile.
        first.Close();
        peek.Request();
        PumpUntil(() => first.Reads == 2);
        for (var index = 0; index < 10; index++) peek.Request();
        AssertDispatcherResponds();
        first.Open();
        Drain(peek.Pending);
        Assert.Equal(3, first.Reads);
        Assert.Equal(2, applied.Count);

        // The drawer opened during the read: its rows are not applied.
        first.Close();
        peek.Request();
        PumpUntil(() => first.Reads == 4);
        current = null;
        first.Open();
        Drain(peek.Pending);
        Assert.Equal(2, applied.Count);

        // Reconfigured during the read: the old source's rows are dropped, the new source's rows applied.
        current = first;
        first.Close();
        peek.Request();
        PumpUntil(() => first.Reads == 5);
        current = second;
        peek.Request();
        first.Open();
        Drain(peek.Pending);
        Assert.Equal(1, second.Reads);
        Assert.Equal(3, applied.Count);
        Assert.Contains(applied[^1], row => row.ItemCountLabel == "1项");

        // A failed read keeps the rows already shown and is observed off the dispatcher.
        second.Fail = true;
        peek.Request();
        Drain(peek.Pending);
        Assert.Equal(2, second.Reads);
        Assert.Equal(3, applied.Count);
        Assert.DoesNotContain(first.ReadThreads.Concat(second.ReadThreads), id => id == uiThread);
    });

    [Fact]
    public void Memory_control_reads_snapshots_off_the_dispatcher_and_starts_the_command_on_it() => InSta(() =>
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var uiThread = Environment.CurrentManagedThreadId;
        var source = new GatedSource(new AcademicDrawerSnapshot(new(true, DateTimeOffset.UnixEpoch, [], [], 0, 0, true, true, null, 1),
            [], "合成", false) { IsBuildingGroupBackgrounds = true, AllVisibleGroups = [new("g1", "合成课程群")] });
        var router = new MemoryControlRouter(source, "test");
        source.Close();

        // As MemoryControlService does: the router runs in a Background dispatcher operation.
        var reply = dispatcher.InvokeAsync(() => router.HandleAsync(new JsonObject
            { ["tool"] = "arior_pause_memory", ["arguments"] = new JsonObject() }), DispatcherPriority.Background).Task.Unwrap();
        PumpUntil(() => source.Reads == 1);
        AssertDispatcherResponds();
        Assert.False(reply.IsCompleted);
        Assert.Null(source.PauseThread);
        source.Open();

        var data = Settle(reply)["structuredContent"]!.AsObject();
        Assert.True(data["accepted"]!.GetValue<bool>());
        // The synthetic pause finished at once; the status read after the start already reports that.
        Assert.Equal("completed", data["status"]!["last_control_command"]!["state"]!.GetValue<string>());
        Assert.Equal(uiThread, source.PauseThread);
        Assert.Equal(2, source.Reads);
        Assert.DoesNotContain(source.ReadThreads, id => id == uiThread);
    });

    internal static void AssertMonitorCoalescesLightweightSnapshotReads() => AsInApplication(() =>
    {
        var uiThread = Environment.CurrentManagedThreadId;
        var source = new GatedSource(MonitorMemory("初始进度")) { CaptureBeforeGate = true };
        var replacement = new GatedSource(MonitorMemory("新来源进度"));
        var monitor = new ModelMonitorView { Visibility = Visibility.Collapsed };
        var hub = new ModelActivityHub();
        var window = new Window
        {
            Content = monitor, Width = 900, Height = 600, WindowStyle = WindowStyle.None,
            ShowInTaskbar = false, ShowActivated = false, Left = -10000, Top = -10000
        };
        var progress = Assert.IsType<TextBlock>(monitor.FindName("QueueDetailText"));
        var shown = new List<string>();
        var text = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
        EventHandler record = (_, _) => shown.Add(progress.Text);
        text.AddValueChanged(progress, record);
        try
        {
            window.Show();
            monitor.Configure(hub, source, null);
            source.RaiseChanged();
            Flush();
            Assert.Equal(0, source.Reads);

            monitor.Visibility = Visibility.Visible;
            PumpUntil(() => progress.Text == "初始进度");
            Assert.Equal(1, source.Reads);

            source.Close();
            source.RaiseChanged();
            PumpUntil(() => source.Reads == 2);
            for (var index = 0; index < 10; index++) source.RaiseChanged();
            Flush();
            AssertDispatcherResponds();
            Assert.Equal(2, source.Reads);
            source.Snapshot = MonitorMemory("尾随进度");
            source.Open();
            PumpUntil(() => progress.Text == "尾随进度");
            Assert.Equal(3, source.Reads);

            source.Snapshot = MonitorMemory("隐藏前旧进度");
            source.Close();
            source.RaiseChanged();
            PumpUntil(() => source.Reads == 4);
            monitor.Visibility = Visibility.Collapsed;
            source.Snapshot = MonitorMemory("重显最新进度");
            source.RaiseChanged();
            Flush();
            Assert.Equal(4, source.Reads);
            monitor.Visibility = Visibility.Visible;
            source.Open();
            PumpUntil(() => progress.Text == "重显最新进度");
            Assert.Equal(5, source.Reads);
            Assert.DoesNotContain("隐藏前旧进度", shown);

            source.Snapshot = MonitorMemory("旧来源迟到进度");
            source.Close();
            source.RaiseChanged();
            PumpUntil(() => source.Reads == 6);
            monitor.Configure(hub, replacement, null);
            Flush();
            Assert.Equal(0, replacement.Reads);
            source.Open();
            PumpUntil(() => progress.Text == "新来源进度");
            Assert.Equal(1, replacement.Reads);
            Assert.DoesNotContain("旧来源迟到进度", shown);
            Assert.Equal(0, source.FullReads);
            Assert.Equal(0, replacement.FullReads);
            Assert.DoesNotContain(source.ReadThreads.Concat(replacement.ReadThreads), id => id == uiThread);
        }
        finally
        {
            text.RemoveValueChanged(progress, record);
            monitor.Detach();
            source.Open();
            window.Close();
        }
    });

    internal static void AssertMonitorReadsGroupMemoryStatusAfterCompletion() => AsInApplication(() =>
    {
        var uiThread = Environment.CurrentManagedThreadId;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new GatedSource(Unconnected("上次更新结果") with
        {
            ProcessingLiveState = new(false, null, null, null, 1, [])
        }) { CaptureBeforeGate = true };
        source.BuildHandler = () =>
        {
            source.Snapshot = MonitorMemory("仍在运行");
            return finished.Task;
        };
        var monitor = new ModelMonitorView();
        var window = new Window
        {
            Content = monitor, Width = 900, Height = 600, WindowStyle = WindowStyle.None,
            ShowInTaskbar = false, ShowActivated = false, Left = -10000, Top = -10000
        };
        try
        {
            window.Show();
            monitor.Configure(new ModelActivityHub(), source, null);
            var queueCount = Assert.IsType<TextBlock>(monitor.FindName("QueueCountText"));
            PumpUntil(() => queueCount.Text == "待处理 1 条");
            Assert.Equal(1, source.Reads);

            var button = Assert.IsType<Button>(monitor.FindName("GroupMemoryActionButton"));
            var notice = Assert.IsType<TextBlock>(monitor.FindName("ActionNoticeText"));
            source.Close();
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => source.Reads == 2);
            source.Snapshot = Unconnected("本次更新已完成");
            finished.SetResult();
            Flush();
            AssertDispatcherResponds();
            Assert.Equal(2, source.Reads);
            Assert.Contains("已提交", notice.Text);

            source.Open();
            PumpUntil(() => notice.Text == "本次更新已完成");
            Assert.Equal(3, source.Reads);
            Assert.Equal(0, source.FullReads);
            Assert.DoesNotContain(source.ReadThreads, id => id == uiThread);
        }
        finally
        {
            monitor.Detach();
            finished.TrySetResult();
            source.Open();
            window.Close();
        }
    });

    // Run from GroupMemoryManagementRenderTests, which owns the one WPF Application and its resources.
    internal static void AssertMemoryViewReadsOffTheUiThreadAndOnlyWhileShown()
    {
        var uiThread = Environment.CurrentManagedThreadId;
        var source = new GatedSource(Unconnected("合成状态"));
        var view = new GroupMemoryManagementView { Visibility = Visibility.Collapsed };
        var window = new Window
        {
            Content = new ContentControl { Content = view }, Width = 900, Height = 600,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Left = -10000, Top = -10000
        };
        try
        {
            window.Show();
            Assert.False(view.IsVisible);
            view.Configure(source);
            Drain(view.RefreshTask);
            Assert.Equal(1, source.Reads);

            // Hidden: changes only mark the page as behind.
            for (var index = 0; index < 5; index++) source.RaiseChanged();
            Flush();
            Assert.Equal(1, source.Reads);

            // Shown: exactly one read.
            view.Visibility = Visibility.Visible;
            Flush();
            Assert.True(view.IsVisible);
            Drain(view.RefreshTask);
            Assert.Equal(2, source.Reads);

            // A burst of ten changes while visible, the first read blocked on the lock: at most one more read.
            source.Close();
            source.RaiseChanged();
            PumpUntil(() => source.Reads == 3);
            AssertDispatcherResponds();
            for (var index = 0; index < 9; index++) source.RaiseChanged();
            Flush();
            source.Open();
            Drain(view.RefreshTask);
            Assert.InRange(source.Reads, 3, 4);
            Assert.DoesNotContain(source.ReadThreads, id => id == uiThread);

            // Reconfigured while the old source's read is blocked: that result is never applied.
            var stale = new GatedSource(Unconnected("旧账号状态"));
            var fresh = new GatedSource(Unconnected("新账号状态"));
            var status = Assert.IsType<TextBlock>(view.FindName("ReadStatus"));
            var shown = new List<string>();
            var text = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
            EventHandler record = (_, _) => shown.Add(status.Text);
            text.AddValueChanged(status, record);
            try
            {
                stale.Close();
                view.Configure(stale);
                PumpUntil(() => stale.Reads == 1);
                view.Configure(fresh);
                stale.Open();
                Drain(view.RefreshTask);
            }
            finally { text.RemoveValueChanged(status, record); }
            Assert.DoesNotContain("旧账号状态", shown);
            Assert.Equal("新账号状态", status.Text);
            Assert.Equal(1, fresh.Reads);
            Assert.DoesNotContain(stale.ReadThreads.Concat(fresh.ReadThreads), id => id == uiThread);
        }
        finally
        {
            source.Open();
            view.Detach();
            window.Close();
        }
    }

    // Run from GroupMemoryManagementRenderTests, which owns the one WPF Application and its resources.
    internal static void AssertDrawerRefreshReadsOffTheUiThread() => AsInApplication(() =>
    {
        var uiThread = Environment.CurrentManagedThreadId;
        var workflow = new AcademicWorkflowSnapshot(true, DateTimeOffset.UnixEpoch, ["g1"], [], 0, 0, true, true, null, 1);
        var source = new GatedSource(new AcademicDrawerSnapshot(workflow, [new("g1", "合成课程群")], "合成", false));
        var drawer = new AcademicDrawer(source, readInitialSnapshotInBackground: true);
        try
        {
            Drain(drawer.SnapshotRefreshTask);
            var heading = Assert.IsType<TextBlock>(drawer.FindName("ChecklistHeading"));
            var initialReads = source.Reads;
            source.Snapshot = source.Snapshot with { Workflow = workflow with { PreviewConfirmed = false } };
            source.Close();
            drawer.SelectPendingImportPreview();
            PumpUntil(() => source.Reads == initialReads + 1);
            AssertDispatcherResponds();
            Assert.NotEqual("首次导入预览", heading.Text);
            source.Open();
            Drain(drawer.SnapshotRefreshTask);
            Assert.Equal("首次导入预览", heading.Text);
            Assert.DoesNotContain(source.ReadThreads, id => id == uiThread);
        }
        finally
        {
            source.Open();
            drawer.Detach();
        }
    });

    internal static void AssertDrawerStartupReadsOffTheUiThread() => AsInApplication(() =>
    {
        var uiThread = Environment.CurrentManagedThreadId;
        var workflow = new AcademicWorkflowSnapshot(true, DateTimeOffset.UnixEpoch, ["g1"], [], 0, 0, true, true, null, 1);
        var source = new GatedSource(new AcademicDrawerSnapshot(workflow, [new("g1", "合成课程群")], "迟到的初读", false))
            { CaptureBeforeGate = true };
        source.Close();
        var drawer = new AcademicDrawer(source, readInitialSnapshotInBackground: true);
        var window = new Window
        {
            Content = drawer, Width = 900, Height = 600,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Left = -10000, Top = -10000
        };
        var status = Assert.IsType<TextBlock>(drawer.FindName("WorkflowStatus"));
        var statusChanges = new List<string>();
        var closed = false;
        var property = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
        EventHandler recordStatus = (_, _) => statusChanges.Add(status.Text);
        property.AddValueChanged(status, recordStatus);
        try
        {
            PumpUntil(() => source.Reads == 1);
            window.Show();
            var heading = Assert.IsType<TextBlock>(drawer.FindName("ChecklistHeading"));
            var held = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(drawer.FindName("HeldTab"));
            held.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, held));
            Assert.True(drawer.IsVisible);
            Assert.StartsWith("挂起", heading.Text, StringComparison.Ordinal);
            AssertDispatcherResponds();
            Assert.False(drawer.SnapshotRefreshTask.IsCompleted);

            source.Snapshot = source.Snapshot with
            {
                Workflow = workflow with { PreviewConfirmed = false },
                StatusText = "新快照"
            };
            // The read started while hidden is still holding the old snapshot. Opening the drawer requests a current one.
            drawer.ShowPreparedSnapshot();
            source.Open();
            Drain(drawer.SnapshotRefreshTask);
            Assert.Equal("新快照", status.Text);
            Assert.DoesNotContain("迟到的初读", statusChanges);
            Assert.StartsWith("挂起", heading.Text, StringComparison.Ordinal);

            var reads = source.Reads;
            source.Snapshot = source.Snapshot with { StatusText = "关闭后的快照" };
            source.Close();
            drawer.ShowPreparedSnapshot();
            PumpUntil(() => source.Reads > reads);
            drawer.Detach();
            window.Close();
            closed = true;
            source.Open();
            Drain(drawer.SnapshotRefreshTask);
            Assert.Equal("新快照", status.Text);
            Assert.DoesNotContain("关闭后的快照", statusChanges);
            Assert.DoesNotContain(source.ReadThreads, id => id == uiThread);
        }
        finally
        {
            property.RemoveValueChanged(status, recordStatus);
            source.Open();
            if (!closed)
            {
                drawer.Detach();
                window.Close();
            }
        }
    });

    // Run from GroupMemoryManagementRenderTests, which owns the one WPF Application and its resources.
    internal static void AssertLedgerSkipsOffPageRebuildsVirtualizesListAndReconcilesInPlace() => AsInApplication(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var runs = Enumerable.Range(0, 40).Select(index => new AcademicProcessingRunRecord(
            Id: $"run-{index}",
            StartedAtUtc: now.AddMinutes(-50 + index),
            FinishedAtUtc: now.AddMinutes(-50 + index).AddSeconds(3),
            Mode: AcademicProcessingRunMode.Official,
            GroupId: "g1",
            GroupName: "合成课程群",
            ModelId: "gpt-5.4",
            Status: AcademicProcessingRunStatus.Succeeded,
            MessageCount: 2,
            CreatedCount: index == 0 ? 1 : 0,
            UpdatedCount: 0,
            NoticeCount: 0,
            SkippedCount: index == 0 ? 1 : 2,
            ErrorSummary: null,
            Entries:
            [
                new AcademicProcessingRunEntry($"m-{index}-1", now.AddMinutes(-51 + index), "老师", "请查看通知",
                    AcademicProcessingEntryOutcome.Created, null, ["合成事项"], 1, 0),
                new AcademicProcessingRunEntry($"m-{index}-2", now.AddMinutes(-50 + index), "助教", "收到",
                    AcademicProcessingEntryOutcome.Background, null, [], 0, 0)
            ])
        {
            TriggerReason = "静默窗口"
        }).ToArray();
        var fragments = new[]
        {
            new AcademicOpenFragment("frag-1", new AcademicSource("mf-1", "g1", "合成课程群", now.AddHours(-1)), "下周交", "缺具体日期", now.AddHours(-1))
        };
        var workflow = new AcademicWorkflowSnapshot(true, DateTimeOffset.UnixEpoch, ["g1"], [], 3, 0, true, true, null, 1);
        var source = new GatedSource(new AcademicDrawerSnapshot(workflow, [new("g1", "合成课程群")], "合成", false)
        {
            ProcessingLedger = runs,
            OpenFragments = fragments,
            ProcessingLiveState = new AcademicProcessingLiveState(true, "合成课程群", "正在整理学业通知…", now, 3, [])
        });
        var drawer = new AcademicDrawer(source);
        var window = new Window
        {
            Content = drawer, Width = 900, Height = 700,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Left = -10000, Top = -10000
        };
        try
        {
            window.Show();
            Drain(drawer.SnapshotRefreshTask);

            var ledgerList = Assert.IsType<ListBox>(drawer.FindName("LedgerList"));
            var ledgerCount = Assert.IsType<TextBlock>(drawer.FindName("LedgerCount"));
            var ledgerTab = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(drawer.FindName("LedgerTab"));
            Assert.True(VirtualizingPanel.GetIsVirtualizing(ledgerList));
            Assert.Equal(VirtualizationMode.Recycling, VirtualizingPanel.GetVirtualizationMode(ledgerList));

            // While on Agenda, the ledger badge shows the summarizing/pending message count (not failed/total runs),
            // and the off-page ledger list is NOT populated.
            Assert.Equal("3 条", ledgerCount.Text);
            Assert.Empty(ledgerList.Items);

            // Minute clock tick with no pending source changes or failed reads must NOT queue another snapshot read.
            var readsBeforeClock = source.Reads;
            var clockField = typeof(AcademicDrawer).GetField("_clock",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var clock = Assert.IsType<DispatcherTimer>(clockField?.GetValue(drawer));
            var tickEvent = typeof(DispatcherTimer).GetField("Tick",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var tickHandler = Assert.IsType<EventHandler>(tickEvent?.GetValue(clock));
            tickHandler(clock, EventArgs.Empty);
            Flush();
            Assert.Equal(readsBeforeClock, source.Reads);

            // Switching to Ledger populates the virtualized list and fragments.
            ledgerTab.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, ledgerTab));
            Flush();
            Assert.Equal(40, ledgerList.Items.Count);
            var fragmentsList = Assert.IsType<ItemsControl>(drawer.FindName("LedgerFragmentsList"));
            Assert.Single(fragmentsList.Items);

            // Expanding a run and applying an identical snapshot must reconcile in place without rebuilding the item VM.
            var firstVm = Assert.IsType<AcademicDrawer.LedgerRunViewModel>(ledgerList.Items[0]);
            firstVm.IsExpanded = true;
            var readsBeforeChange = source.Reads;
            source.RaiseChanged();
            Flush();
            Drain(drawer.SnapshotRefreshTask);
            Assert.Equal(readsBeforeChange + 1, source.Reads);
            Assert.Equal(40, ledgerList.Items.Count);
            Assert.Same(firstVm, ledgerList.Items[0]);
            Assert.True(firstVm.IsExpanded);
        }
        finally
        {
            source.Open();
            drawer.Detach();
            window.Close();
        }
    });

    // The awaiting caller resumes through the dispatcher, as it does inside the application's dispatcher operations.
    private static void AsInApplication(Action action)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try { action(); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static AcademicDrawerSnapshot Unconnected(string status) =>
        new(null, [], "合成", false) { GroupBackgroundStatus = status };

    private static AcademicDrawerSnapshot MonitorMemory(string progress) =>
        Unconnected(progress) with { IsBuildingGroupBackgrounds = true };

    private static AcademicItem TomorrowNotice()
    {
        var tomorrow = AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow).Today.AddDays(1);
        return new("synthetic-notice", new("合成讲座", AcademicItemKind.Event, "", Date: tomorrow, Time: new(8, 0), EndTime: new(9, 50)),
            AcademicItemStatus.Active, [], IsAdopted: true);
    }

    // A higher-priority operation queued while a read is blocked runs at once: the UI thread is not waiting on the lock.
    private static void AssertDispatcherResponds()
    {
        var elapsed = Stopwatch.StartNew();
        var ran = false;
        Dispatcher.CurrentDispatcher.Invoke(() => ran = true, DispatcherPriority.Normal);
        Assert.True(ran);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"The dispatcher took {elapsed.Elapsed} to respond.");
    }

    private static void Flush() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    private static void PumpUntil(Func<bool> condition)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(5) };
        var deadline = DateTime.UtcNow.AddSeconds(10);
        timer.Tick += (_, _) => { if (condition() || DateTime.UtcNow >= deadline) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(condition(), "The synthetic condition was not reached.");
    }

    // Reads finish on the thread pool; the awaiting code resumes through this dispatcher, as in the application.
    private static void Drain(Task task)
    {
        PumpUntil(() => task.IsCompleted);
        Flush();
    }

    private static JsonObject Settle(Task<JsonObject> task)
    {
        Drain(task);
        Assert.True(task.IsCompletedSuccessfully);
        return task.Result;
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic off-thread snapshot check timed out.");
        error?.Throw();
    }

    private sealed class GatedSource(AcademicDrawerSnapshot snapshot) : IAcademicDrawerSource
    {
        private readonly ManualResetEventSlim _gate = new(initialState: true);
        private readonly ConcurrentQueue<int> _readThreads = new();
        private volatile AcademicDrawerSnapshot _snapshot = snapshot;
        private volatile bool _fail;
        private int _reads;
        private int _fullReads;

        public event Action? Changed;
        internal AcademicDrawerSnapshot Snapshot { get => _snapshot; set => _snapshot = value; }
        internal bool CaptureBeforeGate { get; init; }
        internal bool Fail { get => _fail; set => _fail = value; }
        internal int Reads => Volatile.Read(ref _reads);
        internal int FullReads => Volatile.Read(ref _fullReads);
        internal IReadOnlyCollection<int> ReadThreads => _readThreads;
        internal int? PauseThread { get; private set; }
        internal Func<Task>? BuildHandler { get; set; }
        internal void Close() => _gate.Reset();
        internal void Open() => _gate.Set();
        internal void RaiseChanged() => Changed?.Invoke();

        public AcademicDrawerSnapshot GetSnapshot()
        {
            Interlocked.Increment(ref _fullReads);
            return ReadSnapshot();
        }

        public AcademicDrawerSnapshot GetScheduleSnapshot() => ReadSnapshot();

        private AcademicDrawerSnapshot ReadSnapshot()
        {
            var captured = _snapshot;
            _readThreads.Enqueue(Environment.CurrentManagedThreadId);
            Interlocked.Increment(ref _reads);
            // Stands in for the workflow controller's lock while a background reader holds it.
            if (!_gate.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The synthetic workflow lock was never released.");
            if (_fail) throw new InvalidOperationException("Synthetic store failure.");
            return CaptureBeforeGate ? captured : _snapshot;
        }

        public Task BuildGroupBackgroundsAsync() => BuildHandler?.Invoke() ?? throw new NotSupportedException();

        public Task PauseGroupBackgroundsAsync(CancellationToken requestToken = default)
        {
            PauseThread = Environment.CurrentManagedThreadId;
            return Task.CompletedTask;
        }

        public Task EnableAsync(IReadOnlyList<string> groupIds) => throw new NotSupportedException();
        public Task EnableCommunityAsync(IReadOnlyList<string> groupIds) => throw new NotSupportedException();
        public Task SetPausedAsync(bool paused) => throw new NotSupportedException();
        public Task ImportPreviewAsync() => throw new NotSupportedException();
        public Task RetryAsync() => throw new NotSupportedException();
        public Task RefreshAsync() => throw new NotSupportedException();
        public Task RecheckItemAsync(string itemId) => throw new NotSupportedException();
        public Task SaveAsync(AcademicDrawerDraft draft) => throw new NotSupportedException();
        public Task SetCompletedAsync(string itemId, bool completed) => throw new NotSupportedException();
        public Task ResolveReviewAsync(string itemId, bool accept) => throw new NotSupportedException();
        public Task OpenEvidenceAsync(AcademicSource evidence) => throw new NotSupportedException();
        public Task<AcademicProfileDiscovery?> DiscoverProfileAsync() => throw new NotSupportedException();
        public Task SaveProfileAsync(AcademicProfile profile) => throw new NotSupportedException();
        public Task KeepItemAsync(string itemId) => throw new NotSupportedException();
    }
}

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void AcademicDrawer_first_snapshot_does_not_block_or_restore_stale_state() =>
        host.Run(AcademicSnapshotOffUiThreadTests.AssertDrawerStartupReadsOffTheUiThread);

    [Fact]
    public void ModelMonitor_coalesces_lightweight_snapshot_reads_and_rejects_hidden_or_replaced_state() =>
        host.Run(AcademicSnapshotOffUiThreadTests.AssertMonitorCoalescesLightweightSnapshotReads);

    [Fact]
    public void ModelMonitor_reads_group_memory_completion_after_the_operation_without_blocking_the_ui() =>
        host.Run(AcademicSnapshotOffUiThreadTests.AssertMonitorReadsGroupMemoryStatusAfterCompletion);
}
