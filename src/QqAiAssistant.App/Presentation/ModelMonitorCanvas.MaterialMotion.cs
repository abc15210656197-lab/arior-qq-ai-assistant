using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace QqAiAssistant.App.Presentation;

public sealed partial class ModelMonitorCanvas
{
    private const double MaterialResumeDuration = 0.8;
    private Window? _renderWindow;
    private bool _orbitCanvasLoaded;
    private ModelMonitorMaterialOrbits.Track[]? _materialTracks;
    private static readonly Pen SharedOrbitPen = FreezeDashedPen(Color.FromArgb(0xD0, 0xE7, 0xCF, 0x8C), 1.0, 3.5, 4.5);
    private StreamGeometry? _readingOrbitGuide;
    private ModelMonitorMaterialOrbits.Path? _readingOrbit;
    private ModelMonitorMaterialOrbits.Body[] _readingGuideHosts = [];
    private PlanetNode[] _trefoilPlanets = [];
    private Rect _readingGuideBounds;
    private StreamGeometry? _sharedOrbitGuide;
    private StreamGeometry? _dockedPairGuide;
    private ModelMonitorMaterialOrbits.Track[]? _dockedPairTracks;
    private Rect[] _singleOrbitGuideBounds = [];
    private readonly HashSet<PlanetNode> _sharedGuideHosts = [];
    private bool _hasMovingMaterialTrack;
    private CancellationTokenSource? _materialPlan;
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
        _materialPlan?.Cancel();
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

    private void ResetMaterialTracks()
    {
        _materialPlan?.Cancel();
        _materialLayoutRevision++;
        _materialTracks = null;
        _sharedOrbitGuide = null;
        _singleOrbitGuideBounds = [];
        _sharedGuideHosts.Clear();
        _hasMovingMaterialTrack = false;
        _materialOrbitSeconds = 0;
        _materialResumeSeconds = 0;
    }

    private bool PrepareMaterialOrbits(bool forStaticGuide = false)
    {
        var canAdvance = CanAdvanceMaterialOrbits();
        if (!canAdvance && !(forStaticGuide && _hasLaidOut && !_orbitIsSettling && !_dragMoved)) return false;
        if (_materialTracks is not null) return canAdvance && _hasMovingMaterialTrack;
        if (_materialPlan is not null) return false;
        if (MaterialOrbitsPaused && _dockedPairTracks is not null) return false;

        var bodies = new Dictionary<PlanetNode, ModelMonitorMaterialOrbits.Body>(_planets.Count);
        foreach (var planet in _planets)
            bodies.Add(planet, new(new(planet.X, planet.Y), planet.Radius + PlanetHitPadding));

        var materials = new ModelMonitorMaterialOrbits.Material[_materials.Length];
        var usesReadingHosts = new bool[materials.Length];
        for (var i = 0; i < materials.Length; i++)
        {
            var material = _materials[i];
            var center = _dockedPairTracks?[i] is { IsMoving: true } dock
                ? dock.Rest : new Point(material.X, material.Y);
            materials[i] = new(center, material.Radius + MaterialHitPadding,
                material.CapturedBy.Select(host => bodies[host]).ToArray(), GetMaterialMotionBounds(material));
            usesReadingHosts[i] = _trefoilPlanets.Length == 3 && material.CapturedBy.Count == 3 &&
                material.CapturedBy.All(_trefoilPlanets.Contains);
            material.Vx = material.Vy = 0;
        }

        // Only one calculation can run at a time. The next layout schedules its own plan when this one finishes.
        var plan = _materialPlan = new CancellationTokenSource();
        var revision = _materialLayoutRevision;
        var obstacles = bodies.Values.ToArray();
        var readingOrbit = _readingOrbit;
        var readingHosts = _trefoilPlanets.Select(planet => bodies[planet]).ToArray();
        var dockedPairTracks = _dockedPairTracks;
        var dockedPairOrbit = dockedPairTracks?.First(track => track.IsMoving).Orbit;
        _ = Task.Run(() =>
        {
            ModelMonitorMaterialOrbits.Track[]? tracks = null;
            try { tracks = ModelMonitorMaterialOrbits.Plan(materials, obstacles, plan.Token, readingOrbit, readingHosts, dockedPairTracks); }
            catch (OperationCanceledException) when (plan.IsCancellationRequested) { }
            catch (Exception error)
            {
                Debug.WriteLine(error);
                tracks = materials.Select((material, index) => dockedPairTracks?[index] is { IsMoving: true } dock
                    ? dock : new ModelMonitorMaterialOrbits.Track(material.Rest)).ToArray();
            }

            var readingTrack = tracks?.Where((track, index) => usesReadingHosts[index] && track.HostCount == 3)
                .FirstOrDefault().Orbit;
            var guide = tracks is null || plan.IsCancellationRequested ? null : CreateSharedOrbitGuide(
                tracks.Where(track => !ReferenceEquals(track.Orbit, readingTrack) && !ReferenceEquals(track.Orbit, dockedPairOrbit)));
            var circles = tracks is null || plan.IsCancellationRequested ? [] : tracks
                .Where(track => track.HostCount == 1).Select(track => track.Orbit!).Distinct()
                .Select(path => path.Bounds).ToArray();
            if (Dispatcher.HasShutdownStarted) return;
            _ = Dispatcher.InvokeAsync(() =>
            {
                _materialPlan = null;
                var apply = !plan.IsCancellationRequested && revision == _materialLayoutRevision;
                plan.Dispose();
                if (apply && tracks is not null)
                {
                    _materialTracks = tracks;
                    _hasMovingMaterialTrack = tracks.Any(track => track.IsMoving);
                    _sharedOrbitGuide = guide;
                    _singleOrbitGuideBounds = circles;
                    if (readingTrack is not null) SetReadingOrbit(readingTrack);
                    for (var i = 0; i < tracks.Length; i++)
                        if (tracks[i].HostCount != 0)
                            _sharedGuideHosts.UnionWith(_materials[i].CapturedBy);
                }
                if (HasVisibleOrbitCanvas()) DrawOrbitFrame();
                UpdateRenderingSubscription();
            }, DispatcherPriority.Background);
        });
        return false;
    }

    private static StreamGeometry? CreateSharedOrbitGuide(IEnumerable<ModelMonitorMaterialOrbits.Track> tracks)
    {
        var paths = tracks.Where(track => track.HostCount is 2 or 3).DistinctBy(track => track.Orbit).ToArray();
        return paths.Length == 0 ? null : CreateOrbitGuide(paths.Select(track => track.GuidePoints));
    }

    private static StreamGeometry CreateOrbitGuide(IEnumerable<IReadOnlyList<Point>> paths)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            foreach (var points in paths)
            {
                context.BeginFigure(points[0], isFilled: false, isClosed: true);
                for (var i = 1; i < points.Count - 1; i++)
                    context.LineTo(points[i], isStroked: true, isSmoothJoin: true);
            }
        }
        geometry.Freeze();
        return geometry;
    }

    private void UpdateTrefoilOrbitGuide(PlanetNode[] planets, double width, double height)
    {
        _trefoilPlanets = planets;
        var bounds = new Rect(new Point(0, _starDepth + 8), new Point(width, Math.Max(_starDepth + 8, height)));
        var hosts = planets.Select(planet => new ModelMonitorMaterialOrbits.Body(
            new Point(planet.TargetX, planet.TargetY), planet.Radius + PlanetHitPadding)).ToArray();
        if (_readingGuideBounds == bounds && _readingGuideHosts.SequenceEqual(hosts)) return;
        _readingGuideBounds = bounds;
        _readingGuideHosts = hosts;
        SetReadingOrbit(ModelMonitorMaterialOrbits.ReadingTrefoilGuide(hosts, bounds));
    }

    private void SetReadingOrbit(ModelMonitorMaterialOrbits.Path? orbit)
    {
        if (ReferenceEquals(_readingOrbit, orbit)) return;
        _readingOrbit = orbit;
        _readingOrbitGuide = orbit is null ? null : CreateOrbitGuide([orbit.GuidePoints]);
    }

    private void ClearTrefoilOrbitGuide()
    {
        _trefoilPlanets = [];
        SetReadingOrbit(null);
        _readingGuideHosts = [];
    }

    private void DrawMaterialOrbitGuides(DrawingContext dc, PlanetNode[] activePlanets)
    {
        // A static or paused canvas still shows the shared route. The geometry is
        // frozen off-thread and reused until the host layout actually changes.
        if (_materialTracks is null && _materialPlan is null && HasVisibleOrbitCanvas() &&
            _materials.Any(material => material.CapturedBy.Count > 0))
            PrepareMaterialOrbits(forStaticGuide: true);

        if (_orbitIsSettling || _dragMoved) return;
        if (_readingOrbitGuide is not null) dc.DrawGeometry(null, SharedOrbitPen, _readingOrbitGuide);
        if (_dockedPairGuide is not null) dc.DrawGeometry(null, SharedOrbitPen, _dockedPairGuide);
        foreach (var planet in activePlanets)
        {
            if (_dockedPairGuide is not null || _sharedGuideHosts.Contains(planet) ||
                (_readingOrbitGuide is not null && _trefoilPlanets.Contains(planet))) continue;
            var radius = planet.Radius + NearOrbitOffset;
            dc.DrawEllipse(null, NearOrbitDashedPen, new Point(planet.X, planet.Y), radius, radius);
        }
        foreach (var bounds in _singleOrbitGuideBounds)
            dc.DrawEllipse(null, NearOrbitDashedPen, new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2),
                bounds.Width / 2, bounds.Height / 2);
        if (_sharedOrbitGuide is not null) dc.DrawGeometry(null, SharedOrbitPen, _sharedOrbitGuide);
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
