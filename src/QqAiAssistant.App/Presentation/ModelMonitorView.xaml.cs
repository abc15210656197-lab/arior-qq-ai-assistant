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

    // Left purple-rail color palette (zero jarring colors, harmonious with #6A005E shell)
    private static readonly SolidColorBrush RailInkBrush = FreezeBrush(0xFF, 0xFD, 0xF9);
    private static readonly SolidColorBrush RailGoldBrush = FreezeBrush(0xF1, 0xDD, 0xA8);
    private static readonly SolidColorBrush RailMutedBrush = FreezeBrush(0xDF, 0xCA, 0xDD);
    private static readonly SolidColorBrush RailLineBrush = FreezeBrush(0x26, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush RailGoldLineBrush = FreezeBrush(0x4A, 0xF1, 0xDD, 0xA8);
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
    private string _historyFilter = "all";
    private readonly HashSet<string> _expandedHistoryKeys = new(StringComparer.Ordinal);
    private int _academicRefreshVersion;
    private int _hubRefreshQueued;
    private bool _busy;
    private bool _detached;

    internal bool IsDemoMode => _demoMode != "live";
    internal bool LedgerHasKeyboardFocus => MonitorLedgerHost.IsKeyboardFocusWithin;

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
            ClearDetailPanes();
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
        if (showLedger && MonitorLedgerHost.Content is null && _academicSource is { } source)
        {
            var drawer = new AcademicDrawer(source, readInitialSnapshotInBackground: true);
            drawer.CloseRequested += () => _closeRequested?.Invoke();
            drawer.AcademicSettingsRequested += () => _openAcademicSettings?.Invoke();
            drawer.OpenProcessingLedger();
            MonitorLedgerHost.Content = drawer;
        }

        MonitorLedgerHost.Visibility = showLedger ? Visibility.Visible : Visibility.Collapsed;
        TestModeButton.Visibility = showLedger ? Visibility.Collapsed : Visibility.Visible;
        LiveGalaxyPanel.Visibility = MonitorInspectorTabs.Visibility = MonitorInspectorScroll.Visibility =
            showLedger ? Visibility.Collapsed : Visibility.Visible;
        if (showLedger)
        {
            DemoAutoCycleToggle.IsChecked = false;
            _demoCycleTimer.Stop();
            ExitTestMode();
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
                _selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: livePlanet, CallId: liveFirst?.CallId);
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
        HeaderPauseButton.Visibility = IsDemoMode ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void ExitTestMode()
    {
        if (IsDemoMode) SelectDemoScenario("live");
    }

    private void TestMode_OnClick(object sender, RoutedEventArgs e) => SelectDemoScenario(IsDemoMode ? "live" : "idle");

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

    private void OnCanvasSelectionChanged(MonitorSelection selection) => OpenDetail(selection);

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
        var demoPrefix = IsDemoMode ? "测试 · " : "";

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

        AcademicStatusSummary.Text = $"学业整理 · {academicSub}";
        MemoryStatusSummary.Text = $"群聊记忆 · {memorySub}";
        ChatStatusSummary.Text = $"主对话 · {chatSub}";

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

        foreach (var detail in _detailPanes)
            detail.View.Render(act, acad, now, activeModel, isRateLimited, effectiveRetryUtc, pendingCount,
                quietWaitingCount, paused, academicActive, memoryActive, chatActive, academicSub, memorySub, chatSub,
                academicMaterials, memoryMaterials);

        if (HistoryTabButton.IsChecked == true)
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
        if (!IsLoaded || !IsDemoMode || _suppressDemoRadioEvent || sender is not RadioButton rb || rb.Tag is not string tag) return;
        SelectDemoScenario(tag);
    }

    private void DemoAutoCycle_OnClick(object sender, RoutedEventArgs e)
    {
        if (IsDemoMode && DemoAutoCycleToggle.IsChecked == true)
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
                _ = RunActionAsync("已立即封批开始整理。", () => _academicSource.FlushQuietWindowAsync());
                break;
            case "refresh" when !IsDemoMode && _academicSource is not null:
                _ = RunActionAsync("已触发学业全面刷新。", () => _academicSource.RefreshAsync());
                break;
            case "run-memory" when !IsDemoMode && _academicSource is not null:
                _ = RunActionAsync("已开始群聊记忆增量更新。", () => _academicSource.BuildGroupBackgroundsAsync());
                break;
            case "pause-memory" when !IsDemoMode && _academicSource is not null:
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

    internal void ControlRetry_OnClick(object sender, RoutedEventArgs e)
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

    internal void ControlClearQueue_OnClick(object sender, RoutedEventArgs e)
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

    internal static string PlanetDisplayName(ModelPlanetKind kind) => kind switch
    {
        ModelPlanetKind.Academic => "学业整理",
        ModelPlanetKind.Memory => "群聊记忆",
        _ => "主对话"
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

    internal static string OutcomeLabel(ModelCallOutcome outcome) => outcome switch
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
