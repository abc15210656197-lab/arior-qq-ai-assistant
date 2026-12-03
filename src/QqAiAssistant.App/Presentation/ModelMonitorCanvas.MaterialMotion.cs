using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace QqAiAssistant.App.Presentation;

public sealed partial class ModelMonitorCanvas
{
    private const double MaterialResumeDuration = 0.8;
    private Window? _renderWindow;
    private bool _orbitCanvasLoaded;
    private ModelMonitorMaterialOrbits.Track[]? _materialTracks;
    private bool _hasMovingMaterialTrack;
    private bool _materialPlanPending;
    private int _materialLayoutRevision;
    private bool _detailPaneClosing;
    private double _materialOrbitSeconds;
    private double _materialResumeSeconds;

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
        if (e.PropertyName != nameof(SystemParameters.ClientAreaAnimation)) return;
        if (Dispatcher.CheckAccess()) RefreshOrbitAnimationPreference();
        else if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(RefreshOrbitAnimationPreference);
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

    private void ResetMaterialTracks()
    {
        _materialLayoutRevision++;
        _materialTracks = null;
        _hasMovingMaterialTrack = false;
        _materialOrbitSeconds = 0;
        _materialResumeSeconds = 0;
    }

    private bool PrepareMaterialOrbits()
    {
        if (!CanAdvanceMaterialOrbits()) return false;
        if (_materialTracks is not null) return _hasMovingMaterialTrack;
        if (_materialPlanPending) return false;

        var bodies = new Dictionary<PlanetNode, ModelMonitorMaterialOrbits.Body>(_planets.Count);
        foreach (var planet in _planets)
            bodies.Add(planet, new(new(planet.X, planet.Y), planet.Radius + PlanetHitPadding));

        var materials = new ModelMonitorMaterialOrbits.Material[_materials.Length];
        for (var i = 0; i < materials.Length; i++)
        {
            var material = _materials[i];
            var center = new Point(material.X, material.Y);
            materials[i] = new(center, material.Radius + MaterialHitPadding,
                material.CapturedBy.Select(host => bodies[host]).ToArray(), GetMaterialMotionBounds(material));
            material.Vx = material.Vy = 0;
        }

        // Only one calculation can run at a time. The next layout schedules its own plan when this one finishes.
        _materialPlanPending = true;
        var revision = _materialLayoutRevision;
        var obstacles = bodies.Values.ToArray();
        _ = Task.Run(() =>
        {
            ModelMonitorMaterialOrbits.Track[] tracks;
            try { tracks = ModelMonitorMaterialOrbits.Plan(materials, obstacles); }
            catch (Exception error)
            {
                Debug.WriteLine(error);
                tracks = materials.Select(material => new ModelMonitorMaterialOrbits.Track(material.Rest)).ToArray();
            }

            if (Dispatcher.HasShutdownStarted) return;
            _ = Dispatcher.InvokeAsync(() =>
            {
                _materialPlanPending = false;
                if (revision == _materialLayoutRevision)
                {
                    _materialTracks = tracks;
                    _hasMovingMaterialTrack = tracks.Any(track => track.IsMoving);
                }
                UpdateRenderingSubscription();
            }, DispatcherPriority.Background);
        });
        return false;
    }

    private Rect GetMaterialMotionBounds(MaterialNode material)
    {
        var edge = material.Radius + MaterialHitPadding + 1;
        var top = _starDepth + 8 + edge;
        return new Rect(new Point(edge, top),
            new Point(Math.Max(edge, ActualWidth - edge), Math.Max(top, ActualHeight - edge)));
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
            var position = _materialTracks![i].PositionAt(_materialOrbitSeconds);
            (_materials[i].X, _materials[i].Y) = (position.X, position.Y);
        }
    }
}
