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
    private const double MinimumDetailHeight = 224;
    private static readonly Duration DetailMotion = TimeSpan.FromMilliseconds(190);
    private static readonly SolidColorBrush DetailSurface = FreezeBrush(255, 252, 245);
    private static readonly SolidColorBrush DetailFrame = FreezeBrush(205, 178, 135);

    private readonly List<DetailPane> _detailPanes = [];
    private sealed record DetailPane(Border Surface, ModelMonitorDetails View, TranslateTransform Motion);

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
        var detail = new DetailPane(surface, view, motion);
        view.CloseRequested += () => CloseDetail(detail);
        _detailPanes.Add(detail);
        OrbitDetailHost.Children.Add(surface);
        LayoutDetailPanes(animate: true);
        if (AnimateDetailPanes)
        {
            Animate(surface, OpacityProperty, 0, 1);
            Animate(motion, TranslateTransform.XProperty, 18, 0);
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
        var width = OrbitHost.ActualWidth;
        var height = OrbitHost.ActualHeight;
        if (width <= 40 || height <= 40) return;
        var available = height - DetailGap * 2;
        var capacity = Math.Clamp((int)((available + DetailGap) / (MinimumDetailHeight + DetailGap)), 1, 3);
        while (_detailPanes.Count > capacity) RetireDetailPane(_detailPanes[0]);

        if (_detailPanes.Count == 0)
        {
            OrbitCanvas.SetDetailInset(0);
            return;
        }

        var panelWidth = Math.Min(Math.Clamp(width * 0.36, 280, 370), width * 0.55);
        var panelHeight = Math.Min(376, (available - (_detailPanes.Count - 1) * DetailGap) / _detailPanes.Count);
        OrbitCanvas.SetDetailInset(panelWidth + DetailGap * 2);
        for (var i = 0; i < _detailPanes.Count; i++)
        {
            var pane = _detailPanes[i];
            var previousTop = Canvas.GetTop(pane.Surface);
            var top = DetailGap + i * (panelHeight + DetailGap);
            pane.Surface.Width = panelWidth;
            pane.Surface.Height = panelHeight;
            Canvas.SetRight(pane.Surface, DetailGap);
            Canvas.SetTop(pane.Surface, top);
            if (animate && AnimateDetailPanes && !double.IsNaN(previousTop) && Math.Abs(previousTop - top) >= 1)
                Animate(pane.Motion, TranslateTransform.YProperty, previousTop + pane.Motion.Y - top, 0);
        }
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
        if (!AnimateDetailPanes)
        {
            OrbitDetailHost.Children.Remove(pane.Surface);
            return;
        }

        pane.Surface.IsHitTestVisible = false;
        Panel.SetZIndex(pane.Surface, -1);
        Animate(pane.Motion, TranslateTransform.XProperty, pane.Motion.X, 20);
        Animate(pane.Surface, OpacityProperty, pane.Surface.Opacity, 0, () => OrbitDetailHost.Children.Remove(pane.Surface));
    }

    private void ClearDetailPanes()
    {
        _detailPanes.Clear();
        OrbitDetailHost.Children.Clear();
        OrbitCanvas.SetDetailInset(0);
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
