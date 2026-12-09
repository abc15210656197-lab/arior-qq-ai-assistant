using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using static QqAiAssistant.App.Presentation.ModelMonitorView;

namespace QqAiAssistant.App.Presentation;

internal partial class ModelMonitorDetails : UserControl
{
    private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);
    private static readonly Brush[] RatioPalette =
        [FreezeBrush(192, 141, 66), FreezeBrush(162, 113, 54), FreezeBrush(127, 93, 54),
         FreezeBrush(96, 107, 92), FreezeBrush(112, 103, 86)];
    private static readonly SolidColorBrush RailInkBrush = FreezeBrush(48, 39, 30);
    private static readonly SolidColorBrush RailGoldBrush = FreezeBrush(122, 85, 31);
    private static readonly SolidColorBrush RailGoldStrongBrush = FreezeBrush(128, 88, 35);
    private static readonly SolidColorBrush RailMutedBrush = FreezeBrush(105, 88, 68);
    private static readonly SolidColorBrush RailDimBrush = FreezeBrush(121, 105, 79);
    private static readonly SolidColorBrush RailLineBrush = FreezeBrush(228, 215, 194);
    private static readonly SolidColorBrush RailGoldLineBrush = FreezeBrush(216, 191, 149);
    private static readonly SolidColorBrush RailGoldCardBgBrush = FreezeBrush(247, 239, 225);
    private static readonly SolidColorBrush RailSiblingCardBgBrush = FreezeBrush(252, 248, 239);
    private static readonly SolidColorBrush RailSiblingBorderBrush = FreezeBrush(225, 211, 188);
    private static readonly SolidColorBrush RailChipBgBrush = FreezeBrush(246, 237, 219);
    private static readonly SolidColorBrush RailDangerBrush = FreezeBrush(147, 58, 50);
    private static readonly SolidColorBrush RailIdleDotStrokeBrush = FreezeBrush(165, 149, 124);
    private static readonly SolidColorBrush RailActiveDotFillBrush = FreezeBrush(221, 187, 131);

    private readonly ModelPlanetKind _lastPlanetBeforeMaterial;
    private string? _selectedCallId;
    private string? _historyCallId;
    private ModelMaterialKind? _expandedMaterial;
    private readonly HashSet<ModelMaterialKind> _expandedRawMaterials = [];
    private readonly Dictionary<ModelMaterialKind, MaterialDisclosure> _materialDisclosures = [];
    private readonly Dictionary<ModelPlanetKind, (TextBlock Status, Ellipse Dot)> _starPlanetRows = [];
    private readonly Dictionary<string, SplitCallCard> _splitCallCards = new(StringComparer.Ordinal);
    private IReadOnlyList<ModelActivityMaterial>? _renderedMaterials;
    private HashSet<ModelMaterialKind> _renderedSharedKinds = [];
    private (bool Active, bool Preparing) _renderedMaterialState;
    private IReadOnlyList<ModelActivityQqMessageGroup> _renderedQqMessageGroups = [];
    private IReadOnlyList<ModelActivityQqMessageGroup>[] _renderedQqGroupSources = [];
    private IReadOnlyList<ModelActivityQqMessageGroup> _mergedQqMessageGroups = [];
    private IReadOnlyList<ModelMonitorGroupBackgroundTarget>[] _backgroundTargetSets = [];
    private IReadOnlyList<ModelMonitorGroupBackgroundTarget> _mergedBackgroundTargets = [];
    private IReadOnlyList<ModelMonitorGroupBackgroundTarget> _renderedBackgroundTargets = [];
    private const int DefaultVisibleDedupItems = 30;
    private const int InlineVisibleDedupItems = 8;
    private IReadOnlyList<ModelMonitorDedupItemTarget>[] _dedupItemSets = [];
    private IReadOnlyList<ModelMonitorDedupItemTarget> _mergedDedupItems = [];
    private IReadOnlyList<ModelMonitorDedupItemTarget> _renderedDedupItems = [];
    private bool _showAllDedupItems;
    private bool _renderedDedupExpandedAll;
    private Action? _materialJumpAction;
    private string? _renderedJumpActionKey;
    private string[] _renderedMaterialChoiceIds = [];
    private string? _renderedMaterialChoiceSelection;
    private string[] _renderedStages = [];
    private int _renderedStageIndex = -1;
    private readonly ModelMonitorView _owner;
    private readonly MonitorSelection _selection;
    internal MonitorSelection Selection => _selection;
    internal event Action? CloseRequested;
    private sealed record MaterialDisclosure(TextBlock Label, TextBlock Usage, Border Details, Button? RawToggle, Border? RawContent,
        StackPanel? SourceGroups, TextBlock? QqEmpty, StackPanel? BackgroundGroups, StackPanel? DedupItems);
    private sealed record SplitCallCard(Border Frame, TextBlock Title, TextBlock Status, Button Abort,
        IReadOnlyList<TextBlock> Stages, IReadOnlyDictionary<ModelMaterialKind, (Border Frame, TextBlock Label)> Materials);

    internal ModelMonitorDetails(ModelMonitorView owner, MonitorSelection selection, ModelPlanetKind lastPlanet)
    {
        _owner = owner;
        _selection = selection;
        _selectedCallId = selection.CallId;
        _lastPlanetBeforeMaterial = selection.Planet ?? lastPlanet;
        InitializeComponent();
        MaterialJumpActionButton.Click += MaterialJumpAction_OnClick;
        CancelGroupClickOnDrag(MaterialJumpActionButton);
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void MaterialJumpAction_OnClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _materialJumpAction?.Invoke();
    }

    private void MaterialBackToPlanet_OnClick(object sender, RoutedEventArgs e) =>
        _owner.OpenDetail(new MonitorSelection(MonitorSelectionKind.Planet,
            Planet: MaterialBackToPlanetButton.Tag is ModelPlanetKind planet ? planet : _lastPlanetBeforeMaterial));

    private void FocusPrimaryAction_OnClick(object sender, RoutedEventArgs e)
    {
        if (FocusPrimaryActionButton.Tag is ValueTuple<string, string, ModelPlanetKind> action)
            _owner.ExecuteFocusAction(action);
    }

    private void CallHistory_OnClick(object sender, RoutedEventArgs e)
    {
        _historyCallId = _historyCallId is null ? CallHistoryButton.Tag as string : null;
        _owner.RefreshInspectors();
    }

    private ModelActivityCallSnapshot? ResolveCallHistory(ModelActivitySnapshot activity, bool live,
        Func<ModelActivityCallSnapshot, bool> matches)
    {
        if (live)
        {
            _historyCallId = null;
            CallHistoryButton.Visibility = Visibility.Collapsed;
            CallHistoryButton.Tag = null;
            return null;
        }

        var previous = activity.RecentCalls.FirstOrDefault(call => matches(call) &&
            (_selection.CallId is null || call.CallId == _selection.CallId) &&
            (_historyCallId is null || call.CallId == _historyCallId));
        if (previous is null) _historyCallId = null;
        CallHistoryButton.Tag = previous?.CallId;
        CallHistoryButton.Content = _historyCallId is null
            ? (_selection.CallId is null ? "查看上次调用" : "查看已结束调用")
            : "返回实时";
        CallHistoryButton.Visibility = previous is null ? Visibility.Collapsed : Visibility.Visible;
        return _historyCallId is null ? null : previous;
    }

    private void ControlRetry_OnClick(object sender, RoutedEventArgs e) => _owner.ControlRetry_OnClick(sender, e);
    private void ControlClearQueue_OnClick(object sender, RoutedEventArgs e) => _owner.ControlClearQueue_OnClick(sender, e);

    internal void Render(
        ModelActivitySnapshot act,
        AcademicDrawerSnapshot? acad,
        DateTimeOffset now,
        string activeModel,
        bool isRateLimited,
        bool isAccountQuota,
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
            FocusSubtitleText.Text = _owner.IsDemoMode ? "调试演示模型状态" : "当前活动模型通道";
            var limitPrefix = isAccountQuota ? "上游回报额度受限" : "上游回报频率受限";
            var queueSuffix = pendingCount > 0 ? $"（学业排队 {pendingCount} 条）" : "";
            FocusMetaText.Text = isRateLimited
                ? (retryUtc is { } rt
                    ? $"{limitPrefix}，上游提示 {FormatBeijingStamp(rt, now)} 后可再试{queueSuffix}。"
                    : $"{limitPrefix}，上游未返回重试时间{queueSuffix}。")
                : act.ActiveCallCount > 0
                    ? $"当前并发调用 {act.ActiveCallCount} 路 · 队列待处理 {pendingCount} 条。"
                    : chatActive ? $"主对话 · {chatSub}"
                    : quietWaitingCount <= 0 ? $"模型空闲待机 · 队列待处理 {pendingCount} 条。"
                    : quietWaitingCount >= pendingCount ? $"模型空闲待机 · 队列待处理 {Math.Max(pendingCount, quietWaitingCount)} 条（均在缓冲中）。"
                    : $"模型空闲待机 · 队列待处理 {pendingCount} 条（含缓冲 {quietWaitingCount} 条）。";
            FocusMetaText.Foreground = isRateLimited ? RailDangerBrush : RailGoldBrush;

            SplitCallsHost.Visibility = Visibility.Collapsed;
            StageTrailPanel.Visibility = Visibility.Collapsed;
            MaterialFocusPanel.Visibility = Visibility.Collapsed;
            MaterialsSection.Visibility = Visibility.Collapsed;
            DetailsSection.Visibility = Visibility.Collapsed;
            StarOverviewPanel.Visibility = Visibility.Visible;
            StarAlertActions.Visibility = isRateLimited || pendingCount > 0 ? Visibility.Visible : Visibility.Collapsed;

            RenderStarPlanetRow(ModelPlanetKind.Academic, academicActive, academicSub);
            RenderStarPlanetRow(ModelPlanetKind.Memory, memoryActive, memorySub);
            RenderStarPlanetRow(ModelPlanetKind.Chat, chatActive, chatSub);

            var reception = _owner.InspectorWorkspace is not null
                ? (_owner.InspectorWorkspace.AutoReceiveEnabled
                    ? $"QQ 自动收件已开启 · {_owner.InspectorWorkspace.ReceptionHealthText}"
                    : "QQ 自动收件已暂停（仅查看本地已保存归档）")
                : "仅本地监控模式";
            StarReceptionStatusText.Text = reception;
            return;
        }

        if (_selection.Kind == MonitorSelectionKind.Material && _selection.Material is { } focusedMatKind)
        {
            StreamExpander.Visibility = Visibility.Collapsed;
            var liveStatus = chatActive ? $"主对话 · {chatSub}" :
                academicActive ? $"学业整理 · {academicSub}" : memoryActive ? $"群聊记忆 · {memorySub}" : null;
            RenderMaterialFocusPanel(act, now, focusedMatKind, academicActive, memoryActive, liveStatus,
                academicMaterials, memoryMaterials);
            return;
        }

        StarOverviewPanel.Visibility = Visibility.Collapsed;
        MaterialFocusPanel.Visibility = Visibility.Collapsed;
        MaterialsSection.Visibility = Visibility.Visible;
        DetailsSection.Visibility = Visibility.Visible;

        var planet = ResolveFocusedPlanet(act);
        var followsLocalChat = _selection.IsLocalChat && _owner.HasLocalChatPreparation;
        var activeForPlanet = followsLocalChat ? [] : act.ActiveCalls.Where(c => c.Planet == planet).ToArray();
        var planetLive = activeForPlanet.Length > 0 || (planet == ModelPlanetKind.Academic && academicActive
            || planet == ModelPlanetKind.Memory && memoryActive || planet == ModelPlanetKind.Chat && chatActive);
        var isPreparing = planetLive && activeForPlanet.Length == 0 && _selection.CallId is null;
        var history = ResolveCallHistory(act, planetLive, c => c.Planet == planet);
        var selectedCall = _selectedCallId is { } callId
            ? activeForPlanet.FirstOrDefault(c => c.CallId == callId)
            : null;
        var call = history ?? selectedCall ?? (_selection.CallId is null ? activeForPlanet.FirstOrDefault() : null);
        // Show the N-way overview only for the aggregate planet selection; clicking a specific split planet focuses that single call.
        var isSplit = _selection.CallId is null && activeForPlanet.Length >= 2;
        var selectedSplitIndex = call is not null ? Math.Max(0, Array.IndexOf(activeForPlanet, call)) : 0;

        FocusTitleText.Text = isSplit
            ? $"{PlanetDisplayName(planet)} · {activeForPlanet.Length} 路并行"
            : activeForPlanet.Length >= 2 && call is { IsActive: true }
                ? $"{PlanetDisplayName(planet)} {selectedSplitIndex + 1}"
                : PlanetDisplayName(planet);

        if (isSplit)
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            FocusPrimaryActionButton.Content = "全部中止";
            FocusPrimaryActionButton.Foreground = RailDangerBrush;
            FocusPrimaryActionButton.Tag = ("abort-all", "", planet);
            FocusPrimaryActionButton.IsEnabled = !_owner.InspectorBusy;
        }
        else if (call is { IsActive: true })
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            FocusPrimaryActionButton.Content = "中止调用";
            FocusPrimaryActionButton.Foreground = RailDangerBrush;
            FocusPrimaryActionButton.Tag = ("abort", call.CallId, planet);
            FocusPrimaryActionButton.IsEnabled = !_owner.InspectorBusy;
        }
        else if (history is not null || _selection.CallId is not null)
        {
            FocusPrimaryActionButton.Visibility = Visibility.Collapsed;
            FocusPrimaryActionButton.Tag = null;
        }
        else if (_owner.IsDemoMode)
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            FocusPrimaryActionButton.Content = "演示触发";
            FocusPrimaryActionButton.Foreground = RailGoldBrush;
            FocusPrimaryActionButton.Tag = ("demo-run", "", planet);
            FocusPrimaryActionButton.IsEnabled = true;
        }
        else if (planet == ModelPlanetKind.Academic && _owner.HasAcademicSource)
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            FocusPrimaryActionButton.Content = quietWaitingCount > 0 ? "立即封批" : "立即刷新";
            FocusPrimaryActionButton.Foreground = RailGoldBrush;
            FocusPrimaryActionButton.Tag = (quietWaitingCount > 0 ? "flush" : "refresh", "", planet);
            FocusPrimaryActionButton.IsEnabled = !_owner.InspectorBusy && !paused;
        }
        else if (planet == ModelPlanetKind.Memory && _owner.HasAcademicSource)
        {
            FocusPrimaryActionButton.Visibility = Visibility.Visible;
            var building = acad?.IsBuildingGroupBackgrounds == true;
            FocusPrimaryActionButton.Content = building ? "暂停更新" : "立即更新";
            FocusPrimaryActionButton.Foreground = building ? RailDangerBrush : RailGoldBrush;
            FocusPrimaryActionButton.Tag = (building ? "pause-memory" : "run-memory", "", planet);
            FocusPrimaryActionButton.IsEnabled = !_owner.InspectorBusy;
        }
        else
        {
            FocusPrimaryActionButton.Visibility = Visibility.Collapsed;
            FocusPrimaryActionButton.Tag = null;
        }

        var stages = StagesForPlanet(planet);
        if (isSplit)
        {
            SplitCallsHost.Visibility = Visibility.Visible;
            StageTrailPanel.Visibility = Visibility.Collapsed;
            FocusSubtitleText.Text = "";
            FocusMetaText.Text = "";
            FocusMetaText.Foreground = RailMutedBrush;

            RenderSplitCallCards(activeForPlanet, call?.CallId, stages, now);
        }
        else
        {
            SplitCallsHost.Visibility = Visibility.Collapsed;
            StageTrailPanel.Visibility = call is not null || isPreparing ? Visibility.Visible : Visibility.Collapsed;

            var activeStageIndex = -1;
            if (call is { IsActive: true })
            {
                var elapsedSec = Math.Max(0, (int)Math.Floor((now - call.StartedAtUtc).TotalSeconds));
                FocusSubtitleText.Text = $"{call.Title} · {call.Subtitle}";
                FocusMetaText.Text = $"进行中 · 已耗时 {elapsedSec}s · {call.ModelId}"
                    + (string.IsNullOrWhiteSpace(call.ReasoningEffort) ? "" : $" ({call.ReasoningEffort})")
                    + FormatTriggerReason(call.TriggerReason);
                FocusMetaText.Foreground = RailGoldBrush;
                activeStageIndex = Math.Clamp(call.StageIndex, 0, stages.Length - 1);
            }
            else if (history is not null)
            {
                var durSec = history.FinishedAtUtc is { } fin ? Math.Max(0.1, (fin - history.StartedAtUtc).TotalSeconds) : 0;
                FocusSubtitleText.Text = $"已结束 · {history.Title} · {history.Subtitle}";
                FocusMetaText.Text = $"{OutcomeLabel(history.Outcome)} · {FormatBeijingStamp(history.StartedAtUtc, now, includeSeconds: true)} · 耗时 {durSec:0.0}s · {history.ModelId}"
                    + FormatTriggerReason(history.TriggerReason);
                FocusMetaText.Foreground = history.Outcome is ModelCallOutcome.Failed or ModelCallOutcome.RateLimited ? RailDangerBrush : RailMutedBrush;
                activeStageIndex = history.Outcome == ModelCallOutcome.Succeeded ? stages.Length : -1;
            }
            else if (_selection.CallId is not null)
            {
                FocusSubtitleText.Text = "所选调用已结束";
                var planetStatus = planet switch
                {
                    ModelPlanetKind.Academic => academicSub,
                    ModelPlanetKind.Memory => memorySub,
                    _ => chatSub
                };
                FocusMetaText.Text = planetLive ? $"当前{PlanetDisplayName(planet)} · {planetStatus}" : "";
                FocusMetaText.Foreground = RailMutedBrush;
            }
            else if (planet == ModelPlanetKind.Academic && acad?.ProcessingLiveState is { IsActive: true } acadLive)
            {
                var elapsedSec = acadLive.ActiveStartedAtUtc is { } st ? Math.Max(0, (int)Math.Floor((now - st).TotalSeconds)) : 0;
                FocusSubtitleText.Text = $"{acadLive.ActiveGroupName ?? "学业通知"} · 后台批次准备中";
                FocusMetaText.Text = $"{acadLive.ActiveStage ?? "准备本批材料与附件"} · 已耗时 {elapsedSec}s · 待处理 {pendingCount} 条"
                    + FormatTriggerReason(acadLive.ActiveTriggerReason);
                FocusMetaText.Foreground = RailGoldBrush;
                activeStageIndex = 1;
            }
            else if (planet == ModelPlanetKind.Memory && isPreparing)
            {
                FocusSubtitleText.Text = "正在更新群聊记忆";
                FocusMetaText.Text = (acad?.GroupBackgroundStatus ?? "正在准备本轮材料")
                    + FormatTriggerReason(acad?.GroupBackgroundActivity?.TriggerReason);
                FocusMetaText.Foreground = RailGoldBrush;
                activeStageIndex = 1;
            }
            else if (planet == ModelPlanetKind.Chat && isPreparing && call is null)
            {
                FocusSubtitleText.Text = chatSub;
                FocusMetaText.Text = _owner.InspectorWorkspace is { HasActiveQuestion: true } workspace
                    ? workspace.AiElapsedText + FormatTriggerReason(workspace.ActiveChatTriggerReason) : string.Empty;
                FocusMetaText.Foreground = RailGoldBrush;
                StageTrailPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                FocusSubtitleText.Text = planet switch
                {
                    ModelPlanetKind.Academic => paused ? "后台学业整理已暂停" : isRateLimited ? "等待额度或频率退避恢复" : "当前空闲，等待规则组内的新消息",
                    ModelPlanetKind.Memory => acad?.GroupBackgroundStatus ?? "当前空闲，可随时发起群聊记忆增量更新",
                    _ => "主对话空闲，提问或全量深读时会点亮此星"
                };
                FocusMetaText.Text = "";
                FocusMetaText.Foreground = isRateLimited && planet == ModelPlanetKind.Academic ? RailDangerBrush : RailMutedBrush;
            }

            RenderStageTrail(stages, activeStageIndex);
        }

        var materials = call?.Materials
            ?? (planet == ModelPlanetKind.Academic && isPreparing ? academicMaterials
                : planet == ModelPlanetKind.Memory && isPreparing ? memoryMaterials
                : []);
        var totalBytes = call?.TotalInputBytes ?? materials.Sum(m => m.Bytes);
        var planetIsLive = call is { IsActive: true } || isPreparing;
        MaterialsHeadingText.Text = isSplit
            ? $"第 {selectedSplitIndex + 1} 路材料（{Truncate(call?.Title, 8)}）"
            : history is not null ? "已结束调用的材料" : "当前输入材料";
        MaterialsSummaryText.Text = materials.Count > 0
            ? isPreparing ? $"{materials.Count} 项" : $"{materials.Count} 项 · {ModelActivityHub.FormatBytes(totalBytes)}"
            : "暂无材料";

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
                var cachedText = u.CachedInputTokens is { } cached ? $"缓存命中 {cached:N0}" : "缓存命中 未上报";
                verifySb.AppendLine($"Token 用量：输入 {u.InputTokens:N0}（{cachedText}）· 输出 {u.OutputTokens:N0} · 合计 {u.TotalTokens:N0}");
            }
            if (!string.IsNullOrWhiteSpace(call.ErrorMessage))
                verifySb.AppendLine($"异常信息：{call.ErrorMessage}");
            if (call.MessagePreviews.Count > 0)
            {
                verifySb.AppendLine($"本轮消息预览（前 {call.MessagePreviews.Count} 条）：");
                foreach (var line in call.MessagePreviews)
                    verifySb.AppendLine(line);
            }
            else if (call.IsActive && planet == ModelPlanetKind.Academic && acad?.ProcessingLiveState?.ActiveMessages is { Count: > 0 } liveMsgs)
            {
                verifySb.AppendLine($"当前批次消息（共 {liveMsgs.Count} 条预览）：");
                foreach (var msg in liveMsgs.Take(6))
                    verifySb.AppendLine($"· {msg.SenderName ?? "群成员"}：{Truncate(msg.TextPreview, 72)}");
            }
            if (verifySb.Length == 0)
                verifySb.Append("调用摘要与截断预览仅保留在当前会话内存中（最多 80 次调用），退出软件后自动释放。");
            VerifyBodyText.Text = verifySb.ToString().TrimEnd();
        }
        else
        {
            StreamExpander.Visibility = Visibility.Collapsed;
            RawOutputBodyText.Text = "—";
            VerifyBodyText.Text = "当前没有调用详情。";
        }
    }

    private void RenderMaterialFocusPanel(
        ModelActivitySnapshot act,
        DateTimeOffset now,
        ModelMaterialKind matKind,
        bool academicActive,
        bool memoryActive,
        string? liveStatus,
        IReadOnlyList<ModelActivityMaterial> academicMaterials,
        IReadOnlyList<ModelActivityMaterial> memoryMaterials)
    {
        StarOverviewPanel.Visibility = Visibility.Collapsed;
        SplitCallsHost.Visibility = Visibility.Collapsed;
        StageTrailPanel.Visibility = Visibility.Collapsed;
        MaterialsSection.Visibility = Visibility.Collapsed;
        DetailsSection.Visibility = Visibility.Collapsed;
        MaterialFocusPanel.Visibility = Visibility.Visible;

        var activeMatches = act.ActiveCalls
            .Select(c => (Call: c, Material: c.Materials.FirstOrDefault(m => m.Kind == matKind)))
            .Where(x => x.Material is not null)
            .Select(x => (x.Call, Material: x.Material!))
            .ToArray();
        var history = ResolveCallHistory(act, liveStatus is not null || act.ActiveCallCount > 0,
            call => call.Materials.Any(material => material.Kind == matKind));
        var hasFixedCall = _selection.CallId is not null;
        var fixedCallEnded = hasFixedCall && act.ActiveCalls.All(call => call.CallId != _selection.CallId);
        var emptyStatus = fixedCallEnded ? "所选调用已结束" : liveStatus;

        FocusTitleText.Text = MaterialFullName(matKind);
        FocusPrimaryActionButton.Visibility = Visibility.Collapsed;
        FocusPrimaryActionButton.Tag = null;
        MaterialQqGroupsHost.Visibility = Visibility.Collapsed;
        MaterialGroupBackgroundHost.Visibility = Visibility.Collapsed;
        MaterialDedupItemsHost.Visibility = Visibility.Collapsed;
        MaterialJumpActionButton.Visibility = Visibility.Collapsed;
        MaterialQqEmptyText.Visibility = Visibility.Collapsed;
        FocusSubtitleText.Visibility = Visibility.Visible;
        FocusMetaText.Visibility = Visibility.Visible;
        MaterialPlainCard.Visibility = Visibility.Visible;
        MaterialBackToPlanetButton.Visibility = Visibility.Visible;

        if (matKind == ModelMaterialKind.QqMessages && !hasFixedCall)
        {
            var academicPreparing = academicActive && !act.ActiveCalls.Any(call => call.Planet == ModelPlanetKind.Academic);
            var memoryPreparing = memoryActive && !act.ActiveCalls.Any(call => call.Planet == ModelPlanetKind.Memory);
            var sources = activeMatches.Select(match => match.Material.QqMessageGroups)
                .Concat(academicPreparing ? QqGroupLists(academicMaterials) : [])
                .Concat(memoryPreparing ? QqGroupLists(memoryMaterials) : [])
                .Where(groups => groups.Count != 0)
                .ToArray();
            if (history is not null)
                sources = [history.Materials.First(material => material.Kind == matKind).QqMessageGroups];
            if (sources.Length != _renderedQqGroupSources.Length ||
                !sources.Zip(_renderedQqGroupSources).All(pair => HaveSameQqGroups(pair.First, pair.Second)))
            {
                _renderedQqGroupSources = sources;
                _mergedQqMessageGroups = sources.Length == 1
                    ? sources[0]
                    : ModelActivityHub.MergeQqMessageGroups(sources.SelectMany(groups => groups));
            }
            RenderQqMessageFocus(_mergedQqMessageGroups, academicPreparing || memoryPreparing,
                history is not null ? FormatHistorySubtitle(history, now) :
                sources.Length > 0 ? "当前各任务的 QQ 来源" : emptyStatus);
            return;
        }

        var selected = activeMatches.FirstOrDefault(match => match.Call.CallId == _selectedCallId);
        if (!hasFixedCall && selected.Call is null)
        {
            _selectedCallId = null;
            selected = activeMatches.FirstOrDefault();
        }
        var selectedCall = history ?? selected.Call;
        var selectedMat = history?.Materials.First(material => material.Kind == matKind) ?? selected.Material;
        var backPlanet = selectedCall?.Planet ?? _lastPlanetBeforeMaterial;
        if (selectedMat is null && !hasFixedCall)
        {
            if (academicActive && academicMaterials.FirstOrDefault(m => m.Kind == matKind) is { } prepAcad)
            {
                selectedMat = prepAcad;
                backPlanet = ModelPlanetKind.Academic;
            }
            else if (memoryActive && memoryMaterials.FirstOrDefault(m => m.Kind == matKind) is { } prepMem)
            {
                selectedMat = prepMem;
                backPlanet = ModelPlanetKind.Memory;
            }
        }

        if (selectedMat is not null) FocusTitleText.Text = selectedMat.FullName;
        if (matKind == ModelMaterialKind.QqMessages)
        {
            RenderQqMessageFocus(selectedMat?.QqMessageGroups ?? [], false,
                history is not null ? FormatHistorySubtitle(history, now) : selectedMat is null ? emptyStatus : null);
            return;
        }

        RenderMaterialAttributionPicker(hasFixedCall ? [] : activeMatches, selectedCall?.CallId, now);
        SetMaterialBackTarget(backPlanet);

        if (selectedCall is { IsActive: true } && selectedMat is not null)
        {
            FocusSubtitleText.Text = $"{PlanetDisplayName(selectedCall.Planet)} · {selectedCall.Title}";
            FocusMetaText.Text = $"占本轮输入材料 {FormatShareText(selectedMat)} · {ModelActivityHub.FormatBytes(selectedMat.Bytes)}";
            FocusMetaText.Foreground = RailGoldBrush;
        }
        else if (selectedMat is not null && selectedCall is null)
        {
            FocusSubtitleText.Text = selectedMat.IsRetainedForWorkflow
                ? act.ActiveCalls.Any(call => call.Planet == backPlanet)
                    ? $"本批{PlanetDisplayName(backPlanet)}材料 · 当前调用未直接发送"
                    : $"本批{PlanetDisplayName(backPlanet)}材料"
                : $"正随「{PlanetDisplayName(backPlanet)}」准备发往模型";
            FocusMetaText.Text = "";
            FocusMetaText.Foreground = RailGoldBrush;
        }
        else if (selectedCall is not null && selectedMat is not null)
        {
            FocusSubtitleText.Text = $"已结束 · {PlanetDisplayName(selectedCall.Planet)} · {selectedCall.Title}";
            FocusMetaText.Text = $"{FormatBeijingStamp(selectedCall.StartedAtUtc, now, includeSeconds: true)} · 占该轮输入材料 {FormatShareText(selectedMat)}（{ModelActivityHub.FormatBytes(selectedMat.Bytes)}）";
            FocusMetaText.Foreground = RailMutedBrush;
        }
        else
        {
            FocusSubtitleText.Text = emptyStatus ?? "";
            FocusMetaText.Text = "";
            FocusMetaText.Foreground = RailMutedBrush;
            MaterialBackToPlanetButton.Visibility = Visibility.Collapsed;
        }

        MaterialPlainSummaryText.Text = selectedMat?.EffectivePlainSummary ?? "当前没有这类输入材料。";
        MaterialRawExpander.Visibility = selectedMat is not null && selectedMat.PreviewText != selectedMat.EffectivePlainSummary
            ? Visibility.Visible
            : Visibility.Collapsed;
        MaterialRawBodyText.Text = selectedMat?.PreviewText ?? "";

        if (matKind == ModelMaterialKind.GroupBackground)
        {
            var targets = _selection.CallId is null && activeMatches.Length > 0
                ? MergeActiveBackgroundTargets(activeMatches.Select(match => match.Material.GroupBackgroundTargets).ToArray())
                : selectedMat?.GroupBackgroundTargets ?? [];
            if (!targets.SequenceEqual(_renderedBackgroundTargets))
            {
                UpdateGroupBackgroundRows(MaterialGroupBackgroundHost, targets);
                _renderedBackgroundTargets = targets;
            }
            MaterialGroupBackgroundHost.Visibility = targets.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_selection.CallId is null && activeMatches.Length > 1 && targets.Count > 1)
            {
                // The global material view lists every participating group, while per-call previews stay scoped.
                FocusSubtitleText.Visibility = Visibility.Collapsed;
                FocusMetaText.Visibility = Visibility.Collapsed;
                MaterialAttributionPicker.Visibility = Visibility.Collapsed;
                MaterialPlainCard.Visibility = Visibility.Collapsed;
                MaterialRawExpander.Visibility = Visibility.Collapsed;
            }
            else
            {
                FocusSubtitleText.Visibility = Visibility.Visible;
                FocusMetaText.Visibility = Visibility.Visible;
                MaterialPlainCard.Visibility = Visibility.Visible;
            }
        }
        else if (matKind == ModelMaterialKind.Dedup)
        {
            var dedupTargets = selectedMat?.Purpose != ModelMaterialPurpose.ScheduleBackground &&
                _selection.CallId is null && activeMatches.Length > 0
                ? MergeActiveDedupItems(activeMatches.Select(match => match.Material.DedupItems).ToArray())
                : selectedMat?.DedupItems ?? [];
            ConfigureMaterialJumpAction(
                ScheduleOrCatalogActionLabel(selectedMat),
                dedupTargets.Count > 0 ? $"共 {dedupTargets.Count} 项" : null,
                _owner.CanOpenAcademicDrawer,
                "跳转到学业日程与待办总览页面",
                () => _owner.OpenAcademicDrawer(null));
            if (!dedupTargets.SequenceEqual(_renderedDedupItems) || _showAllDedupItems != _renderedDedupExpandedAll)
            {
                UpdateDedupItemRows(MaterialDedupItemsHost, dedupTargets,
                    _showAllDedupItems ? int.MaxValue : DefaultVisibleDedupItems, allowExpandAll: true);
                _renderedDedupItems = dedupTargets;
                _renderedDedupExpandedAll = _showAllDedupItems;
            }
            MaterialDedupItemsHost.Visibility = dedupTargets.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            MaterialPlainCard.Visibility = dedupTargets.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        else if (matKind == ModelMaterialKind.Profile)
        {
            ConfigureMaterialJumpAction(
                "打开个人整体记忆",
                null,
                _owner.CanOpenPersonalMemory,
                "跳转到记忆管理 · 整体记忆页面",
                _owner.OpenPersonalMemory);
        }
        else if (matKind == ModelMaterialKind.Rules)
        {
            ConfigureRulesMaterialAction(selectedMat);
        }
        else if (matKind == ModelMaterialKind.ChatHistory)
        {
            ConfigureMaterialJumpAction(
                "前往主对话窗口",
                null,
                _owner.CanOpenMainChat,
                "跳转到主对话窗口查看当前会话",
                _owner.OpenMainChatFromMaterial);
        }
        else if (matKind == ModelMaterialKind.Images)
        {
            var imageSources = _selection.CallId is null && activeMatches.Length > 0
                ? ModelActivityHub.MergeQqMessageGroups(activeMatches.SelectMany(match => match.Material.ImageSourceGroups))
                : selectedMat?.ImageSourceGroups ?? [];
            if (!HaveSameQqGroups(_renderedQqMessageGroups, imageSources))
            {
                _renderedQqMessageGroups = imageSources;
                UpdateQqMessageRows(MaterialQqGroupsHost, imageSources);
            }
            MaterialQqGroupsHost.Visibility = imageSources.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!hasFixedCall && activeMatches.Length > 1 && imageSources.Count > 0)
                FocusSubtitleText.Text = "当前各任务的图片来源";
        }
    }

    private IReadOnlyList<ModelMonitorDedupItemTarget> MergeActiveDedupItems(
        IReadOnlyList<ModelMonitorDedupItemTarget>[] itemSets)
    {
        if (itemSets.Length != _dedupItemSets.Length ||
            !itemSets.Zip(_dedupItemSets).All(pair => pair.First.SequenceEqual(pair.Second)))
        {
            _dedupItemSets = itemSets;
            _mergedDedupItems = itemSets.Length == 1
                ? itemSets[0]
                : ModelActivityHub.MergeDedupItemTargets(itemSets.SelectMany(items => items));
        }
        return _mergedDedupItems;
    }

    private void ConfigureMaterialJumpAction(string label, string? rightBadge, bool isEnabled, string toolTip, Action onClick)
    {
        _materialJumpAction = onClick;
        MaterialJumpActionButton.Visibility = Visibility.Visible;
        MaterialJumpActionButton.IsEnabled = isEnabled;
        MaterialJumpActionButton.ToolTip = toolTip;
        AutomationProperties.SetName(MaterialJumpActionButton, string.IsNullOrEmpty(rightBadge) ? label : $"{label}，{rightBadge}");
        var key = $"{label}|{rightBadge}";
        if (_renderedJumpActionKey == key) return;
        _renderedJumpActionKey = key;
        MaterialJumpActionButton.Content = BuildMaterialJumpButtonContent(label, rightBadge);
    }

    private static DockPanel BuildMaterialJumpButtonContent(string label, string? rightBadge)
    {
        var content = new DockPanel { IsHitTestVisible = false };
        var chevron = GroupNavigationChevron();
        DockPanel.SetDock(chevron, Dock.Right);
        content.Children.Add(chevron);
        if (!string.IsNullOrWhiteSpace(rightBadge))
        {
            var badge = new TextBlock
            {
                Text = rightBadge,
                Foreground = RailMutedBrush,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(badge, Dock.Right);
            content.Children.Add(badge);
        }
        content.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = RailInkBrush,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        return content;
    }

    private Button CreateInlineJumpButton(string label, string? rightBadge, bool isEnabled, string toolTip, Action onClick)
    {
        var button = new Button
        {
            Content = BuildMaterialJumpButtonContent(label, rightBadge),
            Style = (Style)FindResource("MonitorRailGroupAction"),
            IsEnabled = isEnabled,
            ToolTip = toolTip
        };
        AutomationProperties.SetName(button, string.IsNullOrEmpty(rightBadge) ? label : $"{label}，{rightBadge}");
        var createdInDemoMode = _owner.IsDemoMode;
        button.Click += (_, args) =>
        {
            args.Handled = true;
            if (_owner.IsDemoMode == createdInDemoMode) onClick();
        };
        CancelGroupClickOnDrag(button);
        return button;
    }

    private void UpdateDedupItemRows(
        StackPanel host,
        IReadOnlyList<ModelMonitorDedupItemTarget> items,
        int maxVisible,
        bool allowExpandAll)
    {
        host.Children.Clear();
        var visibleCount = Math.Min(items.Count, maxVisible);
        var createdInDemoMode = _owner.IsDemoMode;
        for (var i = 0; i < visibleCount; i++)
        {
            var item = items[i];
            var content = new DockPanel { IsHitTestVisible = false };
            var chevron = GroupNavigationChevron();
            DockPanel.SetDock(chevron, Dock.Right);
            content.Children.Add(chevron);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 11.5,
                Foreground = RailInkBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
            if (item.IsExpandedDetail)
            {
                metaRow.Children.Add(new TextBlock
                {
                    Text = "已展开详情 · ",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = RailGoldBrush
                });
            }
            var metaText = $"{item.TimeLabel} · {item.KindLabel}";
            if (!string.IsNullOrWhiteSpace(item.Location))
                metaText += $" · {item.Location}";
            metaRow.Children.Add(new TextBlock
            {
                Text = metaText,
                FontSize = 10.5,
                Foreground = RailMutedBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            info.Children.Add(metaRow);
            content.Children.Add(info);

            var row = new Button
            {
                Content = content,
                Style = (Style)FindResource("MonitorRailGroupAction"),
                Tag = item,
                IsEnabled = _owner.CanOpenAcademicDrawer,
                ToolTip = string.IsNullOrWhiteSpace(item.ItemId)
                    ? $"打开学业事项总览 · {item.Title}（{item.TimeLabel}）"
                    : $"定位到学业事项卡片 · {item.Title}（{item.TimeLabel}）"
            };
            AutomationProperties.SetName(row, $"{item.Title}，{item.TimeLabel}，{item.KindLabel}");
            var capturedId = string.IsNullOrWhiteSpace(item.ItemId) ? null : item.ItemId;
            row.Click += (_, args) =>
            {
                args.Handled = true;
                if (_owner.IsDemoMode == createdInDemoMode)
                    _owner.OpenAcademicDrawer(capturedId);
            };
            CancelGroupClickOnDrag(row);
            host.Children.Add(row);
        }

        if (items.Count > visibleCount)
        {
            var moreButton = new Button
            {
                Content = allowExpandAll ? $"显示全部 {items.Count} 项 ▾" : $"展开完整查重清单（共 {items.Count} 项）›",
                Style = (Style)FindResource("MonitorRailQuietAction"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 2, 0, 4)
            };
            moreButton.Click += (_, args) =>
            {
                args.Handled = true;
                if (allowExpandAll)
                {
                    _showAllDedupItems = true;
                    _renderedDedupExpandedAll = true;
                    UpdateDedupItemRows(host, items, int.MaxValue, allowExpandAll: false);
                }
                else
                {
                    _owner.OpenDetail(new MonitorSelection(MonitorSelectionKind.Material,
                        Planet: _selection.Planet, Material: ModelMaterialKind.Dedup, CallId: _selectedCallId));
                }
            };
            host.Children.Add(moreButton);
        }
    }

    private IReadOnlyList<ModelMonitorGroupBackgroundTarget> MergeActiveBackgroundTargets(
        IReadOnlyList<ModelMonitorGroupBackgroundTarget>[] targetSets)
    {
        if (targetSets.Length != _backgroundTargetSets.Length ||
            !targetSets.Zip(_backgroundTargetSets).All(pair => pair.First.SequenceEqual(pair.Second)))
        {
            _backgroundTargetSets = targetSets;
            _mergedBackgroundTargets = targetSets.Length == 1 ? targetSets[0] :
                ModelActivityHub.MergeGroupBackgroundTargets(targetSets.SelectMany(targets => targets));
        }
        return _mergedBackgroundTargets;
    }

    private static IEnumerable<IReadOnlyList<ModelActivityQqMessageGroup>> QqGroupLists(
        IReadOnlyList<ModelActivityMaterial> materials) =>
        materials.Where(material => material.Kind == ModelMaterialKind.QqMessages).Select(material => material.QqMessageGroups);

    private void SetMaterialBackTarget(ModelPlanetKind planet)
    {
        MaterialBackToPlanetButton.Content = $"← 返回{PlanetDisplayName(planet)}";
        MaterialBackToPlanetButton.Tag = planet;
    }

    private static string FormatTriggerReason(string? reason) =>
        $"\n触发来源：{(string.IsNullOrWhiteSpace(reason) ? "未记录" : reason)}";

    private static string FormatHistorySubtitle(ModelActivityCallSnapshot call, DateTimeOffset now) =>
        $"已结束 · {PlanetDisplayName(call.Planet)} · {FormatBeijingStamp(call.StartedAtUtc, now, includeSeconds: true)}";

    private void RenderQqMessageFocus(IReadOnlyList<ModelActivityQqMessageGroup> groups, bool awaitingBatch, string? subtitle = null)
    {
        FocusSubtitleText.Text = subtitle ?? "";
        FocusSubtitleText.Visibility = string.IsNullOrEmpty(subtitle) ? Visibility.Collapsed : Visibility.Visible;
        FocusMetaText.Visibility = Visibility.Collapsed;
        MaterialBackToPlanetButton.Visibility = Visibility.Collapsed;
        MaterialPlainCard.Visibility = Visibility.Collapsed;
        MaterialRawExpander.Visibility = Visibility.Collapsed;
        if (!HaveSameQqGroups(_renderedQqMessageGroups, groups))
        {
            _renderedQqMessageGroups = groups;
            UpdateQqMessageRows(MaterialQqGroupsHost, groups);
        }
        MaterialQqGroupsHost.Visibility = groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MaterialQqEmptyText.Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MaterialQqEmptyText.Text = awaitingBatch ? "等待本批消息来源。" : "暂无可定位的 QQ 原消息。";
    }

    private void RenderMaterialAttributionPicker(
        (ModelActivityCallSnapshot Call, ModelActivityMaterial Material)[] choices, string? selectedId, DateTimeOffset now)
    {
        var ids = choices.Select(choice => choice.Call.CallId).ToArray();
        if (selectedId == _renderedMaterialChoiceSelection && ids.SequenceEqual(_renderedMaterialChoiceIds))
            return;
        _renderedMaterialChoiceIds = ids;
        _renderedMaterialChoiceSelection = selectedId;
        MaterialAttributionPicker.Children.Clear();
        MaterialAttributionPicker.Visibility = choices.Length >= 2 ? Visibility.Visible : Visibility.Collapsed;
        if (choices.Length < 2) return;

        foreach (var (call, material) in choices)
        {
            var isSelected = selectedId == call.CallId;
            var label = $"{PlanetDisplayName(call.Planet)} · {FormatBeijingStamp(call.StartedAtUtc, now, includeSeconds: true)}";
            if (material.Kind is ModelMaterialKind.Rules or ModelMaterialKind.Dedup)
                label = $"{material.ShortName} · {label}";
            var pill = new Button
            {
                Content = $"{label} · {FormatShareText(material)}",
                Style = (Style)FindResource("MonitorRailQuietAction"),
                Foreground = isSelected ? RailGoldBrush : RailMutedBrush,
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                Margin = new Thickness(0, 0, 8, 2),
                ToolTip = call.Title
            };
            pill.Click += (_, _) =>
            {
                _selectedCallId = call.CallId;
                _owner.RefreshInspectors();
            };
            MaterialAttributionPicker.Children.Add(pill);
        }
    }

    private static bool HaveSameQqGroups(IReadOnlyList<ModelActivityQqMessageGroup> previous,
        IReadOnlyList<ModelActivityQqMessageGroup> current) =>
        ReferenceEquals(previous, current) || previous.Count == current.Count &&
        previous.Zip(current).All(pair => pair.First.GroupId == pair.Second.GroupId &&
            pair.First.GroupName == pair.Second.GroupName && pair.First.MessageIds.SequenceEqual(pair.Second.MessageIds));

    private void UpdateQqMessageRows(StackPanel host, IReadOnlyList<ModelActivityQqMessageGroup> groups)
    {
        var incoming = groups.ToDictionary(group => group.GroupId, StringComparer.Ordinal);
        for (var index = host.Children.Count - 1; index >= 0; index--)
        {
            var row = (Button)host.Children[index];
            if (row.Tag is ModelActivityQqMessageGroup old && incoming.Remove(old.GroupId, out var updated))
                SetQqMessageRowData(row, updated);
            else
                host.Children.RemoveAt(index);
        }
        AddQqMessageRows(host, groups.Where(group => incoming.ContainsKey(group.GroupId)));
    }

    private void AddQqMessageRows(StackPanel host, IEnumerable<ModelActivityQqMessageGroup> groups)
    {
        foreach (var group in groups)
        {
            var content = new DockPanel { IsHitTestVisible = false };
            var chevron = GroupNavigationChevron();
            DockPanel.SetDock(chevron, Dock.Right);
            content.Children.Add(chevron);
            var count = new TextBlock
            {
                Foreground = RailMutedBrush,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            count.SetBinding(TextBlock.TextProperty,
                new Binding(nameof(ModelActivityQqMessageGroup.MessageCount)) { StringFormat = "{0:N0} 条" });
            DockPanel.SetDock(count, Dock.Right);
            content.Children.Add(count);
            var name = new TextBlock
            {
                Foreground = RailInkBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            name.SetBinding(TextBlock.TextProperty, new Binding(nameof(ModelActivityQqMessageGroup.GroupName)));
            content.Children.Add(name);

            var action = new Button
            {
                Content = content,
                Style = (Style)FindResource("MonitorRailGroupAction")
            };
            SetQqMessageRowData(action, group);
            var createdInDemoMode = _owner.IsDemoMode;
            action.Click += (_, args) =>
            {
                args.Handled = true;
                if (createdInDemoMode == _owner.IsDemoMode && action.Tag is ModelActivityQqMessageGroup source)
                    _owner.OpenInboxBatch(source);
            };
            CancelGroupClickOnDrag(action);
            host.Children.Add(action);
        }
    }

    private void SetQqMessageRowData(Button row, ModelActivityQqMessageGroup group)
    {
        row.Tag = group;
        row.DataContext = group;
        row.IsEnabled = _owner.CanOpenInboxBatch && group.MessageCount > 0;
        row.ToolTip = $"打开群消息 · {group.GroupName}";
        AutomationProperties.SetName(row, $"{group.GroupName}，{group.MessageCount:N0} 条");
    }

    private void CancelGroupClickOnDrag(Button row)
    {
        Point? press = null;
        row.PreviewMouseLeftButtonDown += (_, args) => press = args.GetPosition(_owner);
        row.PreviewMouseMove += (_, args) =>
        {
            if (press is not { } start || args.LeftButton != MouseButtonState.Pressed || !row.IsMouseCaptured) return;
            var delta = args.GetPosition(_owner) - start;
            if (Math.Abs(delta.X) >= SystemParameters.MinimumHorizontalDragDistance ||
                Math.Abs(delta.Y) >= SystemParameters.MinimumVerticalDragDistance)
                row.ReleaseMouseCapture();
        };
        row.LostMouseCapture += (_, _) => press = null;
    }

    private void UpdateGroupBackgroundRows(StackPanel host, IReadOnlyList<ModelMonitorGroupBackgroundTarget> targets)
    {
        var incoming = targets.ToDictionary(target => target.GroupId, StringComparer.Ordinal);
        for (var index = host.Children.Count - 1; index >= 0; index--)
        {
            var row = (Button)host.Children[index];
            if (row.Tag is ModelMonitorGroupBackgroundTarget previous && incoming.Remove(previous.GroupId, out var next))
                SetGroupBackgroundRowData(row, next);
            else
                host.Children.RemoveAt(index);
        }

        foreach (var target in targets.Where(target => incoming.ContainsKey(target.GroupId)))
        {
            var content = new DockPanel { IsHitTestVisible = false };
            var chevron = GroupNavigationChevron();
            DockPanel.SetDock(chevron, Dock.Right);
            content.Children.Add(chevron);
            var name = new TextBlock
            {
                Foreground = RailInkBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            name.SetBinding(TextBlock.TextProperty, new Binding(nameof(ModelMonitorGroupBackgroundTarget.GroupName)));
            content.Children.Add(name);
            var row = new Button { Content = content, Style = (Style)FindResource("MonitorRailGroupAction") };
            SetGroupBackgroundRowData(row, target);
            var createdInDemoMode = _owner.IsDemoMode;
            row.Click += (_, args) =>
            {
                args.Handled = true;
                if (_owner.IsDemoMode == createdInDemoMode && row.Tag is ModelMonitorGroupBackgroundTarget source)
                    _owner.OpenGroupBackground(source);
            };
            CancelGroupClickOnDrag(row);
            host.Children.Add(row);
        }
    }

    private void SetGroupBackgroundRowData(Button row, ModelMonitorGroupBackgroundTarget target)
    {
        row.Tag = target;
        row.DataContext = target;
        row.IsEnabled = _owner.CanOpenGroupBackground;
        row.ToolTip = $"打开群聊背景与知识卡 · {target.GroupName}";
        AutomationProperties.SetName(row, $"打开群聊背景与知识卡，{target.GroupName}");
    }

    private static TextBlock GroupNavigationChevron() => new()
    {
        Text = "›",
        FontSize = 14,
        Foreground = RailGoldBrush,
        Margin = new Thickness(8, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center
    };

    private void RenderSplitCallCards(ModelActivityCallSnapshot[] calls, string? selectedId, string[] stages, DateTimeOffset now)
    {
        if (calls.Length != _splitCallCards.Count || calls.Any(call => !_splitCallCards.ContainsKey(call.CallId)))
        {
            var activeIds = calls.Select(call => call.CallId).ToHashSet(StringComparer.Ordinal);
            foreach (var id in _splitCallCards.Keys.Where(id => !activeIds.Contains(id)).ToArray())
            {
                SplitCallsHost.Children.Remove(_splitCallCards[id].Frame);
                _splitCallCards.Remove(id);
            }
            foreach (var call in calls)
            {
                if (_splitCallCards.ContainsKey(call.CallId)) continue;
                var card = CreateSplitCallCard(call, stages);
                _splitCallCards.Add(call.CallId, card);
                SplitCallsHost.Children.Add(card.Frame);
            }
        }

        foreach (var call in calls)
        {
            var card = _splitCallCards[call.CallId];
            var isSelected = call.CallId == selectedId;
            var position = SplitCallsHost.Children.IndexOf(card.Frame) + 1;
            var elapsed = Math.Max(0, (int)Math.Floor((now - call.StartedAtUtc).TotalSeconds));
            card.Frame.Background = isSelected ? RailGoldCardBgBrush : RailSiblingCardBgBrush;
            card.Frame.BorderBrush = isSelected ? RailGoldBrush : RailSiblingBorderBrush;
            card.Title.Text = $"第 {position} 路 · {call.Title}";
            card.Title.Foreground = isSelected ? RailGoldBrush : RailInkBrush;
            card.Status.Text = $"{call.Stage} · {elapsed}s · {call.ModelId}" + FormatTriggerReason(call.TriggerReason);
            card.Status.ToolTip = card.Status.Text;
            card.Status.Foreground = isSelected ? RailInkBrush : RailMutedBrush;
            card.Abort.IsEnabled = !_owner.InspectorBusy;
            var stageIndex = Math.Clamp(call.StageIndex, 0, stages.Length - 1);
            for (var index = 0; index < card.Stages.Count; index++)
            {
                var stage = card.Stages[index];
                stage.Foreground = index == stageIndex ? RailGoldBrush : index < stageIndex ? RailInkBrush : RailDimBrush;
                stage.FontWeight = index == stageIndex ? FontWeights.SemiBold : FontWeights.Normal;
            }
            foreach (var material in call.Materials)
            {
                if (!card.Materials.TryGetValue(material.Kind, out var chip)) continue;
                chip.Frame.BorderBrush = isSelected ? RailGoldLineBrush : RailLineBrush;
                chip.Label.Foreground = isSelected ? RailGoldBrush : RailMutedBrush;
                chip.Label.Text = material.Kind == ModelMaterialKind.QqMessages
                    ? $"{material.ShortName} {material.Count:N0} 条"
                    : $"{material.ShortName} {material.SharePercent}%";
            }
        }
    }

    private SplitCallCard CreateSplitCallCard(ModelActivityCallSnapshot call, string[] stages)
    {
        var body = new StackPanel();
        var header = new DockPanel();
        var abort = new Button
        {
            Content = "中止",
            Style = (Style)FindResource("MonitorRailQuietAction"),
            Foreground = RailDangerBrush,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        abort.Click += (_, args) =>
        {
            args.Handled = true;
            _owner.OnCanvasPlanetAbortRequested(call.Planet, call.CallId);
        };
        DockPanel.SetDock(abort, Dock.Right);
        header.Children.Add(abort);
        var title = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        header.Children.Add(title);
        body.Children.Add(header);

        var status = new TextBlock
        {
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        };
        body.Children.Add(status);

        var trail = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var stageLabels = new List<TextBlock>(stages.Length);
        foreach (var stage in stages)
        {
            if (stageLabels.Count > 0)
                trail.Children.Add(new TextBlock { Text = "–", FontSize = 10, Foreground = RailDimBrush, Margin = new Thickness(3, 0, 3, 0) });
            var label = new TextBlock { Text = stage, FontSize = 10.5 };
            stageLabels.Add(label);
            trail.Children.Add(label);
        }
        body.Children.Add(trail);

        var chips = new Dictionary<ModelMaterialKind, (Border Frame, TextBlock Label)>();
        if (call.Materials.Count > 0)
        {
            var wrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            foreach (var material in call.Materials)
            {
                var chipLabel = new TextBlock { FontSize = 10 };
                var chip = new Border
                {
                    Background = RailChipBgBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1, 5, 1),
                    Margin = new Thickness(0, 0, 4, 4),
                    Cursor = Cursors.Hand,
                    Child = chipLabel
                };
                chip.MouseLeftButtonUp += (_, args) =>
                {
                    args.Handled = true;
                    _owner.OpenDetail(new MonitorSelection(MonitorSelectionKind.Material, Planet: call.Planet,
                        Material: material.Kind, CallId: call.CallId));
                };
                wrap.Children.Add(chip);
                chips.Add(material.Kind, (chip, chipLabel));
            }
            body.Children.Add(wrap);
        }

        var frame = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(9, 7, 9, 7),
            Margin = new Thickness(0, 0, 0, 7),
            Cursor = Cursors.Hand,
            Child = body
        };
        frame.MouseLeftButtonUp += (_, _) =>
        {
            _selectedCallId = call.CallId;
            _owner.RefreshInspectors();
        };
        return new(frame, title, status, abort, stageLabels, chips);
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
            sharedKinds.SetEquals(_renderedSharedKinds) && HaveSameMaterialContents(_renderedMaterials, materials))
        {
            if (!ReferenceEquals(_renderedMaterials, materials))
            {
                if (materials.Zip(_renderedMaterials).Any(pair => pair.First.Bytes != pair.Second.Bytes))
                    RenderRatioBar(materials, materials.Sum(material => material.Bytes));
                for (var i = 0; i < materials.Count; i++)
                {
                    var material = materials[i];
                    var disclosure = _materialDisclosures[material.Kind];
                    disclosure.Usage.Text = MaterialUsageLabel(material, isPreparing);
                    if (disclosure.SourceGroups is { } groups)
                    {
                        var sources = InlineMaterialSources(material);
                        if (!HaveSameQqGroups(InlineMaterialSources(_renderedMaterials[i]), sources))
                        {
                            UpdateQqMessageRows(groups, sources);
                            if (disclosure.QqEmpty is { } empty)
                                empty.Visibility = sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                            else
                                groups.Visibility = sources.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                        }
                    }
                    if (disclosure.BackgroundGroups is { } backgroundGroups &&
                        !_renderedMaterials[i].GroupBackgroundTargets.SequenceEqual(material.GroupBackgroundTargets))
                        UpdateGroupBackgroundRows(backgroundGroups, material.GroupBackgroundTargets);
                    if (disclosure.DedupItems is { } dedupItems &&
                        !_renderedMaterials[i].DedupItems.SequenceEqual(material.DedupItems))
                        UpdateDedupItemRows(dedupItems, material.DedupItems, InlineVisibleDedupItems, allowExpandAll: false);
                }
                _renderedMaterials = materials;
            }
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
                Text = "发起模型调用后，这里会列出发送的材料。",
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
                Text = MaterialUsageLabel(mat, isPreparing),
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
            Button? rawToggle = null;
            Border? rawContent = null;
            StackPanel? sourceGroups = null;
            TextBlock? qqEmpty = null;
            StackPanel? backgroundGroups = null;
            StackPanel? dedupItems = null;
            if (kindCaptured == ModelMaterialKind.QqMessages)
            {
                sourceGroups = new StackPanel();
                AddQqMessageRows(sourceGroups, mat.QqMessageGroups);
                detailBox.Children.Add(sourceGroups);
                qqEmpty = new TextBlock
                {
                    Text = "等待本批消息来源。",
                    Foreground = RailMutedBrush,
                    Visibility = mat.QqMessageGroups.Count == 0 ? Visibility.Visible : Visibility.Collapsed
                };
                detailBox.Children.Add(qqEmpty);
            }
            else
            {
                if (kindCaptured == ModelMaterialKind.GroupBackground)
                {
                    backgroundGroups = new StackPanel();
                    UpdateGroupBackgroundRows(backgroundGroups, mat.GroupBackgroundTargets);
                    detailBox.Children.Add(backgroundGroups);
                }
                else if (kindCaptured == ModelMaterialKind.Dedup)
                {
                    detailBox.Children.Add(CreateInlineJumpButton(
                        ScheduleOrCatalogActionLabel(mat),
                        mat.DedupItems.Count > 0 ? $"共 {mat.DedupItems.Count} 项" : null,
                        _owner.CanOpenAcademicDrawer,
                        "跳转到学业日程与待办总览页面",
                        () => _owner.OpenAcademicDrawer(null)));
                    dedupItems = new StackPanel();
                    UpdateDedupItemRows(dedupItems, mat.DedupItems, InlineVisibleDedupItems, allowExpandAll: false);
                    detailBox.Children.Add(dedupItems);
                }

                if (kindCaptured != ModelMaterialKind.Dedup || mat.DedupItems.Count == 0)
                {
                    detailBox.Children.Add(new TextBlock
                    {
                        Text = mat.EffectivePlainSummary,
                        FontSize = 11.5,
                        Foreground = RailInkBrush,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 18
                    });
                }
                rawToggle = new Button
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
                rawContent = new Border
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
                if (kindCaptured == ModelMaterialKind.Profile)
                {
                    var jump = CreateInlineJumpButton(
                        "打开个人整体记忆", null, _owner.CanOpenPersonalMemory,
                        "跳转到记忆管理 · 整体记忆页面", _owner.OpenPersonalMemory);
                    jump.Margin = new Thickness(0, 6, 0, 0);
                    detailBox.Children.Add(jump);
                }
                else if (kindCaptured == ModelMaterialKind.Rules && OffersAcademicRuleSettings(mat))
                {
                    var jump = CreateInlineJumpButton(
                        "打开学业整理规则与设置", null, _owner.CanOpenAcademicSettings,
                        "跳转到设置 · 学业整理页面", _owner.OpenAcademicSettingsFromMaterial);
                    jump.Margin = new Thickness(0, 6, 0, 0);
                    detailBox.Children.Add(jump);
                }
                else if (kindCaptured == ModelMaterialKind.ChatHistory)
                {
                    var jump = CreateInlineJumpButton(
                        "前往主对话窗口", null, _owner.CanOpenMainChat,
                        "跳转到主对话窗口查看当前会话", _owner.OpenMainChatFromMaterial);
                    jump.Margin = new Thickness(0, 6, 0, 0);
                    detailBox.Children.Add(jump);
                }
                else if (kindCaptured == ModelMaterialKind.Images)
                {
                    sourceGroups = new StackPanel
                    {
                        Margin = new Thickness(0, 6, 0, 0),
                        Visibility = mat.ImageSourceGroups.Count == 0 ? Visibility.Collapsed : Visibility.Visible
                    };
                    AddQqMessageRows(sourceGroups, mat.ImageSourceGroups);
                    detailBox.Children.Add(sourceGroups);
                }
            }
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
            _materialDisclosures.Add(kindCaptured, new(label, rightText, details, rawToggle, rawContent, sourceGroups, qqEmpty, backgroundGroups, dedupItems));
            container.Children.Add(details);
            MaterialsListHost.Children.Add(rowBorder);
        }
        ApplyMaterialDisclosureState();
    }

    private static IReadOnlyList<ModelActivityQqMessageGroup> InlineMaterialSources(ModelActivityMaterial material) =>
        material.Kind == ModelMaterialKind.Images ? material.ImageSourceGroups : material.QqMessageGroups;

    private static bool HaveSameMaterialContents(IReadOnlyList<ModelActivityMaterial> previous,
        IReadOnlyList<ModelActivityMaterial> current) =>
        ReferenceEquals(previous, current) || previous.Count == current.Count &&
        previous.Zip(current).All(pair =>
            pair.First.Kind == pair.Second.Kind && pair.First.ShortName == pair.Second.ShortName &&
            pair.First.Purpose == pair.Second.Purpose &&
            (pair.First.Kind == ModelMaterialKind.QqMessages ||
             pair.First.PreviewText == pair.Second.PreviewText && pair.First.PlainSummary == pair.Second.PlainSummary));

    private static string FormatShareText(ModelActivityMaterial material) =>
        material.SharePercent > 0 ? $"{material.SharePercent}%" : material.Bytes > 0 ? "<1%" : "0%";

    private static string MaterialUsageLabel(ModelActivityMaterial material, bool isPreparing)
    {
        if (material.Kind == ModelMaterialKind.QqMessages)
            return material.Count > 0 ? $"{material.Count:N0} 条" : "";
        return isPreparing ? "" : $"{FormatShareText(material)} · {ModelActivityHub.FormatBytes(material.Bytes)}";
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
            if (row.RawToggle is { } toggle)
                toggle.Content = rawOpen ? "收起输入详情 ▴" : "查看输入详情 ▾";
            if (row.RawContent is { } raw)
                raw.Visibility = rawOpen ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void RenderStarPlanetRow(ModelPlanetKind kind, bool isActive, string status)
    {
        if (_starPlanetRows.TryGetValue(kind, out var existing))
        {
            existing.Status.Text = status;
            existing.Status.Foreground = isActive ? RailGoldBrush : RailMutedBrush;
            existing.Dot.Stroke = isActive ? RailGoldBrush : RailIdleDotStrokeBrush;
            existing.Dot.Fill = isActive ? RailActiveDotFillBrush : Brushes.Transparent;
            return;
        }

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
        var dot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Stroke = isActive ? RailGoldBrush : RailIdleDotStrokeBrush,
            StrokeThickness = 1,
            Fill = isActive ? RailActiveDotFillBrush : Brushes.Transparent,
            Margin = new Thickness(0, 0, 8, 0)
        };
        left.Children.Add(dot);
        left.Children.Add(new TextBlock { Text = PlanetDisplayName(kind), FontSize = 12, Foreground = RailInkBrush });
        row.Children.Add(left);

        row.MouseLeftButtonUp += (_, _) => _owner.OpenDetail(new MonitorSelection(MonitorSelectionKind.Planet, Planet: kind));

        StarPlanetsList.Children.Add(new Border
        {
            BorderBrush = RailLineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = row
        });
        _starPlanetRows.Add(kind, (right, dot));
    }

    private ModelPlanetKind ResolveFocusedPlanet(ModelActivitySnapshot act) =>
        _selection.Planet ?? act.ActiveCalls.FirstOrDefault()?.Planet ?? ModelPlanetKind.Academic;

    private static string MaterialFullName(ModelMaterialKind kind) => kind switch
    {
        ModelMaterialKind.Rules => "任务说明与规则",
        ModelMaterialKind.Dedup => "课表、日程与查重",
        ModelMaterialKind.GroupBackground => "群聊背景与知识卡",
        ModelMaterialKind.QqMessages => "本批 QQ 原消息",
        ModelMaterialKind.Images => "图片与文件附件",
        ModelMaterialKind.Profile => "个人整体记忆",
        _ => "当前会话历史"
    };

    private static string[] StagesForPlanet(ModelPlanetKind kind) => kind switch
    {
        ModelPlanetKind.Academic => ["准备请求", "组装材料", "模型核对", "已返回"],
        ModelPlanetKind.Memory => ["准备请求", "载入记忆", "模型提炼", "已返回"],
        _ => ["准备请求", "拼装材料", "流式作答", "已返回"]
    };

}
