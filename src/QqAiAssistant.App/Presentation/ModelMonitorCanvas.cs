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
    ModelMaterialKind? Material = null);

public sealed record MonitorPlanetVisualState(
    ModelPlanetKind Kind,
    string Name,
    bool IsActive,
    bool IsEnabled,
    bool IsAlert,
    int ActiveCallCount,
    string SubLabel,
    IReadOnlyList<ModelActivityMaterial> Materials);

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
/// - Wide, organically feathered 9-strand pinched gold filament bundles flowing from Star glow to active planets
/// - Flat deep-beige double-ringed Feature Core Planets and zero-tether magnetically docked Material Planets
/// - Spring-damper physics with Lagrange midpoint equilibrium for concurrently shared materials and drag-to-abort
/// </summary>
public sealed class ModelMonitorCanvas : FrameworkElement
{
    private sealed class PlanetNode(ModelPlanetKind kind, string name, double homeX, double homeY, double radius)
    {
        public ModelPlanetKind Kind { get; } = kind;
        public string Name { get; set; } = name;
        public double HomeX { get; } = homeX;
        public double HomeY { get; } = homeY;
        public double Radius { get; } = radius;
        public double X { get; set; }
        public double Y { get; set; }
        public double TargetX { get; set; }
        public double TargetY { get; set; }
        public double Vx { get; set; }
        public double Vy { get; set; }
        public bool IsActive { get; set; }
        public bool IsEnabled { get; set; } = true;
        public bool IsAlert { get; set; }
        public int ActiveCalls { get; set; }
        public string SubLabel { get; set; } = "空闲";
        public bool Dragging { get; set; }
        public double DragX { get; set; }
        public double DragY { get; set; }
    }

    private sealed class MaterialNode(ModelMaterialKind kind, string shortName, double homeX, double homeY, double radius)
    {
        public ModelMaterialKind Kind { get; } = kind;
        public string ShortName { get; } = shortName;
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
        public List<PlanetNode> CapturedBy { get; } = [];
    }

    private const double EscapeDragRadius = 74.0;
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
    private static readonly SolidColorBrush InkSelected = FreezeBrush(0x6A, 0x00, 0x5E);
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

    private readonly PlanetNode[] _planets =
    [
        new(ModelPlanetKind.Academic, "学业整理", 0.28, 0.57, 44),
        new(ModelPlanetKind.Memory, "群聊记忆", 0.72, 0.57, 44),
        new(ModelPlanetKind.Chat, "主对话", 0.50, 0.79, 39)
    ];

    private readonly MaterialNode[] _materials =
    [
        new(ModelMaterialKind.Rules, "整理说明", 0.12, 0.36, 26),
        new(ModelMaterialKind.Dedup, "查重清单", 0.12, 0.74, 25),
        new(ModelMaterialKind.GroupBackground, "群聊背景", 0.29, 0.87, 25),
        new(ModelMaterialKind.QqMessages, "QQ消息", 0.71, 0.87, 25),
        new(ModelMaterialKind.Images, "图片附件", 0.88, 0.76, 24),
        new(ModelMaterialKind.Profile, "整体记忆", 0.88, 0.36, 25),
        new(ModelMaterialKind.ChatHistory, "对话历史", 0.88, 0.56, 25)
    ];

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private MonitorCanvasState _state;
    private MonitorSelection _selection = new(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic);
    private MonitorSelection? _hover;
    private PlanetNode? _dragPlanet;
    private Point _dragStart;
    private bool _dragMoved;
    private bool _hasLaidOut;
    private bool _renderingHooked;

    // Star glow horizon geometry
    private double _starDepth = 68;
    private double _starArcCx;
    private double _starArcCy;
    private double _starArcR;

    public event Action<MonitorSelection>? SelectionChanged;
    public event Action<ModelPlanetKind>? PlanetAbortRequested;
    public event Action<ModelPlanetKind>? PlanetTriggerRequested;

    public MonitorSelection SelectedTarget
    {
        get => _selection;
        set
        {
            if (_selection == value) return;
            _selection = value;
            InvalidateVisual();
        }
    }

    public ModelMonitorCanvas()
    {
        ClipToBounds = true;
        _state = new MonitorCanvasState(
            "gpt-6.1-terra", 0, false, "gpt-6.1-terra", "待机",
            [
                new(ModelPlanetKind.Academic, "学业整理", false, true, false, 0, "空闲", []),
                new(ModelPlanetKind.Memory, "群聊记忆", false, true, false, 0, "空闲", []),
                new(ModelPlanetKind.Chat, "主对话", false, true, false, 0, "空闲", [])
            ]);
        Loaded += (_, _) => UpdateRenderingSubscription();
        Unloaded += (_, _) => StopRendering();
        IsVisibleChanged += (_, _) => UpdateRenderingSubscription();
    }

    public void UpdateState(MonitorCanvasState state)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        foreach (var node in _planets)
        {
            var incoming = state.Planets.FirstOrDefault(p => p.Kind == node.Kind);
            if (incoming is null) continue;
            node.Name = incoming.Name;
            node.IsActive = incoming.IsActive;
            node.IsEnabled = incoming.IsEnabled;
            node.IsAlert = incoming.IsAlert;
            node.ActiveCalls = incoming.ActiveCallCount;
            node.SubLabel = incoming.SubLabel;
        }
        SyncTargets(immediate: !_hasLaidOut);
        UpdateRenderingSubscription();
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (ActualWidth > 40 && ActualHeight > 40)
        {
            SyncTargets(immediate: !_hasLaidOut);
            _hasLaidOut = true;
            InvalidateVisual();
        }
    }

    private void UpdateRenderingSubscription()
    {
        var needFrames = IsLoaded && IsVisible && ShouldAnimate();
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
    }

    private bool ShouldAnimate()
    {
        if (_state.TotalActiveCalls > 0 || _dragPlanet is not null) return true;
        foreach (var p in _planets)
        {
            if (Math.Abs(p.TargetX - p.X) > 0.35 || Math.Abs(p.TargetY - p.Y) > 0.35 ||
                Math.Abs(p.Vx) > 0.08 || Math.Abs(p.Vy) > 0.08)
                return true;
        }
        foreach (var m in _materials)
        {
            if (Math.Abs(m.TargetX - m.X) > 0.35 || Math.Abs(m.TargetY - m.Y) > 0.35 ||
                Math.Abs(m.Vx) > 0.08 || Math.Abs(m.Vy) > 0.08)
                return true;
        }
        return false;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        StepPhysics();
        InvalidateVisual();
        if (!ShouldAnimate()) StopRendering();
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

    private void SyncTargets(bool immediate)
    {
        var w = ActualWidth > 40 ? ActualWidth : 780;
        var h = ActualHeight > 40 ? ActualHeight : 600;
        LayoutStarHorizon(w, h);

        var activePlanets = _planets.Where(p => p.IsActive).ToArray();
        foreach (var p in _planets)
        {
            var hx = p.HomeX * w;
            var hy = p.HomeY * h;
            if (activePlanets.Length == 1 && p.IsActive)
            {
                // Active planet visibly rises upward toward the top Model glow
                hx = p.Kind == ModelPlanetKind.Chat ? w * 0.5 : w * 0.5 + (hx - w * 0.5) * 0.42;
                hy = Math.Max(_starDepth + 136, h * 0.38);
            }
            else if (activePlanets.Length == 2 && p.IsActive)
            {
                var idx = Array.IndexOf(activePlanets, p);
                hx = idx == 0 ? w * 0.28 : w * 0.72;
                hy = Math.Max(_starDepth + 142, h * 0.40);
            }
            else if (activePlanets.Length >= 3 && p.IsActive)
            {
                hx = p.Kind switch
                {
                    ModelPlanetKind.Academic => w * 0.22,
                    ModelPlanetKind.Chat => w * 0.50,
                    _ => w * 0.78
                };
                hy = p.Kind == ModelPlanetKind.Chat
                    ? Math.Max(_starDepth + 168, h * 0.46)
                    : Math.Max(_starDepth + 138, h * 0.39);
            }
            p.TargetX = hx;
            p.TargetY = hy;
            if (immediate)
            {
                p.X = hx; p.Y = hy; p.Vx = 0; p.Vy = 0;
            }
        }

        // Determine captured materials per active planet
        var materialsByPlanet = _state.Planets.ToDictionary(p => p.Kind, p => p.Materials);
        foreach (var m in _materials)
        {
            m.CapturedBy.Clear();
            m.SharePercent = 0;
            foreach (var p in activePlanets)
            {
                if (!materialsByPlanet.TryGetValue(p.Kind, out var list)) continue;
                var match = list.FirstOrDefault(x => x.Kind == m.Kind);
                if (match is not null)
                {
                    m.CapturedBy.Add(p);
                    m.SharePercent = Math.Max(m.SharePercent, match.SharePercent);
                }
            }
        }

        var soloBuckets = activePlanets.ToDictionary(p => p.Kind, _ => new List<MaterialNode>());
        var shared = new List<MaterialNode>();
        foreach (var m in _materials)
        {
            if (m.CapturedBy.Count == 1)
                soloBuckets[m.CapturedBy[0].Kind].Add(m);
            else if (m.CapturedBy.Count >= 2)
                shared.Add(m);
            else
            {
                m.TargetX = m.HomeX * w;
                m.TargetY = Math.Max(_starDepth + 64, m.HomeY * h);
                if (immediate) { m.X = m.TargetX; m.Y = m.TargetY; m.Vx = 0; m.Vy = 0; }
            }
        }

        // Version 2: dock onto the dashed near-orbit ring (r + 44 -> gap ≈ 18, zero connecting lines)
        foreach (var (kind, list) in soloBuckets)
        {
            if (list.Count == 0) continue;
            var p = _planets.First(x => x.Kind == kind);
            double startDeg, endDeg;
            if (shared.Count > 0 && p.TargetX < w * 0.5)
            {
                startDeg = list.Count == 1 ? 155 : 112;
                endDeg = 205;
            }
            else if (shared.Count > 0 && p.TargetX > w * 0.5)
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
                var orbitR = p.Radius + 44.0;
                m.TargetX = p.TargetX + Math.Cos(rad) * orbitR;
                m.TargetY = p.TargetY + Math.Sin(rad) * orbitR;
                if (immediate) { m.X = m.TargetX; m.Y = m.TargetY; m.Vx = 0; m.Vy = 0; }
            }
        }

        // Shared materials settle at the Lagrange equilibrium centroid of their capturing planets
        if (shared.Count > 0)
        {
            var byPair = shared.GroupBy(m => string.Join(",", m.CapturedBy.Select(p => p.Kind).OrderBy(k => k)));
            foreach (var group in byPair)
            {
                var items = group.ToArray();
                var hosts = items[0].CapturedBy;
                var mx = hosts.Average(p => p.TargetX);
                var my = hosts.Average(p => p.TargetY);
                // If all 3 planets share a material, place slightly below the center planet so it never overlaps it
                var baseOffsetY = hosts.Count >= 3 ? 86.0 : 8.0;
                var step = items.Length >= 4 ? 54.0 : 58.0;
                for (var i = 0; i < items.Length; i++)
                {
                    var m = items[i];
                    if (hosts.Count >= 3)
                    {
                        var dx = (i - (items.Length - 1) / 2.0) * 62.0;
                        m.TargetX = mx + dx;
                        m.TargetY = my + baseOffsetY;
                    }
                    else
                    {
                        var dy = (i - (items.Length - 1) / 2.0) * step;
                        m.TargetX = mx;
                        m.TargetY = my + dy + baseOffsetY;
                    }
                    if (immediate) { m.X = m.TargetX; m.Y = m.TargetY; m.Vx = 0; m.Vy = 0; }
                }
            }
        }
    }

    private void StepPhysics()
    {
        const double kPlanet = 0.09, dampPlanet = 0.78;
        foreach (var p in _planets)
        {
            if (p.Dragging)
            {
                p.X += (p.DragX - p.X) * 0.42;
                p.Y += (p.DragY - p.Y) * 0.42;
                p.Vx = 0; p.Vy = 0;
            }
            else
            {
                p.Vx = (p.Vx + (p.TargetX - p.X) * kPlanet) * dampPlanet;
                p.Vy = (p.Vy + (p.TargetY - p.Y) * kPlanet) * dampPlanet;
                p.X += p.Vx; p.Y += p.Vy;
            }
        }

        const double kMat = 0.08, dampMat = 0.77;
        foreach (var m in _materials)
        {
            m.Vx = (m.Vx + (m.TargetX - m.X) * kMat) * dampMat;
            m.Vy = (m.Vy + (m.TargetY - m.Y) * kMat) * dampMat;
            m.X += m.Vx; m.Y += m.Vy;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 40 || h <= 40) return;

        if (!_hasLaidOut)
        {
            SyncTargets(immediate: true);
            _hasLaidOut = true;
        }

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

        // 4. Version 2 dashed near-orbit rings around active planets (zero lines to materials!)
        foreach (var p in activePlanets)
        {
            dc.DrawEllipse(null, NearOrbitDashedPen, new Point(p.X, p.Y), p.Radius + 44.0, p.Radius + 44.0);
        }

        // 5. Wide, natural pinched 9-strand gold filament bundles from Star glow to each active planet
        foreach (var p in activePlanets)
        {
            DrawPinchedGoldBundle(dc, p, w, activePlanets.Length, timeSec);
        }

        // 6. Drag escape ring feedback (only visible while dragging an active planet)
        if (_dragPlanet is { Dragging: true } dp && dp.IsActive)
        {
            var dist = double.Hypot(dp.X - dp.TargetX, dp.Y - dp.TargetY);
            var escaping = dist > EscapeDragRadius;
            dc.DrawEllipse(null, escaping ? EscapeDangerPen : EscapeNormalPen,
                new Point(dp.TargetX, dp.TargetY), EscapeDragRadius, EscapeDragRadius);
            DrawCenteredText(dc, escaping ? "松开以中止调用" : "拖出此圈可中止",
                SerifRegular, 11.5, escaping ? InkAlertSub : InkGold,
                dp.TargetX, dp.TargetY - EscapeDragRadius - 14, dpi);
        }

        // 7. Feature Core Planets (Version 2 flat deep-beige + double fine gold rings)
        foreach (var p in _planets)
        {
            DrawPlanetNode(dc, p, timeSec, dpi);
        }

        // 8. Static Material Planets (flat deep-beige circles with inner text, zero connecting lines)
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
        const int strandCount = 9;
        const double halfCount = (strandCount - 1) / 2.0;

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

        for (var i = 0; i < strandCount; i++)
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
            dc.DrawGeometry(null, strandPen, geo);

            // Subtle crisp gold highlight needle travelling down the strand (emerges softly from Star glow)
            var speed = 0.30 + (1.0 - absS) * 0.12;
            var phase = (timeSec * speed + i * 0.19) % 1.0;
            const double segLen = 0.14;
            var headU = phase;
            var tailU = Math.Max(0.0, phase - segLen);
            if (headU > 0.08 && tailU < 0.98)
            {
                var edgeFade = Math.Clamp(Math.Min((headU - 0.08) / 0.22, (1.0 - tailU) / 0.14), 0.0, 1.0);
                var ptTail = EvalBundle(p0, c1, c2, pw, c3, c4, p3, tailU);
                var ptHead = EvalBundle(p0, c1, c2, pw, c3, c4, p3, headU);

                var glintBrush = new LinearGradientBrush
                {
                    MappingMode = BrushMappingMode.Absolute,
                    StartPoint = ptTail,
                    EndPoint = ptHead
                };
                glintBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xA0, 0x79, 0x3C), 0.0));
                glintBrush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(0xD8 * edgeFade), 0x9B, 0x73, 0x34), 1.0));
                glintBrush.Freeze();

                var glintPen = new Pen(glintBrush, strokeWidth + 0.45)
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
                        ggc.LineTo(EvalBundle(p0, c1, c2, pw, c3, c4, p3, u), isStroked: true, isSmoothJoin: true);
                    }
                }
                glintGeo.Freeze();
                dc.DrawGeometry(null, glintPen, glintGeo);

                var tipBrush = new SolidColorBrush(Color.FromArgb((byte)(0xDF * edgeFade), 0x92, 0x6C, 0x30));
                tipBrush.Freeze();
                dc.DrawEllipse(tipBrush, null, ptHead, 1.35, 1.35);
            }
        }
    }

    private void DrawPlanetNode(DrawingContext dc, PlanetNode p, double timeSec, double dpi)
    {
        var isSel = _selection.Kind == MonitorSelectionKind.Planet && _selection.Planet == p.Kind;
        var isHov = _hover is { Kind: MonitorSelectionKind.Planet } h && h.Planet == p.Kind;

        var fill = p.IsAlert ? PlanetAlertFill : p.IsActive ? PlanetActiveFill : PlanetIdleFill;
        var stroke = p.IsAlert
            ? PlanetAlertStroke
            : isSel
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
        var isSel = _selection.Kind == MonitorSelectionKind.Material && _selection.Material == m.Kind;
        var isHov = _hover is { Kind: MonitorSelectionKind.Material } h && h.Material == m.Kind;

        var center = new Point(m.X, m.Y);
        if (shared)
        {
            dc.DrawEllipse(null, LagrangeDashedPen, center, m.Radius + 4.5, m.Radius + 4.5);
        }

        var fill = captured ? MatCapturedFill : MatIdleFill;
        var stroke = isSel
            ? MatSelectedStroke
            : captured
                ? MatCapturedStroke
                : isHov ? MatHoverStroke : MatIdleStroke;
        dc.DrawEllipse(fill, stroke, center, m.Radius, m.Radius);

        if (captured)
        {
            DrawCenteredText(dc, m.ShortName, SerifSemiBold, 10.5,
                isSel ? InkSelected : InkMain, m.X, m.Y - 5.5, dpi);
            var detail = shared ? "共享" : $"{m.SharePercent}%";
            DrawCenteredText(dc, detail, shared ? SerifRegular : MonoRegular, shared ? 9.8 : 9.5,
                InkGold, m.X, m.Y + 8.5, dpi);
        }
        else
        {
            DrawCenteredText(dc, m.ShortName, SerifRegular, 10.5,
                isSel ? InkSelected : InkMuted, m.X, m.Y + 0.5, dpi);
        }
    }

    // ===================== Pointer Interaction =====================
    private MonitorSelection? HitTestTarget(Point pt, out PlanetNode? hitPlanet)
    {
        hitPlanet = null;
        if (pt.Y <= StarHorizonYAt(pt.X) + 8.0)
            return new MonitorSelection(MonitorSelectionKind.Star);
        foreach (var p in _planets)
        {
            if (double.Hypot(pt.X - p.X, pt.Y - p.Y) <= p.Radius + 4.0)
            {
                hitPlanet = p;
                return new MonitorSelection(MonitorSelectionKind.Planet, Planet: p.Kind);
            }
        }
        foreach (var m in _materials)
        {
            if (double.Hypot(pt.X - m.X, pt.Y - m.Y) <= m.Radius + 5.0)
                return new MonitorSelection(MonitorSelectionKind.Material, Material: m.Kind);
        }
        return null;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var pt = e.GetPosition(this);
        var hit = HitTestTarget(pt, out var planet);
        if (hit is null) return;

        if (planet is not null)
        {
            _dragPlanet = planet;
            _dragStart = pt;
            _dragMoved = false;
            planet.Dragging = true;
            planet.DragX = planet.X;
            planet.DragY = planet.Y;
            CaptureMouse();
            UpdateRenderingSubscription();
        }
        else
        {
            _selection = hit.Value;
            InvalidateVisual();
            SelectionChanged?.Invoke(_selection);
        }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pt = e.GetPosition(this);
        if (_dragPlanet is not null)
        {
            if (double.Hypot(pt.X - _dragStart.X, pt.Y - _dragStart.Y) > 6.0)
                _dragMoved = true;
            _dragPlanet.DragX = Math.Clamp(pt.X, 54.0, Math.Max(54.0, ActualWidth - 54.0));
            _dragPlanet.DragY = Math.Clamp(pt.Y, _starDepth + 44.0, Math.Max(_starDepth + 44.0, ActualHeight - 54.0));
            InvalidateVisual();
            return;
        }

        var nextHover = HitTestTarget(pt, out _);
        if (_hover != nextHover)
        {
            _hover = nextHover;
            Cursor = nextHover is not null ? Cursors.Hand : Cursors.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragPlanet is null) return;

        var planet = _dragPlanet;
        planet.Dragging = false;
        _dragPlanet = null;
        if (IsMouseCaptured) ReleaseMouseCapture();

        if (_dragMoved)
        {
            var distFromAnchor = double.Hypot(planet.X - planet.TargetX, planet.Y - planet.TargetY);
            var distToStar = planet.Y - StarHorizonYAt(planet.X);
            if (planet.IsActive && distFromAnchor > EscapeDragRadius)
            {
                PlanetAbortRequested?.Invoke(planet.Kind);
            }
            else if (!planet.IsActive && distToStar < 125.0)
            {
                PlanetTriggerRequested?.Invoke(planet.Kind);
            }
        }

        _selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: planet.Kind);
        SelectionChanged?.Invoke(_selection);
        UpdateRenderingSubscription();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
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

    private static void DrawCenteredText(DrawingContext dc, string text, Typeface typeface, double size,
        Brush brush, double cx, double cy, double dpi)
    {
        if (string.IsNullOrEmpty(text)) return;
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            typeface, size, brush, dpi);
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
