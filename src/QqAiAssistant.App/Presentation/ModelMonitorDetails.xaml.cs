using System.Text;
using System.Windows;
using System.Windows.Controls;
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
    private ModelMaterialKind? _expandedMaterial;
    private readonly HashSet<ModelMaterialKind> _expandedRawMaterials = [];
    private readonly Dictionary<ModelMaterialKind, MaterialDisclosure> _materialDisclosures = [];
    private IReadOnlyList<ModelActivityMaterial>? _renderedMaterials;
    private HashSet<ModelMaterialKind> _renderedSharedKinds = [];
    private (bool Active, bool Preparing) _renderedMaterialState;
    private string[] _renderedStages = [];
    private int _renderedStageIndex = -1;
    private readonly ModelMonitorView _owner;
    private readonly MonitorSelection _selection;
    internal MonitorSelection Selection => _selection;
    internal event Action? CloseRequested;
    private sealed record MaterialDisclosure(TextBlock Label, Border Details, Button RawToggle, Border RawContent);

    internal ModelMonitorDetails(ModelMonitorView owner, MonitorSelection selection, ModelPlanetKind lastPlanet)
    {
        _owner = owner;
        _selection = selection;
        _selectedCallId = selection.CallId;
        _lastPlanetBeforeMaterial = selection.Planet ?? lastPlanet;
        InitializeComponent();
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void MaterialBackToPlanet_OnClick(object sender, RoutedEventArgs e) =>
        _owner.OpenDetail(new MonitorSelection(MonitorSelectionKind.Planet,
            Planet: MaterialBackToPlanetButton.Tag is ModelPlanetKind planet ? planet : _lastPlanetBeforeMaterial));

    private void FocusPrimaryAction_OnClick(object sender, RoutedEventArgs e)
    {
        if (FocusPrimaryActionButton.Tag is ValueTuple<string, string, ModelPlanetKind> action)
            _owner.ExecuteFocusAction(action);
    }

    private void ControlRetry_OnClick(object sender, RoutedEventArgs e) => _owner.ControlRetry_OnClick(sender, e);
    private void ControlClearQueue_OnClick(object sender, RoutedEventArgs e) => _owner.ControlClearQueue_OnClick(sender, e);

    internal void Render(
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
            FocusSubtitleText.Text = _owner.IsDemoMode ? "调试演示模型状态" : "当前活动模型通道";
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

            var reception = _owner.InspectorWorkspace is not null
                ? (_owner.InspectorWorkspace.AutoReceiveEnabled
                    ? $"QQ 自动收件已开启 · {_owner.InspectorWorkspace.WorkspaceStatus}"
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
        var selectedCall = _selectedCallId is { } callId
            ? activeForPlanet.FirstOrDefault(c => c.CallId == callId) ??
              act.RecentCalls.FirstOrDefault(c => c.Planet == planet && c.CallId == callId)
            : null;
        var call = selectedCall ?? (activeForPlanet.Length > 0 ? activeForPlanet[0] : isPreparing ? null : recentForPlanet);
        var isSplit = activeForPlanet.Length >= 2 && selectedCall?.IsActive != false;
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
                    IsEnabled = !_owner.InspectorBusy
                };
                var abortId = item.CallId;
                var abortPlanet = item.Planet;
                abortOneBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    _owner.OnCanvasPlanetAbortRequested(abortPlanet, abortId);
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
                            _owner.OpenDetail(new MonitorSelection(MonitorSelectionKind.Material, Planet: item.Planet,
                                Material: capturedMat, CallId: capturedCallId));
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
                splitCard.MouseLeftButtonUp += (_, _) =>
                {
                    _selectedCallId = focusId;
                    _owner.RefreshInspectors();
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
                pill.Click += (_, _) => { _selectedCallId = cid; _owner.RefreshInspectors(); };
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
            FocusMetaText.Text = "发起模型调用后，这里会显示它收到的资料。";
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

        row.MouseLeftButtonUp += (_, _) => _owner.OpenDetail(new MonitorSelection(MonitorSelectionKind.Planet, Planet: kind));

        StarPlanetsList.Children.Add(new Border
        {
            BorderBrush = RailLineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = row
        });
    }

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

}
