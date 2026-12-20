using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Presentation;

internal partial class ModelMonitorView : UserControl
{
    private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    private static readonly ModelActivitySnapshot EmptyActivitySnapshot =
        new([], [], LocalAiDefaults.PreferredModelId, false, null, null, 0);

    // Left purple-rail color palette (zero jarring colors, harmonious with #6A005E shell)
    private static readonly SolidColorBrush RailInkBrush = FreezeBrush(0xFF, 0xFD, 0xF9);
    private static readonly SolidColorBrush RailGoldBrush = FreezeBrush(0xF1, 0xDD, 0xA8);
    private static readonly SolidColorBrush RailMutedBrush = FreezeBrush(0xDF, 0xCA, 0xDD);
    private static readonly SolidColorBrush RailLineBrush = FreezeBrush(0x26, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush RailDangerBrush = FreezeBrush(0xFF, 0xB8, 0xB0);
    private static readonly SolidColorBrush RailDangerBorderBrush = FreezeBrush(0x66, 0xFF, 0xB8, 0xB0);
    private static readonly SolidColorBrush RailButtonBorderBrush = FreezeBrush(0x38, 0xFF, 0xFF, 0xFF);

    private static readonly string[] AutoCycleOrder = ["idle", "single", "dual", "split3", "triple", "ratelimit"];

    private ModelActivityHub? _hub;
    private IAcademicDrawerSource? _academicSource;
    private MainWindowViewModel? _workspaceViewModel;
    private Action? _openModelUsage;
    private Action? _focusMainChat;
    private Action? _closeRequested;
    private Action? _openAcademicSettings;
    private Action<string, IReadOnlyList<string>>? _openInboxBatch;
    private Action<ModelActivityQqMessageGroup>? _openDemoInboxBatch;
    private Action<ModelMonitorGroupBackgroundTarget>? _openGroupBackground;
    private Action<ModelMonitorGroupBackgroundTarget>? _openDemoGroupBackground;
    private Action<string?>? _openAcademicDrawer;
    private Action? _openPersonalMemory;

    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _demoCycleTimer;

    private ModelActivitySnapshot _liveActivitySnapshot = EmptyActivitySnapshot;
    private bool _selectInitialLiveDetail;
    private AcademicDrawerSnapshot? _liveAcademicSnapshot;
    private readonly AcademicMaterialOrbit _academicMaterialOrbit = new();

    // Isolated demo-mode state (never mutates real ModelActivityHub or real stores)
    private volatile string _demoMode = "live"; // "live" | "single" | "dual" | "triple" | "split3" | "ratelimit" | "idle"
    private readonly HashSet<ModelPlanetKind> _demoActivePlanets = [];
    private readonly List<string> _demoSplitMemoryIds = [];
    private bool _demoRateLimited;
    private DateTimeOffset _demoScenarioStartedUtc = DateTimeOffset.UtcNow;
    private int _demoAutoCycleStep;
    private bool _suppressDemoRadioEvent;
    private bool _demoDrilldownOpen;

    private IReadOnlyList<AcademicOpenFragment> _railFragments = [];
    private IReadOnlyList<QuietGroupRow> _railWaitingGroups = [];
    private sealed record QuietGroupRow(string Name, string Status);
    private volatile bool _academicSnapshotVisible;
    private int _academicRefreshQueued;
    private int _academicSnapshotGeneration;
    private bool _academicRefreshPending;
    private bool _academicReadInProgress;
    private bool _groupMemoryCompletionPending;
    private int _hubRefreshQueued;
    private int _workspaceRefreshQueued;
    private bool _busy;
    private bool _groupMemoryStarting;
    private bool _detached;

    internal bool IsDemoMode => _demoMode != "live";
    internal bool HasLocalChatPreparation => CurrentLocalChatPreparation != ChatLocalPreparation.None;
    private ChatLocalPreparation CurrentLocalChatPreparation =>
        !IsDemoMode && _workspaceViewModel is { HasActiveQuestion: true } workspace
            ? workspace.AiLocalPreparation : ChatLocalPreparation.None;
    private bool CanAutoCycleDemo =>
        !_detached && !_demoDrilldownOpen && IsVisible && IsDemoMode && DemoAutoCycleToggle.IsChecked == true;
    internal bool CanOpenInboxBatch => !_detached && (IsDemoMode ? _openDemoInboxBatch is not null : _openInboxBatch is not null);
    internal bool CanOpenGroupBackground => !_detached &&
        (IsDemoMode ? _openDemoGroupBackground is not null : _openGroupBackground is not null);
    internal bool CanOpenAcademicDrawer => !_detached && (IsDemoMode || _openAcademicDrawer is not null);
    internal bool CanOpenPersonalMemory => !_detached && (IsDemoMode || _openPersonalMemory is not null);
    internal bool CanOpenAcademicSettings => !_detached && (IsDemoMode || _openAcademicSettings is not null);
    internal bool CanOpenMainChat => !_detached && (IsDemoMode || _focusMainChat is not null);
    internal bool LedgerHasKeyboardFocus => MonitorLedgerHost.IsKeyboardFocusWithin;
    internal Func<DateTimeOffset>? UtcNowOverride { get; set; }
    internal void RefreshForTest() => RefreshView();

    public ModelMonitorView()
    {
        InitializeComponent();

        _tickTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _tickTimer.Tick += (_, _) =>
        {
            if (_detached || !IsVisible)
            {
                _tickTimer.Stop();
                return;
            }
            RefreshView();
        };

        _demoCycleTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4.5) };
        _demoCycleTimer.Tick += (_, _) =>
        {
            if (!CanAutoCycleDemo)
            {
                _demoCycleTimer.Stop();
                return;
            }
            _demoAutoCycleStep = (_demoAutoCycleStep + 1) % AutoCycleOrder.Length;
            SelectDemoScenario(AutoCycleOrder[_demoAutoCycleStep], fromAutoCycle: true);
        };

        OrbitCanvas.SelectionChanged += OnCanvasSelectionChanged;
        OrbitCanvas.EmptySpaceClicked += CloseAllDetailPanes;
        OrbitCanvas.PlanetDragStateChanged += dragging =>
        {
            OrbitDetailHost.Opacity = dragging ? 0.22 : 1.0;
            OrbitDetailHost.IsHitTestVisible = !dragging;
        };
        OrbitCanvas.PlanetAbortRequested += OnCanvasPlanetAbortRequested;
        OrbitCanvas.PlanetTriggerRequested += OnCanvasPlanetTriggerRequested;
        IsVisibleChanged += (_, _) =>
        {
            _academicSnapshotVisible = IsVisible && !_detached;
            if (_academicSnapshotVisible)
            {
                RefreshWorkspaceClip();
                RefreshInitialLiveActivity();
                QueueAcademicRefresh();
                ShowSelectedMonitorPage();
                if (CanAutoCycleDemo) _demoCycleTimer.Start();
            }
            else
            {
                InvalidateAcademicRefresh();
                _tickTimer.Stop();
                _demoCycleTimer.Stop();
            }
        };
    }

    internal void RefreshWorkspaceClip() => UpdateGalaxyClip(GalaxyClipHost.RenderSize);

    private void GalaxyClipHost_OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateGalaxyClip(e.NewSize);

    private void UpdateGalaxyClip(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0)
        {
            GalaxyClipHost.Clip = null;
            return;
        }
        GalaxyClipHost.Clip = MainWindow.CreateAcademicWorkspaceClip(size);
    }

    internal void Configure(
        ModelActivityHub hub,
        IAcademicDrawerSource? academicSource,
        MainWindowViewModel? workspaceViewModel,
        Action? openModelUsage = null,
        Action? focusMainChat = null,
        Action? closeRequested = null,
        Action? openAcademicSettings = null,
        Action<string, IReadOnlyList<string>>? openInboxBatch = null,
        Action<ModelActivityQqMessageGroup>? openDemoInboxBatch = null,
        Action<ModelMonitorGroupBackgroundTarget>? openGroupBackground = null,
        Action<ModelMonitorGroupBackgroundTarget>? openDemoGroupBackground = null,
        Action<string?>? openAcademicDrawer = null,
        Action? openPersonalMemory = null)
    {
        ArgumentNullException.ThrowIfNull(hub);
        UnsubscribeSources();
        InvalidateAcademicRefresh();
        var sourceChanged = !ReferenceEquals(_academicSource, academicSource);
        if (sourceChanged || !ReferenceEquals(_hub, hub))
        {
            ClearDetailPanes();
            _liveActivitySnapshot = EmptyActivitySnapshot;
        }
        if (sourceChanged)
        {
            DetachLedger();
            _liveAcademicSnapshot = null;
        }
        _detached = false;
        _academicSnapshotVisible = IsVisible;
        _hub = hub;
        _academicSource = academicSource;
        _workspaceViewModel = workspaceViewModel;
        _openModelUsage = openModelUsage;
        _focusMainChat = focusMainChat;
        _closeRequested = closeRequested;
        _openAcademicSettings = openAcademicSettings;
        _openInboxBatch = openInboxBatch;
        _openDemoInboxBatch = openDemoInboxBatch;
        _openGroupBackground = openGroupBackground;
        _openDemoGroupBackground = openDemoGroupBackground;
        _openAcademicDrawer = openAcademicDrawer;
        _openPersonalMemory = openPersonalMemory;

        RefreshInitialLiveActivity();
        _hub.Changed += OnHubChanged;
        if (_academicSource is not null) _academicSource.Changed += QueueAcademicRefresh;
        if (_workspaceViewModel is not null) _workspaceViewModel.PropertyChanged += OnWorkspacePropertyChanged;

        ApplyTestModeChrome();
        HeaderCloseButton.Visibility = _closeRequested is not null ? Visibility.Visible : Visibility.Collapsed;
        MonitorLedgerPageTab.IsEnabled = academicSource is not null;
        if (academicSource is null) MonitorLivePageTab.IsChecked = true;
        QueueAcademicRefresh();
        ShowSelectedMonitorPage();
    }

    internal void Detach()
    {
        _detached = true;
        _academicSnapshotVisible = false;
        InvalidateAcademicRefresh();
        _tickTimer.Stop();
        _demoCycleTimer.Stop();
        UnsubscribeSources();
        ClearDetailPanes();
        DetachLedger();
    }

    private void DetachLedger()
    {
        if (MonitorLedgerHost.Content is not AcademicDrawer drawer) return;
        drawer.Detach();
        MonitorLedgerHost.Content = null;
    }

    private void MonitorPage_OnChecked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) ShowSelectedMonitorPage(animate: true);
    }

    private void ShowSelectedMonitorPage(bool animate = false)
    {
        var showLedger = _academicSource is not null && MonitorLedgerPageTab.IsChecked == true;
        var pageChanged = showLedger != (MonitorLedgerHost.Visibility == Visibility.Visible);
        if (showLedger && IsVisible && MonitorLedgerHost.Content is null && _academicSource is { } source)
        {
            var drawer = new AcademicDrawer(source, readInitialSnapshotInBackground: true);
            drawer.CloseRequested += () => _closeRequested?.Invoke();
            drawer.AcademicSettingsRequested += () => _openAcademicSettings?.Invoke();
            drawer.OpenProcessingLedger();
            MonitorLedgerHost.Content = drawer;
        }

        MonitorLedgerHost.Visibility = showLedger ? Visibility.Visible : Visibility.Collapsed;
        TestModeButton.Visibility = showLedger ? Visibility.Collapsed : Visibility.Visible;
        LiveGalaxyPanel.Visibility = showLedger ? Visibility.Collapsed : Visibility.Visible;
        MonitorInspectorScroll.Visibility = Visibility.Visible;
        if (showLedger)
        {
            DemoAutoCycleToggle.IsChecked = false;
            _demoCycleTimer.Stop();
            ExitTestMode();
            ShowNotice("");
        }
        RefreshView();
        if (animate && pageChanged && IsVisible)
            MotionReveal.Play(showLedger ? MonitorLedgerHost : LiveGalaxyPanel, offsetY: 0, durationMs: 170);
    }

    private void UnsubscribeSources()
    {
        if (_hub is not null) _hub.Changed -= OnHubChanged;
        if (_academicSource is not null) _academicSource.Changed -= QueueAcademicRefresh;
        if (_workspaceViewModel is not null) _workspaceViewModel.PropertyChanged -= OnWorkspacePropertyChanged;
    }

    internal void SelectDemoScenario(string scenario, bool fromAutoCycle = false)
    {
        if (_demoMode != scenario) ClearDetailPanes();
        if (!fromAutoCycle && scenario == "live" && DemoAutoCycleToggle.IsChecked == true)
        {
            DemoAutoCycleToggle.IsChecked = false;
            _demoCycleTimer.Stop();
        }
        _demoMode = scenario;
        _demoScenarioStartedUtc = DateTimeOffset.UtcNow;
        _demoActivePlanets.Clear();
        _demoSplitMemoryIds.Clear();
        _demoRateLimited = false;

        switch (scenario)
        {
            case "single":
                _demoActivePlanets.Add(ModelPlanetKind.Academic);
                _detailNavigationContext = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic);
                break;
            case "dual":
                _demoActivePlanets.Add(ModelPlanetKind.Academic);
                _demoActivePlanets.Add(ModelPlanetKind.Memory);
                _detailNavigationContext = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic);
                break;
            case "triple":
                _demoActivePlanets.Add(ModelPlanetKind.Academic);
                _demoActivePlanets.Add(ModelPlanetKind.Memory);
                _demoActivePlanets.Add(ModelPlanetKind.Chat);
                _detailNavigationContext = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic);
                break;
            case "split3":
                _demoSplitMemoryIds.AddRange(["demo-mem-1", "demo-mem-2", "demo-mem-3"]);
                _detailNavigationContext = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Memory, CallId: "demo-mem-1");
                break;
            case "ratelimit":
                _demoRateLimited = true;
                _detailNavigationContext = new MonitorSelection(MonitorSelectionKind.Star);
                break;
            case "idle":
                _detailNavigationContext = new MonitorSelection(MonitorSelectionKind.Star);
                break;
            default:
                _demoMode = "live";
                _selectInitialLiveDetail = true;
                _detailNavigationContext = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic);
                RefreshInitialLiveActivity();
                break;
        }

        _suppressDemoRadioEvent = true;
        try
        {
            DemoSingleRadio.IsChecked = _demoMode == "single";
            DemoDualRadio.IsChecked = _demoMode == "dual";
            DemoTripleRadio.IsChecked = _demoMode == "triple";
            DemoSplit3Radio.IsChecked = _demoMode == "split3";
            DemoRateLimitRadio.IsChecked = _demoMode == "ratelimit";
            DemoIdleRadio.IsChecked = _demoMode == "idle";
        }
        finally
        {
            _suppressDemoRadioEvent = false;
        }

        ApplyTestModeChrome();
        ShowNotice("");
        RefreshView();
    }

    private void ApplyTestModeChrome()
    {
        TestModeButton.Content = IsDemoMode ? "退出测试" : "测试模式";
        TestModeButton.ToolTip = IsDemoMode ? "返回实时数据" : "打开模拟场景，测试操作仅使用模拟数据";
        DemoScenarioBar.Visibility = IsDemoMode ? Visibility.Visible : Visibility.Collapsed;
        HeaderUsageButton.Visibility = !IsDemoMode && _openModelUsage is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void ExitTestMode()
    {
        if (IsDemoMode) SelectDemoScenario("live");
    }

    private void TestMode_OnClick(object sender, RoutedEventArgs e) => SelectDemoScenario(IsDemoMode ? "live" : "idle");

    private void RefreshInitialLiveActivity()
    {
        // Keep the existing detail rows intact during a hidden round trip to the same data sources.
        if (!IsVisible || IsDemoMode || _hub is not { } hub) return;

        _liveActivitySnapshot = hub.GetSnapshot();
        if (!_selectInitialLiveDetail) return;
        _selectInitialLiveDetail = false;
        var first = _liveActivitySnapshot.ActiveCalls.FirstOrDefault();
        _detailNavigationContext = new MonitorSelection(MonitorSelectionKind.Planet,
            Planet: first?.Planet ?? ModelPlanetKind.Academic, CallId: first?.CallId);
    }

    private void OnHubChanged()
    {
        if (!_academicSnapshotVisible || IsDemoMode || Dispatcher.HasShutdownStarted) return;
        if (Interlocked.Exchange(ref _hubRefreshQueued, 1) != 0) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _hubRefreshQueued, 0);
            if (_detached || !IsVisible || IsDemoMode || _hub is null) return;
            _liveActivitySnapshot = _hub.GetSnapshot();
            RefreshView();
        }, DispatcherPriority.Background);
    }

    private void OnWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_academicSnapshotVisible || Dispatcher.HasShutdownStarted) return;
        if (!string.IsNullOrEmpty(e.PropertyName) && e.PropertyName is not (
            nameof(MainWindowViewModel.AutoReceiveEnabled) or nameof(MainWindowViewModel.WorkspaceStatus)
            or nameof(MainWindowViewModel.IsAiBusy) or nameof(MainWindowViewModel.RunningChatSessionIds)
            or nameof(MainWindowViewModel.SelectedAiModel) or nameof(MainWindowViewModel.ReceptionHealthExplanation)))
            return;
        if (Interlocked.Exchange(ref _workspaceRefreshQueued, 1) != 0) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            // Read the latest state after releasing the flag so a change during refresh can queue a follow-up.
            Interlocked.Exchange(ref _workspaceRefreshQueued, 0);
            if (!_detached && IsVisible) RefreshView();
        }, DispatcherPriority.Background);
    }

    private void QueueAcademicRefresh()
    {
        if (!_academicSnapshotVisible || Dispatcher.HasShutdownStarted ||
            Interlocked.Exchange(ref _academicRefreshQueued, 1) != 0) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _academicRefreshQueued, 0);
            RequestAcademicRefresh();
        }, DispatcherPriority.Background);
    }

    private void InvalidateAcademicRefresh()
    {
        _academicSnapshotGeneration++;
        _academicRefreshPending = false;
        _groupMemoryCompletionPending = false;
    }

    private void RequestAcademicRefresh(bool showGroupMemoryCompletion = false)
    {
        if (!_academicSnapshotVisible || _academicSource is null) return;
        _academicRefreshPending = true;
        _groupMemoryCompletionPending |= showGroupMemoryCompletion;
        if (!_academicReadInProgress) _ = ReadAcademicSnapshotsAsync();
    }

    private async Task ReadAcademicSnapshotsAsync()
    {
        _academicReadInProgress = true;
        try
        {
            while (_academicRefreshPending && _academicSnapshotVisible && _academicSource is { } source)
            {
                _academicRefreshPending = false;
                var generation = _academicSnapshotGeneration;
                var showGroupMemoryCompletion = _groupMemoryCompletionPending;
                _groupMemoryCompletionPending = false;
                // The monitor needs progress and controls, without the stored group memories and knowledge cards.
                var snapshot = await new OffDispatcherRead<AcademicDrawerSnapshot>(source.GetScheduleSnapshot, Dispatcher);
                if (!_academicSnapshotVisible || generation != _academicSnapshotGeneration || snapshot is null)
                    continue;
                // Completion that arrived during this read needs a snapshot started after the operation finished.
                if (_groupMemoryCompletionPending) continue;

                _liveAcademicSnapshot = snapshot;
                if (snapshot.Workflow?.ServiceRetryAtUtc is { } retryUtc && retryUtc > DateTimeOffset.UtcNow)
                    _hub?.ObserveProviderCooldown(retryUtc);
                if (showGroupMemoryCompletion && !IsDemoMode && !string.IsNullOrWhiteSpace(snapshot.GroupBackgroundStatus))
                    ShowNotice(snapshot.GroupBackgroundStatus);
                RefreshView();
            }
        }
        finally { _academicReadInProgress = false; }
    }

    private void OnCanvasSelectionChanged(MonitorSelection selection) => ToggleDetail(selection);

    internal void OnCanvasPlanetAbortRequested(ModelPlanetKind planet, string? callId)
    {
        if (IsDemoMode)
        {
            if (planet == ModelPlanetKind.Memory && callId?.StartsWith("demo-mem-", StringComparison.Ordinal) == true)
            {
                if (_demoSplitMemoryIds.Remove(callId))
                {
                    ShowNotice($"演示：已单独中止该路「群聊记忆」，剩余 {_demoSplitMemoryIds.Count} 路继续运行。");
                    RefreshView();
                }
                return;
            }
            if (_demoActivePlanets.Remove(planet) || (planet == ModelPlanetKind.Memory && _demoSplitMemoryIds.Count > 0))
            {
                if (planet == ModelPlanetKind.Memory) _demoSplitMemoryIds.Clear();
                ShowNotice($"演示：已中止「{PlanetDisplayName(planet)}」，资料星回归外轨。");
                RefreshView();
            }
            return;
        }

        if (!string.IsNullOrEmpty(callId))
        {
            if (_hub?.AbortCall(callId) == true)
                ShowNotice($"已单独中止「{PlanetDisplayName(planet)}」的这一路调用。");
            return;
        }
        var aborted = _hub?.AbortPlanet(planet) ?? 0;
        if (aborted > 0)
        {
            ShowNotice($"已中止「{PlanetDisplayName(planet)}」的 {aborted} 路模型调用。");
        }
        else if (planet == ModelPlanetKind.Memory && _liveAcademicSnapshot?.IsBuildingGroupBackgrounds == true && _academicSource is not null)
        {
            _ = RunActionAsync("已暂停群聊记忆读取。", () => _academicSource.PauseGroupBackgroundsAsync());
        }
    }

    private void OnCanvasPlanetTriggerRequested(ModelPlanetKind planet)
    {
        if (IsDemoMode)
        {
            _demoRateLimited = false;
            _demoActivePlanets.Add(planet);
            _detailNavigationContext = new MonitorSelection(MonitorSelectionKind.Planet, Planet: planet);
            ShowNotice($"演示：已拉近顶部模型点亮「{PlanetDisplayName(planet)}」，资料星自动贴靠。");
            RefreshView();
            return;
        }

        if (planet == ModelPlanetKind.Academic)
        {
            if (_academicSource is null) return;
            if (_liveAcademicSnapshot?.ProcessingLiveState?.QuietWaitingGroups.Count > 0)
                _ = RunActionAsync(ServiceHoldNotice("已登记立即封批整理请求"), () => _academicSource.FlushQuietWindowAsync());
            else
                _ = RunActionAsync("已触发学业整理刷新。", () => _academicSource.RefreshAsync());
        }
        else if (planet == ModelPlanetKind.Memory)
        {
            if (_academicSource is null) return;
            _ = StartGroupMemoryBuildAsync("模型监控拖动触发");
        }
        else if (planet == ModelPlanetKind.Chat)
        {
            _focusMainChat?.Invoke();
        }
    }

    private (ModelActivitySnapshot Activity, AcademicDrawerSnapshot? Academic) ResolveSnapshots(DateTimeOffset now)
    {
        if (!IsDemoMode)
        {
            if (_liveActivitySnapshot.RateLimitRetryAtUtc is { } retryAtUtc && retryAtUtc <= now)
            {
                // Expiry does not fire Changed. Another provider may still be limited.
                var status = _hub?.GetStatus(now) ?? default;
                _liveActivitySnapshot = _liveActivitySnapshot with
                {
                    IsRateLimited = status.IsRateLimited,
                    IsAccountQuotaLimited = status.IsAccountQuotaLimited,
                    RateLimitRetryAtUtc = status.RateLimitRetryAtUtc,
                    RateLimitMessage = status.RateLimitMessage
                };
            }
            return (_liveActivitySnapshot, _liveAcademicSnapshot);
        }

        var modelId = !string.IsNullOrWhiteSpace(_workspaceViewModel?.SelectedAiModel)
            ? _workspaceViewModel!.SelectedAiModel!
            : LocalAiDefaults.PreferredModelId;
        var active = new List<ModelActivityCallSnapshot>(3);

        if (_demoActivePlanets.Contains(ModelPlanetKind.Academic))
            active.Add(BuildDemoCall(ModelPlanetKind.Academic, modelId, _demoScenarioStartedUtc.AddSeconds(-18)));
        if (_demoSplitMemoryIds.Count > 0)
        {
            foreach (var splitId in _demoSplitMemoryIds)
                active.Add(BuildDemoSplitMemoryCall(splitId, modelId, _demoScenarioStartedUtc));
        }
        else if (_demoActivePlanets.Contains(ModelPlanetKind.Memory))
        {
            active.Add(BuildDemoCall(ModelPlanetKind.Memory, modelId, _demoScenarioStartedUtc.AddSeconds(-9)));
        }
        if (_demoActivePlanets.Contains(ModelPlanetKind.Chat))
            active.Add(BuildDemoCall(ModelPlanetKind.Chat, modelId, _demoScenarioStartedUtc.AddSeconds(-4)));

        var recent = new List<ModelActivityCallSnapshot>
        {
            BuildDemoCall(ModelPlanetKind.Chat, modelId, now.AddMinutes(-12), finished: true),
            BuildDemoCall(ModelPlanetKind.Memory, modelId, now.AddMinutes(-28), finished: true)
        };

        var retryAt = _demoRateLimited ? now.AddMinutes(14) : (DateTimeOffset?)null;
        var activity = new ModelActivitySnapshot(
            active,
            recent,
            modelId,
            _demoRateLimited,
            retryAt,
            _demoRateLimited ? "演示：上游返回频率或额度受限，正在等待自动退避重试。" : null,
            1);

        var pending = _demoRateLimited ? 12 : active.Count > 0 ? 4 : 0;
        var mergedRl = new AcademicProcessingRunRecord(
            "demo-rl", now.AddMinutes(-25), now.AddMinutes(-3),
            AcademicProcessingRunMode.Official, "demo-g1", "2026级健雄书院通知群", modelId,
            AcademicProcessingRunStatus.Failed, 2, 0, 0, 0, 0, "模型请求频率或额度受限，稍后自动重试。",
            [new AcademicProcessingRunEntry("dm1", now.AddMinutes(-30), "赵老师", "【健雄自习室预告】18:30-20:30 在新教202与204开放", AcademicProcessingEntryOutcome.Failed, "频率受限", [])])
        {
            ConsecutiveRepeatCount = 5
        };
        var okRun = new AcademicProcessingRunRecord(
            "demo-ok", now.AddMinutes(-42), now.AddMinutes(-41),
            AcademicProcessingRunMode.Official, "demo-g1", "2026级健雄书院通知群", modelId,
            AcademicProcessingRunStatus.Succeeded, 2, 1, 0, 0, 1, null,
            [new AcademicProcessingRunEntry("dm0", now.AddMinutes(-45), "助教", "本周五晚提交线性代数第六章习题", AcademicProcessingEntryOutcome.Created, "识别为明确作业截止时间", ["线代第六章习题"])])
        {
            TokenUsage = new AcademicRunTokenUsage(1, 18400, 612, 1, 13200),
            TriggerReason = "立即读取 · 静默封批"
        };

        var wf = new AcademicWorkflowSnapshot(true, DateTimeOffset.UnixEpoch, ["demo-g1"], [], pending, 0, true, true, retryAt, 1);
        var acad = new AcademicDrawerSnapshot(wf, [new("demo-g1", "2026级健雄书院通知群")], "演示中", false)
        {
            ProcessingLedger = _demoRateLimited ? [mergedRl, okRun] : [okRun, mergedRl],
            ProcessingLiveState = new AcademicProcessingLiveState(
                _demoActivePlanets.Contains(ModelPlanetKind.Academic),
                _demoActivePlanets.Contains(ModelPlanetKind.Academic) ? "2026级健雄书院通知群" : null,
                _demoActivePlanets.Contains(ModelPlanetKind.Academic) ? "模型正在核对本批 2 条通知" : null,
                _demoActivePlanets.Contains(ModelPlanetKind.Academic) ? _demoScenarioStartedUtc.AddSeconds(-18) : null,
                pending,
                [])
        };
        return (activity, acad);
    }

    private static ModelActivityCallSnapshot BuildDemoCall(ModelPlanetKind planet, string modelId, DateTimeOffset startedUtc, bool finished = false)
    {
        return planet switch
        {
            ModelPlanetKind.Academic => new ModelActivityCallSnapshot(
                "demo-academic", ModelPlanetKind.Academic, TokenAuditProvider.CodexCli, TokenAuditCallKind.AcademicOfficial,
                "2026级健雄书院通知群", "学业整理 · 官方通知", modelId, "medium",
                startedUtc, finished ? startedUtc.AddSeconds(19) : null,
                finished ? ModelCallOutcome.Succeeded : ModelCallOutcome.Running,
                finished ? "已完成" : "模型核对输出中", finished ? 3 : 2, 46600,
                [
                    new(ModelMaterialKind.Rules, "整理说明", "整理说明与规则", 21100, 1, 45,
                        "系统规则指令：19.4 KB\n用户读取规则：1.1 KB\n已确认澄清答复：620 B",
                        "告诉模型怎么筛选官方学业通知：找出作业、考试、讲座、报名截止等有效事项，对照查重清单避免重复建卡，跳过闲聊。\n同时带上了：你的阅读偏好规则、你亲自回答过的澄清。"),
                    new(ModelMaterialKind.Dedup, "查重清单", "已建事项查重清单", 10800, 19, 23,
                        "已建事项查重条目：19 项（10.5 KB）\n· [日程] 健雄自习室专题答疑 · 2026-12-03 18:30–20:30（已展开详情）\n· [待办] 微积分第六章习题 · 2026-12-04 23:59 截止\n· [日程] 线性代数期中测验 · 2026-12-06 14:00–16:00",
                        "送入了 19 条你已经保存的近 14 天日程与待办（含日期与时间字段），让模型核对新通知是不是重复提醒或变更通知；其中 1 项已按模型请求展开完整详情。\n包含事项示例：\n1. 已展开 · 2026-12-03 18:30–20:30 · 健雄自习室专题答疑（日程）\n2. 2026-12-04 23:59 截止 · 微积分第六章习题（待办）\n3. 2026-12-06 14:00–16:00 · 线性代数期中测验（日程）")
                    {
                        DedupItems =
                        [
                            new("demo-item-1", "健雄自习室专题答疑", "日程", "2026-12-03 18:30–20:30", IsExpandedDetail: true, Location: "新教202/204"),
                            new("demo-item-2", "微积分第六章习题", "待办", "2026-12-04 23:59 截止"),
                            new("demo-item-3", "线性代数期中测验", "日程", "2026-12-06 14:00–16:00", Location: "仙II-205")
                        ]
                    },
                    DemoGroupBackground("demo-jx", "2026级健雄书院通知群", 6040, 4, 13,
                        "{\"derived_group_background\":\"2026级健雄书院官方通知群\",\"knowledge_card\":\"健雄自习室=新教202/204；智c=智能计算C语言\",\"user_group_note\":null}",
                        "向模型提供了「2026级健雄书院通知群」的已有背景与知识卡，用来理解群内简称与语境：\n· 已有群聊简介：2026级健雄书院官方通知群\n· 群内知识卡：健雄自习室=新教202/204；智c=智能计算C语言"),
                    DemoQqMessages("demo-jx", "2026级健雄书院通知群", 5260, 2, 11),
                    new(ModelMaterialKind.Images, "图片附件", "图片与文件附件", 3400, 4, 8,
                        "共附带 4 张图片（编码后 3.3 KB，估算视觉 token 上界 1,280）",
                        "随消息附带了 4 张图片（秋游名单截图与自习室海报），交由模型直接看图识别文字。")
                    {
                        ImageSourceGroups = [new("demo-jx", "2026级健雄书院通知群", ["demo-jx-1", "demo-jx-2"])]
                    }
                ],
                "1) 识别到健雄自习室答疑时间 18:30-20:30、地点新教202/204。\n2) 对比 19 项查重清单未见重复，拟新建日程卡片。\n3) 正在核对秋游名单截图中的姓名匹配…",
                "{\n  \"decisions\": [\n    {\n      \"action\": \"create\",\n      \"kind\": \"schedule\",\n      \"title\": \"健雄自习室专题答疑\",\n      \"location\": \"新教202 / 新教204\"\n    }\n  ]\n}",
                null, null, null,
                finished ? new AiTokenUsage(18400, 612, 19012) { CachedInputTokens = 13200 } : null),

            ModelPlanetKind.Memory => new ModelActivityCallSnapshot(
                "demo-memory", ModelPlanetKind.Memory, TokenAuditProvider.CodexCli, TokenAuditCallKind.AcademicGroupBackground,
                "2026级健雄书院通知群", "群聊记忆 · 增量更新", modelId, "low",
                startedUtc, finished ? startedUtc.AddSeconds(14) : null,
                finished ? ModelCallOutcome.Succeeded : ModelCallOutcome.Running,
                finished ? "已完成" : "模型提炼中", finished ? 3 : 2, 23400,
                [
                    new(ModelMaterialKind.Rules, "整理说明", "整理说明与规则", 9200, 1, 39,
                        "系统规则指令：9.0 KB\n任务说明：群聊背景与术语知识卡提炼指令",
                        "告诉模型怎么总结这个群：通读本批群消息，提炼群用途、发布者角色和近期推进事项，不覆盖你已手动确认的内容。"),
                    DemoGroupBackground("demo-jx", "2026级健雄书院通知群", 6040, 4, 26,
                        "{\"derived_group_background\":\"2026级健雄书院官方通知群\",\"knowledge_card\":\"健雄自习室=新教202/204\",\"user_confirmed_clarifications\":null}",
                        "向模型提供了「2026级健雄书院通知群」的已有背景与知识卡，用于增量比对冲突与重复：\n· 已有群聊简介：2026级健雄书院官方通知群\n· 群内知识卡：健雄自习室=新教202/204"),
                    DemoQqMessages("demo-jx", "2026级健雄书院通知群", 4560, 18, 20),
                    new(ModelMaterialKind.Profile, "整体记忆", "个人整体记忆", 3600, 1, 15,
                        "南京大学 2026 级技术科学试验班、健雄书院，大一修读微积分、线性代数、智c。",
                        "送入了你的个人整体背景，帮模型判断哪些通知与你本人有关：\n· 南京大学 2026 级技术科学试验班、健雄书院，大一修读微积分、线性代数、智c。")
                ],
                "发现新术语线索「信物」在自习室语境下对应信息物理相关答疑，与现有知识卡无冲突，生成 1 条待确认提案。",
                "[\n  {\n    \"topic\": \"用途\",\n    \"summary\": \"该群为 2026 级健雄书院官方通知群，常发布自习室答疑、活动报名和学业提醒。\",\n    \"kind\": \"context\"\n  }\n]",
                null, null, null,
                finished ? new AiTokenUsage(9200, 340, 9540) { CachedInputTokens = 5100 } : null),

            _ => new ModelActivityCallSnapshot(
                "demo-chat", ModelPlanetKind.Chat, TokenAuditProvider.CodexCli, TokenAuditCallKind.ChatFullReadArrangement,
                "本周微积分与线代答疑安排", "主对话 · 整理回答", modelId, "medium",
                startedUtc, finished ? startedUtc.AddSeconds(6) : null,
                finished ? ModelCallOutcome.Succeeded : ModelCallOutcome.Running,
                finished ? "已完成" : "流式作答中", finished ? 3 : 2, 20140,
                [
                    new(ModelMaterialKind.ChatHistory, "对话历史", "当前会话历史", 7900, 6, 39,
                        "历史对话轮次：6 轮\n本轮提问：帮我查一下本周微积分和线代答疑时间地点",
                        "附带了当前对话之前的 6 轮问答记录，方便模型衔接上下文。\n本轮你的提问：帮我查一下本周微积分和线代答疑时间地点。"),
                    DemoGroupBackground("demo-jx", "2026级健雄书院通知群", 6040, 4, 30,
                        "{\"derived_group_background\":\"2026级健雄书院官方通知群\",\"knowledge_card\":\"健雄自习室=新教202/204\"}",
                        "向模型提供了「2026级健雄书院通知群」的背景简介与课程简称知识卡。"),
                    DemoQqMessages("demo-jx", "2026级健雄书院通知群", 1600, 2, 8),
                    new(ModelMaterialKind.Profile, "整体记忆", "个人整体记忆", 4600, 1, 23,
                        "南京大学 2026 级技术科学试验班，大一修读微积分、线性代数、智c。",
                        "送入了你的个人整体背景：\n· 南京大学 2026 级技术科学试验班，大一修读微积分、线性代数、智c。")
                ],
                "已命中 2 条授权原消息引用，按时间先后整理答疑时段并附带原文编号。",
                "本周微积分与线代答疑安排如下：\n1. 健雄自习室专题答疑：明晚 18:30–20:30，新教 202 / 204。",
                null, null, null,
                finished ? new AiTokenUsage(11100, 488, 11588) { CachedInputTokens = 6800 } : null)
        };
    }

    private static ModelActivityMaterial DemoQqMessages(string groupId, string name, int bytes, int count, int percent) =>
        new(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", bytes, count, percent, name)
        {
            QqMessageGroups = [new(groupId, name, Enumerable.Range(1, count).Select(index => $"{groupId}-{index}").ToArray())]
        };

    private static ModelActivityMaterial DemoGroupBackground(string groupId, string name, int bytes, int count,
        int percent, string snapshot, string summary) =>
        new(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", bytes, count, percent, snapshot, summary)
        {
            GroupBackgroundTargets = [new(groupId, name, snapshot)]
        };

    private static ModelActivityCallSnapshot BuildDemoSplitMemoryCall(string callId, string modelId, DateTimeOffset anchorUtc) => callId switch
    {
        "demo-mem-1" => new ModelActivityCallSnapshot(
            "demo-mem-1", ModelPlanetKind.Memory, TokenAuditProvider.CodexCli, TokenAuditCallKind.AcademicGroupBackground,
            "2026级转专业交流群", "群聊记忆 · 阅读群消息", modelId, "medium",
            anchorUtc.AddSeconds(-24), null, ModelCallOutcome.Running, "模型提炼输出中", 2, 29400,
            [
                DemoQqMessages("demo-transfer", "2026级转专业交流群", 27900, 38, 95),
                new(ModelMaterialKind.Rules, "整理说明", "整理说明与规则", 980, 1, 3,
                    "系统规则指令：980 B",
                    "告诉模型怎么总结这个群：提炼群用途、常见发布者与近期推进事项，不要把群友猜测当正式规定。"),
                new(ModelMaterialKind.Profile, "整体记忆", "个人整体记忆", 360, 1, 1,
                    "南京大学 2026 级技术科学试验班、健雄书院。",
                    "送入了你的个人整体背景：\n· 南京大学 2026 级技术科学试验班、健雄书院。"),
                new(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", 160, 1, 1,
                    "{\"user_confirmed_clarifications\":null,\"user_group_note\":null}",
                    "「2026级转专业交流群」目前还没有已保存的群聊简介、知识卡或你的手动备注。\n本轮只向模型送入了一个空模板（表示暂无旧背景可参考，请模型根据本批消息从头提炼）。")
            ],
            "正在总结群用途与转专业时间节点，区分管理员公告与群友经验分享…",
            "[\n  {\n    \"topic\": \"用途\",\n    \"summary\": \"群内交流转专业、大类分流和课程问题，也会分享校园通知，包含个人经验与猜测，不能一律视为正式规定。\",\n    \"kind\": \"context\"\n  }\n]",
            null, null, null, null),

        "demo-mem-2" => new ModelActivityCallSnapshot(
            "demo-mem-2", ModelPlanetKind.Memory, TokenAuditProvider.CodexCli, TokenAuditCallKind.AcademicGroupBackground,
            "2026级健雄书院通知群", "群聊记忆 · 增量更新", modelId, "low",
            anchorUtc.AddSeconds(-15), null, ModelCallOutcome.Running, "模型提炼中", 2, 22600,
            [
                DemoQqMessages("demo-jx", "2026级健雄书院通知群", 16200, 18, 72),
                DemoGroupBackground("demo-jx", "2026级健雄书院通知群", 4200, 4, 19,
                    "{\"derived_group_background\":\"2026级健雄书院官方通知群\",\"knowledge_card\":\"健雄自习室=新教202/204\"}",
                    "向模型提供了「2026级健雄书院通知群」的已有背景与知识卡：\n· 已有群聊简介：2026级健雄书院官方通知群\n· 群内知识卡：健雄自习室=新教202/204"),
                new(ModelMaterialKind.Rules, "整理说明", "整理说明与规则", 1800, 1, 8,
                    "系统规则指令：1.8 KB",
                    "告诉模型如何增量合并已有群记忆：仅更新有新原文依据的段落，不覆盖已确认记录。"),
                new(ModelMaterialKind.Profile, "整体记忆", "个人整体记忆", 400, 1, 2,
                    "南京大学 2026 级技术科学试验班、健雄书院。",
                    "送入了你的个人整体背景：\n· 南京大学 2026 级技术科学试验班、健雄书院。")
            ],
            "正在比对本周自习室答疑安排与已有知识卡，准备补充新学期固定答疑时段…",
            "[\n  {\n    \"topic\": \"事项判断\",\n    \"summary\": \"本周健雄自习室在新教202/204开放微积分、线代与智c答疑。\",\n    \"kind\": \"context\"\n  }\n]",
            null, null, null, null),

        _ => new ModelActivityCallSnapshot(
            "demo-mem-3", ModelPlanetKind.Memory, TokenAuditProvider.CodexCli, TokenAuditCallKind.AcademicGroupBackground,
            "微积分答疑群", "群聊记忆 · 综合整理", modelId, "low",
            anchorUtc.AddSeconds(-8), null, ModelCallOutcome.Running, "综合整合中", 2, 19800,
            [
                DemoQqMessages("demo-calc", "微积分答疑群", 14100, 26, 71),
                DemoGroupBackground("demo-calc", "微积分答疑群", 2000, 1, 10,
                    "{\"derived_group_background\":\"交流微积分习题、作业和助教答疑。\",\"knowledge_card\":\"助教在每周五晚前发布习题解答。\"}",
                    "微积分习题、作业和助教答疑。助教在每周五晚前发布习题解答。"),
                new(ModelMaterialKind.Rules, "整理说明", "整理说明与规则", 2900, 1, 15,
                    "系统规则指令：2.9 KB",
                    "告诉模型如何把多个分批总结整合为 400–1200 字的简洁群记忆，并清除已被回答的旧疑问。"),
                new(ModelMaterialKind.Profile, "整体记忆", "个人整体记忆", 800, 1, 4,
                    "南京大学 2026 级技术科学试验班，大一修读微积分、线性代数、智c。",
                    "送入了你的个人整体背景：\n· 南京大学 2026 级技术科学试验班，大一修读微积分、线性代数、智c。")
            ],
            "正在合并助教答疑时间、每周作业提交方式和常见习题提示…",
            "[\n  {\n    \"topic\": \"角色依据\",\n    \"summary\": \"群内助教每周五晚前发布微积分习题解答并收集纸质作业提交提醒。\",\n    \"kind\": \"context\"\n  }\n]",
            null, null, null, null)
    };

    private void RefreshView()
    {
        var now = UtcNowOverride?.Invoke() ?? DateTimeOffset.UtcNow;
        var (act, acad) = ResolveSnapshots(now);
        var liveAcad = acad?.ProcessingLiveState;
        var workflow = acad?.Workflow;

        var pendingCount = Math.Max(liveAcad?.PendingCount ?? 0, workflow?.Pending ?? 0);
        var quietWaitingCount = Math.Max(liveAcad?.QuietWaitingGroups.Sum(g => g.MessageCount) ?? 0,
            liveAcad?.OfficialBuffer?.MessageCount ?? 0);
        var sealedWaitingCount = Math.Max(liveAcad?.SealedWaitingGroups.Sum(g => g.MessageCount) ?? 0,
            liveAcad?.OfficialSealed?.MessageCount ?? 0);
        var retryWaitingCount = liveAcad?.RetryWaitingCount ?? 0;
        var serviceRetryUtc = workflow?.ServiceRetryAtUtc is { } sr && sr > now ? sr : (DateTimeOffset?)null;
        var isRateLimited = act.IsRateLimited || serviceRetryUtc is not null;
        var isAccountQuota = act.IsAccountQuotaLimited || serviceRetryUtc is not null;
        var effectiveRetryUtc = LaterTimestamp(act.RateLimitRetryAtUtc, serviceRetryUtc);

        var activeAcademicCalls = act.ActiveCalls.Where(c => c.Planet == ModelPlanetKind.Academic).ToArray();
        var activeMemoryCalls = act.ActiveCalls.Where(c => c.Planet == ModelPlanetKind.Memory).ToArray();
        var activeChatCalls = act.ActiveCalls.Where(c => c.Planet == ModelPlanetKind.Chat).ToArray();

        var academicActive = activeAcademicCalls.Length > 0 || liveAcad is { IsActive: true };
        var memoryActive = activeMemoryCalls.Length > 0 || acad?.IsBuildingGroupBackgrounds == true;
        var pendingQuestion = !IsDemoMode && _workspaceViewModel?.HasAnyActiveChatQuestion == true;
        var currentChatStage = pendingQuestion && _workspaceViewModel!.HasActiveQuestion
            ? _workspaceViewModel.AiStageLabel : null;
        var localPreparation = CurrentLocalChatPreparation;
        var hasReadingLanes = act.ReadLanes.Count > 0;
        var hasConcurrentLocalPreparation = localPreparation != ChatLocalPreparation.None && activeChatCalls.Length > 0;
        var showLocalChatSeparately = hasConcurrentLocalPreparation && !hasReadingLanes && act.ActiveCallCount < 3;
        var chatPreparingMaterial = localPreparation switch
        {
            ChatLocalPreparation.CheckingArchive => (ModelMaterialKind?)ModelMaterialKind.QqMessages,
            ChatLocalPreparation.PreparingAttachments => ModelMaterialKind.Images,
            _ => null
        };
        var chatActive = activeChatCalls.Length > 0 || pendingQuestion || hasReadingLanes;
        var totalVisualActive = activeAcademicCalls.Length + activeMemoryCalls.Length + activeChatCalls.Length
            + (activeAcademicCalls.Length == 0 && liveAcad is { IsActive: true } ? 1 : 0)
            + (activeMemoryCalls.Length == 0 && acad?.IsBuildingGroupBackgrounds == true ? 1 : 0)
            + (pendingQuestion && !hasReadingLanes && (activeChatCalls.Length == 0 || showLocalChatSeparately) ? 1 : 0);

        var activeModel = !string.IsNullOrWhiteSpace(act.ActiveModelId)
            ? act.ActiveModelId
            : !string.IsNullOrWhiteSpace(_workspaceViewModel?.SelectedAiModel)
                ? _workspaceViewModel!.SelectedAiModel!
                : "未选择模型";

        // 1. Update Left Rail Header Summary
        var paused = !IsDemoMode && (acad?.IsPaused == true || (workflow is { Enabled: false, EnabledAtUtc: not null }));
        var limitLabel = isAccountQuota ? "额度受限" : "频率受限";
        var demoPrefix = IsDemoMode ? "测试 · " : "";
        var status = totalVisualActive > 0 ? $"进行中 {totalVisualActive}"
            : isRateLimited ? limitLabel
            : hasReadingLanes ? "等待下一批"
            : paused ? "后台已暂停"
            : quietWaitingCount > 0 ? $"缓冲中 · {quietWaitingCount} 条"
            : sealedWaitingCount > 0 ? $"已封批 · {sealedWaitingCount} 条待整理" : "空闲";
        HeaderSummaryText.Text = demoPrefix + status;
        HeaderSummaryText.Foreground = isRateLimited ? RailDangerBrush : totalVisualActive > 0 ? RailGoldBrush : RailMutedBrush;

        // 2. Top glow displays pure Model Name (NO "恒星" wording!) + concise truthful status below
        var modelHeadline = activeModel;
        var modelStatusSub = isRateLimited && totalVisualActive == 0
            ? (effectiveRetryUtc is { } rt
                ? $"{limitLabel} · 上游提示 {FormatBeijingStamp(rt, now)} 后可再试"
                : $"{limitLabel} · 上游未返回重试时间")
            : act.ActiveCallCount > 0 ? $"调用中 {act.ActiveCallCount}"
            : hasReadingLanes ? "等待下一批"
            : currentChatStage is not null ? currentChatStage
            : totalVisualActive > 0 ? "处理中" : "待机";

        // Keep the batch's orbit intact across local preparation and requests with different inputs.
        // Inspectors still use the actual call snapshot whenever the current request includes the material.
        // Recent calls can reveal a category when a short request finished between renders.
        var academicMaterials = _academicMaterialOrbit.Update(liveAcad, activeAcademicCalls.Concat(act.RecentCalls));
        var memoryMaterials = memoryActive && activeMemoryCalls.Length == 0 ? BuildPrepMemoryMaterials() : [];

        var academicSub = activeAcademicCalls.Length > 0
            ? $"{ShortStage(activeAcademicCalls[0].Stage)} · {activeAcademicCalls.Length}路"
            : liveAcad is { IsActive: true }
                ? "准备中"
                : isRateLimited && pendingCount > 0
                    ? $"排队 {pendingCount}"
                    : paused
                        ? "已暂停"
                        : quietWaitingCount > 0
                            ? $"缓冲 {quietWaitingCount}"
                            : sealedWaitingCount > 0 ? $"已封批 {sealedWaitingCount}" : "空闲";

        var memorySub = activeMemoryCalls.Length > 0
            ? $"{ShortStage(activeMemoryCalls[0].Stage)} · {activeMemoryCalls.Length}路"
            : acad?.IsBuildingGroupBackgrounds == true
                ? "更新中"
                : "空闲";

        var chatCallSub = activeChatCalls.Length > 0
            ? $"{ShortStage(activeChatCalls[0].Stage)} · {activeChatCalls.Length}路"
            : hasReadingLanes ? "等待下一批"
            : pendingQuestion ? currentChatStage ?? "其他对话处理中"
            : "空闲";
        var chatSub = hasConcurrentLocalPreparation ? currentChatStage! : chatCallSub;

        UpdateStatusLane(AcademicLane, AcademicIndicator, AcademicStatusSummary, ModelPlanetKind.Academic, academicActive, academicSub, activeAcademicCalls);
        UpdateStatusLane(MemoryLane, MemoryIndicator, MemoryStatusSummary, ModelPlanetKind.Memory, memoryActive, memorySub, activeMemoryCalls);
        UpdateStatusLane(ChatLane, ChatIndicator, ChatStatusSummary, ModelPlanetKind.Chat, chatActive, chatSub,
            hasConcurrentLocalPreparation ? [] : activeChatCalls);
        RenderControlPanel(acad, now, paused, pendingCount, quietWaitingCount, sealedWaitingCount, retryWaitingCount,
            isRateLimited, isAccountQuota, effectiveRetryUtc);

        var showLedger = MonitorLedgerHost.Visibility == Visibility.Visible;
        var needsSecondTick = quietWaitingCount > 0 || liveAcad?.OfficialBuffer is { MessageCount: > 0, IsDeferred: false } ||
            (!showLedger && (totalVisualActive > 0 || (IsDemoMode && isRateLimited)));
        UpdateMonitorTimer(needsSecondTick, isRateLimited ? effectiveRetryUtc : null, now);
        if (showLedger) return;

        var visualPlanets = new List<MonitorPlanetVisualState>(6);
        AppendPlanetVisualNodes(visualPlanets, ModelPlanetKind.Academic, "学业整理", activeAcademicCalls,
            academicActive, !paused, isRateLimited && !academicActive && pendingCount > 0, academicSub, academicMaterials,
            workflowMaterials: _academicMaterialOrbit);
        AppendPlanetVisualNodes(visualPlanets, ModelPlanetKind.Memory, "群聊记忆", activeMemoryCalls,
            memoryActive, true, false, memorySub, memoryMaterials);
        if (hasReadingLanes)
        {
            AppendReadingLaneVisuals(visualPlanets, act, activeChatCalls);
        }
        else if (showLocalChatSeparately)
        {
            AppendPlanetVisualNodes(visualPlanets, ModelPlanetKind.Chat, "主对话", [], true, true, false,
                currentChatStage!, [], chatPreparingMaterial);
            AppendPlanetVisualNodes(visualPlanets, ModelPlanetKind.Chat, "主对话", activeChatCalls,
                true, true, false, chatCallSub, [], laneNumberOffset: 1);
        }
        else
        {
            AppendPlanetVisualNodes(visualPlanets, ModelPlanetKind.Chat, "主对话", activeChatCalls,
                chatActive, true, false, chatSub, [], chatPreparingMaterial);
        }

        OrbitCanvas.UpdateState(new MonitorCanvasState(
            activeModel,
            totalVisualActive,
            isRateLimited && totalVisualActive == 0,
            modelHeadline,
            modelStatusSub,
            visualPlanets));

        foreach (var detail in _detailPanes)
            detail.View.Render(act, acad, now, activeModel, isRateLimited, isAccountQuota, effectiveRetryUtc, pendingCount,
                quietWaitingCount, paused, academicActive, memoryActive, chatActive, academicSub, memorySub, chatSub,
                academicMaterials, memoryMaterials);
    }

    private void UpdateMonitorTimer(bool needsSecondTick, DateTimeOffset? retryAtUtc, DateTimeOffset now)
    {
        if (!IsVisible || (!needsSecondTick && retryAtUtc is null))
        {
            _tickTimer.Stop();
            return;
        }

        var maximumDelayMs = needsSecondTick ? 1000 : int.MaxValue;
        var delayMs = retryAtUtc is { } deadline
            ? Math.Clamp(Math.Ceiling((deadline - now).TotalMilliseconds), 1, maximumDelayMs)
            : maximumDelayMs;
        var interval = TimeSpan.FromMilliseconds(delayMs);
        if (_tickTimer.Interval != interval) _tickTimer.Interval = interval;
        if (!_tickTimer.IsEnabled) _tickTimer.Start();
    }

    private static void UpdateStatusLane(Button lane, Ellipse indicator, TextBlock label, ModelPlanetKind kind,
        bool active, string status, IReadOnlyList<ModelActivityCallSnapshot> calls)
    {
        var hasOutput = calls.Any(call => !string.IsNullOrWhiteSpace(call.OutputText));
        label.Text = hasOutput ? (calls.Count > 1 ? $"已有输出 · {calls.Count} 路" : "已有输出") : status;
        indicator.Fill = active ? RailGoldBrush : Brushes.Transparent;
        indicator.Stroke = active ? RailGoldBrush : RailMutedBrush;
        lane.Tag = new MonitorSelection(MonitorSelectionKind.Planet, Planet: kind);
        System.Windows.Automation.AutomationProperties.SetName(lane, $"{PlanetDisplayName(kind)}，{label.Text}");
    }

    private void StatusLane_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MonitorSelection selection }) OpenDetail(selection);
    }

    internal static void AppendReadingLaneVisuals(List<MonitorPlanetVisualState> planets,
        ModelActivitySnapshot activity, ModelActivityCallSnapshot[] chatCalls)
    {
        var remaining = chatCalls.ToDictionary(call => call.CallId, StringComparer.Ordinal);
        foreach (var lane in activity.ReadLanes)
        {
            ModelActivityCallSnapshot? call = null;
            if (lane.CallId is { } id) remaining.Remove(id, out call);
            planets.Add(new MonitorPlanetVisualState(lane.NodeKey, ModelPlanetKind.Chat, call?.CallId,
                $"主对话 {lane.Number}", call is not null, call is not null, false, call is null ? 0 : 1,
                call is null ? "等待下一批" : ShortStage(call.Stage), call?.Materials ?? []) { IsReadingLane = true });
        }
        AppendPlanetVisualNodes(planets, ModelPlanetKind.Chat, "主对话", remaining.Values.ToArray(),
            true, true, false, "", [], laneNumberOffset: activity.ReadLanes.Count);
    }

    private static void AppendPlanetVisualNodes(
        List<MonitorPlanetVisualState> list,
        ModelPlanetKind kind,
        string displayName,
        ModelActivityCallSnapshot[] activeCalls,
        bool isActive,
        bool isEnabled,
        bool isAlert,
        string fallbackSub,
        IReadOnlyList<ModelActivityMaterial> fallbackMaterials,
        ModelMaterialKind? preparingMaterial = null,
        int laneNumberOffset = 0,
        AcademicMaterialOrbit? workflowMaterials = null)
    {
        if (activeCalls.Length >= 2 || laneNumberOffset > 0)
        {
            // Mitosis: split into N distinct sibling planets (1 per concurrent call) so every live lane gets its own star bundle!
            for (var i = 0; i < activeCalls.Length; i++)
            {
                var c = activeCalls[i];
                list.Add(new MonitorPlanetVisualState(
                    $"{kind}:{c.CallId}",
                    kind,
                    c.CallId,
                    $"{displayName} {i + laneNumberOffset + 1}",
                    true,
                    isEnabled,
                    false,
                    1,
                    Truncate(c.Title, 6),
                    workflowMaterials?.ForCall(c) ?? c.Materials));
            }
            return;
        }

        var single = activeCalls.Length == 1 ? activeCalls[0] : null;
        list.Add(new MonitorPlanetVisualState(
            kind.ToString(),
            kind,
            single?.CallId,
            displayName,
            isActive,
            isEnabled,
            isAlert,
            activeCalls.Length,
            fallbackSub,
            single is null ? fallbackMaterials : workflowMaterials?.ForCall(single) ?? single.Materials,
            preparingMaterial));
    }

    internal sealed class AcademicMaterialOrbit
    {
        private DateTimeOffset? _startedAtUtc;
        private bool _hasDispatched;
        private readonly Dictionary<ModelMaterialKind, ModelActivityMaterial> _membership = [];

        internal IReadOnlyList<ModelActivityMaterial> Update(
            AcademicProcessingLiveState? live,
            IEnumerable<ModelActivityCallSnapshot> calls)
        {
            var startedAtUtc = live is { IsActive: true } ? live.ActiveStartedAtUtc : null;
            if (_startedAtUtc != startedAtUtc)
            {
                _membership.Clear();
                _hasDispatched = false;
                _startedAtUtc = startedAtUtc;
            }
            if (live is not { IsActive: true }) return [];

            foreach (var material in BuildPrepAcademicMaterials(live))
                _membership[material.Kind] = material;

            foreach (var call in calls.Where(BelongsToCurrentBatch))
            {
                _hasDispatched = true;
                foreach (var material in call.Materials)
                    if (!_membership.ContainsKey(material.Kind))
                        _membership.Add(material.Kind, new ModelActivityMaterial(material.Kind, material.ShortName,
                            material.FullName, 0, 0, 0, "", "本批学业整理使用过这类材料。"));
            }

            var result = _membership.Values
                .Select(material => _hasDispatched ? AsOrbitMembership(material) : material)
                .ToArray();
            // An active status without a batch timestamp can be a queue between batches.
            if (startedAtUtc is null) _membership.Clear();
            return result;
        }

        internal IReadOnlyList<ModelActivityMaterial> ForCall(ModelActivityCallSnapshot call)
        {
            if (!BelongsToCurrentBatch(call)) return call.Materials;
            var actualKinds = call.Materials.Select(material => material.Kind).ToHashSet();
            return call.Materials.Concat(_membership.Values
                .Where(material => !actualKinds.Contains(material.Kind))
                .Select(AsOrbitMembership)).ToArray();
        }

        private bool BelongsToCurrentBatch(ModelActivityCallSnapshot call) =>
            _startedAtUtc is { } first && call.StartedAtUtc >= first &&
            call.CallKind is TokenAuditCallKind.AcademicOfficial or TokenAuditCallKind.AcademicOfficialLookup
                or TokenAuditCallKind.AcademicOfficialRepair or TokenAuditCallKind.AcademicOfficialRecheck
                or TokenAuditCallKind.AcademicCommunity or TokenAuditCallKind.AcademicCommunityChronological
                or TokenAuditCallKind.AcademicCommunityLookup or TokenAuditCallKind.AcademicCommunityRepair
                or TokenAuditCallKind.AcademicScheduleReview or TokenAuditCallKind.AcademicKnowledgeReview;

        private static ModelActivityMaterial AsOrbitMembership(ModelActivityMaterial material) =>
            new(material.Kind, material.ShortName, material.FullName, 0, 0, 0, "",
                "这是本批学业整理的材料。每次调用实际发送的内容可在该次调用的输入明细中查看。")
            {
                IsRetainedForWorkflow = true,
                QqMessageGroups = material.QqMessageGroups
            };
    }

    private static IReadOnlyList<ModelActivityMaterial> BuildPrepAcademicMaterials(AcademicProcessingLiveState? live)
    {
        var list = new List<ModelActivityMaterial>
        {
            new(ModelMaterialKind.Rules, "整理说明", "整理说明与规则", 0, 0, 0,
                "正在载入本批学业整理规则与已确认学习规则…",
                "正在组装本轮学业整理规则（告诉模型如何筛选作业、考试与报名截止并避开重复）。"),
            new(ModelMaterialKind.Dedup, "查重清单", "已建事项查重清单", 0, 0, 0,
                "正在整理当前活动事项的查重比对清单…",
                "正在汇总你已保存的日程与待办，马上发给模型核对查重。"),
            new(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", 0, 0, 0,
                "正在读取该群背景摘要与生效知识卡…",
                "等待本批群聊背景与知识卡。")
        };
        var msgCount = Math.Max(live?.ActiveMessageTotalCount ?? 0, live?.ActiveMessages.Count ?? 0);
        var groups = (live?.ActiveMessages ?? [])
            .Where(message => !string.IsNullOrWhiteSpace(message.GroupId) && !string.IsNullOrWhiteSpace(message.MessageId))
            .GroupBy(message => message.GroupId, StringComparer.Ordinal)
            .Select(group => new ModelActivityQqMessageGroup(group.Key, group.First().GroupName,
                group.Select(message => message.MessageId).Distinct(StringComparer.Ordinal).ToArray()))
            .ToArray();
        list.Add(new(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", 0, msgCount, 0, "")
        {
            // Previews can be capped before the call starts. Publish the set only when it is complete.
            QqMessageGroups = live?.ActiveMessages.Count == msgCount ? groups : []
        });
        if (live?.ActiveMessages.Any(m => m.MediaCount > 0) == true)
        {
            var imgCount = live.ActiveMessages.Sum(m => m.MediaCount);
            list.Add(new(ModelMaterialKind.Images, "图片附件", "图片与文件附件", 0, imgCount, 0,
                $"消息预览中有 {imgCount} 个附件",
                $"消息预览中有 {imgCount} 个附件，正在准备可供模型读取的资料。"));
        }
        return list;
    }

    private static IReadOnlyList<ModelActivityMaterial> BuildPrepMemoryMaterials() =>
    [
        new(ModelMaterialKind.Rules, "整理说明", "整理说明与规则", 0, 0, 0,
            "正在载入群聊背景与知识卡提炼规则…",
            "正在组装群聊记忆提炼说明，准备让模型总结群用途与近期事项。"),
        new(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", 0, 0, 0,
            "正在载入已有群背景与知识卡…",
            "正在读取群内已保存的背景简介与备注（若尚未建立则会送入空模板）。"),
        new(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", 0, 0, 0,
            "正在采样近期增量群聊消息…",
            "正在筛选近期新增的群聊文字消息，准备交给模型提炼。"),
        new(ModelMaterialKind.Profile, "整体记忆", "个人整体记忆", 0, 0, 0,
            "正在载入个人整体记忆文档…",
            "正在读取你的个人整体档案，帮助模型判断消息与你的关联度。")
    ];

    private void RenderControlPanel(
        AcademicDrawerSnapshot? acad,
        DateTimeOffset now,
        bool paused,
        int pendingCount,
        int quietWaitingCount,
        int sealedWaitingCount,
        int retryWaitingCount,
        bool isRateLimited,
        bool isAccountQuota,
        DateTimeOffset? retryUtc)
    {
        var workflow = acad?.Workflow;
        var hasWorkflow = !IsDemoMode && _academicSource is not null && workflow?.EnabledAtUtc is not null;
        var failedCount = workflow?.Failed ?? 0;
        AcademicEnabledToggle.IsEnabled = !_busy && hasWorkflow;
        AcademicEnabledToggle.IsChecked = IsDemoMode ? workflow?.Enabled == true : hasWorkflow && !paused;
        AcademicEnabledToggle.ToolTip = IsDemoMode ? "测试中" : !hasWorkflow ? "尚未授权学业整理" : paused ? "恢复自动整理" : "暂停自动整理";

        QqAutoReceiveToggle.IsEnabled = !_busy && !IsDemoMode && _workspaceViewModel is { CanManageWorkspace: true };
        QqAutoReceiveToggle.IsChecked = IsDemoMode || _workspaceViewModel?.AutoReceiveEnabled == true;
        QqAutoReceiveToggle.ToolTip = IsDemoMode ? "测试中" : QqAutoReceiveToggle.IsChecked == true ? "暂停自动收件" : "开启自动收件";

        QueueCountText.Text = FormatQueueCountLabel(pendingCount, quietWaitingCount, sealedWaitingCount, retryWaitingCount);
        var buildingMemory = acad?.IsBuildingGroupBackgrounds == true;
        var live = acad?.ProcessingLiveState;
        var isServiceRateLimited = workflow?.ServiceRetryAtUtc > now;
        if (live?.OfficialBuffer is { MessageCount: > 0 } buffer)
        {
            var display = FormatOfficialBufferDisplay(buffer, now);
            BufferHeadlineText.Text = display.Headline;
            BufferStatusText.Text = display.Status;
            if (display.ShowTimeline)
            {
                BufferEtaMainRun.Text = display.EtaMain;
                BufferEtaNoteRun.Text = display.EtaNote;
                BufferEtaText.Visibility = Visibility.Visible;
                BufferProgressBar.CooldownFraction = display.CooldownFraction;
                BufferProgressBar.NowFraction = display.NowFraction;
                BufferProgressBar.ExpectedFraction = display.ExpectedFraction;
                BufferTickStartText.Text = display.TickStart;
                BufferTickCooldownText.Text = display.TickCooldown;
                BufferTickLatestText.Text = display.TickLatest;
                BufferProgressPanel.Visibility = Visibility.Visible;
                BufferDetailText.Visibility = Visibility.Collapsed;
                BufferDetailText.Text = "";
            }
            else
            {
                BufferEtaMainRun.Text = "";
                BufferEtaNoteRun.Text = "";
                BufferEtaText.Visibility = Visibility.Collapsed;
                BufferProgressPanel.Visibility = Visibility.Collapsed;
                BufferDetailText.Text = display.DetailText;
                BufferDetailText.Visibility = Visibility.Visible;
            }
            OfficialBufferCard.Visibility = Visibility.Visible;
        }
        else if (ResolveOfficialSealed(live) is { MessageCount: > 0 } sealedState)
        {
            var display = FormatOfficialSealedDisplay(sealedState, now, isRateLimited || isServiceRateLimited);
            BufferHeadlineText.Text = display.Headline;
            BufferStatusText.Text = display.Status;
            BufferEtaMainRun.Text = "";
            BufferEtaNoteRun.Text = "";
            BufferEtaText.Visibility = Visibility.Collapsed;
            BufferProgressPanel.Visibility = Visibility.Collapsed;
            BufferDetailText.Text = display.DetailText;
            BufferDetailText.Visibility = Visibility.Visible;
            OfficialBufferCard.Visibility = Visibility.Visible;
        }
        else
        {
            OfficialBufferCard.Visibility = Visibility.Collapsed;
        }
        var sealedStatus = isServiceRateLimited ? "已封批 · 等待限流结束" : "已封批";
        var waiting = (live?.SealedWaitingGroups ?? []).Select(group => new QuietGroupRow(group.GroupName,
                $"{group.MessageCount} 条 · {sealedStatus}"))
            .Concat((live?.QuietWaitingGroups ?? []).Select(group => new QuietGroupRow(group.GroupName,
                $"{group.MessageCount} 条")))
            .ToArray();
        if (!_railWaitingGroups.SequenceEqual(waiting))
        {
            _railWaitingGroups = waiting;
            QuietQueueList.ItemsSource = waiting;
        }
        QueueDetailText.Text = isRateLimited
            ? (retryUtc is { } rt
                ? $"上游提示 {FormatBeijingStamp(rt, now)} 后可再试"
                : isAccountQuota ? "上游回报额度受限，未返回重试时间" : "上游回报频率受限，未返回重试时间")
            : live is { RetryWaitingCount: > 0 }
                ? live.NextRetryUtc is { } retryAt && retryAt > now
                    ? $"{live.RetryWaitingCount} 条等待重试 · 下次 {FormatBeijingStamp(retryAt, now)}"
                    : $"{live.RetryWaitingCount} 条待重试"
                : buildingMemory ? acad?.GroupBackgroundStatus ?? "" : "";
        QueueDetailText.Visibility = QueueDetailText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        FlushQuietButton.Visibility = quietWaitingCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        FlushQuietButton.IsEnabled = !_busy && hasWorkflow && !paused && quietWaitingCount > 0;
        FullRefreshButton.IsEnabled = !_busy && hasWorkflow && !paused;

        GroupMemoryActionButton.IsEnabled = !_busy && !_groupMemoryStarting && !IsDemoMode && _academicSource is not null;
        GroupMemoryActionButton.Content = buildingMemory ? "暂停群记忆更新" : "立即更新群记忆";
        GroupMemoryActionButton.SetResourceReference(ForegroundProperty, buildingMemory ? "RailDanger" : "RailInk");
        GroupMemoryActionButton.SetResourceReference(BorderBrushProperty, buildingMemory ? "RailDangerBorder" : "RailButtonBorder");

        RetryRateLimitButton.Visibility = isRateLimited || failedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        RetryRateLimitButton.IsEnabled = !_busy && (IsDemoMode || (_academicSource is not null && hasWorkflow && !paused));
        var hasAnyQueued = pendingCount > 0 || quietWaitingCount > 0 || sealedWaitingCount > 0 || retryWaitingCount > 0;
        ClearQueueButton.Visibility = hasAnyQueued ? Visibility.Visible : Visibility.Collapsed;
        ClearQueueButton.IsEnabled = !_busy && !IsDemoMode && _academicSource is not null && hasAnyQueued;

        var fragments = acad?.OpenFragments ?? [];
        if (!_railFragments.SequenceEqual(fragments))
        {
            _railFragments = fragments.ToArray();
            OpenFragmentsListHost.Children.Clear();
        }
        if (!IsDemoMode && fragments.Count > 0 && _academicSource is not null)
        {
            OpenFragmentsSection.Visibility = Visibility.Visible;
            OpenFragmentsHeader.Text = $"存疑碎片 · {fragments.Count} 条";
            if (OpenFragmentsListHost.Children.Count > 0) return;
            foreach (var f in fragments.Take(15))
            {
                var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
                var closeBtn = new Button
                {
                    Content = "清掉",
                    Style = (Style)FindResource("MonitorRailQuietAction"),
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                var fid = f.Id;
                closeBtn.Click += (_, _) => _ = RunActionAsync("已清掉该条存疑碎片。", () => _academicSource.CloseFragmentAsync(fid));
                DockPanel.SetDock(closeBtn, Dock.Right);
                row.Children.Add(closeBtn);

                var info = new StackPanel();
                info.Children.Add(new TextBlock
                {
                    Text = $"{f.Source.GroupName} · 缺：{f.Missing}",
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = RailInkBrush,
                    TextWrapping = TextWrapping.Wrap
                });
                info.Children.Add(new TextBlock
                {
                    Text = Truncate(f.Quote, 80),
                    FontSize = 11,
                    Foreground = RailMutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0)
                });
                row.Children.Add(info);

                OpenFragmentsListHost.Children.Add(new Border
                {
                    BorderBrush = RailLineBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Child = row
                });
            }
        }
        else
        {
            OpenFragmentsSection.Visibility = Visibility.Collapsed;
        }
    }

    // ===================== Event Handlers =====================
    private void DemoScenario_OnChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || !IsDemoMode || _suppressDemoRadioEvent || sender is not RadioButton rb || rb.Tag is not string tag) return;
        SelectDemoScenario(tag);
    }

    private void DemoAutoCycle_OnClick(object sender, RoutedEventArgs e)
    {
        if (CanAutoCycleDemo)
        {
            _demoAutoCycleStep = 1;
            SelectDemoScenario(AutoCycleOrder[_demoAutoCycleStep], fromAutoCycle: true);
            _demoCycleTimer.Start();
        }
        else
        {
            _demoCycleTimer.Stop();
        }
    }

    internal void OpenInboxBatch(string groupId, IReadOnlyList<string> messageIds)
    {
        if (!_detached && !IsDemoMode && messageIds.Count > 0) _openInboxBatch?.Invoke(groupId, messageIds);
    }

    internal void OpenInboxBatch(ModelActivityQqMessageGroup group)
    {
        if (!CanOpenInboxBatch || group.MessageCount == 0) return;
        if (IsDemoMode) _openDemoInboxBatch?.Invoke(group);
        else OpenInboxBatch(group.GroupId, group.MessageIds);
    }

    internal void OpenGroupBackground(ModelMonitorGroupBackgroundTarget target)
    {
        if (!CanOpenGroupBackground) return;
        if (IsDemoMode) _openDemoGroupBackground?.Invoke(target);
        else _openGroupBackground?.Invoke(target);
    }

    internal void OpenAcademicDrawer(string? itemId = null)
    {
        if (_detached) return;
        if (IsDemoMode)
        {
            ShowNotice("演示模式仅展示模拟数据，退出测试后可直接跳转到对应学业事项。");
            return;
        }
        _openAcademicDrawer?.Invoke(itemId);
    }

    internal void OpenPersonalMemory()
    {
        if (_detached) return;
        if (IsDemoMode)
        {
            ShowNotice("演示模式仅展示模拟数据，退出测试后可直接跳转到个人整体记忆。");
            return;
        }
        _openPersonalMemory?.Invoke();
    }

    internal void OpenAcademicSettingsFromMaterial()
    {
        if (_detached) return;
        if (IsDemoMode)
        {
            ShowNotice("演示模式仅展示模拟数据，退出测试后可直接跳转到学业整理设置。");
            return;
        }
        _openAcademicSettings?.Invoke();
    }

    internal void OpenMainChatFromMaterial()
    {
        if (_detached) return;
        if (IsDemoMode)
        {
            ShowNotice("演示模式仅展示模拟数据，退出测试后可直接跳转到主对话。");
            return;
        }
        _focusMainChat?.Invoke();
    }

    internal void SetDemoDrilldownOpen(bool open)
    {
        _demoDrilldownOpen = open;
        if (CanAutoCycleDemo) _demoCycleTimer.Start();
        else _demoCycleTimer.Stop();
    }

    internal void ShowGroupBackgroundNavigationNotice(string text) => ShowNotice(text);

    private void HeaderUsage_OnClick(object sender, RoutedEventArgs e) => _openModelUsage?.Invoke();

    private void HeaderClose_OnClick(object sender, RoutedEventArgs e) => _closeRequested?.Invoke();

    internal void ExecuteFocusAction((string Mode, string CallId, ModelPlanetKind Planet) tag)
    {
        switch (tag.Mode)
        {
            case "abort":
                OnCanvasPlanetAbortRequested(tag.Planet, tag.CallId);
                break;
            case "abort-all":
                OnCanvasPlanetAbortRequested(tag.Planet, null);
                break;
            case "demo-run" when IsDemoMode:
                _demoRateLimited = false;
                _demoActivePlanets.Add(tag.Planet);
                ShowNotice($"演示：已触发「{PlanetDisplayName(tag.Planet)}」。");
                RefreshView();
                break;
            case "flush" when !IsDemoMode && _academicSource is not null:
                _ = RunActionAsync(ServiceHoldNotice("已登记立即封批整理请求"), () => _academicSource.FlushQuietWindowAsync());
                break;
            case "refresh" when !IsDemoMode && _academicSource is not null:
                _ = RunActionAsync(ServiceHoldNotice("已发起学业全面刷新"), () => _academicSource.RefreshAsync());
                break;
            case "run-memory" when !IsDemoMode && _academicSource is not null:
                _ = StartGroupMemoryBuildAsync("模型监控立即更新按钮");
                break;
            case "pause-memory" when !IsDemoMode && _academicSource is not null:
                _ = RunActionAsync("已请求暂停群聊记忆更新。", () => _academicSource.PauseGroupBackgroundsAsync());
                break;
        }
    }

    private string ServiceHoldNotice(string baseSuccess)
    {
        var now = DateTimeOffset.UtcNow;
        if (_liveAcademicSnapshot?.Workflow?.ServiceRetryAtUtc is { } holdUntil && holdUntil > now)
            return $"{baseSuccess}（当前受供应商退避期限制，预计 {FormatBeijingStamp(holdUntil, now)} 后才允许重新派发）。";
        return baseSuccess + "。";
    }

    private void AcademicEnabledToggle_OnClick(object sender, RoutedEventArgs e)
    {
        if (_academicSource is null || IsDemoMode) return;
        var wantEnabled = AcademicEnabledToggle.IsChecked == true;
        _ = RunActionAsync(wantEnabled ? "已开启后台学业整理。" : "已暂停后台学业整理。",
            () => _academicSource.SetPausedAsync(!wantEnabled));
    }

    private int _autoReceiveToggleRequest;

    private async void QqAutoReceiveToggle_OnClick(object sender, RoutedEventArgs e)
    {
        if (_workspaceViewModel is null || IsDemoMode) return;
        var request = ++_autoReceiveToggleRequest;
        var want = QqAutoReceiveToggle.IsChecked == true;
        _workspaceViewModel.AutoReceiveEnabled = want;
        if (!want)
        {
            ShowNotice("已暂停 QQ 自动收件。");
            RefreshView();
            return;
        }
        if (!_workspaceViewModel.IsLiveConnected)
        {
            ShowNotice("已保存自动收件偏好（连接 QQ 后生效）。");
            RefreshView();
            return;
        }
        ShowNotice("正在启动 QQ 自动收件…");
        RefreshView();
        try { await _workspaceViewModel.ReceptionPreferenceTask; }
        catch { /* Handled via ReceptionHealth below. */ }
        if (_detached || request != _autoReceiveToggleRequest || !_workspaceViewModel.AutoReceiveEnabled) return;
        if (_workspaceViewModel.ReceptionHealth.State == ReceptionHealthState.Failed)
            ShowNotice("QQ 自动收件未能启动，请检查 QQ 连接。", isError: true);
        else
            ShowNotice("已启动 QQ 自动收件。");
        RefreshView();
    }

    private void ControlFlushQuiet_OnClick(object sender, RoutedEventArgs e)
    {
        if (_academicSource is null || IsDemoMode) return;
        _ = RunActionAsync(ServiceHoldNotice("已登记立即封批整理请求"), () => _academicSource.FlushQuietWindowAsync());
    }

    private void ControlRefresh_OnClick(object sender, RoutedEventArgs e)
    {
        if (_academicSource is null || IsDemoMode) return;
        _ = RunActionAsync(ServiceHoldNotice("已发起学业全面刷新"), () => _academicSource.RefreshAsync());
    }

    private void ControlGroupMemory_OnClick(object sender, RoutedEventArgs e)
    {
        if (_academicSource is null || IsDemoMode) return;
        var building = _liveAcademicSnapshot?.IsBuildingGroupBackgrounds == true;
        if (building)
            _ = RunActionAsync("已请求暂停群聊记忆更新。", () => _academicSource.PauseGroupBackgroundsAsync());
        else
            _ = StartGroupMemoryBuildAsync("模型监控立即更新按钮");
    }

    private async Task StartGroupMemoryBuildAsync(string triggerReason)
    {
        if (_academicSource is not { } source || _busy || _groupMemoryStarting || IsDemoMode) return;
        _groupMemoryStarting = true;
        ShowNotice("已提交群聊记忆更新任务，运行期间可随时暂停。");
        RefreshView();
        Task buildTask;
        try
        {
            using var monitorTrigger = ModelActivityHub.PushTriggerReason(ModelPlanetKind.Memory, triggerReason);
            buildTask = source.BuildGroupBackgroundsAsync();
        }
        catch (Exception error)
        {
            _groupMemoryStarting = false;
            ShowNotice(error.Message, isError: true);
            RefreshView();
            return;
        }
        // Release the starting guard immediately so the Pause button stays clickable while the multi-minute run executes.
        _groupMemoryStarting = false;
        if (!buildTask.IsCompleted) QueueAcademicRefresh();
        RefreshView();
        try
        {
            await buildTask;
        }
        catch (Exception error)
        {
            if (!_detached && ReferenceEquals(source, _academicSource)) ShowNotice(error.Message, isError: true);
            return;
        }
        if (_detached || !ReferenceEquals(source, _academicSource)) return;
        RequestAcademicRefresh(showGroupMemoryCompletion: true);
    }

    internal void ControlRetry_OnClick(object sender, RoutedEventArgs e)
    {
        if (IsDemoMode)
        {
            SelectDemoScenario("single");
            ShowNotice("演示：已模拟恢复并重新触发学业整理。");
            return;
        }
        _hub?.ClearRateLimitNotice();
        if (_academicSource is null)
        {
            ShowNotice("已清除当前限流提示。");
            return;
        }
        var now = DateTimeOffset.UtcNow;
        var notice = _liveAcademicSnapshot?.Workflow?.ServiceRetryAtUtc is { } holdUntil && holdUntil > now
            ? $"已重置本地失败计数，但当前仍处于供应商退避期至 {FormatBeijingStamp(holdUntil, now)}，暂不会绕过上游限制发请求。"
            : "已将待重试通知重新排入队列。";
        _ = RunActionAsync(notice, () => _academicSource.RetryAsync());
    }

    internal void ControlClearQueue_OnClick(object sender, RoutedEventArgs e)
    {
        if (IsDemoMode)
        {
            SelectDemoScenario("idle");
            ShowNotice("演示：已模拟清空待处理队列。");
            return;
        }
        if (_academicSource is null) return;
        _ = RunActionAsync("已清空官方待处理队列（已保存事项与原消息不受影响）。", () => _academicSource.ClearPendingQueueAsync());
    }

    private async Task RunActionAsync(string successNotice, Func<Task> operation)
    {
        if (_busy) return;
        _busy = true;
        RefreshView();
        try
        {
            await operation();
            ShowNotice(successNotice);
        }
        catch (Exception error)
        {
            ShowNotice(error.Message, isError: true);
        }
        finally
        {
            _busy = false;
            QueueAcademicRefresh();
            RefreshView();
        }
    }

    private void ShowNotice(string text, bool isError = false)
    {
        ActionNoticeBar.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        ActionNoticeText.Text = text;
        ActionNoticeText.Foreground = isError ? RailDangerBrush : RailGoldBrush;
    }

    // ===================== Formatting Helpers =====================

    internal static string PlanetDisplayName(ModelPlanetKind kind) => kind switch
    {
        ModelPlanetKind.Academic => "学业整理",
        ModelPlanetKind.Memory => "群聊记忆",
        _ => "主对话"
    };

    internal sealed record OfficialBufferDisplay(
        string Headline,
        string Status,
        bool ShowTimeline,
        string EtaMain,
        string EtaNote,
        double CooldownFraction,
        double NowFraction,
        double ExpectedFraction,
        string TickStart,
        string TickCooldown,
        string TickLatest,
        string DetailText);

    internal sealed record OfficialSealedDisplay(
        string Headline,
        string Status,
        string PackSummaryLine,
        string DetailText);

    internal static string FormatQueueCountLabel(int pendingCount, int quietWaitingCount,
        int sealedWaitingCount = 0, int retryWaitingCount = 0)
    {
        var breakdown = Math.Max(0, quietWaitingCount) + Math.Max(0, sealedWaitingCount) + Math.Max(0, retryWaitingCount);
        var total = Math.Max(Math.Max(0, pendingCount), breakdown);
        return $"共 {total:N0} 条";
    }

    internal static AcademicOfficialSealedState? ResolveOfficialSealed(AcademicProcessingLiveState? live)
    {
        if (live?.OfficialSealed is { MessageCount: > 0 } sealedState) return sealedState;
        if (live?.SealedWaitingGroups is not { Count: > 0 } groups) return null;
        var count = groups.Sum(group => group.MessageCount);
        return count <= 0
            ? null
            : new AcademicOfficialSealedState(count, groups.Count, null, AcademicOfficialSealReason.Unknown,
                AcademicLearningSettings.DefaultOfficialQuietSettleSeconds);
    }

    internal static OfficialBufferDisplay FormatOfficialBufferDisplay(
        AcademicOfficialBufferState buffer, DateTimeOffset nowUtc)
    {
        var headline = $"缓冲区 {buffer.MessageCount:N0} 条 · 来自 {buffer.GroupCount:N0} 个群";
        if (buffer.IsDeferred)
        {
            var deferredStatus = "启动补查中，补查完成后一起打包";
            var detail = $"补查期间不打包，也不按最长跨度截断\n第一条到达：{FormatBeijingStamp(buffer.FirstMessageAtUtc, nowUtc)}";
            return new OfficialBufferDisplay(headline, deferredStatus, false, "", "", 0.0, 0.0, 0.0, "", "", "", detail);
        }

        var isCooling = nowUtc < buffer.EarliestPackAtUtc;
        var isPackingSoon = nowUtc >= buffer.ExpectedPackAtUtc;
        var status = isPackingSoon ? "即将打包"
            : isCooling ? "冷静期中"
            : $"有人还在发，等安静 {FormatQuietSettleDuration(buffer.QuietSettleSeconds)}";
        var etaMain = $"预计 {FormatBeijingStamp(buffer.ExpectedPackAtUtc, nowUtc, includeSeconds: true)} 打包";
        var etaNote = isPackingSoon ? " 即将封批"
            : buffer.ExpectedPackAtUtc >= buffer.LatestPackAtUtc ? " 已达最长跨度，不再顺延"
            : isCooling ? " 若之后无人再发"
            : " 再有人发会顺延";

        var totalTicks = (buffer.LatestPackAtUtc - buffer.FirstMessageAtUtc).Ticks;
        static double Fraction(DateTimeOffset target, DateTimeOffset start, long spanTicks) =>
            spanTicks <= 0 ? 1.0 : Math.Clamp((target - start).Ticks / (double)spanTicks, 0.0, 1.0);

        return new OfficialBufferDisplay(
            headline,
            status,
            ShowTimeline: true,
            etaMain,
            etaNote,
            CooldownFraction: Fraction(buffer.EarliestPackAtUtc, buffer.FirstMessageAtUtc, totalTicks),
            NowFraction: Fraction(nowUtc, buffer.FirstMessageAtUtc, totalTicks),
            ExpectedFraction: Fraction(buffer.ExpectedPackAtUtc, buffer.FirstMessageAtUtc, totalTicks),
            TickStart: $"{FormatBeijingStamp(buffer.FirstMessageAtUtc, nowUtc)} 第一条",
            TickCooldown: $"{FormatBeijingStamp(buffer.EarliestPackAtUtc, nowUtc)} 冷静期到",
            TickLatest: $"{FormatBeijingStamp(buffer.LatestPackAtUtc, nowUtc)} 最晚",
            DetailText: "");
    }

    internal static OfficialSealedDisplay FormatOfficialSealedDisplay(
        AcademicOfficialSealedState sealedState, DateTimeOffset nowUtc, bool isRateLimited)
    {
        var headline = $"已打包 {sealedState.MessageCount:N0} 条 · 来自 {sealedState.GroupCount:N0} 个群";
        var status = isRateLimited ? "等待限流结束" : "正在送去整理";
        var reasonLabel = sealedState.Reason switch
        {
            AcademicOfficialSealReason.QuietSettled => $"安静满 {FormatQuietSettleDuration(sealedState.QuietSettleSeconds)}",
            AcademicOfficialSealReason.MaxSpanReached => "最长跨度到点",
            AcademicOfficialSealReason.ManualFlush => "手动封批",
            AcademicOfficialSealReason.BypassRefresh => "全面刷新",
            _ => null
        };
        var packSummary = sealedState.SealedAtUtc is { } atUtc
            ? (reasonLabel is null
                ? $"{FormatBeijingStamp(atUtc, nowUtc, includeSeconds: true)} 打包"
                : $"{FormatBeijingStamp(atUtc, nowUtc, includeSeconds: true)} 打包（{reasonLabel}）")
            : (reasonLabel is null ? "已完成打包" : $"已完成打包（{reasonLabel}）");
        return new OfficialSealedDisplay(
            headline,
            status,
            packSummary,
            $"{packSummary}\n之后来的消息会进入新的缓冲区");
    }

    internal static string FormatQuietSettleDuration(int seconds) => seconds switch
    {
        _ when seconds >= 60 && seconds % 60 == 0 => $"{seconds / 60} 分钟",
        _ => $"{seconds} 秒"
    };

    internal static string FormatBeijingStamp(DateTimeOffset utc, DateTimeOffset nowUtc, bool includeSeconds = false)
    {
        var target = utc.ToOffset(BeijingOffset);
        var current = nowUtc.ToOffset(BeijingOffset);
        var timePart = includeSeconds ? "HH:mm:ss" : "HH:mm";
        if (target.Year != current.Year)
            return target.ToString("yyyy-MM-dd " + timePart, System.Globalization.CultureInfo.InvariantCulture);
        if (target.Date != current.Date)
            return target.ToString("MM-dd " + timePart, System.Globalization.CultureInfo.InvariantCulture);
        return target.ToString(timePart, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static DateTimeOffset? LaterTimestamp(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null ? first : first >= second ? first : second;

    private static string ShortStage(string stage)
    {
        if (string.IsNullOrWhiteSpace(stage)) return "进行中";
        if (stage.Contains("追查", StringComparison.Ordinal) || stage.Contains("补查", StringComparison.Ordinal)) return "追查详情";
        if (stage.Contains("思考", StringComparison.Ordinal)) return "思考中";
        if (stage.Contains("输出", StringComparison.Ordinal)) return "输出中";
        if (stage.Contains("核对", StringComparison.Ordinal)) return "核对中";
        if (stage.Contains("提炼", StringComparison.Ordinal)) return "提炼中";
        if (stage.Contains("作答", StringComparison.Ordinal)) return "作答中";
        if (stage.Contains("搜索", StringComparison.Ordinal) || stage.Contains("网页", StringComparison.Ordinal)) return "查网页";
        if (stage.Contains("图片", StringComparison.Ordinal) || stage.Contains("文件", StringComparison.Ordinal)) return "读附件";
        if (stage.Contains("中止", StringComparison.Ordinal)) return "中止中";
        if (stage.Contains("返回", StringComparison.Ordinal)) return "已返回";
        return stage.Length <= 4 ? stage : stage[..4];
    }

    internal static string OutcomeLabel(ModelCallOutcome outcome) => outcome switch
    {
        ModelCallOutcome.Running => "进行中",
        ModelCallOutcome.Succeeded => "已返回",
        ModelCallOutcome.Cancelled => "已中止",
        ModelCallOutcome.RateLimited => "限流受限",
        _ => "失败"
    };

    internal static string Truncate(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= max ? clean : clean[..max] + "…";
    }

    internal static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush FreezeBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
