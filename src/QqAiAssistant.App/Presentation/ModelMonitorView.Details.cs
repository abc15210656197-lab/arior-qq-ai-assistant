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
    private static readonly Duration DetailMotion = TimeSpan.FromMilliseconds(190);
    private static readonly SolidColorBrush DetailSurface = FreezeBrush(255, 252, 245);
    private static readonly SolidColorBrush DetailFrame = FreezeBrush(205, 178, 135);

    private readonly List<DetailPane> _detailPanes = [];
    private sealed record DetailPane(Border Surface, ModelMonitorDetails View, TranslateTransform Motion,
        Point AnchorFraction, double AnchorRadius)
    {
        public Rect Bounds { get; set; } = Rect.Empty;

        public Point AnchorAt(Size size) => new(AnchorFraction.X * size.Width, AnchorFraction.Y * size.Height);
    }

    internal bool HasAcademicSource => _academicSource is not null;
    internal bool InspectorBusy => _busy;
    internal MainWindowViewModel? InspectorWorkspace => _workspaceViewModel;
    internal void RefreshInspectors() => RefreshView();

    internal ModelMonitorDetails OpenDetail(MonitorSelection selection)
    {
        if (MonitorLivePageTab.IsChecked != true) MonitorLivePageTab.IsChecked = true;
        var lastPlanet = _selection.Planet ?? ModelPlanetKind.Academic;
        _selection = selection;
        var alreadyOpen = _detailPanes.FirstOrDefault(pane => IsSameDetail(pane.View.Selection, selection));
        if (alreadyOpen is not null)
        {
            RefreshView();
            return alreadyOpen.View;
        }

        var view = new ModelMonitorDetails(this, selection, lastPlanet);
        var (anchor, radius) = OrbitCanvas.GetSelectionAnchor(selection);
        var anchorFraction = new Point(anchor.X / Math.Max(1, OrbitHost.ActualWidth),
            anchor.Y / Math.Max(1, OrbitHost.ActualHeight));
        var motion = new TranslateTransform();
        var surface = new Border
        {
            Background = DetailSurface,
            BorderBrush = DetailFrame,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = view,
            RenderTransform = motion,
            SnapsToDevicePixels = true
        };
        var detail = new DetailPane(surface, view, motion, anchorFraction, radius);
        view.CloseRequested += () => CloseDetail(detail);
        _detailPanes.Add(detail);
        OrbitDetailHost.Children.Add(surface);
        LayoutDetailPanes(animate: true);
        if (AnimateDetailPanes && !detail.Bounds.IsEmpty)
        {
            var approach = MotionToward(detail.Bounds, anchor);
            Animate(surface, OpacityProperty, 0, 1);
            Animate(motion, TranslateTransform.XProperty, approach.X, 0);
            Animate(motion, TranslateTransform.YProperty, approach.Y, 0);
        }
        RefreshView();
        return view;
    }

    private static bool IsSameDetail(MonitorSelection a, MonitorSelection b) => a.Kind == b.Kind &&
        a.CallId == b.CallId && (a.Kind == MonitorSelectionKind.Material ? a.Material == b.Material : a.Planet == b.Planet);

    private bool AnimateDetailPanes => IsVisible && SystemParameters.ClientAreaAnimation;

    private void OrbitHost_OnSizeChanged(object sender, SizeChangedEventArgs e) => LayoutDetailPanes(animate: false);

    private void LayoutDetailPanes(bool animate)
    {
        if (_detailPanes.Count == 0)
        {
            OrbitCanvas.SetDetailPanels([]);
            return;
        }
        var size = OrbitHost.RenderSize;
        if (size.Width <= 40 || size.Height <= 40) return;
        var viewport = new Rect(DetailGap, DetailGap, size.Width - DetailGap * 2, size.Height - DetailGap * 2);
        var panelSize = new Size(Math.Min(viewport.Width, Math.Clamp(size.Width * 0.34, 260, 360)),
            Math.Min(viewport.Height, Math.Clamp(size.Height * 0.7, 214, 320)));
        Rect[] placements;
        while (!TryLayoutPanes(size, viewport, panelSize, out placements)) RetireDetailPane(_detailPanes[0]);

        OrbitCanvas.SetDetailPanels(placements);
        for (var i = 0; i < _detailPanes.Count; i++)
        {
            var pane = _detailPanes[i];
            var previous = pane.Bounds;
            var bounds = placements[i];
            if (bounds == previous) continue;
            pane.Bounds = bounds;
            pane.Surface.Width = bounds.Width;
            pane.Surface.Height = bounds.Height;
            Canvas.SetLeft(pane.Surface, bounds.Left);
            Canvas.SetTop(pane.Surface, bounds.Top);
            if (animate && AnimateDetailPanes && !previous.IsEmpty)
            {
                Animate(pane.Motion, TranslateTransform.XProperty, previous.Left + pane.Motion.X - bounds.Left, 0);
                Animate(pane.Motion, TranslateTransform.YProperty, previous.Top + pane.Motion.Y - bounds.Top, 0);
            }
        }
    }

    private bool TryLayoutPanes(Size size, Rect viewport, Size panelSize, out Rect[] placements)
    {
        placements = new Rect[_detailPanes.Count];
        for (var i = 0; i < _detailPanes.Count; i++)
        {
            var pane = _detailPanes[i];
            var anchor = pane.AnchorAt(size);
            var bounds = FindNearbyBounds(anchor, pane.AnchorRadius, viewport, panelSize, placements.AsSpan(0, i));
            if (bounds is null && _detailPanes.Count > 1) return false;
            // On a very small canvas a single pane may need the ball's space. The ball still avoids the rectangle.
            placements[i] = bounds ?? ClampToViewport(anchor.X - panelSize.Width / 2, anchor.Y - panelSize.Height / 2,
                viewport, panelSize);
        }
        return true;
    }

    internal static Rect? FindNearbyBounds(Point anchor, double radius, Rect viewport, Size size, ReadOnlySpan<Rect> occupied)
    {
        var clearance = radius + DetailGap;
        var anchorSpace = new Rect(anchor.X - clearance, anchor.Y - clearance, clearance * 2, clearance * 2);
        var xs = new List<double> { anchor.X - size.Width / 2, anchorSpace.Left - size.Width, anchorSpace.Right,
            viewport.Left, viewport.Right - size.Width };
        var ys = new List<double> { anchor.Y - size.Height / 2, anchorSpace.Top - size.Height, anchorSpace.Bottom,
            viewport.Top, viewport.Bottom - size.Height };
        foreach (var other in occupied)
        {
            xs.Add(other.Left - DetailGap - size.Width);
            xs.Add(other.Right + DetailGap);
            ys.Add(other.Top - DetailGap - size.Height);
            ys.Add(other.Bottom + DetailGap);
        }

        Rect? best = null;
        var bestScore = double.PositiveInfinity;
        var maxDistance = Math.Max(110, clearance + 65);
        foreach (var x in xs)
        foreach (var y in ys)
        {
            var bounds = ClampToViewport(x, y, viewport, size);
            if (Overlaps(bounds, anchorSpace, gap: 0)) continue;
            var distance = (NearestPoint(bounds, anchor) - anchor).LengthSquared;
            if (distance > maxDistance * maxDistance) continue;
            var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            var score = distance + (center - anchor).LengthSquared * 0.25;
            if (score >= bestScore) continue;
            var overlaps = false;
            foreach (var other in occupied)
            {
                if (!Overlaps(bounds, other, DetailGap)) continue;
                overlaps = true;
                break;
            }
            if (overlaps) continue;
            best = bounds;
            bestScore = score;
        }
        return best;
    }

    private static bool Overlaps(Rect a, Rect b, double gap) => a.Left < b.Right + gap && a.Right > b.Left - gap &&
        a.Top < b.Bottom + gap && a.Bottom > b.Top - gap;

    private static Rect ClampToViewport(double x, double y, Rect viewport, Size size) => new(
        new Point(Math.Clamp(x, viewport.Left, Math.Max(viewport.Left, viewport.Right - size.Width)),
            Math.Clamp(y, viewport.Top, Math.Max(viewport.Top, viewport.Bottom - size.Height))), size);

    private static Point NearestPoint(Rect bounds, Point anchor) => new(Math.Clamp(anchor.X, bounds.Left, bounds.Right),
        Math.Clamp(anchor.Y, bounds.Top, bounds.Bottom));

    private static Vector MotionToward(Rect bounds, Point anchor)
    {
        var offset = anchor - NearestPoint(bounds, anchor);
        return offset.Length > 24 ? offset * (24 / offset.Length) : offset;
    }

    private void CloseDetail(DetailPane detail)
    {
        RetireDetailPane(detail);
        LayoutDetailPanes(animate: true);
        RefreshView();
    }

    private void RetireDetailPane(DetailPane pane)
    {
        if (!_detailPanes.Remove(pane)) return;
        if (_selection == pane.View.Selection && _detailPanes.LastOrDefault() is { } remaining)
            _selection = remaining.View.Selection;
        if (!AnimateDetailPanes || pane.Bounds.IsEmpty)
        {
            OrbitDetailHost.Children.Remove(pane.Surface);
            return;
        }

        pane.Surface.IsHitTestVisible = false;
        Panel.SetZIndex(pane.Surface, -1);
        var approach = MotionToward(pane.Bounds, pane.AnchorAt(OrbitHost.RenderSize));
        Animate(pane.Motion, TranslateTransform.XProperty, pane.Motion.X, approach.X);
        Animate(pane.Motion, TranslateTransform.YProperty, pane.Motion.Y, approach.Y);
        Animate(pane.Surface, OpacityProperty, pane.Surface.Opacity, 0, () => OrbitDetailHost.Children.Remove(pane.Surface));
    }

    private void ClearDetailPanes()
    {
        _detailPanes.Clear();
        OrbitDetailHost.Children.Clear();
        OrbitCanvas.SetDetailPanels([]);
    }

    private static void Animate(Animatable target, DependencyProperty property, double from, double to) =>
        target.BeginAnimation(property, DetailAnimation(from, to));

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
