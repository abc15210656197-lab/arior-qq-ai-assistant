using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Presentation;

public enum MonitorSelectionKind { Star, Planet, Material }

public readonly record struct MonitorSelection(
    MonitorSelectionKind Kind,
    ModelPlanetKind? Planet = null,
    ModelMaterialKind? Material = null,
    string? CallId = null,
    bool IsLocalChat = false);

public sealed record MonitorPlanetVisualState(
    string NodeKey,
    ModelPlanetKind Kind,
    string? CallId,
    string Name,
    bool IsActive,
    bool IsEnabled,
    bool IsAlert,
    int ActiveCallCount,
    string SubLabel,
    IReadOnlyList<ModelActivityMaterial> Materials,
    ModelMaterialKind? PreparingMaterial = null)
{
    public bool IsReadingLane { get; init; }
}

public sealed record MonitorCanvasState(
    string ModelId,
    int TotalActiveCalls,
    bool IsRateLimited,
    string StarHeadline,
    string StarSubtitle,
    IReadOnlyList<MonitorPlanetVisualState> Planets);

/// <summary>
/// Native WPF 60fps celestial gravity canvas ("版本二 · 双线金刻"):
/// - Monumental top Model Star rendered as a soft sunlit parchment glow horizon (no harsh border stroke)
/// - Wide, organically feathered 9-strand pinched gold filament bundles flowing from Star glow to each active planet
/// - Concurrent multi-way calls dynamically split into N sibling planets (mitosis) and re-merge when finished
/// - Flat deep-beige double-ringed Feature Core Planets and zero-tether magnetically docked Material Planets
/// - Spring-damper physics with Lagrange midpoint equilibrium for shared materials and per-call drag-to-abort
/// </summary>
public sealed partial class ModelMonitorCanvas : FrameworkElement
{
    private sealed class PlanetNode(string nodeKey, ModelPlanetKind kind, string? callId, string name, double homeX, double homeY, double radius)
    {
        public string NodeKey { get; } = nodeKey;
        public ModelPlanetKind Kind { get; } = kind;
        public string? CallId { get; set; } = callId;
        public string Name { get; set; } = name;
        public double HomeX { get; } = homeX;
        public double HomeY { get; } = homeY;
        public double Radius { get; set; } = radius;
        public double X { get; set; }
        public double Y { get; set; }
        public double TargetX { get; set; }
        public double TargetY { get; set; }
        public double Vx { get; set; }
        public double Vy { get; set; }
        public bool IsActive { get; set; }
        public bool IsReadingLane { get; set; }
        public bool IsEnabled { get; set; } = true;
        public bool IsAlert { get; set; }
        public int ActiveCalls { get; set; }
        public string SubLabel { get; set; } = "空闲";
        public bool Dragging { get; set; }
        public double DragX { get; set; }
        public double DragY { get; set; }
        public IReadOnlyList<ModelActivityMaterial> Materials { get; set; } = [];
        public ModelMaterialKind? PreparingMaterial { get; set; }
        public PinchedBundle? Bundle { get; set; }

        public bool CanAbort => IsActive && (Kind != ModelPlanetKind.Chat || CallId is not null);
    }

    private sealed class MaterialNode(ModelMaterialKind kind, string shortName, double homeX, double homeY, double radius)
    {
        public ModelMaterialKind Kind { get; } = kind;
        public string DefaultShortName { get; } = shortName;
        public string ShortName { get; set; } = shortName;
        public double HomeX { get; } = homeX;
        public double HomeY { get; } = homeY;
        public double Radius { get; } = radius;
        public double X { get; set; }
        public double Y { get; set; }
        public double TargetX { get; set; }
        public double TargetY { get; set; }
        public double Vx { get; set; }
        public double Vy { get; set; }
        public int SharePercent { get; set; }
        public bool HasBytes { get; set; }
        public bool IsRetainedForWorkflow { get; set; }
        public int ExpandedDedupCount { get; set; }
        public List<PlanetNode> CapturedBy { get; } = [];
    }

    private const double EscapeDragRadius = 74.0;
    private const double NearOrbitOffset = ModelMonitorMaterialOrbits.CircleClearance + PlanetHitPadding;
    private const double PlanetHitPadding = 4.0;
    private const double MaterialHitPadding = 5.0;
    private const double MaterialGap = 6.0;
    private const int MaximumCachedLabels = 128;
    private const int MaximumCachedLabelLength = 384;
    private const int MaximumCachedBundles = 32;
    private const int BundleStrandCount = 9;

    private readonly record struct LabelKey(string Text, Typeface Typeface, double Size, Brush Brush,
        double PixelsPerDip, CultureInfo Culture);
    private readonly record struct BundleKey(double Width, double StarDepth, Point Center, double Radius, int ActiveCount);
    private sealed record PinchedBundle(BundleKey Key, BundleStrand[] Strands);
    private readonly record struct BundleStrand(Pen Pen, StreamGeometry Geometry, Point Start,
        Point FirstControl, Point SecondControl, Point Waist, Point ThirdControl, Point FourthControl, Point End,
        double GlintSpeed);

    private static readonly FontFamily ReadingFont = new("Noto Serif SC, Source Han Serif SC, Songti SC, SimSun, Georgia");
    private static readonly FontFamily MonoFont = new("Cascadia Code, Consolas, Segoe UI");
    private static readonly Typeface SerifSemiBold = new(ReadingFont, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface SerifRegular = new(ReadingFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface MonoRegular = new(MonoFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    // Frozen palette aligned strictly to Arior's restrained warm-paper & fine-gold design system
    private static readonly SolidColorBrush PaperCanvasBrush = FreezeBrush(0xFA, 0xF6, 0xF0);
    private static readonly SolidColorBrush PlanetActiveFill = FreezeBrush(0xE6, 0xD8, 0xBE);
    private static readonly SolidColorBrush PlanetIdleFill = FreezeBrush(0xF0, 0xE7, 0xD6);
    private static readonly SolidColorBrush PlanetAlertFill = FreezeBrush(0xF0, 0xDF, 0xDC);
    private static readonly SolidColorBrush MatCapturedFill = FreezeBrush(0xE8, 0xDA, 0xC1);
    private static readonly SolidColorBrush MatIdleFill = FreezeBrush(0xF3, 0xEC, 0xDE);

    private static readonly SolidColorBrush InkMain = FreezeBrush(0x24, 0x1C, 0x16);
    private static readonly SolidColorBrush InkAlert = FreezeBrush(0x7A, 0x2D, 0x28);
    private static readonly SolidColorBrush InkGold = FreezeBrush(0x6E, 0x54, 0x30);
    private static readonly SolidColorBrush InkMuted = FreezeBrush(0x85, 0x77, 0x66);
    private static readonly SolidColorBrush InkSelected = FreezeBrush(0x5E, 0x41, 0x16);
    private static readonly SolidColorBrush InkStarSub = FreezeBrush(0x78, 0x64, 0x4B);
    private static readonly SolidColorBrush InkAlertSub = FreezeBrush(0x98, 0x44, 0x3F);

    private static readonly Pen AxisHairlinePen = FreezePen(Color.FromArgb(0x21, 0xA8, 0x83, 0x4A), 0.65);
    private static readonly Pen PlanetActiveStroke = FreezePen(Color.FromRgb(0xA8, 0x83, 0x4A), 1.1);
    private static readonly Pen PlanetSelectedStroke = FreezePen(Color.FromRgb(0x7D, 0x5B, 0x27), 1.55);
    private static readonly Pen PlanetIdleStroke = FreezePen(Color.FromRgb(0xCF, 0xC0, 0xA5), 0.9);
    private static readonly Pen PlanetHoverStroke = FreezePen(Color.FromRgb(0xB4, 0x93, 0x5E), 1.0);
    private static readonly Pen PlanetAlertStroke = FreezePen(Color.FromRgb(0xA4, 0x4A, 0x45), 1.15);
    private static readonly Pen PlanetInnerGoldRing = FreezePen(Color.FromArgb(0x6B, 0xA8, 0x83, 0x4A), 0.7);
    private static readonly Pen ProgressArcPen = FreezePen(Color.FromRgb(0x8F, 0x6A, 0x34), 1.45);
    private static readonly Pen NearOrbitDashedPen = FreezeDashedPen(Color.FromArgb(0x58, 0xA8, 0x83, 0x4A), 0.8, 3.0, 5.2);
    private static readonly Pen LagrangeDashedPen = FreezeDashedPen(Color.FromArgb(0x94, 0xA8, 0x83, 0x4A), 0.8, 3.0, 4.2);
    private static readonly Pen EscapeNormalPen = FreezeDashedPen(Color.FromRgb(0xA8, 0x83, 0x4A), 1.0, 4.0, 4.0);
    private static readonly Pen EscapeDangerPen = FreezeDashedPen(Color.FromRgb(0xA4, 0x4A, 0x45), 1.1, 4.0, 4.0);
    private static readonly Pen MatCapturedStroke = FreezePen(Color.FromRgb(0xA8, 0x83, 0x4A), 1.0);
    private static readonly Pen MatSelectedStroke = FreezePen(Color.FromRgb(0x7D, 0x5B, 0x27), 1.45);
    private static readonly Pen MatIdleStroke = FreezePen(Color.FromRgb(0xD5, 0xC7, 0xAE), 0.8);
    private static readonly Pen MatHoverStroke = FreezePen(Color.FromRgb(0xB9, 0x9B, 0x69), 0.95);

    private readonly List<PlanetNode> _planets =
    [
        new("Academic", ModelPlanetKind.Academic, null, "学业整理", 0.28, 0.57, 44),
        new("Memory", ModelPlanetKind.Memory, null, "群聊记忆", 0.72, 0.57, 44),
        new("Chat", ModelPlanetKind.Chat, null, "主对话", 0.50, 0.79, 39)
    ];

    private readonly MaterialNode[] _materials =
    [
        new(ModelMaterialKind.Rules, "任务规则", 0.12, 0.36, 26),
        new(ModelMaterialKind.Dedup, "日程/查重", 0.12, 0.74, 25),
        new(ModelMaterialKind.GroupBackground, "群聊背景", 0.29, 0.87, 25),
        new(ModelMaterialKind.QqMessages, "QQ消息", 0.71, 0.87, 25),
        new(ModelMaterialKind.Images, "图片附件", 0.88, 0.76, 24),
        new(ModelMaterialKind.Profile, "整体记忆", 0.88, 0.36, 25),
        new(ModelMaterialKind.ChatHistory, "对话历史", 0.88, 0.56, 25)
    ];

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DrawingGroup _orbitFrame = new();
    private readonly Dictionary<LabelKey, FormattedText> _labels = [];
    private MonitorCanvasState _state;
    private MonitorSelection[] _openDetailTargets = [];
    private MonitorSelection? _hover;
    private Point? _hoverPoint;
    private PlanetNode? _dragPlanet;
    private Point _dragStart;
    private Vector _dragOffset;
    private bool _dragMoved;
    private bool _hasLaidOut;
    private Size _orbitLayoutSize;
    private bool _renderingHooked;
    private bool _orbitIsSettling;
    private TimeSpan? _lastRenderTime;

    // Star glow horizon geometry
    private double _starDepth = 68;
    private double _starArcCx;
    private double _starArcCy;
    private double _starArcR;

    public event Action<MonitorSelection>? SelectionChanged;
    public event Action? EmptySpaceClicked;
    public event Action<bool>? PlanetDragStateChanged;
    public event Action<ModelPlanetKind, string?>? PlanetAbortRequested;
    public event Action<ModelPlanetKind>? PlanetTriggerRequested;
    internal event Action? OrbitLayoutChanged;
    internal event Action? OrbitPositionsChanged;

    internal int PlanetNodeCount => _planets.Count;
    internal int ActivePlanetNodeCount => _planets.Count(p => p.IsActive);

    internal void SetOpenDetailTargets(MonitorSelection[] targets, bool paneClosing = false)
    {
        var wasPaused = MaterialOrbitsPaused;
        _openDetailTargets = targets;
        _detailPaneClosing = paneClosing;
        if (wasPaused != MaterialOrbitsPaused)
        {
            _materialResumeSeconds = 0;
            if (MaterialOrbitsPaused)
            {
                foreach (var material in _materials)
                    material.Vx = material.Vy = 0;
            }
            _orbitIsSettling = _dragMoved || HasMovingNodes();
            UpdateRenderingSubscription();
        }
        InvalidateVisual();
    }

    public ModelMonitorCanvas()
    {
        ClipToBounds = true;
        _state = new MonitorCanvasState(
            "", 0, false, "未选择模型", "待机",
            [
                new("Academic", ModelPlanetKind.Academic, null, "学业整理", false, true, false, 0, "空闲", []),
                new("Memory", ModelPlanetKind.Memory, null, "群聊记忆", false, true, false, 0, "空闲", []),
                new("Chat", ModelPlanetKind.Chat, null, "主对话", false, true, false, 0, "空闲", [])
            ]);
        Loaded += OnOrbitCanvasLoaded;
        Unloaded += OnOrbitCanvasUnloaded;
        IsVisibleChanged += (_, _) => UpdateRenderingSubscription();
        IsHitTestVisibleChanged += (_, _) => UpdateRenderingSubscription();
    }

    private static (double HomeX, double HomeY, double BaseRadius) DefaultHomeFor(ModelPlanetKind kind) => kind switch
    {
        ModelPlanetKind.Academic => (0.28, 0.57, 44.0),
        ModelPlanetKind.Memory => (0.72, 0.57, 44.0),
        _ => (0.50, 0.79, 39.0)
    };

    public void UpdateState(MonitorCanvasState state)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        if (_dragPlanet is { } dragged &&
            !state.Planets.Any(planet => planet.NodeKey == dragged.NodeKey &&
                planet.IsActive == dragged.IsActive && planet.CallId == dragged.CallId))
            ReleaseMouseCapture();

        if (HasSameOrbitLayout(state.Planets))
        {
            for (var i = 0; i < _planets.Count; i++)
                UpdatePlanetVisuals(_planets[i], state.Planets[i]);
        }
        else
        {
            ClearDrawingCaches();
            ReconcileOrbitLayout(state.Planets);
            SyncTargets(immediate: !_hasLaidOut || !SystemParameters.ClientAreaAnimation);
            _orbitIsSettling = HasMovingNodes();
            OrbitLayoutChanged?.Invoke();
        }

        UpdateMaterialShares();
        UpdateRenderingSubscription();
        InvalidateVisual();
    }

    private bool HasSameOrbitLayout(IReadOnlyList<MonitorPlanetVisualState> planets)
    {
        if (_planets.Count != planets.Count) return false;
        for (var i = 0; i < planets.Count; i++)
        {
            var current = _planets[i];
            var incoming = planets[i];
            if (current.NodeKey != incoming.NodeKey || current.Kind != incoming.Kind ||
                current.IsReadingLane != incoming.IsReadingLane ||
                current.IsActive != incoming.IsActive ||
                (incoming.IsActive && CapturedMaterialKinds(current.Materials, current.PreparingMaterial) !=
                    CapturedMaterialKinds(incoming.Materials, incoming.PreparingMaterial)))
                return false;
        }
        return true;
    }

    private static int CapturedMaterialKinds(IReadOnlyList<ModelActivityMaterial> materials, ModelMaterialKind? preparing)
    {
        var kinds = preparing is { } kind ? 1 << (int)kind : 0;
        foreach (var material in materials) kinds |= 1 << (int)material.Kind;
        return kinds;
    }

    private void ReconcileOrbitLayout(IReadOnlyList<MonitorPlanetVisualState> planets)
    {
        var existingByKey = _planets.ToDictionary(p => p.NodeKey, StringComparer.Ordinal);
        var prevByKind = _planets.GroupBy(p => p.Kind).ToDictionary(g => g.Key, g => g.ToArray());
        var next = new List<PlanetNode>(planets.Count);

        var activeTotal = planets.Count(p => p.IsActive);
        var incomingByKindCount = planets.GroupBy(p => p.Kind).ToDictionary(g => g.Key, g => g.Count());
        var seenKindIndex = new Dictionary<ModelPlanetKind, int>();
        foreach (var incoming in planets)
        {
            var (homeX, homeY, baseR) = DefaultHomeFor(incoming.Kind);
            var radius = incoming.IsReadingLane ? baseR
                : incoming.IsActive && activeTotal >= 4 ? Math.Min(baseR, 38.0)
                : incoming.IsActive && activeTotal == 3 ? Math.Min(baseR, 42.0)
                : baseR;
            seenKindIndex.TryGetValue(incoming.Kind, out var sibIdx);
            seenKindIndex[incoming.Kind] = sibIdx + 1;
            var sibTotal = incomingByKindCount[incoming.Kind];

            if (!existingByKey.TryGetValue(incoming.NodeKey, out var node) || node.Kind != incoming.Kind)
            {
                node = new PlanetNode(incoming.NodeKey, incoming.Kind, incoming.CallId, incoming.Name, homeX, homeY, radius);
                // Mitosis / merge animation: spawn cleanly from parent/sibling centroid with a small initial fan so split buds separate cleanly from frame 1!
                if (_hasLaidOut && prevByKind.TryGetValue(incoming.Kind, out var prevSiblings) && prevSiblings.Length > 0)
                {
                    var fanOffset = sibTotal >= 2 ? (sibIdx - (sibTotal - 1) / 2.0) * 34.0 : 0.0;
                    node.X = prevSiblings.Average(p => p.X) + fanOffset;
                    node.Y = prevSiblings.Average(p => p.Y);
                }
                else if (_hasLaidOut)
                {
                    node.X = homeX * ActualWidth;
                    node.Y = homeY * ActualHeight;
                }
            }
            node.Radius = radius;
            UpdatePlanetVisuals(node, incoming);
            next.Add(node);
        }

        if (_dragPlanet is not null && !next.Contains(_dragPlanet))
        {
            var wasDragged = _dragMoved;
            _dragPlanet.Dragging = false;
            _dragPlanet = null;
            _dragMoved = false;
            if (IsMouseCaptured) ReleaseMouseCapture();
            if (wasDragged) PlanetDragStateChanged?.Invoke(false);
        }
        _planets.Clear();
        _planets.AddRange(next);
    }

    private static void UpdatePlanetVisuals(PlanetNode node, MonitorPlanetVisualState state)
    {
        node.CallId = state.CallId;
        node.Name = state.Name;
        node.IsActive = state.IsActive;
        node.IsReadingLane = state.IsReadingLane;
        node.IsEnabled = state.IsEnabled;
        node.IsAlert = state.IsAlert;
        node.ActiveCalls = state.ActiveCallCount;
        node.SubLabel = state.SubLabel;
        node.Materials = state.Materials;
        node.PreparingMaterial = state.PreparingMaterial;
    }

    private void UpdateMaterialShares()
    {
        var bytes = new long[_materials.Length];
        for (var index = 0; index < _materials.Length; index++)
        {
            var material = _materials[index];
            var actualNames = new HashSet<string>(StringComparer.Ordinal);
            material.IsRetainedForWorkflow = false;
            material.ExpandedDedupCount = 0;
            HashSet<string>? expandedIds = material.Kind == ModelMaterialKind.Dedup ? new(StringComparer.Ordinal) : null;
            foreach (var planet in material.CapturedBy)
            {
                var match = planet.Materials.FirstOrDefault(item => item.Kind == material.Kind);
                if (match is null) continue;
                actualNames.Add(match.ShortName);
                bytes[index] += Math.Max(0L, match.Bytes);
                material.IsRetainedForWorkflow |= match.IsRetainedForWorkflow;
                if (expandedIds is not null)
                {
                    foreach (var d in match.DedupItems)
                    {
                        if (d.IsExpandedDetail)
                            expandedIds.Add(string.IsNullOrEmpty(d.ItemId) ? d.Title : d.ItemId);
                    }
                }
            }
            if (expandedIds is not null) material.ExpandedDedupCount = expandedIds.Count;
            material.ShortName = actualNames.Count == 1 ? actualNames.Single() : material.DefaultShortName;
        }
        var shares = ModelMaterialShares.FromBytes(bytes);
        for (var index = 0; index < _materials.Length; index++)
        {
            _materials[index].SharePercent = shares[index];
            _materials[index].HasBytes = bytes[index] > 0;
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ClearDrawingCaches();
        if (ActualWidth > 40 && ActualHeight > 40 && RenderSize != _orbitLayoutSize &&
            _renderWindow?.WindowState != WindowState.Minimized)
        {
            // Snap immediately to the resized viewport on the same layout pass so planets and docked materials never lag behind window resizing.
            _orbitLayoutSize = RenderSize;
            SyncTargets(immediate: true, viewportChanged: true);
            _hasLaidOut = true;
            _orbitIsSettling = false;
            OrbitLayoutChanged?.Invoke();
            InvalidateVisual();
        }
        UpdateRenderingSubscription();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ClearDrawingCaches();
        InvalidateVisual();
    }

    private void ClearDrawingCaches()
    {
        _labels.Clear();
        foreach (var planet in _planets)
            planet.Bundle = null;
    }

    internal (Point Planet, Point Material) GetNodePositions(ModelPlanetKind planet, ModelMaterialKind material)
    {
        var p = _planets.First(x => x.Kind == planet);
        var m = _materials.First(x => x.Kind == material);
        return (new Point(p.X, p.Y), new Point(m.X, m.Y));
    }

    internal Point[] GetActivePlanetPositions() =>
        _planets.Where(p => p.IsActive).Select(p => new Point(p.X, p.Y)).ToArray();

    internal void SettleLayoutForTest()
    {
        SyncTargets(immediate: true);
        _hasLaidOut = true;
        _orbitIsSettling = false;
        OrbitLayoutChanged?.Invoke();
        InvalidateVisual();
    }

    internal (Point Center, double Radius) GetSelectionAnchor(MonitorSelection selection)
    {
        if (FindSelectedPlanet(selection) is { } planet) return (new(planet.X, planet.Y), planet.Radius);
        if (selection.Kind == MonitorSelectionKind.Material && selection.Material is { } material)
        {
            var node = _materials.FirstOrDefault(m => m.Kind == material);
            if (node is not null) return (new(node.X, node.Y), node.Radius);
        }
        return (new(ActualWidth / 2, _starDepth * 0.48), 27);
    }

    private PlanetNode? FindSelectedPlanet(MonitorSelection selection) =>
        selection.Kind == MonitorSelectionKind.Planet && selection.Planet is { } kind
            ? _planets.FirstOrDefault(planet => planet.Kind == kind && planet.CallId == selection.CallId)
                ?? (selection.CallId is null ? _planets.FirstOrDefault(planet => planet.Kind == kind) : null)
            : null;

    internal (Point Center, Rect Footprint, Rect TravelBounds) GetDetailAnchor(MonitorSelection selection)
    {
        if (FindSelectedPlanet(selection) is { } planet)
        {
            var radius = planet.Radius + (planet.IsActive ? NearOrbitOffset : 0) + 1;
            return DetailAnchor(new(planet.X, planet.Y), new(planet.TargetX, planet.TargetY), radius);
        }
        if (selection.Kind == MonitorSelectionKind.Material &&
            _materials.FirstOrDefault(node => node.Kind == selection.Material) is { } material)
        {
            var radius = material.Radius + (material.CapturedBy.Count >= 2 ? 4.5 : 0) + 1;
            var center = new Point(material.X, material.Y);
            var target = MaterialOrbitsPaused || _materialTracks is not null
                ? center : new Point(material.TargetX, material.TargetY);
            var anchor = DetailAnchor(center, target, radius);
            return (center, anchor.Footprint, anchor.TravelBounds);
        }
        var (starCenter, starRadius) = GetSelectionAnchor(selection);
        return DetailAnchor(starCenter, starCenter, starRadius);
    }

    private static (Point Center, Rect Footprint, Rect TravelBounds) DetailAnchor(Point current, Point target, double radius)
    {
        var footprint = new Rect(current.X - radius, current.Y - radius, 2 * radius, 2 * radius);
        var travel = new Rect(current, target);
        travel.Inflate(radius, radius);
        return (target, footprint, travel);
    }

    private void UpdateRenderingSubscription()
    {
        var needFrames = CanRenderOrbitFrames() && ShouldAnimate();
        if (needFrames && !_renderingHooked)
        {
            CompositionTarget.Rendering += OnCompositionRendering;
            _renderingHooked = true;
        }
        else if (!needFrames && _renderingHooked)
        {
            StopRendering();
        }
    }

    private void StopRendering()
    {
        if (!_renderingHooked) return;
        CompositionTarget.Rendering -= OnCompositionRendering;
        _renderingHooked = false;
        _lastRenderTime = null;
        _materialResumeSeconds = 0;
    }

    private bool ShouldAnimate()
    {
        return _state.TotalActiveCalls > 0 || _dragPlanet is not null || _orbitIsSettling || PrepareMaterialOrbits();
    }

    private bool HasMovingNodes()
    {
        foreach (var p in _planets)
        {
            if (Math.Abs(p.TargetX - p.X) > 0.35 || Math.Abs(p.TargetY - p.Y) > 0.35 ||
                Math.Abs(p.Vx) > 1.0 || Math.Abs(p.Vy) > 1.0)
                return true;
        }
        if (MaterialOrbitsPaused || _materialTracks is not null) return false;
        foreach (var m in _materials)
        {
            if (Math.Abs(m.TargetX - m.X) > 0.35 || Math.Abs(m.TargetY - m.Y) > 0.35 ||
                Math.Abs(m.Vx) > 1.0 || Math.Abs(m.Vy) > 1.0)
                return true;
        }
        return false;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs frame) return;
        if (!CanRenderOrbitFrames())
        {
            StopRendering();
            return;
        }
        var minimumInterval = _state.TotalActiveCalls > 0 || _orbitIsSettling || _dragPlanet is not null ? 0.012 : 0.03;
        var seconds = _lastRenderTime is { } last
            ? (frame.RenderingTime - last).TotalSeconds
            : minimumInterval;
        // Drawing every composition event duplicates work on high-refresh displays.
        if (seconds < minimumInterval) return;
        _lastRenderTime = frame.RenderingTime;
        AdvanceMotionFrame(Math.Min(seconds, 0.05));
        if (!ShouldAnimate()) StopRendering();
    }

    internal void AdvanceMotionFrame(double seconds)
    {
        if (seconds <= 0 || !HasVisibleOrbitCanvas()) return;
        var settling = _orbitIsSettling || _dragMoved;
        if (settling)
        {
            StepPhysics(seconds);
            _orbitIsSettling = _dragMoved || HasMovingNodes();
            OrbitPositionsChanged?.Invoke();
            if (!_orbitIsSettling) OrbitLayoutChanged?.Invoke();
        }

        var movingMaterials = PrepareMaterialOrbits();
        if (movingMaterials) StepMaterialOrbits(seconds);
        if ((settling || movingMaterials) && _dragPlanet is null && _hoverPoint is { } point)
            UpdateHover(point);
        if (settling || movingMaterials || _state.TotalActiveCalls > 0)
            DrawOrbitFrame();
    }

    private void LayoutStarHorizon(double w, double h)
    {
        _starDepth = Math.Clamp(h * 0.115, 58, 74);
        var halfChord = Math.Max(w * 0.58, 340);
        _starArcR = (_starDepth * _starDepth + halfChord * halfChord) / (2.0 * _starDepth);
        _starArcCx = w * 0.5;
        _starArcCy = _starDepth - _starArcR;
    }

    private double StarHorizonYAt(double x)
    {
        var dx = x - _starArcCx;
        var inside = Math.Max(0.0, _starArcR * _starArcR - dx * dx);
        return _starArcCy + Math.Sqrt(inside);
    }

    private PlanetNode[] KeepTrefoilSlots(PlanetNode[] activePlanets)
    {
        if (_trefoilPlanets.Length != 3 || _trefoilPlanets.Any(planet => planet.IsReadingLane))
            return activePlanets;

        var remaining = activePlanets.ToList();
        var slots = new PlanetNode?[_trefoilPlanets.Length];
        for (var i = 0; i < slots.Length; i++)
        {
            var previous = _trefoilPlanets[i];
            var match = remaining.Find(planet => planet.NodeKey == previous.NodeKey)
                ?? remaining.Find(planet => previous.CallId is not null && planet.CallId == previous.CallId);
            if (match is null) continue;
            slots[i] = match;
            remaining.Remove(match);
        }
        var replacements = new Queue<PlanetNode>(remaining);
        return slots.Select(planet => planet ?? replacements.Dequeue()).ToArray();
    }

    private void SyncTargets(bool immediate, bool viewportChanged = false)
    {
        ResetMaterialTracks();
        _dockedPairTracks = null;
        _dockedPairGuide = null;
        var w = _orbitLayoutSize.Width > 40 ? _orbitLayoutSize.Width : (ActualWidth > 40 ? ActualWidth : 780);
        var h = _orbitLayoutSize.Height > 40 ? _orbitLayoutSize.Height : (ActualHeight > 40 ? ActualHeight : 600);
        LayoutStarHorizon(w, h);

        var activePlanets = _planets.Where(p => p.IsActive).ToArray();
        var idlePlanets = _planets.Where(p => !p.IsActive).ToArray();
        var readingPlanets = _planets.Where(p => p.IsReadingLane)
            .OrderBy(p => p.NodeKey, StringComparer.Ordinal).ToArray();
        var readingTrefoil = readingPlanets.Length == 3;
        var trefoilPlanets = readingTrefoil ? readingPlanets
            : activePlanets.Length == 3 ? KeepTrefoilSlots(activePlanets) : [];
        var showTrefoil = trefoilPlanets.Length == 3;
        var activeMaterialKinds = activePlanets.Select(p => CapturedMaterialKinds(p.Materials, p.PreparingMaterial)).ToArray();
        var allActiveSharedKinds = activeMaterialKinds.Length is 2 or 3
            ? activeMaterialKinds.Aggregate((common, kinds) => common & kinds)
            : 0;
        var onlyPairSharedMaterials = !showTrefoil && activePlanets.Length == 2 && allActiveSharedKinds != 0 &&
            activeMaterialKinds.All(kinds => kinds == allActiveSharedKinds);
        var threeSharedHosts = activePlanets.Length == 3 && allActiveSharedKinds != 0;
        var pairSharedKinds = threeSharedHosts
            ? (activeMaterialKinds[0] & activeMaterialKinds[1]) |
              (activeMaterialKinds[1] & activeMaterialKinds[2]) |
              (activeMaterialKinds[0] & activeMaterialKinds[2])
            : 0;
        var mixedSharedOrbits = !readingTrefoil && threeSharedHosts &&
            (allActiveSharedKinds & (allActiveSharedKinds - 1)) != 0 &&
            (pairSharedKinds & ~allActiveSharedKinds) != 0 && activeMaterialKinds.Any(kinds => (kinds & ~pairSharedKinds) != 0);
        var triangleBase = Math.Min(420.0, Math.Min(w * 0.48, h * 0.58));
        var triangleTop = Math.Max(_starDepth + 105.0, h * 0.29);
        var triangleHeight = triangleBase * 0.72;
        if (showTrefoil && trefoilPlanets.Select(planet => planet.Kind).Distinct().Count() == 3)
        {
            var materialRadius = _materials.Max(material => material.Radius + MaterialHitPadding);
            var hostRadius = trefoilPlanets.Max(planet => planet.Radius + PlanetHitPadding);
            // The lobes and the radius of a ball following them both need to
            // fit between the horizon and the bottom of the canvas.
            var lobeClearance = hostRadius + 2 * materialRadius + 79;
            var topLimit = _starDepth + 8 + lobeClearance;
            var bottomLimit = h - lobeClearance - 1;
            var mixedHeight = triangleBase * 0.522;
            if (triangleTop + triangleHeight + 16 > bottomLimit && topLimit + mixedHeight <= bottomLimit)
            {
                triangleTop = Math.Max(triangleTop, topLimit);
                triangleHeight = mixedHeight;
            }
        }

        if (showTrefoil)
        {
            for (var i = 0; i < trefoilPlanets.Length; i++)
            {
                var planet = trefoilPlanets[i];
                PlacePlanet(planet, w * 0.50 + (i - 1) * triangleBase / 2,
                    i == 1 ? triangleTop : triangleTop + triangleHeight);
            }
            UpdateTrefoilOrbitGuide(trefoilPlanets, w, h);
        }
        else ClearTrefoilOrbitGuide();

        var otherActive = readingTrefoil ? activePlanets.Where(p => !p.IsReadingLane).ToArray()
            : showTrefoil ? [] : activePlanets;
        var occupiedReadingSlots = readingTrefoil
            ? readingPlanets.Select(p => (Center: new Point(p.TargetX, p.TargetY), Radius: p.Radius + PlanetHitPadding)).ToList()
            : null;
        for (var a = 0; a < otherActive.Length; a++)
        {
            var p = otherActive[a];
            double hx, hy;
            if (readingTrefoil)
            {
                var t = (a / 2) / (double)Math.Max(1, (otherActive.Length - 1) / 2);
                hx = w * (a % 2 == 0 ? 0.14 : 0.86);
                hy = h * (0.45 + 0.27 * t);
            }
            else if (activePlanets.Length == 1)
            {
                hx = p.Kind == ModelPlanetKind.Chat ? w * 0.5 : w * 0.5 + (p.HomeX * w - w * 0.5) * 0.42;
                hy = Math.Max(_starDepth + 136, h * 0.38);
            }
            else if (activePlanets.Length == 2)
            {
                hx = a == 0 ? w * 0.30 : w * 0.70;
                hy = Math.Max(_starDepth + 142, h * 0.40);
            }
            else
            {
                var frac = activePlanets.Length <= 1 ? 0.5 : a / (double)(activePlanets.Length - 1);
                hx = w * (0.15 + 0.70 * frac);
                hy = a % 2 == 1
                    ? Math.Max(_starDepth + 166, h * 0.45)
                    : Math.Max(_starDepth + 134, h * 0.37);
            }

            PlacePlanet(p, hx, hy, occupiedReadingSlots);
        }

        void PlacePlanet(PlanetNode p, double hx, double hy, List<(Point Center, double Radius)>? occupied = null)
        {
            var minPx = p.Radius + 24.0;
            var maxPx = Math.Max(minPx, w - p.Radius - 24.0);
            var minPy = _starDepth + p.Radius + 30.0;
            var maxPy = Math.Max(minPy, h - p.Radius - 36.0);
            var preferred = new Point(hx, hy);
            var bounds = new Rect(new Point(minPx, minPy), new Point(maxPx, maxPy));
            var center = ClampToBounds(preferred, bounds);
            if (occupied is not null)
            {
                var radius = p.Radius + PlanetHitPadding;
                (center, _) = FindUnoccupiedPosition(preferred, bounds, radius, MaterialGap, occupied);
                occupied.Add((center, radius));
            }
            p.TargetX = center.X;
            p.TargetY = center.Y;
            if (immediate && !p.Dragging)
            {
                p.X = p.TargetX; p.Y = p.TargetY; p.Vx = 0; p.Vy = 0;
            }
        }

        var dualSharedKinds = !readingTrefoil && activePlanets.Length == 2 ? allActiveSharedKinds : 0;
        var dualSharedRadius = _materials.Where(material => (dualSharedKinds & (1 << (int)material.Kind)) != 0)
            .Select(material => material.Radius + MaterialHitPadding).DefaultIfEmpty(0).Max();
        var occupiedPlanets = showTrefoil
            ? activePlanets.Concat(trefoilPlanets).Distinct()
                .Select(p => (Center: new Point(p.TargetX, p.TargetY), Radius: p.Radius + PlanetHitPadding)).ToList()
            : null;

        var otherIdle = readingTrefoil ? idlePlanets.Where(p => !p.IsReadingLane).ToArray() : idlePlanets;
        for (var idx = 0; idx < otherIdle.Length; idx++)
        {
            var p = otherIdle[idx];
            double hx = p.HomeX * w;
            double hy = p.HomeY * h;
            // When 3+ active planets occupy the upper-middle stage, idle planets gently step to the lower calm rim
            if (readingTrefoil || activePlanets.Length >= 3)
            {
                var side = showTrefoil ? 0.18 : 0.24;
                hx = otherIdle.Length == 1
                    ? w * 0.50
                    : w * (side + (1 - 2 * side) * (idx / (double)(otherIdle.Length - 1)));
                hy = Math.Max(h * 0.84, h - p.Radius - 48.0);
            }
            var minPx = p.Radius + 24.0;
            var maxPx = Math.Max(minPx, w - p.Radius - 24.0);
            var minPy = _starDepth + p.Radius + 30.0;
            var maxPy = Math.Max(minPy, h - p.Radius - 36.0);
            if (dualSharedRadius > 0)
            {
                // A shared orbit needs room for its lobe and a second material radius past the lobe.
                const double lobePadding = 18.0;
                var lobeRadius = activePlanets.Max(host => host.Radius) + PlanetHitPadding + dualSharedRadius + lobePadding;
                var lowerEdge = activePlanets.Max(host => host.TargetY) + lobeRadius + dualSharedRadius;
                var clearBelow = lowerEdge + p.Radius + PlanetHitPadding;
                var halfHostSeparation = (activePlanets[1].TargetX - activePlanets[0].TargetX) / 2;
                if (halfHostSeparation > lobeRadius && clearBelow <= maxPy)
                    hy = Math.Max(hy, clearBelow);
                else if (onlyPairSharedMaterials && halfHostSeparation > lobeRadius)
                {
                    // In a short viewport, the lower middle stays clear of the two lobes.
                    hx = w * 0.5 + (idx - (otherIdle.Length - 1) / 2.0) * (2 * (p.Radius + PlanetHitPadding) + MaterialGap);
                    hy = maxPy;
                }
            }
            var preferred = new Point(hx, hy);
            var bounds = new Rect(new Point(minPx, minPy), new Point(maxPx, maxPy));
            var center = ClampToBounds(preferred, bounds);
            if (occupiedPlanets is not null)
            {
                var radius = p.Radius + PlanetHitPadding;
                (center, _) = FindUnoccupiedPosition(preferred, bounds, radius, MaterialGap, occupiedPlanets);
                occupiedPlanets.Add((center, radius));
            }
            p.TargetX = center.X;
            p.TargetY = center.Y;
            if (immediate && !p.Dragging)
            {
                p.X = p.TargetX; p.Y = p.TargetY; p.Vx = 0; p.Vy = 0;
            }
        }

        // Determine captured materials per active PlanetNode (supports N sibling split planets sharing the same Kind!)
        foreach (var m in _materials)
        {
            m.CapturedBy.Clear();
            var kind = 1 << (int)m.Kind;
            for (var i = 0; i < activePlanets.Length; i++)
            {
                if ((activeMaterialKinds[i] & kind) != 0)
                    m.CapturedBy.Add(activePlanets[i]);
            }
        }

        var soloBuckets = activePlanets.ToDictionary(p => p.NodeKey, _ => new List<MaterialNode>(), StringComparer.Ordinal);
        var shared = new List<MaterialNode>();
        var idle = new List<MaterialNode>();
        foreach (var m in _materials)
        {
            if (m.CapturedBy.Count == 1)
                soloBuckets[m.CapturedBy[0].NodeKey].Add(m);
            else if (m.CapturedBy.Count >= 2)
                shared.Add(m);
            else
                idle.Add(m);
        }

        // A clear single-host ring can start with all its materials already spaced around it.
        var planetDisks = _planets.Select(p =>
            (Center: new Point(p.TargetX, p.TargetY), Radius: p.Radius + PlanetHitPadding)).ToList();
        foreach (var (nodeKey, list) in soloBuckets)
        {
            if (list.Count == 0) continue;
            var p = activePlanets.First(x => string.Equals(x.NodeKey, nodeKey, StringComparison.Ordinal));
            if (activePlanets.Length == 1 && TryPlaceEvenRing(p, list)) continue;

            double startDeg, endDeg;
            if (shared.Count > 0 && p.TargetX < w * 0.45)
            {
                startDeg = list.Count == 1 ? 155 : 112;
                endDeg = 205;
            }
            else if (shared.Count > 0 && p.TargetX > w * 0.55)
            {
                startDeg = list.Count == 1 ? 25 : -25;
                endDeg = 68;
            }
            else
            {
                startDeg = list.Count <= 2 ? 38 : -12;
                endDeg = list.Count <= 2 ? 142 : 192;
            }

            for (var i = 0; i < list.Count; i++)
            {
                var m = list[i];
                var deg = list.Count == 1
                    ? (startDeg + endDeg) * 0.5
                    : startDeg + (endDeg - startDeg) * (i / (double)(list.Count - 1));
                var rad = deg * Math.PI / 180.0;
                var orbitR = p.Radius + NearOrbitOffset;
                var minMx = m.Radius + 12.0;
                var maxMx = Math.Max(minMx, w - m.Radius - 12.0);
                var minMy = _starDepth + m.Radius + 16.0;
                var maxMy = Math.Max(minMy, h - m.Radius - 32.0);
                m.TargetX = Math.Clamp(p.TargetX + Math.Cos(rad) * orbitR, minMx, maxMx);
                m.TargetY = Math.Clamp(p.TargetY + Math.Sin(rad) * orbitR, minMy, maxMy);
            }
        }

        // Keep the original orbit anchors and idle homes that do not cover another ball's hit area.
        var occupied = planetDisks
            .Concat(_materials.Where(m => m.CapturedBy.Count == 1)
                .Select(m => (Center: new Point(m.TargetX, m.TargetY), Radius: m.Radius + MaterialHitPadding)))
            .ToList();
        if (onlyPairSharedMaterials)
        {
            var hosts = activePlanets.Select(host => new ModelMonitorMaterialOrbits.Body(
                new Point(host.TargetX, host.TargetY), host.Radius + PlanetHitPadding)).ToArray();
            var obstacles = planetDisks.Select(disk => new ModelMonitorMaterialOrbits.Body(disk.Center, disk.Radius)).ToArray();
            var materials = shared.Select(material => new ModelMonitorMaterialOrbits.Material(
                default, material.Radius + MaterialHitPadding, hosts, GetMaterialMotionBounds(material))).ToArray();
            if (ModelMonitorMaterialOrbits.DockSharedPair(materials, hosts, obstacles) is { } docks)
            {
                _dockedPairTracks = new ModelMonitorMaterialOrbits.Track[_materials.Length];
                for (var i = 0; i < shared.Count; i++)
                {
                    var material = shared[i];
                    _dockedPairTracks[Array.IndexOf(_materials, material)] = docks[i];
                    (material.TargetX, material.TargetY) = (docks[i].Rest.X, docks[i].Rest.Y);
                }
                var path = docks[0].Orbit!;
                _dockedPairGuide = CreateOrbitGuide([path.GuidePoints]);
                // Keep idle materials clear of the entire swept band of the moving balls.
                const int intervals = 32;
                var clearance = dualSharedRadius + path.Length / (2 * intervals) + path.SampleError;
                for (var interval = 0; interval < intervals; interval++)
                    occupied.Add((path.PositionAtTurn(interval / (double)intervals), clearance));
            }
        }
        var displaced = new List<(MaterialNode Material, Point Center, Rect Bounds)>();
        foreach (var material in idle)
        {
            var bounds = MaterialBounds(material, topPadding: 24.0);
            var center = ClampToBounds(new Point(material.HomeX * w, material.HomeY * h), bounds);
            if (MaterialClearance(center, material.Radius + MaterialHitPadding, occupied) >= 0)
                ReservePosition(material, center);
            else
                displaced.Add((material, center, bounds));
        }

        var groups = _dockedPairTracks is not null ? [] : shared
            .GroupBy(m => string.Join("|", m.CapturedBy.Select(p => p.NodeKey).OrderBy(k => k, StringComparer.Ordinal))).ToArray();
        var fixedCount = occupied.Count;
        var regularClearance = PlaceRemainingMaterials(compact: false);
        if (regularClearance < 0)
        {
            // Shrink the whitespace before accepting a collision. Anchored balls keep their positions in both attempts.
            var original = _materials.Select(m => (m.TargetX, m.TargetY)).ToArray();
            occupied.RemoveRange(fixedCount, occupied.Count - fixedCount);
            if (PlaceRemainingMaterials(compact: true) < regularClearance)
            {
                for (var i = 0; i < _materials.Length; i++)
                    (_materials[i].TargetX, _materials[i].TargetY) = original[i];
            }
        }

        if (immediate)
        {
            foreach (var material in _materials)
            {
                // Preserve the paused position through state refresh and resize, unless a viewport edge clips it.
                var center = new Point(material.TargetX, material.TargetY);
                if (MaterialOrbitsPaused && _hasLaidOut)
                {
                    center = new Point(material.X, material.Y);
                    if (viewportChanged)
                        center = ClampToBounds(center, GetMaterialMotionBounds(material));
                }
                (material.X, material.Y) = (center.X, center.Y);
                material.Vx = 0;
                material.Vy = 0;
            }
        }

        bool TryPlaceEvenRing(PlanetNode host, List<MaterialNode> materials)
        {
            var center = new Point(host.TargetX, host.TargetY);
            var orbitRadius = host.Radius + NearOrbitOffset;
            var materialRadius = materials.Max(material => material.Radius) + MaterialHitPadding;
            var extent = orbitRadius + materialRadius + 1;
            if (center.X - extent < 0 || center.X + extent > w ||
                center.Y - extent < _starDepth + 8 || center.Y + extent > h)
                return false;
            if (planetDisks.Any(disk => Math.Abs((disk.Center - center).Length - orbitRadius) <
                disk.Radius + materialRadius + 1))
                return false;

            for (var slot = 0; slot < materials.Count; slot++)
            {
                var position = ModelMonitorMaterialOrbits.CircleSlot(center, orbitRadius, slot, materials.Count);
                (materials[slot].TargetX, materials[slot].TargetY) = (position.X, position.Y);
            }
            return true;
        }

        double PlaceRemainingMaterials(bool compact)
        {
            var leastClearance = double.PositiveInfinity;
            foreach (var group in groups)
            {
                var items = group.ToArray();
                var hosts = items[0].CapturedBy;
                var mx = hosts.Average(p => p.TargetX);
                var my = hosts.Average(p => p.TargetY);
                var maxHostY = hosts.Max(p => p.TargetY + p.Radius);
                var step = 2 * (items.Max(m => m.Radius) + MaterialHitPadding) + MaterialGap;
                var pairSide = new Vector();
                if (mixedSharedOrbits && hosts.Count == 2)
                {
                    var third = activePlanets.Single(planet => !hosts.Contains(planet));
                    var axis = new Vector(hosts[1].TargetX - hosts[0].TargetX, hosts[1].TargetY - hosts[0].TargetY);
                    pairSide = new Vector(-axis.Y, axis.X);
                    if (pairSide.LengthSquared > 0)
                    {
                        pairSide.Normalize();
                        if (pairSide * new Vector(mx - third.TargetX, my - third.TargetY) < 0)
                            pairSide = -pairSide;
                        pairSide *= step;
                        // Shift the join away from the crossing near the upper host.
                        if (axis.Y != 0)
                        {
                            axis.Normalize();
                            pairSide += axis * Math.CopySign(MaterialGap, axis.Y);
                        }
                    }
                }
                for (var i = 0; i < items.Length; i++)
                {
                    var material = items[i];
                    var offset = i - (items.Length - 1) / 2.0;
                    var preferred = hosts.Count >= 3
                        ? new Point(mx + offset * step, (threeSharedHosts ? my + 8.0 : maxHostY + 62.0) - Math.Abs(offset) * 6.0)
                        : new Point(mx, my + offset * step + 8.0) + pairSide;
                    Place(material, preferred, MaterialBounds(material, topPadding: 16.0, compact));
                }
            }

            // A blocked idle home yields to the active orbits before looking for a nearby landing spot.
            foreach (var (material, center, bounds) in displaced)
                Place(material, center, compact ? MaterialBounds(material, topPadding: 24.0, compact: true) : bounds);

            return leastClearance;

            void Place(MaterialNode material, Point preferred, Rect bounds)
            {
                var (center, clearance) = FindUnoccupiedPosition(preferred, bounds, material.Radius + MaterialHitPadding,
                    compact ? 0 : MaterialGap, occupied);
                leastClearance = Math.Min(leastClearance, clearance);
                ReservePosition(material, center);
            }
        }

        Rect MaterialBounds(MaterialNode material, double topPadding, bool compact = false)
        {
            // Keep the pointer target inside the viewport and below the star's 8-DIP hit extension.
            var edgePadding = MaterialHitPadding + 1.0;
            var minX = material.Radius + (compact ? edgePadding : 16.0);
            var minY = _starDepth + material.Radius + (compact ? 8.0 + edgePadding : topPadding);
            var bottomPadding = compact ? edgePadding : 34.0;
            return new Rect(new Point(minX, minY), new Point(Math.Max(minX, w - minX),
                Math.Max(minY, h - material.Radius - bottomPadding)));
        }

        void ReservePosition(MaterialNode material, Point center)
        {
            material.TargetX = center.X;
            material.TargetY = center.Y;
            occupied.Add((center, material.Radius + MaterialHitPadding));
        }
    }

    private static Point ClampToBounds(Point point, Rect bounds) =>
        new(Math.Clamp(point.X, bounds.Left, bounds.Right), Math.Clamp(point.Y, bounds.Top, bounds.Bottom));

    private static double MaterialClearance(Point point, double radius, IReadOnlyList<(Point Center, double Radius)> occupied)
    {
        var clearance = double.PositiveInfinity;
        foreach (var obstacle in occupied)
            clearance = Math.Min(clearance, (point - obstacle.Center).Length - (radius + obstacle.Radius));
        return clearance;
    }

    private static (Point Center, double Clearance) FindUnoccupiedPosition(Point preferred, Rect bounds, double radius, double gap,
        IReadOnlyList<(Point Center, double Radius)> occupied)
    {
        var origin = ClampToBounds(preferred, bounds);
        var best = origin;
        var paddedRadius = radius + gap;
        var bestClearance = MaterialClearance(origin, paddedRadius, occupied);
        if (bestClearance >= 0) return (origin, bestClearance + gap);

        // Most conflicts are resolved nearby. Bound the fallback grid even in a very large viewport.
        const double searchRadius = 128.0;
        var nearby = new Rect(origin.X - searchRadius, origin.Y - searchRadius, 2 * searchRadius, 2 * searchRadius);
        nearby.Intersect(bounds);
        var bestDistanceSquared = double.PositiveInfinity;
        Sample(nearby);
        if (bestClearance < 0 || bestDistanceSquared > searchRadius * searchRadius)
            Sample(bounds);
        return (best, bestClearance + gap);

        void Sample(Rect area)
        {
            const double sampleStep = 8.0;
            const int maxIntervalsPerAxis = 64;
            var columns = (int)Math.Clamp(Math.Ceiling(area.Width / sampleStep), 1, maxIntervalsPerAxis);
            var rows = (int)Math.Clamp(Math.Ceiling(area.Height / sampleStep), 1, maxIntervalsPerAxis);
            for (var row = 0; row <= rows; row++)
            {
                for (var column = 0; column <= columns; column++)
                {
                    var sample = new Point(area.Left + area.Width * column / columns,
                        area.Top + area.Height * row / rows);
                    var distanceSquared = (sample - origin).LengthSquared;
                    if (bestClearance >= 0 && distanceSquared >= bestDistanceSquared) continue;

                    // If no free slot exists, keep the point with the greatest tested clearance.
                    var clearance = MaterialClearance(sample, paddedRadius, occupied);
                    if (clearance < 0 && clearance <= bestClearance) continue;
                    best = sample;
                    bestClearance = clearance;
                    bestDistanceSquared = distanceSquared;
                }
            }
        }
    }

    private void StepPhysics(double seconds)
    {
        foreach (var p in _planets)
        {
            if (p.Dragging)
            {
                var follow = 1.0 - Math.Exp(-48.0 * seconds);
                p.X += (p.DragX - p.X) * follow;
                p.Y += (p.DragY - p.Y) * follow;
                p.Vx = 0;
                p.Vy = 0;
            }
            else
            {
                (p.X, p.Vx) = AdvanceSpring(p.X, p.Vx, p.TargetX, 17.0, seconds);
                (p.Y, p.Vy) = AdvanceSpring(p.Y, p.Vy, p.TargetY, 17.0, seconds);
            }
        }

        if (MaterialOrbitsPaused || _materialTracks is not null) return;
        foreach (var m in _materials)
        {
            var x = m.TargetX;
            var y = m.TargetY;
            if (m.CapturedBy.Count > 0)
            {
                // Translate the dock with the moving host, or the midpoint of shared hosts.
                x += m.CapturedBy.Average(host => host.X - host.TargetX);
                y += m.CapturedBy.Average(host => host.Y - host.TargetY);
                var xPadding = m.CapturedBy.Count == 1 ? 12.0 : 16.0;
                var bottomPadding = m.CapturedBy.Count == 1 ? 32.0 : 34.0;
                var minX = m.Radius + xPadding;
                var minY = _starDepth + m.Radius + 16.0;
                // A compact layout may settle closer to the edge than the normal moving-orbit padding.
                x = Math.Clamp(x, Math.Min(minX, m.TargetX), Math.Max(m.TargetX, ActualWidth - minX));
                y = Math.Clamp(y, Math.Min(minY, m.TargetY), Math.Max(m.TargetY, ActualHeight - m.Radius - bottomPadding));
            }
            (m.X, m.Vx) = AdvanceSpring(m.X, m.Vx, x, 17.0, seconds);
            (m.Y, m.Vy) = AdvanceSpring(m.Y, m.Vy, y, 17.0, seconds);
        }
    }

    internal static (double Position, double Velocity) AdvanceSpring(
        double position, double velocity, double target, double response, double seconds)
    {
        var offset = position - target;
        var slope = velocity + response * offset;
        var decay = Math.Exp(-response * seconds);
        return (target + (offset + slope * seconds) * decay,
            (velocity - response * slope * seconds) * decay);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth <= 40 || ActualHeight <= 40) return;
        DrawOrbitFrame();
        dc.DrawDrawing(_orbitFrame);
    }

    private void DrawOrbitFrame()
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 40 || h <= 40) return;

        if (!_hasLaidOut)
        {
            _orbitLayoutSize = RenderSize;
            SyncTargets(immediate: true);
            _hasLaidOut = true;
        }

        // Keep the existing visual and update its drawing. InvalidateVisual would queue Arrange on every frame.
        using var dc = _orbitFrame.Open();
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var timeSec = _clock.Elapsed.TotalSeconds;
        var activePlanets = _planets.Where(p => p.IsActive).ToArray();

        // 1. Flat pale-beige paper background
        dc.DrawRectangle(PaperCanvasBrush, null, new Rect(0, 0, w, h));

        // 2. Version 2 subtle drafting crosshairs
        dc.DrawLine(AxisHairlinePen, new Point(w * 0.5, _starDepth * 0.8), new Point(w * 0.5, h - 32));
        dc.DrawLine(AxisHairlinePen, new Point(28, h * 0.54), new Point(w - 28, h * 0.54));

        // 3. Top Model Star — luminous warm glow horizon with NO harsh solid stroke outline
        DrawStarGlowHorizon(dc, w, timeSec, dpi);

        // 4. Dashed orbit guides.
        DrawMaterialOrbitGuides(dc, activePlanets);

        // 5. Gold filament bundles from the star to each active planet
        foreach (var p in activePlanets)
        {
            DrawPinchedGoldBundle(dc, p, w, activePlanets.Length, timeSec);
        }

        // 6. Drag feedback (escape ring for active planets, trigger approach hint for idle enabled planets)
        if (_dragPlanet is { Dragging: true } dp && _dragMoved)
        {
            if (dp.CanAbort)
            {
                var escaping = IsBeyondEscapeRadius(dp);
                var origin = _dragStart + _dragOffset;
                dc.DrawEllipse(null, escaping ? EscapeDangerPen : EscapeNormalPen,
                    origin, EscapeDragRadius, EscapeDragRadius);
                DrawCenteredText(dc, escaping ? "松手即中止" : "拖出此圈可中止",
                    escaping ? SerifSemiBold : SerifRegular, 11.5, escaping ? InkAlert : InkGold,
                    escaping ? dp.X : origin.X, escaping ? dp.Y + dp.Radius + 15 : origin.Y - EscapeDragRadius - 14, dpi);
            }
            else if (!dp.IsActive && dp.IsEnabled)
            {
                var nearStar = dp.DragY - StarHorizonYAt(dp.DragX) < 125.0;
                DrawCenteredText(dc, nearStar ? "松手即触发" : "拖向顶部可触发",
                    nearStar ? SerifSemiBold : SerifRegular, 11.0, nearStar ? InkGold : InkMuted,
                    dp.X, dp.Y + dp.Radius + 15, dpi);
            }
        }

        // 7. Feature Core Planets (Version 2 flat deep-beige + double fine gold rings)
        foreach (var p in _planets)
        {
            DrawPlanetNode(dc, p, timeSec, dpi);
        }

        // 8. Material Planets (flat deep-beige circles with inner text, zero connecting lines)
        foreach (var m in _materials)
        {
            DrawMaterialNode(dc, m, dpi);
        }
    }

    private void DrawStarGlowHorizon(DrawingContext dc, double w, double timeSec, double dpi)
    {
        var active = _state.TotalActiveCalls > 0;
        var alert = _state.IsRateLimited;
        var breath = active ? 0.5 + 0.5 * Math.Sin(timeSec * 1.9) : 0.0;

        // Wide atmospheric glow dome flush against y = 0, feathering cleanly into #FAF6F0 (no solid border stroke!)
        var outerRx = w * 0.64;
        var outerRy = _starDepth * (active ? 2.45 + breath * 0.14 : 2.15);
        var center = new Point(w * 0.5, -_starDepth * 0.55);

        RadialGradientBrush outerGlow;
        if (alert)
        {
            outerGlow = new RadialGradientBrush
            {
                Center = new Point(0.5, 0.5),
                GradientOrigin = new Point(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5
            };
            outerGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0xCC, 0xEC, 0xCF, 0xCA), 0.0));
            outerGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0x88, 0xF1, 0xDD, 0xD9), 0.45));
            outerGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0x28, 0xF5, 0xE7, 0xE3), 0.78));
            outerGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFA, 0xF6, 0xF0), 1.0));
        }
        else if (active)
        {
            var peakAlpha = (byte)(0xD8 + (int)(breath * 0x16));
            outerGlow = new RadialGradientBrush
            {
                Center = new Point(0.5, 0.5),
                GradientOrigin = new Point(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5
            };
            outerGlow.GradientStops.Add(new GradientStop(Color.FromArgb(peakAlpha, 0xE2, 0xCC, 0xA4), 0.0));
            outerGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0xA6, 0xEB, 0xDC, 0xBE), 0.42));
            outerGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0x42, 0xF3, 0xE9, 0xD6), 0.75));
            outerGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFA, 0xF6, 0xF0), 1.0));
        }
        else
        {
            outerGlow = new RadialGradientBrush
            {
                Center = new Point(0.5, 0.5),
                GradientOrigin = new Point(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5
            };
            outerGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0xB8, 0xEB, 0xDF, 0xC8), 0.0));
            outerGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0x68, 0xF2, 0xE9, 0xD9), 0.52));
            outerGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFA, 0xF6, 0xF0), 1.0));
        }
        outerGlow.Freeze();
        dc.DrawEllipse(outerGlow, null, center, outerRx, outerRy);

        // Subtle inner luminous crown at top center to give soft depth without any hard rim line
        var innerRx = w * 0.34;
        var innerRy = _starDepth * 1.38;
        var innerGlow = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        var coreColor = alert
            ? Color.FromArgb(0x74, 0xDE, 0xB3, 0xAC)
            : active
                ? Color.FromArgb(0x88, 0xD8, 0xBB, 0x86)
                : Color.FromArgb(0x52, 0xE4, 0xD4, 0xB5);
        innerGlow.GradientStops.Add(new GradientStop(coreColor, 0.0));
        innerGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFA, 0xF6, 0xF0), 1.0));
        innerGlow.Freeze();
        dc.DrawEllipse(innerGlow, null, new Point(w * 0.5, -_starDepth * 0.25), innerRx, innerRy);

        // Model typography inside the luminous top horizon (Model Name on line 1, status on line 2)
        var textY = _starDepth * 0.46;
        DrawCenteredText(dc, _state.StarHeadline, SerifSemiBold, 14.0,
            alert ? InkAlert : InkMain, w * 0.5, textY - 8, dpi);
        DrawCenteredText(dc, _state.StarSubtitle, SerifRegular, 11.2,
            alert ? InkAlertSub : InkStarSub, w * 0.5, textY + 10, dpi);
    }

    private void DrawPinchedGoldBundle(DrawingContext dc, PlanetNode planet, double w, int activeCount, double timeSec)
    {
        var key = new BundleKey(w, _starDepth, new Point(planet.X, planet.Y), planet.Radius, activeCount);
        var bundle = planet.Bundle;
        if (bundle is null || bundle.Key != key)
        {
            bundle = new PinchedBundle(key, BuildBundleStrands(planet, w, activeCount));
            if (activeCount <= MaximumCachedBundles && !planet.Dragging) planet.Bundle = bundle;
            else planet.Bundle = null;
        }

        for (var i = 0; i < bundle.Strands.Length; i++)
        {
            var strand = bundle.Strands[i];
            dc.DrawGeometry(null, strand.Pen, strand.Geometry);

            // Keep the motion on three rays so the flow reads as a direction, with fewer paths to redraw.
            if (strand.GlintSpeed > 0) DrawBundleGlint(dc, strand, i, timeSec);
        }
    }

    private BundleStrand[] BuildBundleStrands(PlanetNode planet, double w, int activeCount)
    {
        const double halfCount = (BundleStrandCount - 1) / 2.0;

        // Top anchor tracks planet horizontally so bundles flow organically from the luminous horizon without colliding
        var trackFactor = activeCount >= 3 ? 0.78 : activeCount == 2 ? 0.72 : 0.54;
        var topCenterX = _starArcCx + (planet.X - _starArcCx) * trackFactor;
        var topCenterY = StarHorizonYAt(topCenterX) - 10.0;

        var botCenterAngle = Math.Atan2(topCenterY - planet.Y, topCenterX - planet.X);
        var botCenterX = planet.X + Math.Cos(botCenterAngle) * (planet.Radius + 1.0);
        var botCenterY = planet.Y + Math.Sin(botCenterAngle) * (planet.Radius + 1.0);

        var dxAxis = botCenterX - topCenterX;
        var dyAxis = botCenterY - topCenterY;
        var spanLen = Math.Max(1.0, double.Hypot(dxAxis, dyAxis));
        var axisX = dxAxis / spanLen;
        var axisY = dyAxis / spanLen;
        // Rightward unit normal perpendicular to downward axis: guarantees s=-1..+1 stay monotonically ordered
        var perpX = axisY;
        var perpY = -axisX;

        const double waistT = 0.52;
        var waistCx = topCenterX + dxAxis * waistT;
        var waistCy = topCenterY + dyAxis * waistT;

        // Wide, natural fan along the Star horizon without multi-bundle overlap
        var topHalfSpread = activeCount >= 3
            ? Math.Clamp(w * 0.095, 58.0, 92.0)
            : activeCount == 2
                ? Math.Clamp(w * 0.135, 80.0, 122.0)
                : Math.Clamp(w * 0.22, 116.0, 192.0);
        const double botHalfAngle = 0.74;
        const double waistHalfWidth = 11.0;

        var hTop = spanLen * 0.27;
        var hMid = spanLen * 0.21;
        var hBot = spanLen * 0.23;

        var strands = new BundleStrand[BundleStrandCount];
        for (var i = 0; i < strands.Length; i++)
        {
            var s = (i - halfCount) / halfCount; // -1 (left) .. +1 (right)
            var absS = Math.Abs(s);
            // Gentle non-linear spread makes outer rays open wider and breathe naturally into the Star glow
            var sWide = Math.Sign(s) * Math.Pow(absS, 0.88);

            var sx = topCenterX + sWide * topHalfSpread;
            var sy = Math.Max(8.0, StarHorizonYAt(sx) - 18.0 + absS * 12.0);

            var wx = waistCx + perpX * (s * waistHalfWidth);
            var wy = waistCy + perpY * (s * waistHalfWidth);

            var endAngle = botCenterAngle + s * botHalfAngle;
            var ex = planet.X + Math.Cos(endAngle) * (planet.Radius + 1.0);
            var ey = planet.Y + Math.Sin(endAngle) * (planet.Radius + 1.0);
            var planetNx = Math.Cos(endAngle);
            var planetNy = Math.Sin(endAngle);

            var p0 = new Point(sx, sy);
            // Slight outward splay near the luminous top horizon, smoothly gathering along axis into the waist
            var topFlareX = perpX * (sWide * 18.0);
            var c1 = new Point(sx + axisX * hTop + topFlareX * 0.25, sy + axisY * hTop);
            var c2 = new Point(wx - axisX * hMid, wy - axisY * hMid);
            var pw = new Point(wx, wy);
            var c3 = new Point(wx + axisX * hMid, wy + axisY * hMid);
            var c4 = new Point(
                ex + (planetNx * 0.22 - axisX * 0.78) * hBot,
                ey + (planetNy * 0.22 - axisY * 0.78) * hBot);
            var p3 = new Point(ex, ey);

            // Base fine gold strand: top end softly feathers out of the Star glow (zero abrupt cutoff!)
            var baseAlpha = (byte)Math.Clamp((0.56 - absS * 0.30) * 255.0, 32, 160);
            var strokeWidth = 0.96 - absS * 0.32;

            var strandBrush = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = p0,
                EndPoint = p3
            };
            strandBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xA8, 0x83, 0x4A), 0.0));
            strandBrush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(baseAlpha * 0.72), 0xA8, 0x83, 0x4A), 0.16));
            strandBrush.GradientStops.Add(new GradientStop(Color.FromArgb(baseAlpha, 0xA8, 0x83, 0x4A), 0.55));
            strandBrush.GradientStops.Add(new GradientStop(Color.FromArgb(baseAlpha, 0xA8, 0x83, 0x4A), 1.0));
            strandBrush.Freeze();

            var strandPen = new Pen(strandBrush, strokeWidth)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            strandPen.Freeze();

            var geo = new StreamGeometry();
            using (var gc = geo.Open())
            {
                gc.BeginFigure(p0, isFilled: false, isClosed: false);
                gc.BezierTo(c1, c2, pw, isStroked: true, isSmoothJoin: true);
                gc.BezierTo(c3, c4, p3, isStroked: true, isSmoothJoin: true);
            }
            geo.Freeze();
            strands[i] = new BundleStrand(strandPen, geo, p0, c1, c2, pw, c3, c4, p3,
                i % 3 == 1 ? 0.30 + (1.0 - absS) * 0.12 : 0.0);
        }
        return strands;
    }

    private static void DrawBundleGlint(DrawingContext dc, BundleStrand strand, int index, double timeSec)
    {
        var headU = (timeSec * strand.GlintSpeed + index * 0.19) % 1.0;
        var tailU = Math.Max(0.0, headU - 0.14);
        if (headU <= 0.08 || tailU >= 0.98) return;

        Point PointAt(double u) => EvalBundle(strand.Start, strand.FirstControl, strand.SecondControl,
            strand.Waist, strand.ThirdControl, strand.FourthControl, strand.End, u);

        var edgeFade = Math.Clamp(Math.Min((headU - 0.08) / 0.15, (1.0 - headU) / 0.18), 0.0, 1.0);
        var ptTail = PointAt(tailU);
        var ptHead = PointAt(headU);
        var glintBrush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = ptTail,
            EndPoint = ptHead
        };
        glintBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xA0, 0x79, 0x3C), 0.0));
        glintBrush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(0xD8 * edgeFade), 0x9B, 0x73, 0x34), 1.0));
        glintBrush.Freeze();

        var glintPen = new Pen(glintBrush, strand.Pen.Thickness + 0.45)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        glintPen.Freeze();

        var glintGeo = new StreamGeometry();
        using (var ggc = glintGeo.Open())
        {
            ggc.BeginFigure(ptTail, isFilled: false, isClosed: false);
            const int segSteps = 8;
            for (var k = 1; k <= segSteps; k++)
            {
                var u = tailU + (headU - tailU) * (k / (double)segSteps);
                ggc.LineTo(PointAt(u), isStroked: true, isSmoothJoin: true);
            }
        }
        glintGeo.Freeze();
        dc.DrawGeometry(null, glintPen, glintGeo);

        var tipBrush = new SolidColorBrush(Color.FromArgb((byte)(0xDF * edgeFade), 0x92, 0x6C, 0x30));
        tipBrush.Freeze();
        dc.DrawEllipse(tipBrush, null, ptHead, 1.35, 1.35);
    }

    private bool MatchesPlanetNode(MonitorSelection sel, PlanetNode p) =>
        sel.Kind == MonitorSelectionKind.Planet &&
        sel.Planet == p.Kind &&
        (!sel.IsLocalChat || p.CallId is null || !_planets.Any(node => node.Kind == p.Kind && node.CallId is null)) &&
        (sel.CallId is null || string.Equals(sel.CallId, p.CallId, StringComparison.Ordinal));

    private void DrawPlanetNode(DrawingContext dc, PlanetNode p, double timeSec, double dpi)
    {
        var hasOpenDetail = false;
        foreach (var target in _openDetailTargets)
        {
            if (!MatchesPlanetNode(target, p)) continue;
            hasOpenDetail = true;
            break;
        }
        var isHov = _hover is { } h && MatchesPlanetNode(h, p);

        var fill = p.IsAlert ? PlanetAlertFill : p.IsActive ? PlanetActiveFill : PlanetIdleFill;
        var stroke = p.IsAlert
            ? PlanetAlertStroke
            : hasOpenDetail
                ? PlanetSelectedStroke
                : p.IsActive
                    ? PlanetActiveStroke
                    : isHov ? PlanetHoverStroke : PlanetIdleStroke;

        var center = new Point(p.X, p.Y);
        dc.DrawEllipse(fill, stroke, center, p.Radius, p.Radius);

        // Version 2 signature inner fine gold circle on active planets
        if (p.IsActive)
        {
            dc.DrawEllipse(null, PlanetInnerGoldRing, center, p.Radius - 4.5, p.Radius - 4.5);

            // Subtle steady perimeter progress arc (replaces fuzzy glow halo)
            var startA = (timeSec * 0.9) % (Math.PI * 2.0);
            var endA = startA + 1.05;
            var arcR = p.Radius + 3.5;
            var pStart = new Point(p.X + Math.Cos(startA) * arcR, p.Y + Math.Sin(startA) * arcR);
            var pEnd = new Point(p.X + Math.Cos(endA) * arcR, p.Y + Math.Sin(endA) * arcR);
            var arcGeo = new StreamGeometry();
            using (var gc = arcGeo.Open())
            {
                gc.BeginFigure(pStart, isFilled: false, isClosed: false);
                gc.ArcTo(pEnd, new Size(arcR, arcR), 0, isLargeArc: false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
            }
            arcGeo.Freeze();
            dc.DrawGeometry(null, ProgressArcPen, arcGeo);
        }

        DrawCenteredText(dc, p.Name, SerifSemiBold, 13.5,
            p.IsAlert ? InkAlert : InkMain, p.X, p.Y - 7.5, dpi);
        DrawCenteredText(dc, p.SubLabel, SerifRegular, 10.8,
            p.IsAlert ? InkAlertSub : (p.IsActive ? InkGold : InkMuted), p.X, p.Y + 10.5, dpi);
    }

    private void DrawMaterialNode(DrawingContext dc, MaterialNode m, double dpi)
    {
        var captured = m.CapturedBy.Count > 0;
        var shared = m.CapturedBy.Count >= 2;
        var hasOpenDetail = false;
        foreach (var target in _openDetailTargets)
        {
            if (target.Kind != MonitorSelectionKind.Material || target.Material != m.Kind) continue;
            hasOpenDetail = true;
            break;
        }
        var isHov = _hover is { Kind: MonitorSelectionKind.Material } h && h.Material == m.Kind;

        var center = new Point(m.X, m.Y);
        if (shared)
        {
            dc.DrawEllipse(null, LagrangeDashedPen, center, m.Radius + 4.5, m.Radius + 4.5);
        }
        else if (captured && m.Kind == ModelMaterialKind.Dedup && m.ExpandedDedupCount > 0)
        {
            dc.DrawEllipse(null, PlanetInnerGoldRing, center, m.Radius + 3.5, m.Radius + 3.5);
        }

        var fill = captured ? MatCapturedFill : MatIdleFill;
        var stroke = hasOpenDetail
            ? MatSelectedStroke
            : captured
                ? MatCapturedStroke
                : isHov ? MatHoverStroke : MatIdleStroke;
        dc.DrawEllipse(fill, stroke, center, m.Radius, m.Radius);

        if (captured)
        {
            DrawCenteredText(dc, m.ShortName, SerifSemiBold, 10.5,
                hasOpenDetail ? InkSelected : InkMain, m.X, m.Y - 5.5, dpi);
            string detail;
            bool isMono = false;
            if (m.Kind == ModelMaterialKind.Dedup && m.ExpandedDedupCount > 0)
            {
                detail = $"展开{m.ExpandedDedupCount}项";
            }
            else if (shared)
            {
                detail = "共享";
            }
            else if (m.SharePercent > 0)
            {
                detail = $"{m.SharePercent}%";
                isMono = true;
            }
            else if (m.HasBytes)
            {
                detail = "<1%";
                isMono = true;
            }
            else
            {
                detail = m.IsRetainedForWorkflow ? "本批材料" : "准备中";
            }
            DrawCenteredText(dc, detail, isMono ? MonoRegular : SerifRegular, isMono ? 9.5 : 9.8,
                InkGold, m.X, m.Y + 8.5, dpi);
        }
        else
        {
            DrawCenteredText(dc, m.ShortName, SerifRegular, 10.5,
                hasOpenDetail ? InkSelected : InkMuted, m.X, m.Y + 0.5, dpi);
        }
    }

    // ===================== Pointer Interaction =====================
    internal MonitorSelection? GetSelectionAt(Point point) => HitTestTarget(point, out _);

    private MonitorSelection? HitTestTarget(Point pt, out PlanetNode? hitPlanet)
    {
        hitPlanet = null;
        if (pt.Y <= StarHorizonYAt(pt.X) + 8.0)
            return new MonitorSelection(MonitorSelectionKind.Star);
        foreach (var p in _planets)
        {
            if (p.IsReadingLane && p.CallId is null) continue;
            if (double.Hypot(pt.X - p.X, pt.Y - p.Y) <= p.Radius + PlanetHitPadding)
            {
                hitPlanet = p;
                return BuildPlanetSelection(p);
            }
        }
        foreach (var m in _materials)
        {
            if (double.Hypot(pt.X - m.X, pt.Y - m.Y) <= m.Radius + MaterialHitPadding)
                return new MonitorSelection(MonitorSelectionKind.Material, Material: m.Kind);
        }
        return null;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var pt = e.GetPosition(this);
        var hit = HitTestTarget(pt, out var planet);
        if (hit is null)
        {
            EmptySpaceClicked?.Invoke();
            return;
        }

        if (planet is not null)
        {
            _dragPlanet = planet;
            _dragStart = pt;
            _dragOffset = new Point(planet.X, planet.Y) - pt;
            _dragMoved = false;
            planet.Dragging = true;
            planet.DragX = planet.X;
            planet.DragY = planet.Y;
            if (!CaptureMouse())
            {
                planet.Dragging = false;
                _dragPlanet = null;
            }
            UpdateRenderingSubscription();
        }
        else
        {
            SelectionChanged?.Invoke(hit.Value);
        }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pt = e.GetPosition(this);
        if (_dragPlanet is { } planet)
        {
            SetDragTarget(planet, pt);
            InvalidateVisual();
            return;
        }

        _hoverPoint = pt;
        if (UpdateHover(pt)) InvalidateVisual();
    }

    private bool UpdateHover(Point pointer)
    {
        var next = GetSelectionAt(pointer);
        if (_hover == next) return false;
        _hover = next;
        Cursor = next is not null ? Cursors.Hand : Cursors.Arrow;
        return true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragPlanet is null) return;

        var planet = _dragPlanet;
        SetDragTarget(planet, e.GetPosition(this));
        var wasDragged = _dragMoved;
        planet.Dragging = false;
        _dragPlanet = null;
        _dragMoved = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (wasDragged) PlanetDragStateChanged?.Invoke(false);

        if (wasDragged)
        {
            var distToStar = planet.DragY - StarHorizonYAt(planet.DragX);
            if (planet.CanAbort && IsBeyondEscapeRadius(planet))
            {
                PlanetAbortRequested?.Invoke(planet.Kind, planet.CallId);
            }
            else if (!planet.IsActive && planet.IsEnabled && distToStar < 125.0)
            {
                PlanetTriggerRequested?.Invoke(planet.Kind);
            }
        }

        if (!wasDragged)
        {
            SelectionChanged?.Invoke(BuildPlanetSelection(planet));
        }
        UpdateRenderingSubscription();
        InvalidateVisual();
        e.Handled = true;
    }

    private MonitorSelection BuildPlanetSelection(PlanetNode planet)
    {
        var split = _planets.Count(p => p.Kind == planet.Kind) > 1;
        return new(MonitorSelectionKind.Planet, Planet: planet.Kind, CallId: split ? planet.CallId : null,
            IsLocalChat: split && planet.Kind == ModelPlanetKind.Chat && planet.CallId is null);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_dragPlanet is not { } planet) return;
        var wasDragged = _dragMoved;
        planet.Dragging = false;
        _dragPlanet = null;
        _dragMoved = false;
        if (wasDragged) PlanetDragStateChanged?.Invoke(false);
        UpdateRenderingSubscription();
        InvalidateVisual();
    }

    private void SetDragTarget(PlanetNode planet, Point pointer)
    {
        if ((pointer - _dragStart).Length <= 6.0 && !_dragMoved) return;
        var started = !_dragMoved;
        _dragMoved = true;
        var desired = pointer + _dragOffset;
        planet.DragX = Math.Clamp(desired.X, 54.0, Math.Max(54.0, ActualWidth - 54.0));
        planet.DragY = Math.Clamp(desired.Y, _starDepth + 44.0, Math.Max(_starDepth + 44.0, ActualHeight - 54.0));
        if (started)
        {
            ResetMaterialTracks();
            _orbitIsSettling = true;
            PlanetDragStateChanged?.Invoke(true);
        }
    }

    private bool IsBeyondEscapeRadius(PlanetNode planet) =>
        (new Point(planet.DragX, planet.DragY) - (_dragStart + _dragOffset)).Length > EscapeDragRadius;

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverPoint = null;
        if (_hover is not null)
        {
            _hover = null;
            Cursor = Cursors.Arrow;
            InvalidateVisual();
        }
    }

    // ===================== Geometry & Typography Helpers =====================
    private static Point EvalBundle(Point p0, Point c1, Point c2, Point pw, Point c3, Point c4, Point p3, double u)
    {
        return u <= 0.5
            ? CubicBezier(p0, c1, c2, pw, u * 2.0)
            : CubicBezier(pw, c3, c4, p3, (u - 0.5) * 2.0);
    }

    private static Point CubicBezier(Point p0, Point p1, Point p2, Point p3, double t)
    {
        var u = 1.0 - t;
        var uu = u * u;
        var tt = t * t;
        var uuu = uu * u;
        var ttt = tt * t;
        return new Point(
            uuu * p0.X + 3.0 * uu * t * p1.X + 3.0 * u * tt * p2.X + ttt * p3.X,
            uuu * p0.Y + 3.0 * uu * t * p1.Y + 3.0 * u * tt * p2.Y + ttt * p3.Y);
    }

    private void DrawCenteredText(DrawingContext dc, string text, Typeface typeface, double size,
        Brush brush, double cx, double cy, double dpi)
    {
        if (string.IsNullOrEmpty(text)) return;
        var culture = CultureInfo.CurrentUICulture;
        var canCache = brush.IsFrozen && text.Length <= MaximumCachedLabelLength;
        var key = new LabelKey(text, typeface, size, brush, dpi, culture);
        if (!canCache || !_labels.TryGetValue(key, out var ft))
        {
            ft = new FormattedText(text, culture, FlowDirection.LeftToRight, typeface, size, brush, dpi);
            if (canCache)
            {
                if (_labels.Count >= MaximumCachedLabels) _labels.Clear();
                _labels.Add(key, ft);
            }
        }
        dc.DrawText(ft, new Point(cx - ft.Width * 0.5, cy - ft.Height * 0.5));
    }

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Pen FreezePen(Color color, double thickness)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    private static Pen FreezeDashedPen(Color color, double thickness, double dash, double gap)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness)
        {
            DashStyle = new DashStyle([dash, gap], 0),
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();
        return pen;
    }
}
