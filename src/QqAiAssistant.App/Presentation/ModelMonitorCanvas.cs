using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using QqAiAssistant.App.Services;
using Orbits = QqAiAssistant.App.Presentation.ModelMonitorMaterialOrbits;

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
/// - Concurrent calls retain independent selectable centers and shared material guides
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
        public double BaseRadius { get; set; } = radius;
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
        public double BaseRadius { get; } = radius;
        public double Radius { get; set; } = radius;
        public double X { get; set; }
        public double Y { get; set; }
        public double TargetX { get; set; }
        public double TargetY { get; set; }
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
            _materialOrbitSeconds = 0;
            SyncTargets();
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
        var next = new List<PlanetNode>(planets.Count);

        var activeTotal = planets.Count(p => p.IsActive);
        foreach (var incoming in planets)
        {
            var (homeX, homeY, baseR) = DefaultHomeFor(incoming.Kind);
            var radius = incoming.IsReadingLane ? baseR
                : incoming.IsActive && activeTotal >= 4 ? Math.Min(baseR, 38.0)
                : incoming.IsActive && activeTotal == 3 ? Math.Min(baseR, 42.0)
                : baseR;
            if (!existingByKey.TryGetValue(incoming.NodeKey, out var node) || node.Kind != incoming.Kind)
                node = new PlanetNode(incoming.NodeKey, incoming.Kind, incoming.CallId, incoming.Name, homeX, homeY, radius);
            node.BaseRadius = radius;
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
            SyncTargets();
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
        SyncTargets();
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
            var radius = planet.Radius + (planet.IsActive ? NearOrbitOffset * _orbitScale : 0) + 1;
            return DetailAnchor(new(planet.X, planet.Y), new(planet.TargetX, planet.TargetY), radius);
        }
        if (selection.Kind == MonitorSelectionKind.Material &&
            _materials.FirstOrDefault(node => node.Kind == selection.Material) is { } material)
        {
            var radius = material.Radius + (material.CapturedBy.Count >= 2 ? 4.5 * _orbitScale : 0) + 1;
            var center = new Point(material.X, material.Y);
            return DetailAnchor(center, center, radius);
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
        // A slow frame must not stretch the orbit's one-minute period.
        AdvanceMotionFrame(seconds);
        if (!ShouldAnimate()) StopRendering();
    }

    internal void AdvanceMotionFrame(double seconds)
    {
        if (seconds <= 0 || !HasVisibleOrbitCanvas()) return;
        var settling = _orbitIsSettling || _dragMoved;
        if (settling)
        {
            StepPhysics(Math.Min(seconds, 0.05));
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
        _starDepth = Math.Min(Math.Clamp(h * 0.115, 58, 74), h * 0.35 - 8);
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

    private double _orbitScale = 1;

    internal Orbits.Dock? GetMaterialDock(ModelMaterialKind kind) =>
        _materialTracks?[Array.FindIndex(_materials, material => material.Kind == kind)];

    private void SyncTargets()
    {
        var w = _orbitLayoutSize.Width > 40 ? _orbitLayoutSize.Width : (ActualWidth > 40 ? ActualWidth : 780);
        var h = _orbitLayoutSize.Height > 40 ? _orbitLayoutSize.Height : (ActualHeight > 40 ? ActualHeight : 600);
        LayoutStarHorizon(w, h);

        var active = _planets.Where(p => p.IsActive).ToArray();
        var lanes = _planets.Where(p => p.IsReadingLane).OrderBy(p => p.NodeKey, StringComparer.Ordinal).ToArray();
        // An empty reading lane keeps its lobe until the read run ends, but
        // does not participate in any material's actual capture set.
        PlanetNode[] hosts = lanes.Length == 3 ? [.. lanes, .. active.Where(p => !p.IsReadingLane)]
            : active.Length == 3 ? KeepTrefoilSlots(active) : active;
        var idle = _planets.Except(hosts).ToArray();
        var masks = active.Select(p => CapturedMaterialKinds(p.Materials, p.PreparingMaterial)).ToArray();
        foreach (var material in _materials)
        {
            material.CapturedBy.Clear();
            for (var i = 0; i < active.Length; i++)
                if ((masks[i] & (1 << (int)material.Kind)) != 0) material.CapturedBy.Add(active[i]);
        }

        var top = _starDepth + 8;
        var height = Math.Max(1, h - top);
        var span = Math.Min(420, Math.Min(w * 0.48, height * 0.66));
        var baseY = top + height * 0.5 + span * 0.36;
        var pairY = Math.Min(top + height * 0.40, Math.Max(top + Math.Min(126, height * 0.32), h * 0.57 - 172));
        var pairOffset = Math.Min(w * 0.20, height * 0.65);
        Point[] centers = hosts.Length switch
        {
            0 => [],
            1 => [new(w * (0.5 + (hosts[0].HomeX - 0.5) * 0.42), top + height * 0.40)],
            2 => [new(w / 2 - pairOffset, pairY), new(w / 2 + pairOffset, pairY)],
            _ => [new((w - span) / 2, baseY), new(w / 2, baseY - span * 0.72), new((w + span) / 2, baseY)]
        };
        if (centers.Length == 3)
        {
            _trefoilPlanets = hosts[..3];
            if (_readingOrbit is null || _guideLeft != centers[0] || _guideSpan != span)
            {
                _guideLeft = centers[0];
                _guideSpan = span;
                _readingOrbit = Orbits.Trefoil(_guideLeft, span);
                _readingOrbitGuide = CreateOrbitGuide([_readingOrbit.GuidePoints]);
            }
        }
        else
        {
            _trefoilPlanets = [];
            _readingOrbit = null;
            _readingOrbitGuide = null;
        }

        // More than three simultaneous calls share three spatial groups. Keep
        // each call visible, independently selectable and in the byte totals.
        var clusters = new Dictionary<PlanetNode, int>();
        var clusterSize = (hosts.Length + 2) / 3;
        for (var i = 0; i < hosts.Length; i++)
        {
            var cluster = i % 3;
            clusters[hosts[i]] = cluster;
            var members = (hosts.Length - 1 - cluster) / 3 + 1;
            var center = centers[cluster];
            if (members > 1)
            {
                var angle = Math.Tau * (i / 3) / members;
                center += new Vector(Math.Cos(angle), Math.Sin(angle)) * (span * 0.105);
            }
            SetPlanetCenter(hosts[i], center);
        }

        var captured = _materials.Where(m => m.CapturedBy.Count > 0)
            .OrderByDescending(m => m.CapturedBy.Count).ToArray();
        var routes = captured.Select(m => m.CapturedBy.Aggregate(0, (mask, host) => mask | (1 << clusters[host]))).ToArray();
        var scale = Math.Min(1, Math.Min(w / 740, height / 388));
        if (hosts.Length > 3)
            scale = Math.Min(scale, span * 0.105 * Math.Sin(Math.PI / clusterSize) / 49);
        // Compact only when either the complete swept paths or their hit
        // targets cannot coexist. Never replace a failed orbit with a queue.
        const int retries = 12;
        for (var attempt = 0; attempt <= retries; attempt++, scale *= 0.86)
        {
            var compact = attempt == retries;
            if (compact) scale = Math.Min(scale, span / 1000);
            _orbitScale = scale;
            foreach (var p in _planets) p.Radius = p.BaseRadius * scale;
            foreach (var m in _materials) m.Radius = m.BaseRadius * scale;
            var gap = Math.Min(w >= 400 ? 15.0 : 10.0, scale * 26);
            if (TryDock(compact ? 0 : gap, compact)) break;
        }

        // Commit the complete layout together. Interpolating the two center
        // points and each satellite independently would cut across the loops.
        foreach (var p in _planets)
        {
            if (p.Dragging) continue;
            p.X = p.TargetX;
            p.Y = p.TargetY;
            p.Vx = p.Vy = 0;
        }
        foreach (var m in _materials)
            (m.X, m.Y) = (m.TargetX, m.TargetY);

        static void SetPlanetCenter(PlanetNode planet, Point point) =>
            (planet.TargetX, planet.TargetY) = (point.X, point.Y);

        bool TryDock(double gap, bool compact)
        {
            var maxRadius = _materials.Max(m => m.Radius);
            var edge = maxRadius + Math.Min(MaterialHitPadding + 1, 10 * scale);
            var bounds = new Rect(new Point(edge, top + edge),
                new Point(Math.Max(edge, w - edge), Math.Max(top + edge, h - edge)));
            var bodies = hosts.Select(p => new Orbits.Body(new(p.TargetX, p.TargetY), p.Radius)).ToArray();
            var paths = new Dictionary<int, Orbits.Path>();
            var margin = maxRadius + gap;
            foreach (var mask in routes.Distinct())
            {
                var indices = Enumerable.Range(0, centers.Length).Where(i => (mask & (1 << i)) != 0).ToArray();
                var first = centers[indices[0]];
                var extent = bodies.Select((body, i) => (body, i)).Where(pair => (mask & (1 << (pair.i % 3))) != 0)
                    .Max(pair => (pair.body.Center - centers[pair.i % 3]).Length + pair.body.Radius);
                Orbits.Path? path;
                if (indices.Length == 1)
                {
                    var radius = extent + Math.Max(NearOrbitOffset * scale, margin + scale);
                    if (compact) radius = Math.Max(radius, span * 0.17);
                    // Match the nearby lobe's direction. Running the right-hand
                    // circle against the eight would force unnecessary shrinking.
                    var reverse = centers.Length == 2 && mask == 2 && routes.Contains(3);
                    path = new Orbits.Path(first, radius, reverse);
                }
                else if (indices.Length == 2)
                {
                    var second = centers[indices[1]];
                    var distance = (second - first).Length;
                    // Traverse the two diagonals in opposite directions so
                    // neither follows the trefoil through its central crossings.
                    if (mask == 6) (first, second) = (second, first);
                    var radius = Math.Max(extent + margin + scale, distance * 0.26);
                    if (centers.Length == 2) radius = Math.Min(radius, first.Y - bounds.Top - scale);
                    path = radius > 0 ? Orbits.FigureEight(first, second, radius, 1.18) : null;
                    if (compact)
                        path = Orbits.FigureEight(first, second, distance * 0.26, 1.18);
                    else if (path is null || !Orbits.FitsDock(path, bounds, margin, bodies))
                        path = Orbits.FigureEight(first, second, extent + margin + scale, 1);
                }
                else path = _readingOrbit;
                if (!compact && (path is null || !Orbits.FitsDock(path, bounds, margin, bodies)))
                    return false;
                paths.Add(mask, path!);
            }

            var guides = routes.Select(mask => paths[mask]).ToArray();
            var docks = Orbits.DockMaterials(guides, 2 * maxRadius + gap);
            if (docks is null)
            {
                if (!compact) return false;
                // Keep all the current guides even if the bounded search ran
                // out of phases. Use the widest available clearance per ball.
                docks = Orbits.WidestDocks(guides);
            }
            var occupied = bodies.Select(body => (body.Center, body.Radius)).ToList();
            // Reserve the entire path rather than only the current position.
            // Half an interval covers every point between the sampled disks.
            const int samples = 128;
            foreach (var path in paths.Values)
            {
                var radius = maxRadius + path.Length / (2 * samples) + path.SampleError;
                for (var i = 0; i < samples; i++)
                    occupied.Add((path.Samples[i * (path.Samples.Length / samples)], radius));
            }
            for (var i = 0; i < idle.Length; i++)
            {
                var planet = idle[i];
                var x = planet.HomeX * w;
                var y = planet.HomeY * h;
                if (centers.Length == 3)
                {
                    x = idle.Length == 1 ? w / 2 : w * (0.18 + 0.64 * i / (idle.Length - 1));
                    y = h - planet.Radius - 48 * scale;
                }
                else if (centers.Length == 2 && (routes.Contains(3) || w < 500))
                {
                    y = Math.Max(y, pairY + Math.Max(w * 0.12, 90 * scale) +
                        margin + planet.Radius + 12 * scale);
                }
                if (!PlaceFree(new Point(x, y), planet.Radius, out var point)) return false;
                SetPlanetCenter(planet, point);
            }

            foreach (var material in _materials.Where(m => m.CapturedBy.Count == 0))
            {
                if (!PlaceFree(new Point(material.HomeX * w, material.HomeY * h), material.Radius, out var point))
                    return false;
                (material.TargetX, material.TargetY) = (point.X, point.Y);
            }

            _materialTracks = new Orbits.Dock?[_materials.Length];
            for (var i = 0; i < captured.Length; i++)
            {
                var point = docks[i].At(_materialOrbitSeconds);
                (captured[i].TargetX, captured[i].TargetY) = (point.X, point.Y);
                _materialTracks[Array.IndexOf(_materials, captured[i])] = docks[i];
            }
            _hasMovingMaterialTrack = captured.Length > 0;
            _singleOrbitGuideBounds = paths.Values.Where(path => path.HostCount == 1).Select(path => path.Bounds).ToArray();
            var pairs = paths.Values.Where(path => path.HostCount == 2).Select(path => path.GuidePoints).ToArray();
            _sharedOrbitGuide = pairs.Length > 0 ? CreateOrbitGuide(pairs) : null;
            return true;

            bool PlaceFree(Point preferred, double radius, out Point point)
            {
                var inset = radius + Math.Min(6, 10 * scale);
                var area = new Rect(new Point(inset, top + inset),
                    new Point(Math.Max(inset, w - inset), Math.Max(top + inset, h - inset)));
                var (position, clearance) = FindUnoccupiedPosition(preferred, area, radius, gap, occupied);
                point = position;
                if (clearance < gap - 0.001 && !compact) return false;
                occupied.Add((point, radius));
                return true;
            }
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
            SyncTargets();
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
            dc.DrawEllipse(null, PlanetInnerGoldRing, center, p.Radius - 4.5 * _orbitScale, p.Radius - 4.5 * _orbitScale);

            // Subtle steady perimeter progress arc (replaces fuzzy glow halo)
            var startA = (timeSec * 0.9) % (Math.PI * 2.0);
            var endA = startA + 1.05;
            var arcR = p.Radius + 3.5 * _orbitScale;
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

        DrawCenteredText(dc, p.Name, SerifSemiBold, 13.5 * _orbitScale,
            p.IsAlert ? InkAlert : InkMain, p.X, p.Y - 7.5 * _orbitScale, dpi);
        DrawCenteredText(dc, p.SubLabel, SerifRegular, 10.8 * _orbitScale,
            p.IsAlert ? InkAlertSub : (p.IsActive ? InkGold : InkMuted), p.X, p.Y + 10.5 * _orbitScale, dpi);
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
            dc.DrawEllipse(null, LagrangeDashedPen, center, m.Radius + 4.5 * _orbitScale, m.Radius + 4.5 * _orbitScale);
        }
        else if (captured && m.Kind == ModelMaterialKind.Dedup && m.ExpandedDedupCount > 0)
        {
            dc.DrawEllipse(null, PlanetInnerGoldRing, center, m.Radius + 3.5 * _orbitScale, m.Radius + 3.5 * _orbitScale);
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
            DrawCenteredText(dc, m.ShortName, SerifSemiBold, 10.5 * _orbitScale,
                hasOpenDetail ? InkSelected : InkMain, m.X, m.Y - 5.5 * _orbitScale, dpi);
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
            DrawCenteredText(dc, detail, isMono ? MonoRegular : SerifRegular, (isMono ? 9.5 : 9.8) * _orbitScale,
                InkGold, m.X, m.Y + 8.5 * _orbitScale, dpi);
        }
        else
        {
            DrawCenteredText(dc, m.ShortName, SerifRegular, 10.5 * _orbitScale,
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
            _materialResumeSeconds = 0;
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
