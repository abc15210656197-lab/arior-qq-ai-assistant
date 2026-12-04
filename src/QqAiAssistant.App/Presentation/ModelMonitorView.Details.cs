using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

internal partial class ModelMonitorView
{
    private const double DetailGap = 12;
    private const double AnchorGap = 8;
    private const double QqMessagePaneHeight = 175;
    private static readonly Duration DetailMotion = TimeSpan.FromMilliseconds(190);
    private static readonly SolidColorBrush DetailSurface = FreezeBrush(255, 252, 245);
    private static readonly SolidColorBrush DetailFrame = FreezeBrush(205, 178, 135);

    private readonly List<DetailPane> _detailPanes = [];
    private readonly HashSet<Border> _retiringDetailSurfaces = [];
    private readonly Dictionary<Border, DetailClip> _detailClips = [];
    private DetailPane? _activeDetailPane;
    // Material details use the previous planet as a fallback for their return button.
    private MonitorSelection _detailNavigationContext = new(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic);

    private sealed record DetailPane(Border Surface, ModelMonitorDetails View)
    {
        public Rect Bounds { get; set; } = Rect.Empty;
    }

    private sealed record DetailClip(Size Size, Rect[] Obstructions);

    internal bool HasAcademicSource => _academicSource is not null;
    internal bool InspectorBusy => _busy;
    internal MainWindowViewModel? InspectorWorkspace => _workspaceViewModel;
    internal bool HasOpenDetailPanes => _detailPanes.Count > 0;
    internal void RefreshInspectors() => RefreshView();

    internal void ToggleDetail(MonitorSelection selection)
    {
        var alreadyOpen = _detailPanes.FirstOrDefault(pane => IsSameDetail(pane.View.Selection, selection));
        if (alreadyOpen is not null)
        {
            CloseDetail(alreadyOpen);
            return;
        }
        _ = OpenDetail(selection);
    }

    internal bool TryCloseTopDetailPane()
    {
        if (_activeDetailPane is not { } detail) return false;
        CloseDetail(detail);
        return true;
    }

    internal void CloseAllDetailPanes()
    {
        if (_detailPanes.Count == 0) return;
        foreach (var pane in _detailPanes.ToArray())
            RetireDetailPane(pane);
        RefreshView();
    }

    internal ModelMonitorDetails OpenDetail(MonitorSelection selection)
    {
        if (MonitorLivePageTab.IsChecked != true) MonitorLivePageTab.IsChecked = true;
        var lastPlanet = _detailNavigationContext.Planet ?? ModelPlanetKind.Academic;
        _detailNavigationContext = selection;
        var alreadyOpen = _detailPanes.FirstOrDefault(pane => IsSameDetail(pane.View.Selection, selection));
        if (alreadyOpen is not null)
        {
            _activeDetailPane = alreadyOpen;
            RefreshView();
            return alreadyOpen.View;
        }

        var view = new ModelMonitorDetails(this, selection, lastPlanet);
        var surface = new Border
        {
            Background = DetailSurface,
            BorderBrush = DetailFrame,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = view,
            Visibility = Visibility.Collapsed,
            SnapsToDevicePixels = true
        };
        var detail = new DetailPane(surface, view);
        view.CloseRequested += () => CloseDetail(detail);
        if (_detailPanes.Count == 0)
        {
            OrbitCanvas.OrbitLayoutChanged += LayoutDetailPanes;
            OrbitCanvas.OrbitPositionsChanged += UpdateDetailClips;
        }
        _detailPanes.Add(detail);
        _activeDetailPane = detail;
        UpdateOpenDetailTargets();
        OrbitDetailHost.Children.Add(surface);
        LayoutDetailPanes();
        if (AnimateDetailPanes && !detail.Bounds.IsEmpty)
            Animate(surface, OpacityProperty, 0, 1);
        RefreshView();
        return view;
    }

    private static bool IsSameDetail(MonitorSelection a, MonitorSelection b) => a.Kind == b.Kind && a.IsLocalChat == b.IsLocalChat &&
        a.CallId == b.CallId && (a.Kind == MonitorSelectionKind.Material ? a.Material == b.Material : a.Planet == b.Planet);

    private bool AnimateDetailPanes => IsVisible && SystemParameters.ClientAreaAnimation;

    private void OrbitHost_OnSizeChanged(object sender, SizeChangedEventArgs e) => LayoutDetailPanes();

    private void LayoutDetailPanes()
    {
        if (_detailPanes.Count == 0) return;
        var size = OrbitHost.RenderSize;
        if (size.Width <= 40 || size.Height <= 40) return;
        var viewport = new Rect(DetailGap, DetailGap, size.Width - DetailGap * 2, size.Height - DetailGap * 2);
        var panelSize = new Size(Math.Min(viewport.Width, Math.Clamp(size.Width * 0.34, 260, 360)),
            Math.Min(viewport.Height, Math.Clamp(size.Height * 0.7, 214, 320)));
        Rect[] placements;
        while (!TryLayoutPanes(viewport, panelSize, out placements)) RetireDetailPane(_detailPanes[0]);

        for (var i = 0; i < _detailPanes.Count; i++)
        {
            var pane = _detailPanes[i];
            var previous = pane.Bounds;
            var bounds = placements[i];
            if (bounds == previous) continue;
            pane.Bounds = bounds;
            pane.Surface.Visibility = bounds.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
            if (bounds.IsEmpty) continue;
            pane.Surface.Width = bounds.Width;
            pane.Surface.Height = bounds.Height;
            Canvas.SetLeft(pane.Surface, bounds.Left);
            Canvas.SetTop(pane.Surface, bounds.Top);
        }
        UpdateDetailClips();
    }

    private bool TryLayoutPanes(Rect viewport, Size panelSize, out Rect[] placements)
    {
        var anchors = _detailPanes.Select(pane => OrbitCanvas.GetDetailAnchor(pane.View.Selection)).ToArray();
        var protectedAreas = anchors.Select(anchor => anchor.TravelBounds).ToArray();
        return TryPlacePanes(keepPrevious: true, out placements) || TryPlacePanes(keepPrevious: false, out placements);

        bool TryPlacePanes(bool keepPrevious, out Rect[] result)
        {
            result = new Rect[_detailPanes.Count];
            for (var i = 0; i < _detailPanes.Count; i++)
            {
                var pane = _detailPanes[i];
                var selection = pane.View.Selection;
                var size = selection is { Kind: MonitorSelectionKind.Material, Material: ModelMaterialKind.QqMessages }
                    ? new Size(panelSize.Width, Math.Min(panelSize.Height, QqMessagePaneHeight))
                    : panelSize;
                var previous = pane.Bounds;
                var occupied = result.AsSpan(0, i);
                if (keepPrevious && !previous.IsEmpty && previous.Size == size && viewport.Contains(previous) &&
                    ClearsAreas(previous, protectedAreas, AnchorGap) && ClearsAreas(previous, occupied, DetailGap))
                {
                    result[i] = previous;
                    continue;
                }

                var bounds = FindNearbyBounds(anchors[i].Center, viewport, size, occupied, protectedAreas);
                if (bounds is null && _detailPanes.Count > 1) return false;
                result[i] = bounds ?? FindCompactBounds(anchors[i].Center, viewport, size, protectedAreas[i]);
            }
            return true;
        }
    }

    internal static Rect? FindNearbyBounds(Point anchor, double radius, Rect viewport, Size size, ReadOnlySpan<Rect> occupied)
    {
        var anchorSpace = new Rect(anchor.X - radius, anchor.Y - radius, radius * 2, radius * 2);
        return FindNearbyBounds(anchor, viewport, size, occupied, [anchorSpace]);
    }

    internal static Rect? FindNearbyBounds(Point anchor, Rect viewport, Size size, ReadOnlySpan<Rect> occupied,
        ReadOnlySpan<Rect> protectedAreas)
    {
        var xs = new List<double> { anchor.X - size.Width / 2, viewport.Left, viewport.Right - size.Width };
        var ys = new List<double> { anchor.Y - size.Height / 2, viewport.Top, viewport.Bottom - size.Height };
        AddEdges(protectedAreas, AnchorGap);
        AddEdges(occupied, DetailGap);

        Rect? best = null;
        var bestScore = double.PositiveInfinity;
        foreach (var x in xs)
        foreach (var y in ys)
        {
            var bounds = ClampToViewport(x, y, viewport, size);
            var distance = (NearestPoint(bounds, anchor) - anchor).LengthSquared;
            var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            var score = distance + (center - anchor).LengthSquared * 0.25;
            if (score >= bestScore || !ClearsAreas(bounds, protectedAreas, AnchorGap) ||
                !ClearsAreas(bounds, occupied, DetailGap)) continue;
            best = bounds;
            bestScore = score;
        }
        return best;

        void AddEdges(ReadOnlySpan<Rect> areas, double gap)
        {
            foreach (var area in areas)
            {
                xs.Add(area.Left - gap - size.Width);
                xs.Add(area.Right + gap);
                ys.Add(area.Top - gap - size.Height);
                ys.Add(area.Bottom + gap);
            }
        }
    }

    internal static Rect FindCompactBounds(Point anchor, Rect viewport, Size size, Rect protectedArea)
    {
        protectedArea.Inflate(AnchorGap, AnchorGap);
        var left = Math.Clamp(protectedArea.Left, viewport.Left, viewport.Right);
        var right = Math.Clamp(protectedArea.Right, viewport.Left, viewport.Right);
        var top = Math.Clamp(protectedArea.Top, viewport.Top, viewport.Bottom);
        var bottom = Math.Clamp(protectedArea.Bottom, viewport.Top, viewport.Bottom);
        Rect[] slots = [
            new(viewport.TopLeft, new Point(left, viewport.Bottom)),
            new(new Point(right, viewport.Top), viewport.BottomRight),
            new(viewport.TopLeft, new Point(viewport.Right, top)),
            new(new Point(viewport.Left, bottom), viewport.BottomRight)
        ];
        var best = Rect.Empty;
        var largest = 0.0;
        foreach (var slot in slots)
        {
            var compact = new Size(Math.Min(size.Width, slot.Width), Math.Min(size.Height, slot.Height));
            var area = compact.Width * compact.Height;
            if (area <= largest) continue;
            largest = area;
            best = ClampToViewport(anchor.X - compact.Width / 2, anchor.Y - compact.Height / 2, slot, compact);
        }
        return best;
    }

    private void UpdateDetailClips()
    {
        var count = _detailPanes.Count;
        Span<Rect> footprints = count <= 16 ? stackalloc Rect[count] : new Rect[count];
        Span<Rect> intersections = count <= 16 ? stackalloc Rect[count] : new Rect[count];
        for (var i = 0; i < count; i++)
            footprints[i] = OrbitCanvas.GetDetailAnchor(_detailPanes[i].View.Selection).Footprint;

        // Retiring panes stay in the host while they fade and must also clear the open anchors.
        foreach (Border surface in OrbitDetailHost.Children)
        {
            if (surface.Visibility != Visibility.Visible) continue;
            var bounds = new Rect(Canvas.GetLeft(surface), Canvas.GetTop(surface), surface.Width, surface.Height);
            var obstructionCount = 0;
            foreach (var footprint in footprints)
            {
                var obstruction = Rect.Intersect(bounds, footprint);
                if (obstruction.IsEmpty || obstruction.Width == 0 || obstruction.Height == 0) continue;
                obstruction.Offset(-bounds.Left, -bounds.Top);
                intersections[obstructionCount++] = obstruction;
            }
            if (obstructionCount == 0)
            {
                if (_detailClips.Remove(surface)) surface.Clip = null;
                continue;
            }

            var obstructions = intersections[..obstructionCount];
            if (_detailClips.TryGetValue(surface, out var previous) && previous.Size == bounds.Size &&
                obstructions.SequenceEqual(previous.Obstructions)) continue;

            Geometry remaining = new RectangleGeometry(new Rect(bounds.Size));
            foreach (var obstruction in obstructions)
                remaining = Geometry.Combine(remaining, new RectangleGeometry(obstruction), GeometryCombineMode.Exclude, null);
            remaining.Freeze();
            surface.Clip = remaining;
            _detailClips[surface] = new(bounds.Size, obstructions.ToArray());
        }
    }

    private static bool ClearsAreas(Rect bounds, ReadOnlySpan<Rect> areas, double gap)
    {
        foreach (var area in areas)
            if (Overlaps(bounds, area, gap)) return false;
        return true;
    }

    private static bool Overlaps(Rect a, Rect b, double gap) => a.Left < b.Right + gap && a.Right > b.Left - gap &&
        a.Top < b.Bottom + gap && a.Bottom > b.Top - gap;

    private static Rect ClampToViewport(double x, double y, Rect viewport, Size size) => new(
        new Point(Math.Clamp(x, viewport.Left, Math.Max(viewport.Left, viewport.Right - size.Width)),
            Math.Clamp(y, viewport.Top, Math.Max(viewport.Top, viewport.Bottom - size.Height))), size);

    private static Point NearestPoint(Rect bounds, Point anchor) => new(Math.Clamp(anchor.X, bounds.Left, bounds.Right),
        Math.Clamp(anchor.Y, bounds.Top, bounds.Bottom));

    private void CloseDetail(DetailPane detail)
    {
        RetireDetailPane(detail);
        LayoutDetailPanes();
        RefreshView();
    }

    private void RetireDetailPane(DetailPane pane)
    {
        if (!_detailPanes.Remove(pane)) return;
        if (_activeDetailPane == pane) _activeDetailPane = _detailPanes.LastOrDefault();
        var animate = AnimateDetailPanes && !pane.Bounds.IsEmpty;
        if (animate) _retiringDetailSurfaces.Add(pane.Surface);
        UpdateOpenDetailTargets();
        if (_detailNavigationContext == pane.View.Selection && _detailPanes.LastOrDefault() is { } remaining)
            _detailNavigationContext = remaining.View.Selection;
        if (_detailPanes.Count == 0) DetachOrbitLayout();
        if (!animate)
        {
            _detailClips.Remove(pane.Surface);
            OrbitDetailHost.Children.Remove(pane.Surface);
            return;
        }

        pane.Surface.IsHitTestVisible = false;
        Panel.SetZIndex(pane.Surface, -1);
        Animate(pane.Surface, OpacityProperty, pane.Surface.Opacity, 0, () =>
        {
            if (!_retiringDetailSurfaces.Remove(pane.Surface)) return;
            _detailClips.Remove(pane.Surface);
            OrbitDetailHost.Children.Remove(pane.Surface);
            UpdateOpenDetailTargets();
        });
    }

    private void ClearDetailPanes()
    {
        _detailPanes.Clear();
        _retiringDetailSurfaces.Clear();
        _detailClips.Clear();
        _activeDetailPane = null;
        UpdateOpenDetailTargets();
        DetachOrbitLayout();
        OrbitDetailHost.Children.Clear();
    }

    private void UpdateOpenDetailTargets() =>
        OrbitCanvas.SetOpenDetailTargets(_detailPanes.Select(pane => pane.View.Selection).ToArray(), _retiringDetailSurfaces.Count != 0);

    private void DetachOrbitLayout()
    {
        OrbitCanvas.OrbitLayoutChanged -= LayoutDetailPanes;
        OrbitCanvas.OrbitPositionsChanged -= UpdateDetailClips;
    }

    private static void Animate(UIElement target, DependencyProperty property, double from, double to, Action? complete = null)
    {
        var animation = DetailAnimation(from, to);
        if (complete is not null) animation.Completed += (_, _) => complete();
        target.BeginAnimation(property, animation);
    }

    private static DoubleAnimation DetailAnimation(double from, double to) => new(from, to, DetailMotion)
    {
        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        FillBehavior = FillBehavior.Stop
    };
}
