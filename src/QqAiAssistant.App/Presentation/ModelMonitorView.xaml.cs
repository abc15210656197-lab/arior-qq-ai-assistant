using System.ComponentModel;
using System.Text;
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

    // Warm antique-gold ratio shades adapted for the left #6A005E purple rail
    private static readonly Brush[] RatioPalette =
    [
        FreezeBrush(0xF1, 0xDD, 0xA8),
        FreezeBrush(0xDE, 0xC0, 0x7B),
        FreezeBrush(0xC7, 0xA3, 0x5A),
        FreezeBrush(0xAB, 0x85, 0x43),
        FreezeBrush(0x8E, 0x6C, 0x34)
    ];

    // Left purple-rail color palette (zero jarring colors, harmonious with #6A005E shell)
    private static readonly SolidColorBrush RailInkBrush = FreezeBrush(0xFF, 0xFD, 0xF9);
    private static readonly SolidColorBrush RailGoldBrush = FreezeBrush(0xF1, 0xDD, 0xA8);
    private static readonly SolidColorBrush RailGoldStrongBrush = FreezeBrush(0xE8, 0xCB, 0x82);
    private static readonly SolidColorBrush RailMutedBrush = FreezeBrush(0xDF, 0xCA, 0xDD);
    private static readonly SolidColorBrush RailDimBrush = FreezeBrush(0xBE, 0x9F, 0xBC);
    private static readonly SolidColorBrush RailLineBrush = FreezeBrush(0x26, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush RailGoldLineBrush = FreezeBrush(0x4A, 0xF1, 0xDD, 0xA8);
    private static readonly SolidColorBrush RailGoldCardBgBrush = FreezeBrush(0x1E, 0xF1, 0xDD, 0xA8);
    private static readonly SolidColorBrush RailSiblingCardBgBrush = FreezeBrush(0x14, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush RailSiblingBorderBrush = FreezeBrush(0x30, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush RailChipBgBrush = FreezeBrush(0x1B, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush RailDangerBrush = FreezeBrush(0xFF, 0xB8, 0xB0);
    private static readonly SolidColorBrush RailDangerBorderBrush = FreezeBrush(0x66, 0xFF, 0xB8, 0xB0);
    private static readonly SolidColorBrush RailButtonBorderBrush = FreezeBrush(0x38, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush RailIdleDotStrokeBrush = FreezeBrush(0x70, 0xDF, 0xCA, 0xDD);
    private static readonly SolidColorBrush RailActiveDotFillBrush = FreezeBrush(0x44, 0xF1, 0xDD, 0xA8);

    private static readonly string[] AutoCycleOrder = ["idle", "single", "dual", "split3", "triple", "ratelimit"];

    private ModelActivityHub? _hub;
    private IAcademicDrawerSource? _academicSource;
    private MainWindowViewModel? _workspaceViewModel;
    private Action? _openModelUsage;
    private Action? _focusMainChat;
    private Action? _closeRequested;
    private Action? _openAcademicSettings;

    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _demoCycleTimer;

    private ModelActivitySnapshot _liveActivitySnapshot = new([], [], LocalAiDefaults.PreferredModelId, false, null, null, 0);
    private AcademicDrawerSnapshot? _liveAcademicSnapshot;

    // Isolated demo-mode state (never mutates real ModelActivityHub or real stores)
    private string _demoMode = "live"; // "live" | "single" | "dual" | "triple" | "split3" | "ratelimit" | "idle"
    private readonly HashSet<ModelPlanetKind> _demoActivePlanets = [];
    private readonly List<string> _demoSplitMemoryIds = [];
    private bool _demoRateLimited;
    private DateTimeOffset _demoScenarioStartedUtc = DateTimeOffset.UtcNow;
    private int _demoAutoCycleStep;
    private bool _suppressDemoRadioEvent;

    private MonitorSelection _selection = new(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic);
    private ModelPlanetKind _lastPlanetBeforeMaterial = ModelPlanetKind.Academic;
    private string? _selectedCallId;
    private ModelMaterialKind? _expandedMaterial;
    private readonly HashSet<ModelMaterialKind> _expandedRawMaterials = [];
    private readonly Dictionary<ModelMaterialKind, MaterialDisclosure> _materialDisclosures = [];
    private IReadOnlyList<ModelActivityMaterial>? _renderedMaterials;
    private HashSet<ModelMaterialKind> _renderedSharedKinds = [];
    private (bool Active, bool Preparing) _renderedMaterialState;
    private string[] _renderedStages = [];
    private int _renderedStageIndex = -1;
    private string _historyFilter = "all";
    private readonly HashSet<string> _expandedHistoryKeys = new(StringComparer.Ordinal);
    private int _academicRefreshVersion;
    private int _hubRefreshQueued;
    private bool _busy;
    private bool _detached;

    internal bool IsDemoMode => _demoMode != "live";
    internal bool LedgerHasKeyboardFocus => MonitorLedgerHost.IsKeyboardFocusWithin;

    private sealed record MaterialDisclosure(TextBlock Label, Border Details, Button RawToggle, Border RawContent);

    public ModelMonitorView()
    {
        InitializeComponent();
#if DEBUG
        DemoScenarioBar.Visibility = Visibility.Visible;
#endif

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
            if (_detached || !IsVisible || DemoAutoCycleToggle.IsChecked != true)
            {
                _demoCycleTimer.Stop();
                return;
            }
            _demoAutoCycleStep = (_demoAutoCycleStep + 1) % AutoCycleOrder.Length;
            SelectDemoScenario(AutoCycleOrder[_demoAutoCycleStep], fromAutoCycle: true);
        };

        OrbitCanvas.SelectionChanged += OnCanvasSelectionChanged;
        OrbitCanvas.PlanetAbortRequested += OnCanvasPlanetAbortRequested;
        OrbitCanvas.PlanetTriggerRequested += OnCanvasPlanetTriggerRequested;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && !_detached)
            {
                RefreshWorkspaceClip();
                if (_hub is not null) _liveActivitySnapshot = _hub.GetSnapshot();
                QueueAcademicRefresh();
                RefreshView();
            }
            else
            {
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
        Action? openAcademicSettings = null)
    {
        UnsubscribeSources();
        if (!ReferenceEquals(_academicSource, academicSource))
        {
            DetachLedger();
            _liveAcademicSnapshot = null;
        }
        _detached = false;
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _academicSource = academicSource;
        _workspaceViewModel = workspaceViewModel;
        _openModelUsage = openModelUsage;
        _focusMainChat = focusMainChat;
        _closeRequested = closeRequested;
        _openAcademicSettings = openAcademicSettings;

        _liveActivitySnapshot = _hub.GetSnapshot();
        _hub.Changed += OnHubChanged;
        if (_academicSource is not null) _academicSource.Changed += QueueAcademicRefresh;
        if (_workspaceViewModel is not null) _workspaceViewModel.PropertyChanged += OnWorkspacePropertyChanged;

        HeaderUsageButton.Visibility = _openModelUsage is not null ? Visibility.Visible : Visibility.Collapsed;
        HeaderCloseButton.Visibility = _closeRequested is not null ? Visibility.Visible : Visibility.Collapsed;
        MonitorLedgerPageTab.IsEnabled = academicSource is not null;
        if (academicSource is null) MonitorLivePageTab.IsChecked = true;
        QueueAcademicRefresh();
        ShowSelectedMonitorPage();
    }

    internal void Detach()
    {
        _detached = true;
        _tickTimer.Stop();
        _demoCycleTimer.Stop();
        UnsubscribeSources();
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
        if (showLedger && MonitorLedgerHost.Content is null && _academicSource is { } source)
        {
            var drawer = new AcademicDrawer(source, readInitialSnapshotInBackground: true);
            drawer.CloseRequested += () => _closeRequested?.Invoke();
            drawer.AcademicSettingsRequested += () => _openAcademicSettings?.Invoke();
            drawer.OpenProcessingLedger();
            MonitorLedgerHost.Content = drawer;
        }

        MonitorLedgerHost.Visibility = showLedger ? Visibility.Visible : Visibility.Collapsed;
        LiveGalaxyPanel.Visibility = MonitorInspectorTabs.Visibility = MonitorInspectorScroll.Visibility =
            showLedger ? Visibility.Collapsed : Visibility.Visible;
        if (showLedger)
        {
            DemoAutoCycleToggle.IsChecked = false;
            _demoCycleTimer.Stop();
            if (IsDemoMode) SelectDemoScenario("live");
            ShowNotice("");
        }
        RefreshView();
        if (animate && pageChanged && IsVisible)
            AcademicDrawer.Reveal(showLedger ? MonitorLedgerHost : LiveGalaxyPanel, offset: 5);
    }

    private void UnsubscribeSources()
    {
        if (_hub is not null) _hub.Changed -= OnHubChanged;
        if (_academicSource is not null) _academicSource.Changed -= QueueAcademicRefresh;
        if (_workspaceViewModel is not null) _workspaceViewModel.PropertyChanged -= OnWorkspacePropertyChanged;
    }

    internal void SelectDemoScenario(string scenario, bool fromAutoCycle = false)
    {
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
        _selectedCallId = null;

        switch (scenario)
        {
            case "single":
                _demoActivePlanets.Add(ModelPlanetKind.Academic);
                _selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic);
                break;
            case "dual":
                _demoActivePlanets.Add(ModelPlanetKind.Academic);
                _demoActivePlanets.Add(ModelPlanetKind.Memory);
                _selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic);
                break;
            case "triple":
                _demoActivePlanets.Add(ModelPlanetKind.Academic);
                _demoActivePlanets.Add(ModelPlanetKind.Memory);
                _demoActivePlanets.Add(ModelPlanetKind.Chat);
                _selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic);
                break;
            case "split3":
                _demoSplitMemoryIds.AddRange(["demo-mem-1", "demo-mem-2", "demo-mem-3"]);
                _selectedCallId = "demo-mem-1";
                _selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Memory, CallId: "demo-mem-1");
                break;
            case "ratelimit":
                _demoRateLimited = true;
                _selection = new MonitorSelection(MonitorSelectionKind.Star);
                break;
            case "idle":
                _selection = new MonitorSelection(MonitorSelectionKind.Star);
                break;
            default:
                _demoMode = "live";
                if (_hub is not null) _liveActivitySnapshot = _hub.GetSnapshot();
                var liveFirst = _liveActivitySnapshot.ActiveCalls.FirstOrDefault();
                var livePlanet = liveFirst?.Planet ?? ModelPlanetKind.Academic;
                _selectedCallId = liveFirst?.CallId;
                _selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: livePlanet, CallId: liveFirst?.CallId);
                break;
        }

        _suppressDemoRadioEvent = true;
        try
        {
            DemoLiveRadio.IsChecked = _demoMode == "live";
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

        if (IsDemoMode)
            ShowNotice("当前为本地调试演示数据（不消耗额度，不影响真实后台）；可点击资料星看大白话说明，或拖拽中心星测试中止与触发。");
        else
            ShowNotice("");

        RefreshView();
    }

    internal void SelectMaterialForInspection(ModelMaterialKind kind)
    {
        if (_selection.Kind == MonitorSelectionKind.Planet && _selection.Planet is { } prev)
            _lastPlanetBeforeMaterial = prev;
        _selection = new MonitorSelection(MonitorSelectionKind.Material, Material: kind);
        _selectedCallId = null;
        MaterialRawExpander.IsExpanded = false;
        if (LiveTabButton.IsChecked != true) LiveTabButton.IsChecked = true;
        RefreshView();
    }

    private void OnHubChanged()
    {
        if (_detached || Dispatcher.HasShutdownStarted) return;
        if (Interlocked.Exchange(ref _hubRefreshQueued, 1) != 0) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _hubRefreshQueued, 0);
            if (_detached || _hub is null) return;
            _liveActivitySnapshot = _hub.GetSnapshot();
            if (!IsDemoMode && IsVisible) RefreshView();
        }, DispatcherPriority.Background);
    }

    private void OnWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_detached || Dispatcher.HasShutdownStarted) return;
        if (e.PropertyName is nameof(MainWindowViewModel.AutoReceiveEnabled)
            or nameof(MainWindowViewModel.WorkspaceStatus)
            or nameof(MainWindowViewModel.SelectedAiModel)
            or nameof(MainWindowViewModel.ReceptionHealthExplanation))
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!_detached && IsVisible) RefreshView();
            }, DispatcherPriority.Background);
        }
    }

    private void QueueAcademicRefresh()
    {
        if (_detached || _academicSource is not { } source) return;
        var version = Interlocked.Increment(ref _academicRefreshVersion);
        _ = Task.Run(() =>
        {
            try { return source.GetSnapshot(); }
            catch { return null; }
        }).ContinueWith(task =>
        {
            if (_detached || Dispatcher.HasShutdownStarted) return;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (_detached || version != Volatile.Read(ref _academicRefreshVersion)) return;
                if (task.IsCompletedSuccessfully && task.Result is { } snapshot)
                {
                    _liveAcademicSnapshot = snapshot;
                    if (snapshot.Workflow?.ServiceRetryAtUtc is { } retryUtc && retryUtc > DateTimeOffset.UtcNow)
                        _hub?.ObserveProviderCooldown(retryUtc);
                    if (IsVisible) RefreshView();
                }
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private void OnCanvasSelectionChanged(MonitorSelection selection)
    {
        if (selection.Kind == MonitorSelectionKind.Material)
        {
            if (_selection.Kind == MonitorSelectionKind.Planet && _selection.Planet is { } prev)
                _lastPlanetBeforeMaterial = prev;
            MaterialRawExpander.IsExpanded = false;
        }
        else if (selection.Kind == MonitorSelectionKind.Planet && selection.Planet is { } p)
        {
            _lastPlanetBeforeMaterial = p;
        }
        _selection = selection;
        _selectedCallId = selection.Kind == MonitorSelectionKind.Planet ? selection.CallId : null;
        if (selection.Kind == MonitorSelectionKind.Material && selection.Material is { } mat)
            _expandedMaterial = mat;
        if (LiveTabButton.IsChecked != true) LiveTabButton.IsChecked = true;
        RefreshView();
    }

    private void OnCanvasPlanetAbortRequested(ModelPlanetKind planet, string? callId)
    {
        if (IsDemoMode)
        {
            if (planet == ModelPlanetKind.Memory && !string.IsNullOrEmpty(callId) && _demoSplitMemoryIds.Remove(callId))
            {
                if (_selectedCallId == callId) _selectedCallId = _demoSplitMemoryIds.FirstOrDefault();
                ShowNotice($"演示：已单独中止该路「群聊记忆」，剩余 {_demoSplitMemoryIds.Count} 路继续运行。");
                RefreshView();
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

        if (!string.IsNullOrEmpty(callId) && _hub?.AbortCall(callId) == true)
        {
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
            _selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: planet);
            ShowNotice($"演示：已拉近顶部模型点亮「{PlanetDisplayName(planet)}」，资料星自动贴靠。");
            RefreshView();
            return;
        }

        if (planet == ModelPlanetKind.Academic)
        {
            if (_academicSource is null) return;
            if (_liveAcademicSnapshot?.ProcessingLiveState?.QuietWaitingGroups.Count > 0)
                _ = RunActionAsync("已立即封批开始学业整理。", () => _academicSource.FlushQuietWindowAsync());
            else
                _ = RunActionAsync("已触发学业整理刷新。", () => _academicSource.RefreshAsync());
        }
        else if (planet == ModelPlanetKind.Memory)
        {
            if (_academicSource is null) return;
            _ = RunActionAsync("已启动群聊记忆增量更新。", () => _academicSource.BuildGroupBackgroundsAsync());
        }
        else if (planet == ModelPlanetKind.Chat)
        {
            _focusMainChat?.Invoke();
        }
    }

    private (ModelActivitySnapshot Activity, AcademicDrawerSnapshot? Academic) ResolveSnapshots(DateTimeOffset now)
    {
        if (!IsDemoMode)
            return (_liveActivitySnapshot, _liveAcademicSnapshot);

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
                        "已建事项查重条目：19 项（10.5 KB）\n· [Task] 微积分第六章习题\n· [Schedule] 线性代数期中测验",
                        "送入了 19 条你已经保存的近 14 天日程与待办，让模型核对新通知是不是重复提醒或变更通知。\n包含事项示例：\n1. 微积分第六章习题（待办）\n2. 线性代数期中测验（日程）"),
                    new(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", 6040, 4, 13,
                        "{\"derived_group_background\":\"2026级健雄书院官方通知群\",\"knowledge_card\":\"健雄自习室=新教202/204；智c=智能计算C语言\",\"user_group_note\":null}",
                        "向模型提供了「2026级健雄书院通知群」的已有背景与知识卡，用来理解群内简称与语境：\n· 已有群聊简介：2026级健雄书院官方通知群\n· 群内知识卡：健雄自习室=新教202/204；智c=智能计算C语言"),
                    new(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", 5260, 2, 11,
                        "共 2 条消息（锚点 2 · 上下文 0）\n· 赵老师：【健雄自习室预告】明晚 18:30-20:30 在新教202与204开放…\n· 杜元丰：以上同学成功报名秋游活动，请尽快加入活动QQ群…",
                        "读取了来自「2026级健雄书院通知群」的 2 条新通知。\n消息内容摘录：\n· 赵老师：明晚 18:30–20:30 在新教 202/204 开放健雄自习室答疑（微积分/线代/智c/信物）\n· 杜元丰：秋游活动报名成功名单及进群提醒"),
                    new(ModelMaterialKind.Images, "图片附件", "图片与文件附件", 3400, 4, 8,
                        "共附带 4 张图片（编码后 3.3 KB，估算视觉 token 上界 1,280）",
                        "随消息附带了 4 张图片（秋游名单截图与自习室海报），交由模型直接看图识别文字。")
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
                    new(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", 6040, 4, 26,
                        "{\"derived_group_background\":\"2026级健雄书院官方通知群\",\"knowledge_card\":\"健雄自习室=新教202/204\",\"user_confirmed_clarifications\":null}",
                        "向模型提供了「2026级健雄书院通知群」的已有背景与知识卡，用于增量比对冲突与重复：\n· 已有群聊简介：2026级健雄书院官方通知群\n· 群内知识卡：健雄自习室=新教202/204"),
                    new(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", 4560, 18, 20,
                        "共 18 条消息（近 24 小时增量采样）",
                        "读取了来自「2026级健雄书院通知群」近 24 小时的 18 条增量聊天记录，已过滤纯表情与空白消息。"),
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
                finished ? "已完成" : "流式作答中", finished ? 3 : 2, 18540,
                [
                    new(ModelMaterialKind.ChatHistory, "对话历史", "当前会话历史", 7900, 6, 43,
                        "历史对话轮次：6 轮\n本轮提问：帮我查一下本周微积分和线代答疑时间地点",
                        "附带了当前对话之前的 6 轮问答记录，方便模型衔接上下文。\n本轮你的提问：帮我查一下本周微积分和线代答疑时间地点。"),
                    new(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", 6040, 4, 32,
                        "{\"derived_group_background\":\"2026级健雄书院官方通知群\",\"knowledge_card\":\"健雄自习室=新教202/204\"}",
                        "向模型提供了「2026级健雄书院通知群」的背景简介与课程简称知识卡。"),
                    new(ModelMaterialKind.Profile, "整体记忆", "个人整体记忆", 4600, 1, 25,
                        "南京大学 2026 级技术科学试验班，大一修读微积分、线性代数、智c。",
                        "送入了你的个人整体背景：\n· 南京大学 2026 级技术科学试验班，大一修读微积分、线性代数、智c。")
                ],
                "已命中 2 条授权原消息引用，按时间先后整理答疑时段并附带原文编号。",
                "本周微积分与线代答疑安排如下：\n1. 健雄自习室专题答疑：明晚 18:30–20:30，新教 202 / 204。",
                null, null, null,
                finished ? new AiTokenUsage(11100, 488, 11588) { CachedInputTokens = 6800 } : null)
        };
    }

    private static ModelActivityCallSnapshot BuildDemoSplitMemoryCall(string callId, string modelId, DateTimeOffset anchorUtc) => callId switch
    {
        "demo-mem-1" => new ModelActivityCallSnapshot(
            "demo-mem-1", ModelPlanetKind.Memory, TokenAuditProvider.CodexCli, TokenAuditCallKind.AcademicGroupBackground,
            "2026级转专业交流群", "群聊记忆 · 阅读群消息", modelId, "medium",
            anchorUtc.AddSeconds(-24), null, ModelCallOutcome.Running, "模型提炼输出中", 2, 29400,
            [
                new(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", 27900, 38, 95,
                    "共 38 条消息\n· {\"record_scope\":\"current\",\"sent_at\":\"2026-12-01T10:10:00Z\"}：欢迎加入转专业交流群，提问前先查看群待办、群公告…",
                    "读取了来自「2026级转专业交流群」的 38 条聊天记录（11-28 至 12-01）。\n消息内容摘录：\n· 管理员：提问前先查看群待办、群公告、群文件与群精华\n· 同学A：请问今年转专业笔试大纲预计何时公布？"),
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
                new(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", 16200, 18, 72,
                    "共 18 条消息（近 24 小时增量采样）",
                    "读取了来自「2026级健雄书院通知群」近 24 小时的 18 条新增通知消息，附带 4 段已有旧群记忆做增量合并。"),
                new(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", 4200, 4, 19,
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
            anchorUtc.AddSeconds(-8), null, ModelCallOutcome.Running, "综合整合中", 2, 17800,
            [
                new(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", 14100, 26, 79,
                    "共 26 条消息（多批次摘句整合）",
                    "读取了来自「微积分答疑群」的 26 条重点讨论与助教答疑摘录，正在把多批笔记整合为一份简明群记忆。"),
                new(ModelMaterialKind.Rules, "整理说明", "整理说明与规则", 2900, 1, 16,
                    "系统规则指令：2.9 KB",
                    "告诉模型如何把多个分批总结整合为 400–1200 字的简洁群记忆，并清除已被回答的旧疑问。"),
                new(ModelMaterialKind.Profile, "整体记忆", "个人整体记忆", 800, 1, 5,
                    "南京大学 2026 级技术科学试验班，大一修读微积分、线性代数、智c。",
                    "送入了你的个人整体背景：\n· 南京大学 2026 级技术科学试验班，大一修读微积分、线性代数、智c。")
            ],
            "正在合并助教答疑时间、每周作业提交方式和常见习题提示…",
            "[\n  {\n    \"topic\": \"角色依据\",\n    \"summary\": \"群内助教每周五晚前发布微积分习题解答并收集纸质作业提交提醒。\",\n    \"kind\": \"context\"\n  }\n]",
            null, null, null, null)
    };

    private void RefreshView()
    {
        var now = DateTimeOffset.UtcNow;
        var (act, acad) = ResolveSnapshots(now);
        var liveAcad = acad?.ProcessingLiveState;
        var workflow = acad?.Workflow;

        var pendingCount = Math.Max(liveAcad?.PendingCount ?? 0, workflow?.Pending ?? 0);
        var quietWaitingCount = liveAcad?.QuietWaitingGroups.Sum(g => g.MessageCount) ?? 0;
        var serviceRetryUtc = workflow?.ServiceRetryAtUtc is { } sr && sr > now ? sr : (DateTimeOffset?)null;
        var isRateLimited = act.IsRateLimited || serviceRetryUtc is not null;
        var effectiveRetryUtc = act.RateLimitRetryAtUtc ?? serviceRetryUtc;

        var activeAcademicCalls = act.ActiveCalls.Where(c => c.Planet == ModelPlanetKind.Academic).ToArray();
        var activeMemoryCalls = act.ActiveCalls.Where(c => c.Planet == ModelPlanetKind.Memory).ToArray();
        var activeChatCalls = act.ActiveCalls.Where(c => c.Planet == ModelPlanetKind.Chat).ToArray();

        var academicActive = activeAcademicCalls.Length > 0 || liveAcad is { IsActive: true };
        var memoryActive = activeMemoryCalls.Length > 0 || acad?.IsBuildingGroupBackgrounds == true;
        var chatActive = activeChatCalls.Length > 0;
        var totalVisualActive = activeAcademicCalls.Length + activeMemoryCalls.Length + activeChatCalls.Length
            + (activeAcademicCalls.Length == 0 && liveAcad is { IsActive: true } ? 1 : 0)
            + (activeMemoryCalls.Length == 0 && acad?.IsBuildingGroupBackgrounds == true ? 1 : 0);

        var activeModel = !string.IsNullOrWhiteSpace(act.ActiveModelId)
            ? act.ActiveModelId
            : _workspaceViewModel?.SelectedAiModel ?? LocalAiDefaults.PreferredModelId;

        // 1. Update Left Rail Header Summary
        var paused = !IsDemoMode && (acad?.IsPaused == true || (workflow is { Enabled: false, EnabledAtUtc: not null }));
        HeaderPauseButton.IsEnabled = !_busy && !IsDemoMode && _academicSource is not null && workflow?.EnabledAtUtc is not null;
        HeaderPauseButton.Content = paused ? "恢复后台" : "暂停后台";
        var demoPrefix = IsDemoMode ? "演示 · " : "";

        if (totalVisualActive > 0)
        {
            var activeNames = new List<string>(3);
            if (academicActive) activeNames.Add("学业整理");
            if (memoryActive) activeNames.Add("群聊记忆");
            if (chatActive) activeNames.Add("主对话");
            var queuePart = pendingCount > 0 ? $" · 待处理 {pendingCount} 条" : quietWaitingCount > 0 ? $" · 静默 {quietWaitingCount} 条" : "";
            HeaderSummaryText.Text = $"{demoPrefix}进行中 {totalVisualActive}（{string.Join(" / ", activeNames)}）· {activeModel}{queuePart}";
            HeaderSummaryText.Foreground = RailGoldBrush;
        }
        else if (isRateLimited)
        {
            var retryText = effectiveRetryUtc is { } r
                ? $" · 预计 {r.ToOffset(BeijingOffset):HH:mm} 恢复"
                : " · 自动退避中";
            HeaderSummaryText.Text = $"{demoPrefix}额度受限{retryText}" + (pendingCount > 0 ? $" · 排队 {pendingCount} 条" : "");
            HeaderSummaryText.Foreground = RailDangerBrush;
        }
        else if (paused)
        {
            HeaderSummaryText.Text = $"后台整理已暂停 · {activeModel}" + (pendingCount > 0 ? $" · 保留 {pendingCount} 条" : "");
            HeaderSummaryText.Foreground = RailMutedBrush;
        }
        else if (quietWaitingCount > 0)
        {
            HeaderSummaryText.Text = $"静默等待封批 {quietWaitingCount} 条 · {activeModel}";
            HeaderSummaryText.Foreground = RailGoldBrush;
        }
        else
        {
            HeaderSummaryText.Text = $"{demoPrefix}空闲 · {activeModel}" + (pendingCount > 0 ? $" · 待处理 {pendingCount} 条" : "");
            HeaderSummaryText.Foreground = RailMutedBrush;
        }
        UpdateActivityShortcut(act, academicActive, memoryActive);
        if (MonitorLedgerHost.Visibility == Visibility.Visible)
        {
            _tickTimer.Stop();
            return;
        }

        // 2. Top glow displays pure Model Name (NO "恒星" wording!) + concise status below
        var modelHeadline = activeModel;
        var modelStatusSub = isRateLimited && totalVisualActive == 0
            ? (effectiveRetryUtc is { } rt
                ? $"额度受限 · 预计 {rt.ToOffset(BeijingOffset):HH:mm} 恢复"
                : "额度受限 · 退避重试中")
            : totalVisualActive > 0
                ? $"调用中 {totalVisualActive}"
                : "待机";

        // Ensure real pre-call academic/memory prep ALSO attracts the corresponding material planets!
        var academicMaterials = activeAcademicCalls.Length > 0
            ? MergeMaterials(activeAcademicCalls)
            : academicActive
                ? BuildPrepAcademicMaterials(liveAcad)
                : [];
        var memoryMaterials = activeMemoryCalls.Length > 0
            ? MergeMaterials(activeMemoryCalls)
            : memoryActive
                ? BuildPrepMemoryMaterials()
                : [];
        var chatMaterials = MergeMaterials(activeChatCalls);

        var academicSub = activeAcademicCalls.Length > 0
            ? $"{ShortStage(activeAcademicCalls[0].Stage)} · {activeAcademicCalls.Length}路"
            : liveAcad is { IsActive: true }
                ? "准备中"
                : isRateLimited && pendingCount > 0
                    ? $"排队 {pendingCount}"
                    : paused
                        ? "已暂停"
                        : quietWaitingCount > 0
                            ? $"静默 {quietWaitingCount}"
                            : "空闲";

        var memorySub = activeMemoryCalls.Length > 0
            ? $"{ShortStage(activeMemoryCalls[0].Stage)} · {activeMemoryCalls.Length}路"
            : acad?.IsBuildingGroupBackgrounds == true
                ? "更新中"
                : "空闲";

        var chatSub = activeChatCalls.Length > 0
            ? $"{ShortStage(activeChatCalls[0].Stage)} · {activeChatCalls.Length}路"
            : "空闲";

        var visualPlanets = new List<MonitorPlanetVisualState>(6);
        AppendPlanetVisualNodes(visualPlanets, ModelPlanetKind.Academic, "学业整理", activeAcademicCalls,
            academicActive, !paused, isRateLimited && !academicActive && pendingCount > 0, academicSub, academicMaterials);
        AppendPlanetVisualNodes(visualPlanets, ModelPlanetKind.Memory, "群聊记忆", activeMemoryCalls,
            memoryActive, true, false, memorySub, memoryMaterials);
        AppendPlanetVisualNodes(visualPlanets, ModelPlanetKind.Chat, "主对话", activeChatCalls,
            chatActive, true, false, chatSub, chatMaterials);

        OrbitCanvas.SelectedTarget = _selection;
        OrbitCanvas.UpdateState(new MonitorCanvasState(
            activeModel,
            totalVisualActive,
            isRateLimited && totalVisualActive == 0,
            modelHeadline,
            modelStatusSub,
            visualPlanets));

        // 3. Left Purple Rail Inspector Panel
        if (LiveTabButton.IsChecked == true)
            RenderLivePanel(act, acad, now, activeModel, isRateLimited, effectiveRetryUtc, pendingCount, quietWaitingCount,
                paused, academicActive, memoryActive, chatActive, academicSub, memorySub, chatSub,
                academicMaterials, memoryMaterials);
        else if (HistoryTabButton.IsChecked == true)
            RenderHistoryPanel(act, acad);
        else if (ControlTabButton.IsChecked == true)
            RenderControlPanel(acad, now, paused, pendingCount, quietWaitingCount, isRateLimited, effectiveRetryUtc);

        // 4. Manage 1-second timer only when live durations or countdowns need ticking
        var needsTick = totalVisualActive > 0 || quietWaitingCount > 0 || (isRateLimited && effectiveRetryUtc is not null);
        if (needsTick && IsVisible)
        {
            if (!_tickTimer.IsEnabled) _tickTimer.Start();
        }
        else if (_tickTimer.IsEnabled)
        {
            _tickTimer.Stop();
        }
    }

    private void UpdateActivityShortcut(ModelActivitySnapshot snapshot, bool academicActive, bool memoryActive)
    {
        var focused = MonitorLivePageTab.IsChecked == true && LiveTabButton.IsChecked == true && _selection.Kind == MonitorSelectionKind.Planet
            ? _selection.Planet
            : null;
        var otherActive = snapshot.ActiveCalls.Where(call => call.Planet != focused).ToArray();
        var call = otherActive.LastOrDefault(c => !string.IsNullOrWhiteSpace(c.OutputText))
            ?? otherActive.LastOrDefault();
        string status;
        ModelPlanetKind planet;
        if (call is not null)
        {
            planet = call.Planet;
            status = !string.IsNullOrWhiteSpace(call.OutputText) ? "已有输出" : "进行中";
        }
        else if (academicActive && focused != ModelPlanetKind.Academic)
        {
            planet = ModelPlanetKind.Academic;
            status = "准备中";
        }
        else if (memoryActive && focused != ModelPlanetKind.Memory)
        {
            planet = ModelPlanetKind.Memory;
            status = "准备中";
        }
        else if (snapshot.ActiveCalls.Count == 0 && !academicActive && !memoryActive
                 && snapshot.RecentCalls.FirstOrDefault() is { } recent && recent.Planet != focused)
        {
            call = recent;
            planet = call.Planet;
            status = OutcomeLabel(call.Outcome);
        }
        else
        {
            HeaderActivityButton.Visibility = Visibility.Collapsed;
            HeaderActivityButton.Tag = null;
            return;
        }

        HeaderActivityButton.Content = $"{PlanetDisplayName(planet)} · {status}  ›";
        HeaderActivityButton.Foreground = call?.Outcome is ModelCallOutcome.Failed or ModelCallOutcome.RateLimited
            ? RailDangerBrush : RailGoldBrush;
        HeaderActivityButton.Tag = new MonitorSelection(MonitorSelectionKind.Planet, Planet: planet, CallId: call?.CallId);
        HeaderActivityButton.Visibility = Visibility.Visible;
    }

    private void HeaderActivity_OnClick(object sender, RoutedEventArgs e)
    {
        if (HeaderActivityButton.Tag is not MonitorSelection selection) return;
        MonitorLivePageTab.IsChecked = true;
        OnCanvasSelectionChanged(selection);
        FocusTitleText.BringIntoView();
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
        IReadOnlyList<ModelActivityMaterial> fallbackMaterials)
    {
        if (activeCalls.Length >= 2)
        {
            // Mitosis: split into N distinct sibling planets (1 per concurrent call) so every live lane gets its own star bundle!
            for (var i = 0; i < activeCalls.Length; i++)
            {
                var c = activeCalls[i];
                list.Add(new MonitorPlanetVisualState(
                    $"{kind}:{c.CallId}",
                    kind,
                    c.CallId,
                    $"{displayName} {i + 1}",
                    true,
                    isEnabled,
                    false,
                    1,
                    Truncate(c.Title, 6),
                    c.Materials));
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
            single?.Materials ?? fallbackMaterials));
    }

    private static IReadOnlyList<ModelActivityMaterial> BuildPrepAcademicMaterials(AcademicProcessingLiveState? live)
    {
        var groupLabel = !string.IsNullOrWhiteSpace(live?.ActiveGroupName) ? $"「{live!.ActiveGroupName}」" : "当前学业通知群";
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
                $"正在读取{groupLabel}的已有背景简介与知识卡。")
        };
        var msgCount = Math.Max(live?.ActiveMessageTotalCount ?? 0, live?.ActiveMessages.Count ?? 0);
        var msgPreview = live?.ActiveMessages is { Count: > 0 } msgs
            ? string.Join("\n", msgs.Take(6).Select(m => $"· {m.SenderName ?? "成员"}：{Truncate(m.TextPreview, 80)}"))
            : "正在装配本批待整理的 QQ 原消息…";
        var msgPlain = live?.ActiveMessages is { Count: > 0 }
            ? $"正在准备{groupLabel}的 {Math.Max(1, msgCount)} 条待整理 QQ 消息：\n{msgPreview}"
            : $"正在读取{groupLabel}的本批新消息…";
        list.Add(new(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", 0, msgCount, 0, msgPreview, msgPlain));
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

    private void RenderLivePanel(
        ModelActivitySnapshot act,
        AcademicDrawerSnapshot? acad,
        DateTimeOffset now,
        string activeModel,
        bool isRateLimited,
        DateTimeOffset? retryUtc,
        int pendingCount,
        int quietWaitingCount,
        bool paused,
        bool academicActive,
        bool memoryActive,
        bool chatActive,
        string academicSub,
        string memorySub,
        string chatSub,
        IReadOnlyList<ModelActivityMaterial> academicMaterials,
        IReadOnlyList<ModelActivityMaterial> memoryMaterials)
    {
        if (_selection.Kind == MonitorSelectionKind.Star)
        {
            StreamExpander.Visibility = Visibility.Collapsed;
            FocusTitleText.Text = activeModel;
            FocusPrimaryActionButton.Visibility = Visibility.Collapsed;
            FocusPrimaryActionButton.Tag = null;
            FocusSubtitleText.Text = IsDemoMode ? "调试演示模型状态" : "当前活动模型通道";
            FocusMetaText.Text = isRateLimited
                ? (retryUtc is { } rt
                    ? $"上游频率或额度受限，预计 {rt.ToOffset(BeijingOffset):MM-dd HH:mm} 后自动重试（排队 {pendingCount} 条）。"
                    : $"上游频率或额度受限，自动退避重试中（排队 {pendingCount} 条）。")
                : act.ActiveCallCount > 0
                    ? $"当前并发调用 {act.ActiveCallCount} 路 · 队列待处理 {pendingCount} 条。"
                    : $"模型空闲待机 · 队列待处理 {pendingCount} 条，静默缓冲 {quietWaitingCount} 条。";
            FocusMetaText.Foreground = isRateLimited ? RailDangerBrush : RailGoldBrush;

            SplitCallsHost.Visibility = Visibility.Collapsed;
            StageTrailPanel.Visibility = Visibility.Collapsed;
            MaterialFocusPanel.Visibility = Visibility.Collapsed;
            MaterialsSection.Visibility = Visibility.Collapsed;
            DetailsSection.Visibility = Visibility.Collapsed;
            StarOverviewPanel.Visibility = Visibility.Visible;
            StarAlertActions.Visibility = isRateLimited || pendingCount > 0 ? Visibility.Visible : Visibility.Collapsed;

            StarPlanetsList.Children.Clear();
            AddStarPlanetRow(ModelPlanetKind.Academic, "学业整理", academicActive, academicSub);
            AddStarPlanetRow(ModelPlanetKind.Memory, "群聊记忆", memoryActive, memorySub);
            AddStarPlanetRow(ModelPlanetKind.Chat, "主对话", chatActive, chatSub);

            var reception = _workspaceViewModel is not null
                ? (_workspaceViewModel.AutoReceiveEnabled
                    ? $"QQ 自动收件已开启 · {_workspaceViewModel.WorkspaceStatus}"
                    : "QQ 自动收件已暂停（仅查看本地已保存归档）")
                : "仅本地监控模式";
            StarReceptionStatusText.Text = reception;
            return;
        }

        if (_selection.Kind == MonitorSelectionKind.Material && _selection.Material is { } focusedMatKind)
        {
            StreamExpander.Visibility = Visibility.Collapsed;
            RenderMaterialFocusPanel(act, now, focusedMatKind, academicActive, memoryActive, academicMaterials, memoryMaterials);
            return;
        }

        StarOverviewPanel.Visibility = Visibility.Collapsed;
        MaterialFocusPanel.Visibility = Visibility.Collapsed;
        MaterialsSection.Visibility = Visibility.Visible;
        DetailsSection.Visibility = Visibility.Visible;

        var planet = ResolveFocusedPlanet(act);
        var activeForPlanet = act.ActiveCalls.Where(c => c.Planet == planet).ToArray();
        var isPreparing = activeForPlanet.Length == 0 && (planet == ModelPlanetKind.Academic && academicActive
            || planet == ModelPlanetKind.Memory && memoryActive);
        var recentForPlanet = act.RecentCalls.FirstOrDefault(c => c.Planet == planet);
        var call = activeForPlanet.Length > 0
            ? (activeForPlanet.FirstOrDefault(c => c.CallId == _selectedCallId) ?? activeForPlanet[0])
            : isPreparing ? null : recentForPlanet;
        var isSplit = activeForPlanet.Length >= 2;
        var selectedSplitIndex = isSplit && call is not null ? Math.Max(0, Array.IndexOf(activeForPlanet, call)) : 0;

        FocusTitleText.Text = isSplit
            ? $"{PlanetDisplayName(planet)} · {activeForPlanet.Length} 路并行"
            : PlanetDisplayName(planet);

        if (isSplit)
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            FocusPrimaryActionButton.Content = "全部中止";
            FocusPrimaryActionButton.Foreground = RailDangerBrush;
            FocusPrimaryActionButton.Tag = ("abort-all", "", planet);
            FocusPrimaryActionButton.IsEnabled = !_busy;
        }
        else if (call is { IsActive: true })
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            FocusPrimaryActionButton.Content = "中止调用";
            FocusPrimaryActionButton.Foreground = RailDangerBrush;
            FocusPrimaryActionButton.Tag = ("abort", call.CallId, planet);
            FocusPrimaryActionButton.IsEnabled = !_busy;
        }
        else if (IsDemoMode)
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            FocusPrimaryActionButton.Content = "演示触发";
            FocusPrimaryActionButton.Foreground = RailGoldBrush;
            FocusPrimaryActionButton.Tag = ("demo-run", "", planet);
            FocusPrimaryActionButton.IsEnabled = true;
        }
        else if (planet == ModelPlanetKind.Academic && _academicSource is not null)
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            FocusPrimaryActionButton.Content = quietWaitingCount > 0 ? "立即封批" : "立即刷新";
            FocusPrimaryActionButton.Foreground = RailGoldBrush;
            FocusPrimaryActionButton.Tag = (quietWaitingCount > 0 ? "flush" : "refresh", "", planet);
            FocusPrimaryActionButton.IsEnabled = !_busy && !paused;
        }
        else if (planet == ModelPlanetKind.Memory && _academicSource is not null)
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            var building = acad?.IsBuildingGroupBackgrounds == true;
            FocusPrimaryActionButton.Content = building ? "暂停更新" : "立即更新";
            FocusPrimaryActionButton.Foreground = building ? RailDangerBrush : RailGoldBrush;
            FocusPrimaryActionButton.Tag = (building ? "pause-memory" : "run-memory", "", planet);
            FocusPrimaryActionButton.IsEnabled = !_busy;
        }
        else
        {
            FocusPrimaryActionButton.Visibility = Visibility.Collapsed;
            FocusPrimaryActionButton.Tag = null;
        }

        var stages = StagesForPlanet(planet);
        SplitCallsHost.Children.Clear();
        if (isSplit)
        {
            SplitCallsHost.Visibility = Visibility.Visible;
            StageTrailPanel.Visibility = Visibility.Collapsed;
            FocusSubtitleText.Text = $"当前已分裂为 {activeForPlanet.Length} 颗并行星球，下方同步列出每一路：";
            FocusMetaText.Text = $"点击任一路可与右侧星球联动，点击材料标签直接查看该路大白话说明。";
            FocusMetaText.Foreground = RailMutedBrush;

            for (var i = 0; i < activeForPlanet.Length; i++)
            {
                var item = activeForPlanet[i];
                var isCur = call?.CallId == item.CallId;
                var itemElapsed = Math.Max(0, (int)Math.Floor((now - item.StartedAtUtc).TotalSeconds));
                var itemStageIdx = Math.Clamp(item.StageIndex, 0, stages.Length - 1);
                var cardStack = new StackPanel();

                var cardHeader = new DockPanel();
                var abortOneBtn = new Button
                {
                    Content = "中止",
                    Style = (Style)FindResource("MonitorRailQuietAction"),
                    Foreground = RailDangerBrush,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0),
                    IsEnabled = !_busy
                };
                var abortId = item.CallId;
                var abortPlanet = item.Planet;
                abortOneBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    OnCanvasPlanetAbortRequested(abortPlanet, abortId);
                };
                DockPanel.SetDock(abortOneBtn, Dock.Right);
                cardHeader.Children.Add(abortOneBtn);

                cardHeader.Children.Add(new TextBlock
                {
                    Text = $"第 {i + 1} 路 · {item.Title}",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = isCur ? RailGoldBrush : RailInkBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                });
                cardStack.Children.Add(cardHeader);

                cardStack.Children.Add(new TextBlock
                {
                    Text = $"{item.Stage} · 已耗时 {itemElapsed}s · {item.ModelId}",
                    FontSize = 10.5,
                    Foreground = isCur ? RailInkBrush : RailMutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0)
                });

                // Compact stage trail inside each split card
                var miniTrail = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
                for (var sIdx = 0; sIdx < stages.Length; sIdx++)
                {
                    miniTrail.Children.Add(new TextBlock
                    {
                        Text = stages[sIdx],
                        FontSize = 10.5,
                        Foreground = sIdx == itemStageIdx ? RailGoldBrush : (sIdx < itemStageIdx ? RailInkBrush : RailDimBrush),
                        FontWeight = sIdx == itemStageIdx ? FontWeights.SemiBold : FontWeights.Normal
                    });
                    if (sIdx < stages.Length - 1)
                        miniTrail.Children.Add(new TextBlock { Text = "–", FontSize = 10, Foreground = RailDimBrush, Margin = new Thickness(3, 0, 3, 0) });
                }
                cardStack.Children.Add(miniTrail);

                // Clickable material chips for THIS specific split call (opens Layer 1 plain-language card!)
                if (item.Materials.Count > 0)
                {
                    var chipWrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
                    foreach (var mat in item.Materials)
                    {
                        var capturedCallId = item.CallId;
                        var capturedMat = mat.Kind;
                        var chipBorder = new Border
                        {
                            Background = RailChipBgBrush,
                            BorderBrush = isCur ? RailGoldLineBrush : RailLineBrush,
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(4),
                            Padding = new Thickness(5, 1, 5, 1),
                            Margin = new Thickness(0, 0, 4, 4),
                            Cursor = Cursors.Hand,
                            Child = new TextBlock
                            {
                                Text = $"{mat.ShortName} {mat.SharePercent}%",
                                FontSize = 10,
                                Foreground = isCur ? RailGoldBrush : RailMutedBrush
                            }
                        };
                        chipBorder.MouseLeftButtonUp += (_, ev) =>
                        {
                            ev.Handled = true;
                            _lastPlanetBeforeMaterial = item.Planet;
                            _selectedCallId = capturedCallId;
                            _selection = new MonitorSelection(MonitorSelectionKind.Material, Material: capturedMat, CallId: capturedCallId);
                            MaterialRawExpander.IsExpanded = false;
                            RefreshView();
                        };
                        chipWrap.Children.Add(chipBorder);
                    }
                    cardStack.Children.Add(chipWrap);
                }

                var splitCard = new Border
                {
                    Background = isCur ? RailGoldCardBgBrush : RailSiblingCardBgBrush,
                    BorderBrush = isCur ? RailGoldBrush : RailSiblingBorderBrush,
                    BorderThickness = new Thickness(isCur ? 1.2 : 1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(9, 7, 9, 7),
                    Margin = new Thickness(0, 0, 0, 7),
                    Cursor = Cursors.Hand,
                    Child = cardStack
                };
                var focusId = item.CallId;
                var focusKind = item.Planet;
                splitCard.MouseLeftButtonUp += (_, _) =>
                {
                    _selectedCallId = focusId;
                    _selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: focusKind, CallId: focusId);
                    RefreshView();
                };
                SplitCallsHost.Children.Add(splitCard);
            }
        }
        else
        {
            SplitCallsHost.Visibility = Visibility.Collapsed;
            StageTrailPanel.Visibility = Visibility.Visible;

            var activeStageIndex = -1;
            if (call is { IsActive: true })
            {
                var elapsedSec = Math.Max(0, (int)Math.Floor((now - call.StartedAtUtc).TotalSeconds));
                FocusSubtitleText.Text = $"{call.Title} · {call.Subtitle}";
                FocusMetaText.Text = $"进行中 · 已耗时 {elapsedSec}s · {call.ModelId}"
                    + (string.IsNullOrWhiteSpace(call.ReasoningEffort) ? "" : $" ({call.ReasoningEffort})");
                FocusMetaText.Foreground = RailGoldBrush;
                activeStageIndex = Math.Clamp(call.StageIndex, 0, stages.Length - 1);
            }
            else if (planet == ModelPlanetKind.Academic && acad?.ProcessingLiveState is { IsActive: true } acadLive)
            {
                var elapsedSec = acadLive.ActiveStartedAtUtc is { } st ? Math.Max(0, (int)Math.Floor((now - st).TotalSeconds)) : 0;
                FocusSubtitleText.Text = $"{acadLive.ActiveGroupName ?? "学业通知"} · 后台批次准备中";
                FocusMetaText.Text = $"{acadLive.ActiveStage ?? "准备本批材料与附件"} · 已耗时 {elapsedSec}s · 待处理 {pendingCount} 条";
                FocusMetaText.Foreground = RailGoldBrush;
                activeStageIndex = 1;
            }
            else if (planet == ModelPlanetKind.Memory && isPreparing)
            {
                FocusSubtitleText.Text = "正在更新群聊记忆";
                FocusMetaText.Text = acad?.GroupBackgroundStatus ?? "正在准备本轮材料";
                FocusMetaText.Foreground = RailGoldBrush;
                activeStageIndex = 1;
            }
            else if (call is not null)
            {
                var durSec = call.FinishedAtUtc is { } fin ? Math.Max(0.1, (fin - call.StartedAtUtc).TotalSeconds) : 0;
                FocusSubtitleText.Text = $"最近一次：{call.Title} · {call.Subtitle}";
                FocusMetaText.Text = $"{OutcomeLabel(call.Outcome)} · {call.StartedAtUtc.ToOffset(BeijingOffset):HH:mm:ss} · 耗时 {durSec:0.0}s · {call.ModelId}";
                FocusMetaText.Foreground = call.Outcome is ModelCallOutcome.Failed or ModelCallOutcome.RateLimited ? RailDangerBrush : RailMutedBrush;
                activeStageIndex = call.Outcome == ModelCallOutcome.Succeeded ? stages.Length : -1;
            }
            else
            {
                FocusSubtitleText.Text = planet switch
                {
                    ModelPlanetKind.Academic => paused ? "后台学业整理已暂停" : isRateLimited ? "等待额度或频率退避恢复" : "当前空闲，等待规则组内的新消息",
                    ModelPlanetKind.Memory => acad?.GroupBackgroundStatus ?? "当前空闲，可随时发起群聊记忆增量更新",
                    _ => "主对话空闲，提问或全量深读时会点亮此星"
                };
                FocusMetaText.Text = "本次启动尚未记录到此模块的模型调用。";
                FocusMetaText.Foreground = isRateLimited && planet == ModelPlanetKind.Academic ? RailDangerBrush : RailMutedBrush;
            }

            RenderStageTrail(stages, activeStageIndex);
        }

        var materials = call?.Materials
            ?? (planet == ModelPlanetKind.Academic && academicActive ? academicMaterials
                : planet == ModelPlanetKind.Memory && memoryActive ? memoryMaterials
                : []);
        var totalBytes = materials.Sum(m => m.Bytes);
        var planetIsLive = call is { IsActive: true } || isPreparing;
        MaterialsHeadingText.Text = isSplit
            ? $"第 {selectedSplitIndex + 1} 路材料（{Truncate(call?.Title, 8)}）"
            : isPreparing ? "正在准备的材料" : planetIsLive ? "本次送入材料" : "最近一次送入材料";
        MaterialsSummaryText.Text = materials.Count > 0
            ? isPreparing ? $"{materials.Count} 项" : $"{materials.Count} 项 · {ModelActivityHub.FormatBytes(totalBytes)}"
            : "暂无记录";

        RenderMaterialsList(act, materials, planetIsLive, isPreparing);

        if (call is not null)
        {
            var streamSb = new StringBuilder();
            var output = call.OutputText?.Trim() ?? "";
            var hasOutput = output.Length > 0;
            var hasReasoning = !string.IsNullOrWhiteSpace(call.ReasoningText);
            var hasError = !string.IsNullOrWhiteSpace(call.ErrorMessage);
            var preview = hasError ? call.ErrorMessage! : "";
            if (hasOutput)
            {
                var plainOutput = ModelActivityHub.FormatPlainLiveOutput(output);
                streamSb.AppendLine(call.IsActive ? "【实时输出】" : "【本次输出】");
                streamSb.AppendLine(plainOutput ?? output);
                if (!hasError)
                    preview = plainOutput ?? (output[0] is '{' or '[' ? "已收到模型返回，展开查看。" : output);
            }
            if (hasReasoning)
            {
                if (hasOutput) streamSb.AppendLine();
                streamSb.AppendLine("【思考过程】");
                streamSb.AppendLine(call.ReasoningText!.Trim());
            }
            if (hasError)
            {
                if (streamSb.Length > 0) streamSb.AppendLine();
                streamSb.AppendLine(call.ErrorMessage);
            }

            StreamExpander.Visibility = hasOutput || hasReasoning || hasError ? Visibility.Visible : Visibility.Collapsed;
            StreamHintText.Text = hasError ? OutcomeLabel(call.Outcome)
                : hasOutput ? (call.IsActive ? "已有实时输出" : "本次输出") : "已收到思考片段";
            StreamHintText.Foreground = hasError ? RailDangerBrush : RailGoldBrush;
            StreamPreviewText.Text = Truncate(preview, 132);
            StreamBodyText.Text = streamSb.ToString().TrimEnd();

            RawOutputBodyText.Text = !string.IsNullOrWhiteSpace(call.OutputText)
                ? call.OutputText
                : call.IsActive ? "模型正在生成，完成后展示完整返回文本…" : "无原始返回内容。";

            var verifySb = new StringBuilder();
            if (call.Usage is { } u)
            {
                verifySb.AppendLine($"Token 用量：输入 {u.InputTokens:N0}（缓存命中 {u.CachedInputTokens ?? 0:N0}）· 输出 {u.OutputTokens:N0} · 合计 {u.TotalTokens:N0}");
            }
            if (!string.IsNullOrWhiteSpace(call.ErrorMessage))
                verifySb.AppendLine($"异常信息：{call.ErrorMessage}");
            if (planet == ModelPlanetKind.Academic && acad?.ProcessingLiveState?.ActiveMessages is { Count: > 0 } liveMsgs)
            {
                verifySb.AppendLine($"当前批次消息（共 {liveMsgs.Count} 条预览）：");
                foreach (var msg in liveMsgs.Take(6))
                    verifySb.AppendLine($"· {msg.SenderName ?? "群成员"}：{Truncate(msg.TextPreview, 72)}");
            }
            if (verifySb.Length == 0)
                verifySb.Append("完整上下文与原文仅保留在当前会话内存中（最多 80 次调用），退出软件后自动释放。");
            VerifyBodyText.Text = verifySb.ToString().TrimEnd();
        }
        else
        {
            StreamExpander.Visibility = Visibility.Collapsed;
            RawOutputBodyText.Text = "—";
            VerifyBodyText.Text = "历史批次记录可在「最近记录」页签查看。";
        }
    }

    private void RenderMaterialFocusPanel(
        ModelActivitySnapshot act,
        DateTimeOffset now,
        ModelMaterialKind matKind,
        bool academicActive,
        bool memoryActive,
        IReadOnlyList<ModelActivityMaterial> academicMaterials,
        IReadOnlyList<ModelActivityMaterial> memoryMaterials)
    {
        StarOverviewPanel.Visibility = Visibility.Collapsed;
        SplitCallsHost.Visibility = Visibility.Collapsed;
        StageTrailPanel.Visibility = Visibility.Collapsed;
        MaterialsSection.Visibility = Visibility.Collapsed;
        DetailsSection.Visibility = Visibility.Collapsed;
        MaterialFocusPanel.Visibility = Visibility.Visible;

        // Collect all active calls using this material
        var activeMatches = act.ActiveCalls
            .Select(c => (Call: c, Material: c.Materials.FirstOrDefault(m => m.Kind == matKind)))
            .Where(x => x.Material is not null)
            .Select(x => (x.Call, Material: x.Material!))
            .ToArray();

        ModelActivityCallSnapshot? selectedCall = null;
        ModelActivityMaterial? selectedMat = null;
        ModelPlanetKind backPlanet = _lastPlanetBeforeMaterial;

        if (activeMatches.Length > 0)
        {
            var chosen = activeMatches.FirstOrDefault(x => x.Call.CallId == _selectedCallId);
            if (chosen.Call is null) chosen = activeMatches[0];
            selectedCall = chosen.Call;
            selectedMat = chosen.Material;
            backPlanet = chosen.Call.Planet;
        }
        else if (academicActive && academicMaterials.FirstOrDefault(m => m.Kind == matKind) is { } prepAcad)
        {
            selectedMat = prepAcad;
            backPlanet = ModelPlanetKind.Academic;
        }
        else if (memoryActive && memoryMaterials.FirstOrDefault(m => m.Kind == matKind) is { } prepMem)
        {
            selectedMat = prepMem;
            backPlanet = ModelPlanetKind.Memory;
        }
        else
        {
            var recentMatch = act.RecentCalls
                .Select(c => (Call: c, Material: c.Materials.FirstOrDefault(m => m.Kind == matKind)))
                .FirstOrDefault(x => x.Material is not null);
            if (recentMatch.Call is not null && recentMatch.Material is not null)
            {
                selectedCall = recentMatch.Call;
                selectedMat = recentMatch.Material;
                backPlanet = recentMatch.Call.Planet;
            }
        }

        FocusTitleText.Text = MaterialFullName(matKind);
        FocusPrimaryActionButton.Visibility = Visibility.Collapsed;
        FocusPrimaryActionButton.Tag = null;

        MaterialAttributionPicker.Children.Clear();
        if (activeMatches.Length >= 2)
        {
            MaterialAttributionPicker.Visibility = Visibility.Visible;
            for (var i = 0; i < activeMatches.Length; i++)
            {
                var item = activeMatches[i];
                var isCur = selectedCall?.CallId == item.Call.CallId;
                var pill = new Button
                {
                    Content = $"#{i + 1} {PlanetDisplayName(item.Call.Planet)} · {Truncate(item.Call.Title, 8)} ({item.Material.SharePercent}%)",
                    Style = (Style)FindResource("MonitorRailQuietAction"),
                    Foreground = isCur ? RailGoldBrush : RailMutedBrush,
                    FontWeight = isCur ? FontWeights.SemiBold : FontWeights.Normal,
                    Margin = new Thickness(0, 0, 8, 2)
                };
                var cid = item.Call.CallId;
                pill.Click += (_, _) => { _selectedCallId = cid; RefreshView(); };
                MaterialAttributionPicker.Children.Add(pill);
            }
        }
        else
        {
            MaterialAttributionPicker.Visibility = Visibility.Collapsed;
        }

        if (selectedCall is { IsActive: true } && selectedMat is not null)
        {
            var elapsedSec = Math.Max(0, (int)Math.Floor((now - selectedCall.StartedAtUtc).TotalSeconds));
            FocusSubtitleText.Text = activeMatches.Length >= 2
                ? $"正被 {activeMatches.Length} 路调用同时读取 · 当前查看「{PlanetDisplayName(selectedCall.Planet)} · {selectedCall.Title}」"
                : $"正被「{PlanetDisplayName(selectedCall.Planet)} · {selectedCall.Title}」读取";
            FocusMetaText.Text = $"占本轮输入 {selectedMat.SharePercent}%（{ModelActivityHub.FormatBytes(selectedMat.Bytes)}）· {selectedCall.Subtitle} · 已耗时 {elapsedSec}s";
            FocusMetaText.Foreground = RailGoldBrush;
            MaterialPlainHeadingText.Text = "本次送给模型的是什么";
            MaterialPlainSummaryText.Text = selectedMat.EffectivePlainSummary;
            MaterialRawExpander.Visibility = Visibility.Visible;
            MaterialRawBodyText.Text = selectedMat.PreviewText;
        }
        else if (selectedMat is not null && selectedCall is null)
        {
            FocusSubtitleText.Text = $"正随「{PlanetDisplayName(backPlanet)}」准备发往模型";
            FocusMetaText.Text = "材料准备中，发出请求后显示用量。";
            FocusMetaText.Foreground = RailGoldBrush;
            MaterialPlainHeadingText.Text = "即将送给模型的是什么";
            MaterialPlainSummaryText.Text = selectedMat.EffectivePlainSummary;
            MaterialRawExpander.Visibility = Visibility.Visible;
            MaterialRawBodyText.Text = selectedMat.PreviewText;
        }
        else if (selectedCall is not null && selectedMat is not null)
        {
            FocusSubtitleText.Text = $"当前未被活跃调用读取 · 最近一次用于「{PlanetDisplayName(selectedCall.Planet)} · {selectedCall.Title}」";
            FocusMetaText.Text = $"{selectedCall.StartedAtUtc.ToOffset(BeijingOffset):HH:mm:ss} · 占该轮输入 {selectedMat.SharePercent}%（{ModelActivityHub.FormatBytes(selectedMat.Bytes)}）";
            FocusMetaText.Foreground = RailMutedBrush;
            MaterialPlainHeadingText.Text = "上次送给模型的是什么";
            MaterialPlainSummaryText.Text = selectedMat.EffectivePlainSummary;
            MaterialRawExpander.Visibility = Visibility.Visible;
            MaterialRawBodyText.Text = selectedMat.PreviewText;
        }
        else
        {
            FocusSubtitleText.Text = "当前待机，尚未被任何活跃调用读取";
            FocusMetaText.Text = "发起模型调用（或切换顶部调试状态）后，会在这里直接展示本轮究竟送了哪部分资料。";
            FocusMetaText.Foreground = RailMutedBrush;
            MaterialPlainHeadingText.Text = "这份资料平时起什么作用";
            MaterialPlainSummaryText.Text = MaterialDefaultDescription(matKind);
            MaterialRawExpander.Visibility = Visibility.Collapsed;
            MaterialRawBodyText.Text = string.Empty;
        }

        MaterialBackToPlanetButton.Content = $"← 查看「{PlanetDisplayName(backPlanet)}」全部材料与输出";
        MaterialBackToPlanetButton.Tag = backPlanet;
    }

    private void RenderStageTrail(string[] stages, int activeIndex)
    {
        if (activeIndex == _renderedStageIndex && stages.SequenceEqual(_renderedStages)) return;
        _renderedStageIndex = activeIndex;
        _renderedStages = stages;
        StageTrailPanel.Children.Clear();
        for (var i = 0; i < stages.Length; i++)
        {
            var tb = new TextBlock
            {
                Text = stages[i],
                FontSize = 11.5,
                Foreground = i == activeIndex
                    ? RailGoldBrush
                    : i < activeIndex ? RailInkBrush : RailDimBrush,
                FontWeight = i == activeIndex ? FontWeights.SemiBold : FontWeights.Normal
            };
            if (i == activeIndex)
            {
                StageTrailPanel.Children.Add(new Border
                {
                    BorderBrush = RailGoldBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 0, 0, 1),
                    Child = tb
                });
            }
            else
            {
                StageTrailPanel.Children.Add(tb);
            }
            if (i < stages.Length - 1)
            {
                StageTrailPanel.Children.Add(new TextBlock
                {
                    Text = " — ",
                    FontSize = 11,
                    Foreground = RailDimBrush
                });
            }
        }
    }

    private void RenderRatioBar(IReadOnlyList<ModelActivityMaterial> materials, long totalBytes)
    {
        MaterialsRatioGrid.Children.Clear();
        MaterialsRatioGrid.ColumnDefinitions.Clear();
        if (materials.Count == 0 || totalBytes <= 0)
        {
            MaterialsRatioGrid.Visibility = Visibility.Collapsed;
            return;
        }
        MaterialsRatioGrid.Visibility = Visibility.Visible;
        for (var i = 0; i < materials.Count; i++)
        {
            var weight = Math.Max(0.02, materials[i].Bytes / (double)totalBytes);
            MaterialsRatioGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });
            var rect = new Rectangle
            {
                Fill = RatioPalette[i % RatioPalette.Length],
                Margin = new Thickness(i == 0 ? 0 : 1, 0, i == materials.Count - 1 ? 0 : 1, 0)
            };
            Grid.SetColumn(rect, i);
            MaterialsRatioGrid.Children.Add(rect);
        }
    }

    private void RenderMaterialsList(ModelActivitySnapshot act, IReadOnlyList<ModelActivityMaterial> materials, bool isActive, bool isPreparing)
    {
        var sharedKinds = new HashSet<ModelMaterialKind>();
        if (isActive && act.ActiveCalls.Count >= 2)
        {
            foreach (var material in materials)
            {
                if (act.ActiveCalls.Count(call => call.Materials.Any(m => m.Kind == material.Kind)) >= 2)
                    sharedKinds.Add(material.Kind);
            }
        }

        // Streaming and timer updates should leave the open disclosure and focused text box in the visual tree.
        var materialState = (isActive, isPreparing);
        if (_renderedMaterials is not null && materialState == _renderedMaterialState &&
            sharedKinds.SetEquals(_renderedSharedKinds) && materials.SequenceEqual(_renderedMaterials))
        {
            ApplyMaterialDisclosureState();
            return;
        }
        _renderedMaterials = materials;
        _renderedSharedKinds = sharedKinds;
        _renderedMaterialState = materialState;
        _materialDisclosures.Clear();
        RenderRatioBar(materials, materials.Sum(material => material.Bytes));
        MaterialsListHost.Children.Clear();
        if (materials.Count == 0)
        {
            MaterialsListHost.Children.Add(new TextBlock
            {
                Text = "发起一次模型调用（或切换右侧顶部调试状态）后，这里会逐项列出送入上下文的材料与大白话说明。",
                FontSize = 11.5,
                Foreground = RailMutedBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18
            });
            return;
        }

        for (var i = 0; i < materials.Count; i++)
        {
            var mat = materials[i];
            var isShared = sharedKinds.Contains(mat.Kind);

            var container = new StackPanel();
            var rowBorder = new Border
            {
                BorderBrush = RailLineBrush,
                BorderThickness = new Thickness(0, 0, 0, i == materials.Count - 1 ? 0 : 1),
                Child = container
            };

            var rowPanel = new DockPanel { Margin = new Thickness(0, 7, 0, 7), Cursor = Cursors.Hand, Background = Brushes.Transparent };
            var rightText = new TextBlock
            {
                Text = isPreparing ? "" : $"{mat.SharePercent}% · {ModelActivityHub.FormatBytes(mat.Bytes)}",
                FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI"),
                FontSize = 10.5,
                Foreground = RailMutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
            DockPanel.SetDock(rightText, Dock.Right);
            rowPanel.Children.Add(rightText);

            var leftStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            leftStack.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Stroke = isActive ? RailGoldBrush : RailIdleDotStrokeBrush,
                StrokeThickness = 1,
                Fill = isShared ? RailGoldBrush : (isActive ? RailActiveDotFillBrush : Brushes.Transparent),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0)
            });
            var label = new TextBlock
            {
                Text = mat.ShortName,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            leftStack.Children.Add(label);
            if (isShared)
            {
                leftStack.Children.Add(new TextBlock
                {
                    Text = " 共享",
                    FontSize = 10.5,
                    Foreground = RailGoldStrongBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(3, 0, 0, 0)
                });
            }
            rowPanel.Children.Add(leftStack);

            var kindCaptured = mat.Kind;
            rowPanel.MouseLeftButtonUp += (_, _) =>
            {
                var top = rowPanel.TranslatePoint(new Point(), MonitorInspectorScroll).Y;
                _expandedMaterial = _expandedMaterial == kindCaptured ? null : kindCaptured;
                ApplyMaterialDisclosureState();
                MonitorInspectorScroll.UpdateLayout();
                var delta = rowPanel.TranslatePoint(new Point(), MonitorInspectorScroll).Y - top;
                if (Math.Abs(delta) > 0.5)
                    MonitorInspectorScroll.ScrollToVerticalOffset(MonitorInspectorScroll.VerticalOffset + delta);
            };
            container.Children.Add(rowPanel);

            var detailBox = new StackPanel();
            detailBox.Children.Add(new TextBlock
            {
                Text = mat.EffectivePlainSummary,
                FontSize = 11.5,
                Foreground = RailInkBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18
            });
            var rawToggle = new Button
            {
                Style = (Style)FindResource("MonitorRailQuietAction"),
                Foreground = RailMutedBrush,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(-2, 5, 0, 0)
            };
            rawToggle.Click += (_, _) =>
            {
                if (!_expandedRawMaterials.Add(kindCaptured)) _expandedRawMaterials.Remove(kindCaptured);
                ApplyMaterialDisclosureState();
            };
            detailBox.Children.Add(rawToggle);
            var rawContent = new Border
            {
                BorderBrush = RailLineBrush,
                BorderThickness = new Thickness(1, 0, 0, 0),
                Margin = new Thickness(2, 4, 0, 2),
                Padding = new Thickness(8, 2, 0, 2),
                Child = new TextBox
                {
                    Text = mat.PreviewText,
                    Style = (Style)FindResource("MonitorRailReadOnlyText"),
                    FontFamily = new FontFamily("Cascadia Code, Consolas, Microsoft YaHei UI"),
                    FontSize = 10.5
                }
            };
            detailBox.Children.Add(rawContent);
            var details = new Border
            {
                Background = RailGoldCardBgBrush,
                BorderBrush = RailGoldLineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 0, 9),
                Padding = new Thickness(9, 7, 9, 7),
                Child = detailBox
            };
            _materialDisclosures.Add(kindCaptured, new(label, details, rawToggle, rawContent));
            container.Children.Add(details);
            MaterialsListHost.Children.Add(rowBorder);
        }
        ApplyMaterialDisclosureState();
    }

    private void ApplyMaterialDisclosureState()
    {
        foreach (var (kind, row) in _materialDisclosures)
        {
            var expanded = _expandedMaterial == kind;
            var rawOpen = expanded && _expandedRawMaterials.Contains(kind);
            row.Label.Foreground = expanded ? RailGoldBrush : RailInkBrush;
            row.Label.FontWeight = expanded ? FontWeights.SemiBold : FontWeights.Normal;
            row.Details.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            row.RawToggle.Content = rawOpen ? "收起原始送入内容 ▴" : "查看原始送入内容 ▾";
            row.RawContent.Visibility = rawOpen ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void AddStarPlanetRow(ModelPlanetKind kind, string name, bool isActive, string status)
    {
        var row = new DockPanel { Margin = new Thickness(0, 7, 0, 7), Cursor = Cursors.Hand, Background = Brushes.Transparent };
        var right = new TextBlock
        {
            Text = status,
            FontSize = 11,
            Foreground = isActive ? RailGoldBrush : RailMutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(right);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new Ellipse
        {
            Width = 6,
            Height = 6,
            Stroke = isActive ? RailGoldBrush : RailIdleDotStrokeBrush,
            StrokeThickness = 1,
            Fill = isActive ? RailActiveDotFillBrush : Brushes.Transparent,
            Margin = new Thickness(0, 0, 8, 0)
        });
        left.Children.Add(new TextBlock { Text = name, FontSize = 12, Foreground = RailInkBrush });
        row.Children.Add(left);

        row.MouseLeftButtonUp += (_, _) =>
        {
            _selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: kind);
            RefreshView();
        };

        StarPlanetsList.Children.Add(new Border
        {
            BorderBrush = RailLineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = row
        });
    }

    private sealed record UnifiedHistoryRow(
        string Key,
        DateTimeOffset TimestampUtc,
        ModelPlanetKind Planet,
        string Title,
        string StateLabel,
        bool IsFailed,
        string MetaLine,
        string DetailText,
        string? RetryLedgerRunId);

    private void RenderHistoryPanel(ModelActivitySnapshot act, AcademicDrawerSnapshot? acad)
    {
        var rows = new List<UnifiedHistoryRow>();
        var rawLedger = acad?.RecordedProcessingLedger ?? acad?.ProcessingLedger ?? [];
        var visibleLedger = acad?.ProcessingLedger ?? [];

        long totalUncached = 0, totalCached = 0, totalOutput = 0;
        var usageRuns = 0;
        foreach (var run in rawLedger)
        {
            if (run.TokenUsage is { } tu)
            {
                usageRuns++;
                totalUncached += Math.Max(0, tu.InputTokens - tu.CachedInputTokens);
                totalCached += tu.CachedInputTokens;
                totalOutput += tu.OutputTokens;
            }
        }

        foreach (var run in visibleLedger)
        {
            var planet = run.Mode switch
            {
                AcademicProcessingRunMode.GroupMemory => ModelPlanetKind.Memory,
                AcademicProcessingRunMode.ChatSummary => ModelPlanetKind.Chat,
                _ => ModelPlanetKind.Academic
            };
            var failed = run.Status != AcademicProcessingRunStatus.Succeeded;
            var repeatSuffix = run.ConsecutiveRepeatCount >= 2 ? $"（合并 {run.ConsecutiveRepeatCount} 次）" : "";
            var state = failed
                ? (run.ConsecutiveRepeatCount >= 2 ? $"连续受限 {run.ConsecutiveRepeatCount} 次" : run.Status == AcademicProcessingRunStatus.Rejected ? "核验拒收" : "未完成")
                : BuildSucceededStateLabel(run);

            var duration = Math.Max(0.1, (run.FinishedAtUtc - run.StartedAtUtc).TotalSeconds);
            var timeSpan = run.ConsecutiveRepeatCount >= 2
                ? $"{run.StartedAtUtc.ToOffset(BeijingOffset):HH:mm} → {run.FinishedAtUtc.ToOffset(BeijingOffset):HH:mm}"
                : $"{run.FinishedAtUtc.ToOffset(BeijingOffset):MM-dd HH:mm:ss} · {duration:0.1}s";
            var tokenPart = run.TokenUsage is { } u
                ? $" · 输入 {u.InputTokens:N0}（缓存 {u.CachedInputTokens:N0}）· 输出 {u.OutputTokens:N0}"
                : "";
            var meta = $"{timeSpan} · {run.ModelId ?? "默认模型"}{tokenPart}";

            var detail = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(run.TriggerReason)) detail.AppendLine($"触发：{run.TriggerReason}");
            if (!string.IsNullOrWhiteSpace(run.ErrorSummary)) detail.AppendLine($"原因：{run.ErrorSummary}");
            if (run.InputComposition is { IsValid: true } comp && comp.TotalCharacters > 0)
                detail.AppendLine(comp.Describe());
            foreach (var entry in run.Entries.Take(6))
            {
                var titles = entry.ItemTitles.Length > 0 ? $" → {string.Join("、", entry.ItemTitles)}" : "";
                var why = !string.IsNullOrWhiteSpace(entry.DecisionReason) ? $"（{Truncate(entry.DecisionReason, 54)}）" : "";
                detail.AppendLine($"· [{entry.Outcome}] {Truncate(entry.TextPreview, 38)}{titles}{why}");
            }
            if (run.Entries.Length > 6) detail.AppendLine($"…共 {run.Entries.Length} 条消息记录");
            if (!string.IsNullOrWhiteSpace(run.RawModelOutput))
            {
                var plainOut = ModelActivityHub.FormatPlainLiveOutput(run.RawModelOutput);
                detail.AppendLine(!string.IsNullOrWhiteSpace(plainOut)
                    ? "\n模型返回摘要：\n" + plainOut
                    : "\n模型原始返回片段：\n" + Truncate(run.RawModelOutput, 700));
            }

            var canRetry = !IsDemoMode && run.Mode is AcademicProcessingRunMode.Official && run.Entries.Length > 0;
            rows.Add(new UnifiedHistoryRow(
                "ledger:" + run.Id,
                run.FinishedAtUtc,
                planet,
                $"{run.GroupName}{repeatSuffix}",
                state,
                failed,
                meta,
                detail.ToString().TrimEnd(),
                canRetry ? run.Id : null));
        }

        foreach (var call in act.RecentCalls)
        {
            if (call.Planet == ModelPlanetKind.Academic && visibleLedger.Any(r =>
                Math.Abs((r.FinishedAtUtc - (call.FinishedAtUtc ?? call.StartedAtUtc)).TotalSeconds) < 4 &&
                string.Equals(r.ModelId, call.ModelId, StringComparison.Ordinal)))
                continue;

            var dur = call.FinishedAtUtc is { } fin ? Math.Max(0.1, (fin - call.StartedAtUtc).TotalSeconds) : 0;
            var usagePart = call.Usage is { } u ? $" · 输入 {u.InputTokens:N0} · 输出 {u.OutputTokens:N0}" : "";
            var detail = new StringBuilder();
            detail.AppendLine($"{call.Subtitle} · 输入材料 {ModelActivityHub.FormatBytes(call.TotalInputBytes)}");
            if (call.Materials.Count > 0)
                detail.AppendLine("材料构成：" + string.Join(" · ", call.Materials.Select(m => $"{m.ShortName} {m.SharePercent}%")));
            if (!string.IsNullOrWhiteSpace(call.ErrorMessage))
                detail.AppendLine("错误：" + call.ErrorMessage);
            if (!string.IsNullOrWhiteSpace(call.OutputText))
            {
                var plainOut = ModelActivityHub.FormatPlainLiveOutput(call.OutputText);
                detail.AppendLine(!string.IsNullOrWhiteSpace(plainOut)
                    ? "\n返回结论：\n" + plainOut
                    : "\n返回摘要：\n" + Truncate(call.OutputText, 700));
            }

            rows.Add(new UnifiedHistoryRow(
                "mem:" + call.CallId,
                call.FinishedAtUtc ?? call.StartedAtUtc,
                call.Planet,
                call.Title,
                OutcomeLabel(call.Outcome),
                call.Outcome is ModelCallOutcome.Failed or ModelCallOutcome.RateLimited,
                $"{(call.FinishedAtUtc ?? call.StartedAtUtc).ToOffset(BeijingOffset):MM-dd HH:mm:ss} · {dur:0.1}s · {call.ModelId}{usagePart}",
                detail.ToString().TrimEnd(),
                null));
        }

        var filtered = rows
            .OrderByDescending(r => r.TimestampUtc)
            .Where(r => _historyFilter switch
            {
                "academic" => r.Planet == ModelPlanetKind.Academic,
                "memory" => r.Planet == ModelPlanetKind.Memory,
                "chat" => r.Planet == ModelPlanetKind.Chat,
                "failed" => r.IsFailed,
                _ => true
            })
            .Take(80)
            .ToArray();

        HistorySummaryText.Text = usageRuns > 0
            ? $"持久流水 {visibleLedger.Count} 批 · 会话实时 {act.RecentCalls.Count} 次 · 累计未命中 {totalUncached:N0} / 缓存 {totalCached:N0} / 输出 {totalOutput:N0} token"
            : $"持久流水 {visibleLedger.Count} 批 · 会话实时 {act.RecentCalls.Count} 次（连续限流自动合并，不挤出有效记录）";

        ClearLedgerButton.IsEnabled = !_busy && !IsDemoMode && (rawLedger.Count > 0 || act.RecentCalls.Count > 0);
        HistoryListHost.Children.Clear();

        if (filtered.Length == 0)
        {
            HistoryListHost.Children.Add(new TextBlock
            {
                Text = "当前筛选下暂无记录。",
                FontSize = 11.5,
                Foreground = RailMutedBrush,
                Margin = new Thickness(0, 12, 0, 0)
            });
            return;
        }

        foreach (var row in filtered)
        {
            var isOpen = _expandedHistoryKeys.Contains(row.Key);
            var stack = new StackPanel { Margin = new Thickness(0, 8, 0, 8) };

            var header = new DockPanel { Cursor = Cursors.Hand, Background = Brushes.Transparent };
            var stateText = new TextBlock
            {
                Text = row.StateLabel,
                FontSize = 11,
                Foreground = row.IsFailed ? RailDangerBrush : RailGoldBrush,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(stateText, Dock.Right);
            header.Children.Add(stateText);
            header.Children.Add(new TextBlock
            {
                Text = row.Title,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = RailInkBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var rowKey = row.Key;
            header.MouseLeftButtonUp += (_, _) =>
            {
                if (!_expandedHistoryKeys.Add(rowKey)) _expandedHistoryKeys.Remove(rowKey);
                RefreshView();
            };
            stack.Children.Add(header);

            stack.Children.Add(new TextBlock
            {
                Text = row.MetaLine,
                FontSize = 11,
                Foreground = RailMutedBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            });

            if (isOpen)
            {
                var detailStack = new StackPanel();
                detailStack.Children.Add(new TextBox
                {
                    Text = row.DetailText,
                    Style = (Style)FindResource("MonitorRailReadOnlyText"),
                    FontSize = 11.5
                });
                if (row.RetryLedgerRunId is { } runId && _academicSource is not null)
                {
                    var rerunBtn = new Button
                    {
                        Content = "重新整理此批",
                        Style = (Style)FindResource("MonitorRailQuietAction"),
                        Foreground = RailGoldBrush,
                        FontWeight = FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(-2, 6, 0, 0)
                    };
                    rerunBtn.Click += (_, _) => _ = RunActionAsync("已重新入队该批学业通知。", () => _academicSource.RetryLedgerRunAsync(runId));
                    detailStack.Children.Add(rerunBtn);
                }
                stack.Children.Add(new Border
                {
                    BorderBrush = RailGoldLineBrush,
                    BorderThickness = new Thickness(1, 0, 0, 0),
                    Margin = new Thickness(2, 7, 0, 2),
                    Padding = new Thickness(9, 2, 0, 2),
                    Child = detailStack
                });
            }

            HistoryListHost.Children.Add(new Border
            {
                BorderBrush = RailLineBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = stack
            });
        }
    }

    private void RenderControlPanel(
        AcademicDrawerSnapshot? acad,
        DateTimeOffset now,
        bool paused,
        int pendingCount,
        int quietWaitingCount,
        bool isRateLimited,
        DateTimeOffset? retryUtc)
    {
        var workflow = acad?.Workflow;
        var hasWorkflow = !IsDemoMode && _academicSource is not null && workflow?.EnabledAtUtc is not null;
        AcademicEnabledToggle.IsEnabled = !_busy && hasWorkflow;
        AcademicEnabledToggle.IsChecked = hasWorkflow && !paused;
        AcademicToggleDesc.Text = IsDemoMode
            ? "切回「实时数据」后可操作真实开关"
            : !hasWorkflow
                ? "尚未开启学业整理授权范围"
                : paused
                    ? "已暂停自动整理（已保存事项与原消息不受影响）"
                    : "已开启，收到通知后按静默窗自动整理";

        QqAutoReceiveToggle.IsEnabled = !_busy && !IsDemoMode && _workspaceViewModel is { CanManageWorkspace: true };
        QqAutoReceiveToggle.IsChecked = _workspaceViewModel?.AutoReceiveEnabled == true;
        QqReceiveToggleDesc.Text = _workspaceViewModel is not null
            ? (_workspaceViewModel.AutoReceiveEnabled ? "已开启自动收件与后台补拉（不耗模型额度）" : "已暂停自动收件，仅读取本地已存归档")
            : "当前不可管理收件开关";

        QueueCountText.Text = $"待处理 {pendingCount} 条" + (quietWaitingCount > 0 ? $" · 静默 {quietWaitingCount}" : "");
        var queueDesc = new StringBuilder();
        var buildingMemory = acad?.IsBuildingGroupBackgrounds == true;
        if (!string.IsNullOrWhiteSpace(acad?.GroupBackgroundStatus))
        {
            queueDesc.AppendLine($"群记忆：{acad!.GroupBackgroundStatus}");
        }
        if (quietWaitingCount > 0 && acad?.ProcessingLiveState?.QuietWaitingGroups is { Count: > 0 } waiting)
        {
            var items = waiting.Take(3).Select(g =>
            {
                var rem = g.ReadyAtUtc - now;
                var cd = rem <= TimeSpan.Zero ? "即将封批" : rem.TotalMinutes >= 1 ? $"约 {(int)rem.TotalMinutes} 分 {rem.Seconds:D2} 秒" : $"约 {Math.Max(1, (int)Math.Ceiling(rem.TotalSeconds))} 秒";
                return $"{g.GroupName} {g.MessageCount} 条（{cd}）";
            });
            queueDesc.AppendLine("静默等待：" + string.Join("；", items));
        }
        if (isRateLimited)
        {
            queueDesc.AppendLine(retryUtc is { } rt
                ? $"限流退避：预计 {rt.ToOffset(BeijingOffset):MM-dd HH:mm} 自动探活，也可点击下方立即重试。"
                : "限流退避：正在等待上游恢复，可点击下方立即探活重试。");
        }
        if (queueDesc.Length == 0)
            queueDesc.Append("可随时封批整理、全面刷新、手动发起群聊记忆增量更新、探活重试或清空队列。");
        QueueDetailText.Text = queueDesc.ToString().TrimEnd();

        FlushQuietButton.IsEnabled = !_busy && hasWorkflow && !paused;
        FullRefreshButton.IsEnabled = !_busy && hasWorkflow && !paused;

        GroupMemoryActionButton.IsEnabled = !_busy && !IsDemoMode && _academicSource is not null;
        GroupMemoryActionButton.Content = buildingMemory ? "暂停群记忆更新" : "立即更新群记忆";
        GroupMemoryActionButton.Foreground = buildingMemory ? RailDangerBrush : RailInkBrush;
        GroupMemoryActionButton.BorderBrush = buildingMemory ? RailDangerBorderBrush : RailButtonBorderBrush;

        RetryRateLimitButton.IsEnabled = !_busy && (IsDemoMode || _academicSource is not null);
        ClearQueueButton.IsEnabled = !_busy && !IsDemoMode && _academicSource is not null && (pendingCount > 0 || quietWaitingCount > 0);

        var fragments = acad?.OpenFragments ?? [];
        if (!IsDemoMode && fragments.Count > 0 && _academicSource is not null)
        {
            OpenFragmentsSection.Visibility = Visibility.Visible;
            OpenFragmentsHeader.Text = $"存疑碎片 · {fragments.Count} 条";
            OpenFragmentsListHost.Children.Clear();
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
        if (!IsLoaded || _suppressDemoRadioEvent || sender is not RadioButton rb || rb.Tag is not string tag) return;
        SelectDemoScenario(tag);
    }

    private void DemoAutoCycle_OnClick(object sender, RoutedEventArgs e)
    {
        if (DemoAutoCycleToggle.IsChecked == true)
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

    private void InspectorTab_OnChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        LivePanel.Visibility = LiveTabButton.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        HistoryPanel.Visibility = HistoryTabButton.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ControlPanel.Visibility = ControlTabButton.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RefreshView();
    }

    private void HistoryFilter_OnChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb || rb.Tag is not string filter) return;
        _historyFilter = filter;
        RefreshView();
    }

    private void HeaderPause_OnClick(object sender, RoutedEventArgs e)
    {
        if (_academicSource is null || IsDemoMode) return;
        var paused = _liveAcademicSnapshot?.IsPaused == true || _liveAcademicSnapshot?.Workflow?.Enabled == false;
        _ = RunActionAsync(paused ? "已恢复后台学业整理。" : "已暂停后台学业整理。",
            () => _academicSource.SetPausedAsync(!paused));
    }

    private void HeaderUsage_OnClick(object sender, RoutedEventArgs e) => _openModelUsage?.Invoke();

    private void HeaderClose_OnClick(object sender, RoutedEventArgs e) => _closeRequested?.Invoke();

    private void MaterialBackToPlanet_OnClick(object sender, RoutedEventArgs e)
    {
        var target = MaterialBackToPlanetButton.Tag is ModelPlanetKind p ? p : _lastPlanetBeforeMaterial;
        _selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: target);
        RefreshView();
    }

    private void FocusPrimaryAction_OnClick(object sender, RoutedEventArgs e)
    {
        if (FocusPrimaryActionButton.Tag is not ValueTuple<string, string, ModelPlanetKind> tag) return;
        switch (tag.Item1)
        {
            case "abort":
                OnCanvasPlanetAbortRequested(tag.Item3, tag.Item2);
                break;
            case "abort-all":
                OnCanvasPlanetAbortRequested(tag.Item3, null);
                break;
            case "demo-run":
                _demoRateLimited = false;
                _demoActivePlanets.Add(tag.Item3);
                ShowNotice($"演示：已触发「{PlanetDisplayName(tag.Item3)}」。");
                RefreshView();
                break;
            case "flush" when _academicSource is not null:
                _ = RunActionAsync("已立即封批开始整理。", () => _academicSource.FlushQuietWindowAsync());
                break;
            case "refresh" when _academicSource is not null:
                _ = RunActionAsync("已触发学业全面刷新。", () => _academicSource.RefreshAsync());
                break;
            case "run-memory" when _academicSource is not null:
                _ = RunActionAsync("已开始群聊记忆增量更新。", () => _academicSource.BuildGroupBackgroundsAsync());
                break;
            case "pause-memory" when _academicSource is not null:
                _ = RunActionAsync("已暂停群聊记忆更新。", () => _academicSource.PauseGroupBackgroundsAsync());
                break;
        }
    }

    private void AcademicEnabledToggle_OnClick(object sender, RoutedEventArgs e)
    {
        if (_academicSource is null || IsDemoMode) return;
        var wantEnabled = AcademicEnabledToggle.IsChecked == true;
        _ = RunActionAsync(wantEnabled ? "已开启后台学业整理。" : "已暂停后台学业整理。",
            () => _academicSource.SetPausedAsync(!wantEnabled));
    }

    private void QqAutoReceiveToggle_OnClick(object sender, RoutedEventArgs e)
    {
        if (_workspaceViewModel is null || IsDemoMode) return;
        var want = QqAutoReceiveToggle.IsChecked == true;
        _workspaceViewModel.AutoReceiveEnabled = want;
        ShowNotice(want ? "已开启 QQ 自动收件与增量同步。" : "已暂停 QQ 自动收件。");
        RefreshView();
    }

    private void ControlFlushQuiet_OnClick(object sender, RoutedEventArgs e)
    {
        if (_academicSource is null || IsDemoMode) return;
        _ = RunActionAsync("已立即封批开始整理。", () => _academicSource.FlushQuietWindowAsync());
    }

    private void ControlRefresh_OnClick(object sender, RoutedEventArgs e)
    {
        if (_academicSource is null || IsDemoMode) return;
        _ = RunActionAsync("已发起全面刷新。", () => _academicSource.RefreshAsync());
    }

    private void ControlGroupMemory_OnClick(object sender, RoutedEventArgs e)
    {
        if (_academicSource is null || IsDemoMode) return;
        var building = _liveAcademicSnapshot?.IsBuildingGroupBackgrounds == true;
        _ = RunActionAsync(building ? "已暂停群聊记忆更新。" : "已开始群聊记忆增量更新。",
            () => building ? _academicSource.PauseGroupBackgroundsAsync() : _academicSource.BuildGroupBackgroundsAsync());
    }

    private void ControlRetry_OnClick(object sender, RoutedEventArgs e)
    {
        if (IsDemoMode)
        {
            SelectDemoScenario("single");
            ShowNotice("演示：已模拟恢复额度并重新触发学业整理。");
            return;
        }
        _hub?.ClearRateLimitNotice();
        if (_academicSource is null)
        {
            ShowNotice("已清除当前限流提示，等待下次调用。");
            return;
        }
        _ = RunActionAsync("已立即发起探活重试。", () => _academicSource.RetryAsync());
    }

    private void ControlClearQueue_OnClick(object sender, RoutedEventArgs e)
    {
        if (IsDemoMode)
        {
            SelectDemoScenario("idle");
            ShowNotice("演示：已模拟清空待处理队列。");
            return;
        }
        if (_academicSource is null) return;
        _ = RunActionAsync("已清空待处理队列（已保存事项与原消息不受影响）。", () => _academicSource.ClearPendingQueueAsync());
    }

    private void ClearLedger_OnClick(object sender, RoutedEventArgs e)
    {
        if (IsDemoMode) return;
        _hub?.ClearRecentCalls();
        if (_academicSource is not null)
            _ = RunActionAsync("已清空整理流水与会话实时调用记录。", () => _academicSource.ClearProcessingLedgerAsync());
        else
            ShowNotice("已清空本次会话调用记录。");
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
    private ModelPlanetKind ResolveFocusedPlanet(ModelActivitySnapshot act)
    {
        if (_selection.Kind == MonitorSelectionKind.Planet && _selection.Planet is { } p) return p;
        if (_selection.Kind == MonitorSelectionKind.Material && _selection.Material is { } mat)
        {
            var owner = act.ActiveCalls.FirstOrDefault(c => c.Materials.Any(m => m.Kind == mat));
            if (owner is not null) return owner.Planet;
            var recentOwner = act.RecentCalls.FirstOrDefault(c => c.Materials.Any(m => m.Kind == mat));
            if (recentOwner is not null) return recentOwner.Planet;
        }
        return act.ActiveCalls.FirstOrDefault()?.Planet ?? ModelPlanetKind.Academic;
    }

    private static IReadOnlyList<ModelActivityMaterial> MergeMaterials(ModelActivityCallSnapshot[] calls)
    {
        if (calls.Length == 0) return [];
        if (calls.Length == 1) return calls[0].Materials;
        var grouped = calls
            .SelectMany(c => c.Materials)
            .GroupBy(m => m.Kind)
            .Select(g =>
            {
                var first = g.First();
                return first with { Bytes = g.Sum(x => x.Bytes), Count = g.Sum(x => x.Count) };
            })
            .ToArray();
        var sum = grouped.Sum(m => m.Bytes);
        if (sum <= 0) return grouped;
        return grouped
            .Select(m => m with { SharePercent = Math.Max(1, (int)Math.Round(m.Bytes * 100.0 / sum)) })
            .OrderByDescending(m => m.Bytes)
            .ToArray();
    }

    private static string PlanetDisplayName(ModelPlanetKind kind) => kind switch
    {
        ModelPlanetKind.Academic => "学业整理",
        ModelPlanetKind.Memory => "群聊记忆",
        _ => "主对话"
    };

    private static string MaterialFullName(ModelMaterialKind kind) => kind switch
    {
        ModelMaterialKind.Rules => "整理说明与规则",
        ModelMaterialKind.Dedup => "已建事项查重清单",
        ModelMaterialKind.GroupBackground => "群聊背景与知识卡",
        ModelMaterialKind.QqMessages => "本批 QQ 原消息",
        ModelMaterialKind.Images => "图片与文件附件",
        ModelMaterialKind.Profile => "个人整体记忆",
        _ => "当前会话历史"
    };

    private static string MaterialDefaultDescription(ModelMaterialKind kind) => kind switch
    {
        ModelMaterialKind.Rules => "告诉模型本轮任务该如何筛选通知、避开闲聊并遵守你设置的阅读与拒收规则。",
        ModelMaterialKind.Dedup => "把你已经保存的近期日程与待办发给模型对照，避免重复建卡或漏掉时间变更。",
        ModelMaterialKind.GroupBackground => "提供该群已总结的用途简介、群内简称知识卡与你手动补充的备注，帮模型听懂群内黑话。",
        ModelMaterialKind.QqMessages => "本次实际送入模型阅读的 QQ 群聊或私聊原消息，以及必要的邻近上下文。",
        ModelMaterialKind.Images => "随消息附带的图片海报、通知截图或课表，供模型直接看图识字。",
        ModelMaterialKind.Profile => "你的院系、年级、课程等个人整体档案，帮助模型判断某条通知是否与你本人有关。",
        _ => "当前主对话窗口里前几轮的问答记录，方便模型衔接上下文。"
    };

    private static string[] StagesForPlanet(ModelPlanetKind kind) => kind switch
    {
        ModelPlanetKind.Academic => ["接消息", "组材料", "模型核对", "写回"],
        ModelPlanetKind.Memory => ["采样消息", "载旧记忆", "模型提炼", "待确认"],
        _ => ["检索范围", "拼装材料", "流式作答", "完成"]
    };

    private static string ShortStage(string stage)
    {
        if (string.IsNullOrWhiteSpace(stage)) return "进行中";
        if (stage.Contains("思考", StringComparison.Ordinal)) return "思考中";
        if (stage.Contains("输出", StringComparison.Ordinal)) return "输出中";
        if (stage.Contains("核对", StringComparison.Ordinal)) return "核对中";
        if (stage.Contains("提炼", StringComparison.Ordinal)) return "提炼中";
        if (stage.Contains("作答", StringComparison.Ordinal)) return "作答中";
        if (stage.Contains("搜索", StringComparison.Ordinal) || stage.Contains("网页", StringComparison.Ordinal)) return "查网页";
        if (stage.Contains("图片", StringComparison.Ordinal) || stage.Contains("文件", StringComparison.Ordinal)) return "读附件";
        if (stage.Contains("中止", StringComparison.Ordinal)) return "中止中";
        return stage.Length <= 4 ? stage : stage[..4];
    }

    private static string OutcomeLabel(ModelCallOutcome outcome) => outcome switch
    {
        ModelCallOutcome.Running => "进行中",
        ModelCallOutcome.Succeeded => "已完成",
        ModelCallOutcome.Cancelled => "已中止",
        ModelCallOutcome.RateLimited => "额度受限",
        _ => "失败"
    };

    private static string BuildSucceededStateLabel(AcademicProcessingRunRecord run)
    {
        var parts = new List<string>(3);
        if (run.CreatedCount > 0) parts.Add($"建项 {run.CreatedCount}");
        if (run.UpdatedCount > 0) parts.Add($"更新 {run.UpdatedCount}");
        if (run.NoticeCount > 0) parts.Add($"提醒 {run.NoticeCount}");
        if (parts.Count == 0 && run.SkippedCount > 0) parts.Add($"跳过 {run.SkippedCount}");
        return parts.Count > 0 ? string.Join(" · ", parts) : "已完成";
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= max ? clean : clean[..max] + "…";
    }

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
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
