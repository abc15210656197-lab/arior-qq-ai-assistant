using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using Orbits = QqAiAssistant.App.Presentation.ModelMonitorMaterialOrbits;

namespace QqAiAssistant.App.Presentation;

public sealed partial class ModelMonitorCanvas
{
    private const double MaterialResumeDuration = 0.8;
    private Window? _renderWindow;
    private bool _orbitCanvasLoaded;
    private Orbits.Dock?[]? _materialTracks;
    private static readonly Pen SharedOrbitPen = FreezeDashedPen(Color.FromArgb(0xD0, 0xE7, 0xCF, 0x8C), 1.0, 3.5, 4.5);
    private Orbits.Path? _displayOrbit;
    private Geometry? _orbitGuide;
    private Point _trefoilLeft;
    private PlanetNode[] _trefoilPlanets = [];
    private double _trefoilSpan;
    private bool _hasMovingMaterialTrack;
    private bool _detailPaneClosing;
    private double _materialOrbitSeconds;
    private double _materialResumeSeconds = MaterialResumeDuration;

    private bool MaterialOrbitsPaused => _openDetailTargets.Length != 0 || _detailPaneClosing;

    internal bool IsMaterialMotionReady => _materialTracks is not null;
    internal bool IsOrbitRenderingSubscribed => _renderingHooked;

    private void OnOrbitCanvasLoaded(object sender, RoutedEventArgs e)
    {
        _orbitCanvasLoaded = true;
        SystemParameters.StaticPropertyChanged += OnOrbitSystemParametersChanged;
        _renderWindow = Window.GetWindow(this);
        if (_renderWindow is { } window)
        {
            window.Activated += OnRenderWindowChanged;
            window.Deactivated += OnRenderWindowChanged;
            window.StateChanged += OnRenderWindowChanged;
            window.Closed += OnRenderWindowClosed;
        }
        UpdateRenderingSubscription();
    }

    private void OnOrbitCanvasUnloaded(object sender, RoutedEventArgs e) => DetachRenderWindow();

    private void OnRenderWindowClosed(object? sender, EventArgs e) => DetachRenderWindow();

    private void OnRenderWindowChanged(object? sender, EventArgs e) => UpdateRenderingSubscription();

    private void OnOrbitSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        Action? refresh = e.PropertyName switch
        {
            nameof(SystemParameters.ClientAreaAnimation) => RefreshOrbitAnimationPreference,
            nameof(SystemParameters.UxThemeName) or nameof(SystemParameters.UxThemeColor) or
                nameof(SystemParameters.HighContrast) or nameof(SystemParameters.WindowGlassColor) => RefreshOrbitTheme,
            _ => null
        };
        if (refresh is null) return;
        if (Dispatcher.CheckAccess()) refresh();
        else if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(refresh);
    }

    private void RefreshOrbitTheme()
    {
        ClearDrawingCaches();
        InvalidateVisual();
    }

    private void RefreshOrbitAnimationPreference()
    {
        _materialResumeSeconds = 0;
        UpdateRenderingSubscription();
    }

    private void DetachRenderWindow()
    {
        _orbitCanvasLoaded = false;
        SystemParameters.StaticPropertyChanged -= OnOrbitSystemParametersChanged;
        ClearDrawingCaches();
        if (_renderWindow is { } window)
        {
            window.Activated -= OnRenderWindowChanged;
            window.Deactivated -= OnRenderWindowChanged;
            window.StateChanged -= OnRenderWindowChanged;
            window.Closed -= OnRenderWindowClosed;
            _renderWindow = null;
        }
        StopRendering();
    }

    private bool HasVisibleOrbitCanvas() =>
        _orbitCanvasLoaded && IsVisible && IsHitTestVisible && ActualWidth > 40 && ActualHeight > 40 &&
        _renderWindow?.WindowState != WindowState.Minimized;

    private bool CanRenderOrbitFrames() => HasVisibleOrbitCanvas() && _renderWindow?.IsActive != false;

    private bool CanAdvanceMaterialOrbits() => SystemParameters.ClientAreaAnimation && _hasLaidOut &&
        !MaterialOrbitsPaused && !_orbitIsSettling && !_dragMoved;

    private bool PrepareMaterialOrbits() => _hasMovingMaterialTrack && CanAdvanceMaterialOrbits();

    private static Geometry CreateOrbitGuide(Orbits.Path path)
    {
        if (path.HostCount == 1)
        {
            var ring = new EllipseGeometry(path.Bounds);
            ring.Freeze();
            return ring;
        }
        var points = path.GuidePoints;
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(points[0], isFilled: false, isClosed: true);
            for (var i = 1; i < points.Count - 1; i++)
                context.LineTo(points[i], isStroked: true, isSmoothJoin: true);
        }
        geometry.Freeze();
        return geometry;
    }

    private void DrawMaterialOrbitGuide(DrawingContext dc)
    {
        if (_dragMoved || _orbitGuide is null) return;
        dc.DrawGeometry(null, _orbitGuide is EllipseGeometry ? NearOrbitDashedPen : SharedOrbitPen, _orbitGuide);
    }

    private void StepMaterialOrbits(double seconds)
    {
        // Integrate the speed ramp so pausing keeps the exact phase and the first resumed frame moves gently.
        var rampSeconds = Math.Min(seconds, MaterialResumeDuration - _materialResumeSeconds);
        var startSpeed = _materialResumeSeconds / MaterialResumeDuration;
        _materialResumeSeconds = Math.Min(MaterialResumeDuration, _materialResumeSeconds + rampSeconds);
        var endSpeed = _materialResumeSeconds / MaterialResumeDuration;
        _materialOrbitSeconds += rampSeconds * (startSpeed + endSpeed) / 2 + (seconds - rampSeconds);

        for (var i = 0; i < _materials.Length; i++)
        {
            if (_materialTracks![i] is not { } dock) continue;
            var position = dock.At(_materialOrbitSeconds);
            (_materials[i].X, _materials[i].Y) = (position.X, position.Y);
        }
    }
}
