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
    private static readonly Brush[] RatioPalette =
    [
        FreezeBrush(0x9C, 0x7B, 0x47),
        FreezeBrush(0xB9, 0x9A, 0x68),
        FreezeBrush(0xCE, 0xB6, 0x8E),
        FreezeBrush(0xDE, 0xCB, 0xA9),
        FreezeBrush(0xE9, 0xDD, 0xC4)
    ];

    private static readonly SolidColorBrush InkBrushLocal = FreezeBrush(0x20, 0x1A, 0x20);
    private static readonly SolidColorBrush MutedBrushLocal = FreezeBrush(0x6E, 0x66, 0x70);
    private static readonly SolidColorBrush GoldBrushLocal = FreezeBrush(0xA8, 0x83, 0x4A);
    private static readonly SolidColorBrush GoldInkBrushLocal = FreezeBrush(0x5B, 0x4E, 0x3C);
    private static readonly SolidColorBrush GoldLineBrushLocal = FreezeBrush(0xDC, 0xCD, 0xB5);
    private static readonly SolidColorBrush GoldLineSoftBrushLocal = FreezeBrush(0xE8, 0xDE, 0xD0);
    private static readonly SolidColorBrush AccentBrushLocal = FreezeBrush(0x6A, 0x00, 0x5E);
    private static readonly SolidColorBrush CrimsonBrushLocal = FreezeBrush(0xA4, 0x4A, 0x45);
    private static readonly SolidColorBrush DeepBeigeBrushLocal = FreezeBrush(0xEA, 0xE0, 0xCD);
    private static readonly SolidColorBrush IdleDotStrokeBrushLocal = FreezeBrush(0xCF, 0xC1, 0xAA);

    private static readonly string[] AutoCycleOrder = ["idle", "single", "dual", "triple", "ratelimit"];

    private ModelActivityHub? _hub;
    private IAcademicDrawerSource? _academicSource;
    private MainWindowViewModel? _workspaceViewModel;
    private Action? _openModelUsage;
    private Action? _focusMainChat;
    private Action? _closeRequested;

    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _demoCycleTimer;

    private ModelActivitySnapshot _liveActivitySnapshot = new([], [], LocalAiDefaults.PreferredModelId, false, null, null, 0);
    private AcademicDrawerSnapshot? _liveAcademicSnapshot;

    // Isolated demo-mode state (never mutates real ModelActivityHub or real stores)
    private string _demoMode = "live"; // "live" | "single" | "dual" | "triple" | "ratelimit" | "idle"
    private readonly HashSet<ModelPlanetKind> _demoActivePlanets = [];
    private bool _demoRateLimited;
    private DateTimeOffset _demoScenarioStartedUtc = DateTimeOffset.UtcNow;
    private int _demoAutoCycleStep;
    private bool _suppressDemoRadioEvent;

    private MonitorSelection _selection = new(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic);
    private string? _selectedCallId;
    private ModelMaterialKind? _expandedMaterial;
    private string _historyFilter = "all";
    private readonly HashSet<string> _expandedHistoryKeys = new(StringComparer.Ordinal);
    private int _academicRefreshVersion;
    private int _hubRefreshQueued;
    private bool _busy;
    private bool _detached;

    internal bool IsDemoMode => _demoMode != "live";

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

    internal void Configure(
        ModelActivityHub hub,
        IAcademicDrawerSource? academicSource,
        MainWindowViewModel? workspaceViewModel,
        Action? openModelUsage = null,
        Action? focusMainChat = null,
        Action? closeRequested = null)
    {
        UnsubscribeSources();
        _detached = false;
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _academicSource = academicSource;
        _workspaceViewModel = workspaceViewModel;
        _openModelUsage = openModelUsage;
        _focusMainChat = focusMainChat;
        _closeRequested = closeRequested;

        _liveActivitySnapshot = _hub.GetSnapshot();
        _hub.Changed += OnHubChanged;
        if (_academicSource is not null) _academicSource.Changed += QueueAcademicRefresh;
        if (_workspaceViewModel is not null) _workspaceViewModel.PropertyChanged += OnWorkspacePropertyChanged;

        HeaderUsageButton.Visibility = _openModelUsage is not null ? Visibility.Visible : Visibility.Collapsed;
        HeaderCloseButton.Visibility = _closeRequested is not null ? Visibility.Visible : Visibility.Collapsed;
        QueueAcademicRefresh();
        RefreshView();
    }

    internal void Detach()
    {
        _detached = true;
        _tickTimer.Stop();
        _demoCycleTimer.Stop();
        UnsubscribeSources();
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
                var livePlanet = _liveActivitySnapshot.ActiveCalls.FirstOrDefault()?.Planet ?? ModelPlanetKind.Academic;
                _selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: livePlanet);
                break;
        }

        _suppressDemoRadioEvent = true;
        try
        {
            DemoLiveRadio.IsChecked = _demoMode == "live";
            DemoSingleRadio.IsChecked = _demoMode == "single";
            DemoDualRadio.IsChecked = _demoMode == "dual";
            DemoTripleRadio.IsChecked = _demoMode == "triple";
            DemoRateLimitRadio.IsChecked = _demoMode == "ratelimit";
            DemoIdleRadio.IsChecked = _demoMode == "idle";
        }
        finally
        {
            _suppressDemoRadioEvent = false;
        }

        if (IsDemoMode)
            ShowNotice("当前为本地调试演示数据（不消耗额度，不影响真实后台）；可拖拽中心星测试中止或触发。");
        else
            ShowNotice("");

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
        _selection = selection;
        _selectedCallId = null;
        if (selection.Kind == MonitorSelectionKind.Material && selection.Material is { } mat)
            _expandedMaterial = mat;
        if (LiveTabButton.IsChecked != true) LiveTabButton.IsChecked = true;
        RefreshView();
    }

    private void OnCanvasPlanetAbortRequested(ModelPlanetKind planet)
    {
        if (IsDemoMode)
        {
            if (_demoActivePlanets.Remove(planet))
            {
                ShowNotice($"演示：已中止「{PlanetDisplayName(planet)}」，资料星回归外轨。");
                RefreshView();
            }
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
        if (_demoActivePlanets.Contains(ModelPlanetKind.Memory))
            active.Add(BuildDemoCall(ModelPlanetKind.Memory, modelId, _demoScenarioStartedUtc.AddSeconds(-9)));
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
                "2026级健雄书院通知群", "学业整理 · 立即读取", modelId, "medium",
                startedUtc, finished ? startedUtc.AddSeconds(19) : null,
                finished ? ModelCallOutcome.Succeeded : ModelCallOutcome.Running,
                finished ? "已完成" : "模型核对输出中", finished ? 3 : 2, 46600,
                [
                    new(ModelMaterialKind.Rules, "整理说明", "整理说明与规则", 21100, 1, 45, "系统规则：南大学业通知提取规范、时区 Asia/Shanghai、周历日程与待办区分、6 条已确认学习规则。"),
                    new(ModelMaterialKind.Dedup, "查重清单", "已建事项查重清单", 10800, 19, 23, "已建事项查重条目 19 项（近 14 天日程与待办），用于判断新建或更新已有卡片。"),
                    new(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", 6040, 4, 13, "群画像：2026级健雄书院通知群（官方渠道）；知识卡：健雄自习室=新教202/204、智c=智能计算C语言。"),
                    new(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", 5260, 2, 11, "1) 赵老师：「【健雄自习室预告】明晚 18:30-20:30 在新教202与204开放，设微积分/线代/智c/信物答疑…」\n2) 杜元丰：「以上同学成功报名秋游活动，请尽快加入活动QQ群…」"),
                    new(ModelMaterialKind.Images, "图片附件", "图片与文件附件", 3400, 4, 8, "随消息转码发送 4 张缩略图（秋游名单截图、自习室日程海报），长边压缩至 1280px。")
                ],
                "1) 识别到健雄自习室答疑时间 18:30-20:30、地点新教202/204。\n2) 对比 19 项查重清单未见重复，拟新建日程卡片。\n3) 正在核对秋游名单截图中的姓名匹配…",
                "{\n  \"decisions\": [\n    {\n      \"action\": \"create\",\n      \"kind\": \"schedule\",\n      \"title\": \"健雄自习室专题答疑\",\n      \"location\": \"新教202 / 新教204\"\n    }\n  ]\n}",
                null, null, null,
                finished ? new AiTokenUsage(18400, 612, 19012) { CachedInputTokens = 13200 } : null),

            ModelPlanetKind.Memory => new ModelActivityCallSnapshot(
                "demo-memory", ModelPlanetKind.Memory, TokenAuditProvider.CodexCli, TokenAuditCallKind.AcademicGroupBackground,
                "2026级健雄书院通知群", "群聊记忆 · 增量提炼", modelId, "low",
                startedUtc, finished ? startedUtc.AddSeconds(14) : null,
                finished ? ModelCallOutcome.Succeeded : ModelCallOutcome.Running,
                finished ? "已完成" : "模型提炼中", finished ? 3 : 2, 23400,
                [
                    new(ModelMaterialKind.Rules, "整理说明", "整理说明与规则", 9200, 1, 39, "群聊背景与术语知识卡提炼指令，仅输出可验证的新增事实，不覆盖已确认记录。"),
                    new(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", 6040, 4, 26, "现有群背景摘要与 4 条生效知识卡，用于增量比对冲突与重复。"),
                    new(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", 4560, 18, 20, "近 24 小时增量消息采样 18 条，过滤闲聊与表情包。"),
                    new(ModelMaterialKind.Profile, "整体记忆", "个人整体记忆", 3600, 1, 15, "南京大学 2026 级技术科学试验班、健雄书院，大一修读微积分、线性代数、智c。")
                ],
                "发现新术语线索「信物」在自习室语境下对应信息物理相关答疑，与现有知识卡无冲突，生成 1 条待确认提案。",
                "{\n  \"proposals\": [\n    { \"kind\": \"term\", \"key\": \"健雄自习室\", \"value\": \"常规开放于新教202/204\" }\n  ]\n}",
                null, null, null,
                finished ? new AiTokenUsage(9200, 340, 9540) { CachedInputTokens = 5100 } : null),

            _ => new ModelActivityCallSnapshot(
                "demo-chat", ModelPlanetKind.Chat, TokenAuditProvider.CodexCli, TokenAuditCallKind.ChatFullReadArrangement,
                "本周微积分与线代答疑安排", "主对话 · 全量深读", modelId, "medium",
                startedUtc, finished ? startedUtc.AddSeconds(6) : null,
                finished ? ModelCallOutcome.Succeeded : ModelCallOutcome.Running,
                finished ? "已完成" : "流式作答中", finished ? 3 : 2, 18540,
                [
                    new(ModelMaterialKind.ChatHistory, "对话历史", "当前会话历史", 7900, 6, 43, "最近 6 轮对话上下文与本轮提问：「帮我查一下本周微积分和线代答疑时间地点」。"),
                    new(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", 6040, 4, 32, "健雄书院通知群背景与课程缩写知识卡。"),
                    new(ModelMaterialKind.Profile, "整体记忆", "个人整体记忆", 4600, 1, 25, "南京大学 2026 级技术科学试验班，大一修读微积分、线性代数、智c。")
                ],
                "已命中 2 条授权原消息引用，按时间先后整理答疑时段并附带原文编号。",
                "本周微积分与线代答疑安排如下：\n1. 健雄自习室专题答疑：明晚 18:30–20:30，新教 202 / 204。",
                null, null, null,
                finished ? new AiTokenUsage(11100, 488, 11588) { CachedInputTokens = 6800 } : null)
        };
    }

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

        // 1. Update Header Bar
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
            HeaderSummaryText.Text = $"{demoPrefix}进行中 {totalVisualActive}（{string.Join(" / ", activeNames)}） · {activeModel}{queuePart}";
            HeaderSummaryText.Foreground = GoldInkBrushLocal;
        }
        else if (isRateLimited)
        {
            var retryText = effectiveRetryUtc is { } r
                ? $" · 预计 {r.ToOffset(BeijingOffset):HH:mm} 恢复"
                : " · 自动退避中";
            HeaderSummaryText.Text = $"{demoPrefix}额度或频率受限{retryText}" + (pendingCount > 0 ? $" · 排队 {pendingCount} 条" : "");
            HeaderSummaryText.Foreground = CrimsonBrushLocal;
        }
        else if (paused)
        {
            HeaderSummaryText.Text = $"后台整理已暂停 · {activeModel}" + (pendingCount > 0 ? $" · 保留 {pendingCount} 条" : "");
            HeaderSummaryText.Foreground = MutedBrushLocal;
        }
        else if (quietWaitingCount > 0)
        {
            HeaderSummaryText.Text = $"静默等待封批 {quietWaitingCount} 条 · {activeModel}";
            HeaderSummaryText.Foreground = GoldInkBrushLocal;
        }
        else
        {
            HeaderSummaryText.Text = $"{demoPrefix}空闲 · {activeModel}" + (pendingCount > 0 ? $" · 待处理 {pendingCount} 条" : "");
            HeaderSummaryText.Foreground = GoldInkBrushLocal;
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

        OrbitCanvas.SelectedTarget = _selection;
        OrbitCanvas.UpdateState(new MonitorCanvasState(
            activeModel,
            totalVisualActive,
            isRateLimited && totalVisualActive == 0,
            modelHeadline,
            modelStatusSub,
            [
                new(ModelPlanetKind.Academic, "学业整理", academicActive, !paused,
                    isRateLimited && !academicActive && pendingCount > 0,
                    activeAcademicCalls.Length, academicSub, academicMaterials),
                new(ModelPlanetKind.Memory, "群聊记忆", memoryActive, true, false,
                    activeMemoryCalls.Length, memorySub, memoryMaterials),
                new(ModelPlanetKind.Chat, "主对话", chatActive, true, false,
                    activeChatCalls.Length, chatSub, chatMaterials)
            ]));

        // 3. Right panel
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

    private static IReadOnlyList<ModelActivityMaterial> BuildPrepAcademicMaterials(AcademicProcessingLiveState? live)
    {
        var list = new List<ModelActivityMaterial>
        {
            new(ModelMaterialKind.Rules, "整理说明", "整理说明与规则", 16000, 1, 46, "正在载入本批学业整理规则与已确认学习规则…"),
            new(ModelMaterialKind.Dedup, "查重清单", "已建事项查重清单", 9000, 1, 26, "正在整理当前活动事项的查重比对清单…"),
            new(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", 4800, 1, 14, "正在读取该群背景摘要与生效知识卡…")
        };
        var msgCount = Math.Max(live?.ActiveMessageTotalCount ?? 0, live?.ActiveMessages.Count ?? 0);
        var msgPreview = live?.ActiveMessages is { Count: > 0 } msgs
            ? string.Join("\n", msgs.Take(6).Select(m => $"· {m.SenderName ?? "成员"}：{Truncate(m.TextPreview, 100)}"))
            : "正在装配本批待整理的 QQ 原消息…";
        list.Add(new(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", 4200, Math.Max(1, msgCount), 12, msgPreview));
        if (live?.ActiveMessages.Any(m => m.MediaCount > 0) == true)
            list.Add(new(ModelMaterialKind.Images, "图片附件", "图片与文件附件", 1800, live.ActiveMessages.Sum(m => m.MediaCount), 5, "正在准备本批消息附带的图片与文件材料…"));
        return list;
    }

    private static IReadOnlyList<ModelActivityMaterial> BuildPrepMemoryMaterials() =>
    [
        new(ModelMaterialKind.Rules, "整理说明", "整理说明与规则", 8000, 1, 38, "正在载入群聊背景与知识卡提炼规则…"),
        new(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", 6000, 1, 28, "正在载入已有群背景与知识卡…"),
        new(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", 4400, 1, 21, "正在采样近期增量群聊消息…"),
        new(ModelMaterialKind.Profile, "整体记忆", "个人整体记忆", 2800, 1, 13, "正在载入个人整体记忆文档…")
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
            FocusTitleText.Text = activeModel;
            FocusPrimaryActionButton.Visibility = Visibility.Collapsed;
            FocusPrimaryActionButton.Tag = null;
            FocusSubtitleText.Text = IsDemoMode ? "调试演示模型状态" : "当前活动模型通道";
            FocusMetaText.Text = isRateLimited
                ? (retryUtc is { } rt
                    ? $"上游频率或额度受限，预计 {rt.ToOffset(BeijingOffset):MM-dd HH:mm} 后自动重试（当前排队 {pendingCount} 条）。"
                    : $"上游频率或额度受限，自动退避重试中（当前排队 {pendingCount} 条）。")
                : act.ActiveCallCount > 0
                    ? $"当前并发调用 {act.ActiveCallCount} 路 · 队列待处理 {pendingCount} 条。"
                    : $"模型空闲待机 · 当前队列待处理 {pendingCount} 条，静默缓冲 {quietWaitingCount} 条。";
            FocusMetaText.Foreground = isRateLimited ? CrimsonBrushLocal : MutedBrushLocal;

            ConcurrentCallPicker.Visibility = Visibility.Collapsed;
            StageTrailPanel.Visibility = Visibility.Collapsed;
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

        StarOverviewPanel.Visibility = Visibility.Collapsed;
        StageTrailPanel.Visibility = Visibility.Visible;
        MaterialsSection.Visibility = Visibility.Visible;
        DetailsSection.Visibility = Visibility.Visible;

        var planet = ResolveFocusedPlanet(act);
        var activeForPlanet = act.ActiveCalls.Where(c => c.Planet == planet).ToArray();
        var recentForPlanet = act.RecentCalls.FirstOrDefault(c => c.Planet == planet);
        var call = activeForPlanet.Length > 0
            ? (activeForPlanet.FirstOrDefault(c => c.CallId == _selectedCallId) ?? activeForPlanet[0])
            : recentForPlanet;

        FocusTitleText.Text = PlanetDisplayName(planet);

        if (call is { IsActive: true })
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            FocusPrimaryActionButton.Content = "中止调用";
            FocusPrimaryActionButton.Foreground = CrimsonBrushLocal;
            FocusPrimaryActionButton.Tag = ("abort", call.CallId, planet);
            FocusPrimaryActionButton.IsEnabled = !_busy;
        }
        else if (IsDemoMode)
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            FocusPrimaryActionButton.Content = "演示触发";
            FocusPrimaryActionButton.Foreground = AccentBrushLocal;
            FocusPrimaryActionButton.Tag = ("demo-run", "", planet);
            FocusPrimaryActionButton.IsEnabled = true;
        }
        else if (planet == ModelPlanetKind.Academic && _academicSource is not null)
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            FocusPrimaryActionButton.Content = quietWaitingCount > 0 ? "立即封批" : "立即刷新";
            FocusPrimaryActionButton.Foreground = AccentBrushLocal;
            FocusPrimaryActionButton.Tag = (quietWaitingCount > 0 ? "flush" : "refresh", "", planet);
            FocusPrimaryActionButton.IsEnabled = !_busy && !paused;
        }
        else if (planet == ModelPlanetKind.Memory && _academicSource is not null)
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            var building = acad?.IsBuildingGroupBackgrounds == true;
            FocusPrimaryActionButton.Content = building ? "暂停更新" : "更新群记忆";
            FocusPrimaryActionButton.Foreground = building ? CrimsonBrushLocal : AccentBrushLocal;
            FocusPrimaryActionButton.Tag = (building ? "pause-memory" : "run-memory", "", planet);
            FocusPrimaryActionButton.IsEnabled = !_busy;
        }
        else
        {
            FocusPrimaryActionButton.Visibility = Visibility.Collapsed;
        }

        ConcurrentCallPicker.Children.Clear();
        if (activeForPlanet.Length >= 2)
        {
            ConcurrentCallPicker.Visibility = Visibility.Visible;
            for (var i = 0; i < activeForPlanet.Length; i++)
            {
                var item = activeForPlanet[i];
                var isCur = call?.CallId == item.CallId;
                var btn = new Button
                {
                    Content = $"调用 #{i + 1} · {Truncate(item.Title, 10)}",
                    Style = (Style)FindResource("MonitorQuietAction"),
                    Foreground = isCur ? AccentBrushLocal : MutedBrushLocal,
                    FontWeight = isCur ? FontWeights.SemiBold : FontWeights.Normal,
                    Margin = new Thickness(0, 0, 10, 0)
                };
                var cid = item.CallId;
                btn.Click += (_, _) => { _selectedCallId = cid; RefreshView(); };
                ConcurrentCallPicker.Children.Add(btn);
            }
        }
        else
        {
            ConcurrentCallPicker.Visibility = Visibility.Collapsed;
        }

        var stages = StagesForPlanet(planet);
        var activeStageIndex = -1;
        if (call is { IsActive: true })
        {
            var elapsedSec = Math.Max(0, (int)Math.Floor((now - call.StartedAtUtc).TotalSeconds));
            FocusSubtitleText.Text = $"{call.Title} · {call.Subtitle}";
            FocusMetaText.Text = $"进行中 · {activeForPlanet.Length} 路并发 · 已耗时 {elapsedSec}s · {call.ModelId}"
                + (string.IsNullOrWhiteSpace(call.ReasoningEffort) ? "" : $" ({call.ReasoningEffort})");
            FocusMetaText.Foreground = GoldInkBrushLocal;
            activeStageIndex = Math.Clamp(call.StageIndex, 0, stages.Length - 1);
        }
        else if (planet == ModelPlanetKind.Academic && acad?.ProcessingLiveState is { IsActive: true } acadLive)
        {
            var elapsedSec = acadLive.ActiveStartedAtUtc is { } st ? Math.Max(0, (int)Math.Floor((now - st).TotalSeconds)) : 0;
            FocusSubtitleText.Text = $"{acadLive.ActiveGroupName ?? "学业通知"} · 后台批次准备中";
            FocusMetaText.Text = $"{acadLive.ActiveStage ?? "准备本批材料与附件"} · 已耗时 {elapsedSec}s · 待处理 {pendingCount} 条";
            FocusMetaText.Foreground = GoldInkBrushLocal;
            activeStageIndex = 1;
        }
        else if (call is not null)
        {
            var durSec = call.FinishedAtUtc is { } fin ? Math.Max(0.1, (fin - call.StartedAtUtc).TotalSeconds) : 0;
            FocusSubtitleText.Text = $"最近一次：{call.Title} · {call.Subtitle}";
            FocusMetaText.Text = $"{OutcomeLabel(call.Outcome)} · {call.StartedAtUtc.ToOffset(BeijingOffset):HH:mm:ss} · 耗时 {durSec:0.0}s · {call.ModelId}";
            FocusMetaText.Foreground = call.Outcome is ModelCallOutcome.Failed or ModelCallOutcome.RateLimited ? CrimsonBrushLocal : MutedBrushLocal;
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
            FocusMetaText.Foreground = isRateLimited && planet == ModelPlanetKind.Academic ? CrimsonBrushLocal : MutedBrushLocal;
        }

        RenderStageTrail(stages, activeStageIndex);

        var materials = call?.Materials
            ?? (planet == ModelPlanetKind.Academic && academicActive ? academicMaterials
                : planet == ModelPlanetKind.Memory && memoryActive ? memoryMaterials
                : []);
        var totalBytes = materials.Sum(m => m.Bytes);
        var planetIsLive = call is { IsActive: true }
            || (planet == ModelPlanetKind.Academic && academicActive)
            || (planet == ModelPlanetKind.Memory && memoryActive);
        MaterialsHeadingText.Text = planetIsLive ? "已贴靠材料" : "最近一次送入材料";
        MaterialsSummaryText.Text = materials.Count > 0
            ? $"{materials.Count} 项 · {ModelActivityHub.FormatBytes(totalBytes)}"
            : "暂无记录";

        RenderRatioBar(materials, totalBytes);
        RenderMaterialsList(act, materials, planetIsLive);

        if (call is not null)
        {
            var streamSb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(call.ReasoningText))
            {
                streamSb.AppendLine("【思考过程】");
                streamSb.AppendLine(call.ReasoningText.Trim());
                streamSb.AppendLine();
            }
            if (!string.IsNullOrWhiteSpace(call.OutputText))
            {
                streamSb.AppendLine(call.IsActive ? "【实时输出】" : "【模型输出摘要】");
                streamSb.Append(call.OutputText.Trim());
            }
            StreamHintText.Text = call.IsActive ? call.Stage : (streamSb.Length > 0 ? "本次内存留存" : "无流式片段");
            StreamBodyText.Text = streamSb.Length > 0 ? streamSb.ToString().TrimEnd() : "本次调用暂未产生流式思考或输出片段。";

            RawOutputBodyText.Text = !string.IsNullOrWhiteSpace(call.OutputText)
                ? call.OutputText
                : call.IsActive ? "模型正在生成，完成后展示完整返回文本…" : "无原始返回内容。";

            var verifySb = new StringBuilder();
            if (call.Usage is { } u)
            {
                verifySb.AppendLine($"Token 用量：输入 {u.InputTokens:N0}（缓存命中 {u.CachedInputTokens ?? 0:N0}） · 输出 {u.OutputTokens:N0} · 合计 {u.TotalTokens:N0}");
            }
            if (!string.IsNullOrWhiteSpace(call.ErrorMessage))
                verifySb.AppendLine($"异常信息：{call.ErrorMessage}");
            if (planet == ModelPlanetKind.Academic && acad?.ProcessingLiveState?.ActiveMessages is { Count: > 0 } liveMsgs)
            {
                verifySb.AppendLine($"当前批次消息（共 {liveMsgs.Count} 条预览）：");
                foreach (var msg in liveMsgs.Take(6))
                    verifySb.AppendLine($"· {msg.SenderName ?? "群成员"}：{Truncate(msg.TextPreview, 80)}");
            }
            if (verifySb.Length == 0)
                verifySb.Append("完整上下文与原文仅保留在当前会话内存中（最多 80 次调用），退出软件后自动释放，不额外落盘明文。");
            VerifyBodyText.Text = verifySb.ToString().TrimEnd();
        }
        else
        {
            StreamHintText.Text = planetIsLive ? "准备材料中" : "空闲";
            StreamBodyText.Text = planetIsLive ? "正在读取本地归档与附件，待请求发往模型后实时呈现思考与输出流。" : "当前尚无本次会话内的实时调用记录。";
            RawOutputBodyText.Text = "—";
            VerifyBodyText.Text = "历史批次记录可在「最近记录」页签查看。";
        }
    }

    private void RenderStageTrail(string[] stages, int activeIndex)
    {
        StageTrailPanel.Children.Clear();
        for (var i = 0; i < stages.Length; i++)
        {
            var tb = new TextBlock
            {
                Text = stages[i],
                FontSize = 12,
                Foreground = i == activeIndex
                    ? InkBrushLocal
                    : i < activeIndex ? GoldInkBrushLocal : FreezeBrush(0x9E, 0x8F, 0x7B),
                FontWeight = i == activeIndex ? FontWeights.SemiBold : FontWeights.Normal
            };
            if (i == activeIndex)
            {
                StageTrailPanel.Children.Add(new Border
                {
                    BorderBrush = GoldBrushLocal,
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
                    Text = "  —  ",
                    FontSize = 11.5,
                    Foreground = FreezeBrush(0xD2, 0xC2, 0xA8)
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

    private void RenderMaterialsList(ModelActivitySnapshot act, IReadOnlyList<ModelActivityMaterial> materials, bool isActive)
    {
        MaterialsListHost.Children.Clear();
        if (materials.Count == 0)
        {
            MaterialsListHost.Children.Add(new TextBlock
            {
                Text = "发起一次模型调用（或切换顶部调试演示态）后，这里会逐项列出送入上下文的材料与占比。",
                FontSize = 12,
                Foreground = MutedBrushLocal,
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        var sharedKinds = new HashSet<ModelMaterialKind>();
        if (act.ActiveCalls.Count >= 2)
        {
            var byPlanet = act.ActiveCalls
                .GroupBy(c => c.Planet)
                .Select(g => g.SelectMany(c => c.Materials).Select(m => m.Kind).Distinct().ToArray())
                .ToArray();
            if (byPlanet.Length >= 2)
            {
                foreach (var kind in Enum.GetValues<ModelMaterialKind>())
                {
                    if (byPlanet.Count(arr => arr.Contains(kind)) >= 2) sharedKinds.Add(kind);
                }
            }
        }

        for (var i = 0; i < materials.Count; i++)
        {
            var mat = materials[i];
            var isExpanded = _expandedMaterial == mat.Kind;
            var isShared = isActive && sharedKinds.Contains(mat.Kind);

            var container = new StackPanel();
            var rowBorder = new Border
            {
                BorderBrush = FreezeBrush(0xF0, 0xE7, 0xD8),
                BorderThickness = new Thickness(0, 0, 0, i == materials.Count - 1 ? 0 : 1),
                Child = container
            };

            var rowPanel = new DockPanel { Margin = new Thickness(0, 7, 0, 7), Cursor = Cursors.Hand, Background = Brushes.Transparent };
            var rightText = new TextBlock
            {
                Text = $"{mat.SharePercent}% · {ModelActivityHub.FormatBytes(mat.Bytes)}",
                FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI"),
                FontSize = 11.5,
                Foreground = MutedBrushLocal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            };
            DockPanel.SetDock(rightText, Dock.Right);
            rowPanel.Children.Add(rightText);

            var leftStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            leftStack.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Stroke = isActive ? GoldBrushLocal : IdleDotStrokeBrushLocal,
                StrokeThickness = 1,
                Fill = isShared ? GoldBrushLocal : (isActive ? DeepBeigeBrushLocal : Brushes.Transparent),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });
            leftStack.Children.Add(new TextBlock
            {
                Text = mat.FullName,
                FontSize = 12.5,
                Foreground = isExpanded ? AccentBrushLocal : InkBrushLocal,
                FontWeight = isExpanded ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (isShared)
            {
                leftStack.Children.Add(new TextBlock
                {
                    Text = " 共享",
                    FontSize = 11,
                    Foreground = GoldInkBrushLocal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(4, 0, 0, 0)
                });
            }
            rowPanel.Children.Add(leftStack);

            var kindCaptured = mat.Kind;
            rowPanel.MouseLeftButtonUp += (_, _) =>
            {
                _expandedMaterial = _expandedMaterial == kindCaptured ? null : kindCaptured;
                _selection = new MonitorSelection(MonitorSelectionKind.Material, Material: kindCaptured);
                RefreshView();
            };
            container.Children.Add(rowPanel);

            if (isExpanded)
            {
                container.Children.Add(new Border
                {
                    BorderBrush = GoldLineBrushLocal,
                    BorderThickness = new Thickness(1, 0, 0, 0),
                    Margin = new Thickness(3, 0, 0, 9),
                    Padding = new Thickness(11, 2, 0, 2),
                    Child = new TextBox
                    {
                        Text = mat.PreviewText,
                        Style = (Style)FindResource("ReadOnlyMessage"),
                        FontSize = 12,
                        Foreground = GoldInkBrushLocal
                    }
                });
            }

            MaterialsListHost.Children.Add(rowBorder);
        }
    }

    private void AddStarPlanetRow(ModelPlanetKind kind, string name, bool isActive, string status)
    {
        var row = new DockPanel { Margin = new Thickness(0, 7, 0, 7), Cursor = Cursors.Hand, Background = Brushes.Transparent };
        var right = new TextBlock
        {
            Text = status,
            FontSize = 11.5,
            Foreground = isActive ? GoldInkBrushLocal : MutedBrushLocal,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(right);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new Ellipse
        {
            Width = 6,
            Height = 6,
            Stroke = isActive ? GoldBrushLocal : IdleDotStrokeBrushLocal,
            StrokeThickness = 1,
            Fill = isActive ? DeepBeigeBrushLocal : Brushes.Transparent,
            Margin = new Thickness(0, 0, 8, 0)
        });
        left.Children.Add(new TextBlock { Text = name, FontSize = 12.5, Foreground = InkBrushLocal });
        row.Children.Add(left);

        row.MouseLeftButtonUp += (_, _) =>
        {
            _selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: kind);
            RefreshView();
        };

        StarPlanetsList.Children.Add(new Border
        {
            BorderBrush = FreezeBrush(0xF0, 0xE7, 0xD8),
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
                ? $" · 输入 {u.InputTokens:N0}（缓存 {u.CachedInputTokens:N0}） · 输出 {u.OutputTokens:N0}"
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
                var why = !string.IsNullOrWhiteSpace(entry.DecisionReason) ? $"（{Truncate(entry.DecisionReason, 60)}）" : "";
                detail.AppendLine($"· [{entry.Outcome}] {Truncate(entry.TextPreview, 44)}{titles}{why}");
            }
            if (run.Entries.Length > 6) detail.AppendLine($"…共 {run.Entries.Length} 条消息记录");
            if (!string.IsNullOrWhiteSpace(run.RawModelOutput))
                detail.AppendLine("\n模型原始返回片段：\n" + Truncate(run.RawModelOutput, 800));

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
                detail.AppendLine("\n返回摘要：\n" + Truncate(call.OutputText, 800));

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
            ? $"持久流水 {visibleLedger.Count} 批 · 会话实时调用 {act.RecentCalls.Count} 次 · 累计未命中输入 {totalUncached:N0} / 缓存 {totalCached:N0} / 输出 {totalOutput:N0} token"
            : $"持久流水 {visibleLedger.Count} 批 · 会话实时调用 {act.RecentCalls.Count} 次（连续限流重试自动合并，不挤出有效记录）";

        ClearLedgerButton.IsEnabled = !_busy && !IsDemoMode && (rawLedger.Count > 0 || act.RecentCalls.Count > 0);
        HistoryListHost.Children.Clear();

        if (filtered.Length == 0)
        {
            HistoryListHost.Children.Add(new TextBlock
            {
                Text = "当前筛选下暂无记录。",
                FontSize = 12,
                Foreground = MutedBrushLocal,
                Margin = new Thickness(0, 12, 0, 0)
            });
            return;
        }

        foreach (var row in filtered)
        {
            var isOpen = _expandedHistoryKeys.Contains(row.Key);
            var stack = new StackPanel { Margin = new Thickness(0, 9, 0, 9) };

            var header = new DockPanel { Cursor = Cursors.Hand, Background = Brushes.Transparent };
            var stateText = new TextBlock
            {
                Text = row.StateLabel,
                FontSize = 11.5,
                Foreground = row.IsFailed ? CrimsonBrushLocal : GoldInkBrushLocal,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(stateText, Dock.Right);
            header.Children.Add(stateText);
            header.Children.Add(new TextBlock
            {
                Text = row.Title,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = InkBrushLocal,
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
                FontSize = 11.5,
                Foreground = MutedBrushLocal,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            });

            if (isOpen)
            {
                var detailStack = new StackPanel();
                detailStack.Children.Add(new TextBox
                {
                    Text = row.DetailText,
                    Style = (Style)FindResource("ReadOnlyMessage"),
                    FontSize = 12,
                    Foreground = GoldInkBrushLocal
                });
                if (row.RetryLedgerRunId is { } runId && _academicSource is not null)
                {
                    var rerunBtn = new Button
                    {
                        Content = "重新整理此批",
                        Style = (Style)FindResource("MonitorQuietAction"),
                        Foreground = AccentBrushLocal,
                        FontWeight = FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(-2, 6, 0, 0)
                    };
                    rerunBtn.Click += (_, _) => _ = RunActionAsync("已重新入队该批学业通知。", () => _academicSource.RetryLedgerRunAsync(runId));
                    detailStack.Children.Add(rerunBtn);
                }
                stack.Children.Add(new Border
                {
                    BorderBrush = GoldLineBrushLocal,
                    BorderThickness = new Thickness(1, 0, 0, 0),
                    Margin = new Thickness(2, 8, 0, 2),
                    Padding = new Thickness(11, 2, 0, 2),
                    Child = detailStack
                });
            }

            HistoryListHost.Children.Add(new Border
            {
                BorderBrush = GoldLineSoftBrushLocal,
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
            ? "切回「实时数据」后可操作真实后台开关"
            : !hasWorkflow
                ? "尚未开启学业整理授权范围"
                : paused
                    ? "已暂停自动整理（已保存事项与原消息不受影响）"
                    : "已开启，收到通知后按静默窗自动打包整理";

        var buildingMemory = acad?.IsBuildingGroupBackgrounds == true;
        GroupMemoryRunningToggle.IsEnabled = !_busy && !IsDemoMode && _academicSource is not null;
        GroupMemoryRunningToggle.IsChecked = buildingMemory;
        GroupMemoryToggleDesc.Text = !string.IsNullOrWhiteSpace(acad?.GroupBackgroundStatus)
            ? acad.GroupBackgroundStatus!
            : "开启立即增量提炼群背景，关闭则暂停当前群记忆读取";

        QqAutoReceiveToggle.IsEnabled = !_busy && !IsDemoMode && _workspaceViewModel is { CanManageWorkspace: true };
        QqAutoReceiveToggle.IsChecked = _workspaceViewModel?.AutoReceiveEnabled == true;
        QqReceiveToggleDesc.Text = _workspaceViewModel is not null
            ? (_workspaceViewModel.AutoReceiveEnabled ? "已开启自动收件与后台增量补拉（不消耗模型额度）" : "已暂停自动收件，仅读取本地已保存归档")
            : "当前不可管理收件开关";

        QueueCountText.Text = $"待处理 {pendingCount} 条" + (quietWaitingCount > 0 ? $" · 静默 {quietWaitingCount} 条" : "");
        var queueDesc = new StringBuilder();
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
            queueDesc.Append("可随时冲刷静默等待窗口、执行全面刷新、立即探活重试或清空待处理队列。");
        QueueDetailText.Text = queueDesc.ToString().TrimEnd();

        FlushQuietButton.IsEnabled = !_busy && hasWorkflow && !paused;
        FullRefreshButton.IsEnabled = !_busy && hasWorkflow && !paused;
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
                    Style = (Style)FindResource("MonitorQuietAction"),
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(8, 0, 0, 0)
                };
                var fid = f.Id;
                closeBtn.Click += (_, _) => _ = RunActionAsync("已清掉该条存疑碎片。", () => _academicSource.CloseFragmentAsync(fid));
                DockPanel.SetDock(closeBtn, Dock.Right);
                row.Children.Add(closeBtn);

                var info = new StackPanel();
                info.Children.Add(new TextBlock
                {
                    Text = $"{f.Source.GroupName} · 缺：{f.Missing}",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = InkBrushLocal,
                    TextWrapping = TextWrapping.Wrap
                });
                info.Children.Add(new TextBlock
                {
                    Text = Truncate(f.Quote, 90),
                    FontSize = 11.5,
                    Foreground = MutedBrushLocal,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0)
                });
                row.Children.Add(info);

                OpenFragmentsListHost.Children.Add(new Border
                {
                    BorderBrush = GoldLineSoftBrushLocal,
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
            _demoAutoCycleStep = 1; // Start directly at single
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

    private void FocusPrimaryAction_OnClick(object sender, RoutedEventArgs e)
    {
        if (FocusPrimaryActionButton.Tag is not ValueTuple<string, string, ModelPlanetKind> tag) return;
        switch (tag.Item1)
        {
            case "abort":
                if (IsDemoMode)
                {
                    _demoActivePlanets.Remove(tag.Item3);
                    ShowNotice($"演示：已中止「{PlanetDisplayName(tag.Item3)}」。");
                    RefreshView();
                }
                else if (_hub?.AbortCall(tag.Item2) == true)
                {
                    ShowNotice("已请求中止当前模型调用。");
                }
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

    private void GroupMemoryToggle_OnClick(object sender, RoutedEventArgs e)
    {
        if (_academicSource is null || IsDemoMode) return;
        var wantRun = GroupMemoryRunningToggle.IsChecked == true;
        _ = RunActionAsync(wantRun ? "已开始群聊记忆增量更新。" : "已暂停群聊记忆更新。",
            () => wantRun ? _academicSource.BuildGroupBackgroundsAsync() : _academicSource.PauseGroupBackgroundsAsync());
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
        ActionNoticeText.Foreground = isError ? CrimsonBrushLocal : GoldInkBrushLocal;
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
}
