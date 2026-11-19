using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using ShapePath = System.Windows.Shapes.Path;
using System.Windows.Threading;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

/// <summary>Logarithmic overview linked to a linear, progressively zoomed detail domain.</summary>
public sealed class RangeTimeline : Grid
{
    internal const double Gutter = 14;
    internal const double OverviewY = 27;
    internal const double DetailY = 88;
    private static readonly Brush Accent = FrozenBrush("#6A005E");
    private static readonly Brush Muted = FrozenBrush("#786F79");
    private static readonly Brush ActiveHandleFill = FrozenBrush("#F4E4F1");
    private static readonly Brush OriginHandleFill = FrozenBrush("#ECE8ED");
    private static readonly Brush OriginHandleStroke = FrozenBrush("#9B929D");
    private readonly DrawingSurface _drawing;
    private readonly Border _overviewHitSurface = RailHitSurface();
    private readonly Border _detailHitSurface = RailHitSurface();
    private readonly Canvas _segments = new() { Height = 16, VerticalAlignment = VerticalAlignment.Top, ClipToBounds = true };
    private readonly Border _locatorLine = new()
    {
        Name = "TimelineLocatorLine", Width = 1.5, Height = 36, Background = Accent,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false, Visibility = Visibility.Collapsed
    };
    private readonly TextBlock _locatorTime = new()
    { Name = "TimelineLocatorTime", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Accent };
    private readonly Border _locatorLabel;
    private readonly Border _originOverview = OriginHandle("TimelineOriginOverview");
    private readonly Border _originDetail = OriginHandle("TimelineOriginDetail");
    private readonly Thumb[] _handles;
    private TimeRangeViewModel? _range;
    private PrecisionTimelineViewport? _detailDomain;
    private DateTimeOffset _overviewAnchor;
    private bool _overviewEndsAtNow;
    private double _overviewMaximumAge;
    private bool _dragging;
    private bool _interactionChanged;
    private bool _fine;
    private bool _end;
    private bool _attached;
    private bool _segmentsDirty;
    private bool _hasLoadingSegments;
    private double _interactionRailWidth;
    private double _interactionDetailY;
    private bool _isEmbeddedComposerLayout;
    private bool _isOverviewOnly;
    private DateTimeOffset _originStart;
    private DateTimeOffset _originEnd;
    private bool _originFollowNow;
    private TimelineConnection _originStartConnection;
    private TimelineConnection _originEndConnection;
    private DispatcherOperation? _pendingSegments;
    private INotifyCollectionChanged? _segmentChanges;

    public static readonly DependencyProperty SegmentsSourceProperty = DependencyProperty.Register(
        nameof(SegmentsSource), typeof(IEnumerable<CoverageTimelineSegment>), typeof(RangeTimeline),
        new PropertyMetadata(null, (sender, args) => ((RangeTimeline)sender).OnSegmentsChanged(args.NewValue)));
    public IEnumerable<CoverageTimelineSegment>? SegmentsSource
    { get => (IEnumerable<CoverageTimelineSegment>?)GetValue(SegmentsSourceProperty); set => SetValue(SegmentsSourceProperty, value); }
    public event EventHandler<CoverageSegmentSelectedEventArgs>? SegmentSelected;

    /// <summary>Places the linked rails around a composer while leaving its middle available to the editor.</summary>
    public bool IsEmbeddedComposerLayout
    {
        get => _isEmbeddedComposerLayout;
        set
        {
            if (_isEmbeddedComposerLayout == value) return;
            EndInteraction();
            _isEmbeddedComposerLayout = value;
            Height = MinHeight = value ? 184 : 132;
            Background = value ? null : Brushes.Transparent;
            _overviewHitSurface.Visibility = _detailHitSurface.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            UpdateGeometry();
        }
    }

    /// <summary>Shows only the coarse upper rail (no detail rail, status strip or linking lines); used where status bars sit below.</summary>
    public bool IsOverviewOnly
    {
        get => _isOverviewOnly;
        set
        {
            if (_isOverviewOnly == value) return;
            EndInteraction();
            _isOverviewOnly = value;
            Height = MinHeight = value ? OverviewOnlyHeight : IsEmbeddedComposerLayout ? 184 : 132;
            ToolTip = value ? "拖动两端选择时间范围，近期的刻度更宽；方向键每次 15 分钟。" : DualRailToolTip;
            AutomationProperties.SetName(this, value ? "时间范围" : "双层时间范围与收录状态");
            UpdateGeometry();
        }
    }

    internal const double OverviewOnlyHeight = 64;
    private const string DualRailToolTip = "上层采用近期更宽的渐进刻度，下层按所选范围线性放大；下层方向键每次 1 分钟，Shift 每次 15 分钟。点击色段查看状态与重试。";

    public RangeTimeline()
    {
        Height = 132;
        MinHeight = 132;
        Background = Brushes.Transparent;
        Focusable = true;
        _drawing = new DrawingSurface(this) { IsHitTestVisible = false };
        Children.Add(_drawing);
        Children.Add(_overviewHitSurface);
        Children.Add(_detailHitSurface);
        Children.Add(_segments);
        Children.Add(_originOverview);
        Children.Add(_originDetail);
        _locatorLabel = new Border
        {
            Name = "TimelineLocatorLabel", Child = _locatorTime, Background = Brushes.White,
            BorderBrush = Accent, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 3, 5, 3), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, Visibility = Visibility.Collapsed
        };
        Children.Add(_locatorLine);
        Children.Add(_locatorLabel);
        _handles = [CreateHandle(false, false), CreateHandle(false, true), CreateHandle(true, false), CreateHandle(true, true)];
        foreach (var handle in _handles) Children.Add(handle);
        Loaded += (_, _) => { Attach(); OnSegmentsChanged(SegmentsSource); };
        Unloaded += (_, _) =>
        {
            EndInteraction(); Detach(); _pendingSegments?.Abort(); _pendingSegments = null;
            if (_segmentChanges is not null) _segmentChanges.CollectionChanged -= SegmentsChanged;
            _segmentChanges = null;
            ReportLoading();
        };
        // The shared loading shimmer runs only while loading segments are actually on screen.
        _segments.IsVisibleChanged += (_, _) => ReportLoading();
        DataContextChanged += (_, _) => { EndInteraction(); Detach(); Attach(); UpdateGeometry(); };
        SizeChanged += (_, _) => UpdateGeometry();
        IsEnabledChanged += (_, _) => { if (!IsEnabled) EndInteraction(); UpdateGeometry(); };
        ToolTip = DualRailToolTip;
        AutomationProperties.SetName(this, "双层时间范围与收录状态");
        UpdateGeometry();
    }

    private Thumb CreateHandle(bool fine, bool end)
    {
        var chrome = new FrameworkElementFactory(typeof(Border));
        chrome.SetBinding(Border.BackgroundProperty, new Binding(nameof(Control.Background)) { RelativeSource = RelativeSource.TemplatedParent });
        chrome.SetValue(Border.BorderBrushProperty, Accent);
        chrome.SetBinding(Border.BorderThicknessProperty, new Binding(nameof(Control.BorderThickness)) { RelativeSource = RelativeSource.TemplatedParent });
        chrome.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        var handle = new Thumb
        {
            Width = 12, Height = 24, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top, Cursor = Cursors.SizeWE,
            Template = new ControlTemplate(typeof(Thumb)) { VisualTree = chrome }, Focusable = true,
            Background = Brushes.White, BorderThickness = new Thickness(2)
        };
        AutomationProperties.SetAutomationId(handle, (fine ? "Detail" : "Overview") + (end ? "End" : "Start"));
        AutomationProperties.SetName(handle, (fine ? "精调" : "粗选") + (end ? "结束时间" : "开始时间"));
        handle.DragStarted += (_, _) => BeginInteraction(fine, end);
        handle.DragDelta += (_, _) => MoveInteraction(Mouse.GetPosition(this).X);
        handle.DragCompleted += (_, _) => EndInteraction();
        handle.LostMouseCapture += (_, _) => { if (!handle.IsDragging) EndInteraction(); };
        handle.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Left or Key.Right)) return;
            Nudge(fine, end, e.Key == Key.Right ? 1 : -1, (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
            e.Handled = true;
        };
        return handle;
    }

    private void Attach()
    {
        if (_attached || DataContext is not TimeRangeViewModel range) return;
        _range = range;
        range.PropertyChanged += OnRangeChanged;
        _attached = true;
        UpdateGeometry();
    }
    private void Detach()
    {
        if (_range is not null) _range.PropertyChanged -= OnRangeChanged;
        _attached = false;
        _range = null;
    }
    private void OnRangeChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_dragging && _range?.IsValid != true) EndInteraction();
        UpdateGeometry();
    }
    private double AvailableRailWidth => Math.Max(1, ActualWidth - Gutter * 2);
    private double RailWidth => _dragging ? _interactionRailWidth : AvailableRailWidth;
    internal double OverviewRailY => OverviewY;
    private double LayoutDetailRailY => IsEmbeddedComposerLayout
        ? (ActualHeight > 0 ? ActualHeight : double.IsFinite(Height) ? Height : MinHeight) - 26
        : DetailY;
    internal double DetailRailY => _dragging ? _interactionDetailY : LayoutDetailRailY;
    private double CaptionY => IsEmbeddedComposerLayout ? DetailRailY + 12 : 109;
    private double LocatorLabelY => IsEmbeddedComposerLayout ? Math.Max(OverviewRailY + 20, DetailRailY - 42) : 47;
    internal double OverviewX(DateTimeOffset at) => Gutter +
        TimelineScale.ToFraction((_overviewAnchor - at).TotalMinutes, _overviewMaximumAge) * RailWidth;
    internal double DetailX(DateTimeOffset at) => Gutter + (_detailDomain?.Fraction(at) ?? 0) * RailWidth;
    internal PrecisionTimelineViewport? DetailDomain => _detailDomain;
    internal DateTimeOffset? ActiveLocatorTime => _dragging && _range?.IsValid == true
        ? _end ? _range.EndUtcExclusive : _range.StartUtcInclusive : null;
    internal DateTimeOffset? OriginLocatorTime => _dragging ? _end ? _originEnd : _originStart : null;
    internal double? PreviewDetailX => ActiveLocatorTime is { } at ? PreviewX(at) : null;
    internal bool PreviewOutsideRange => ActiveLocatorTime is { } at && _detailDomain is { } domain &&
        (at < domain.StartUtc || at > domain.EndUtc);
    internal IReadOnlyList<TimelineConnection> ConnectionGeometry { get; private set; } = [];
    internal IReadOnlyList<TimelineConnection> VisibleConnections => IsEmbeddedComposerLayout && !_dragging ? [] : ConnectionGeometry;
    internal IReadOnlyList<TimelineOverviewMarker> OverviewMarkers
    {
        get
        {
            var markers = new List<TimelineOverviewMarker>
            {
                new(0, _overviewMaximumAge > 30 * 1440 ? "更早" : "一个月")
            };
            // Week and day are labelled where the logarithmic curve places them; a crowded label is omitted.
            foreach (var (age, label) in new[] { (7 * 1440d, "一周"), (1440d, "一天") })
            {
                var fraction = TimelineScale.ToFraction(age, _overviewMaximumAge);
                if ((fraction - markers[^1].Fraction) * RailWidth >= 28 && (1 - fraction) * RailWidth >= 28)
                    markers.Add(new(fraction, label));
            }
            markers.Add(new(1, _overviewEndsAtNow ? "现在" : "结束"));
            return markers;
        }
    }

    private double PreviewX(DateTimeOffset at)
    {
        if (_detailDomain is not { } domain) return Gutter;
        if (at < domain.StartUtc) return Gutter - 7;
        if (at > domain.EndUtc) return Gutter + RailWidth + 7;
        return DetailX(at);
    }

    private static Border OriginHandle(string name) => new()
    {
        Name = name, Width = 12, Height = 24, Background = OriginHandleFill,
        BorderBrush = OriginHandleStroke, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(4),
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false, Focusable = false, Visibility = Visibility.Collapsed
    };

    private static Border RailHitSurface() => new()
    {
        Height = 28, Background = Brushes.Transparent,
        HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top,
        Focusable = false, Visibility = Visibility.Collapsed
    };

    private void UpdateGeometry()
    {
        _overviewHitSurface.Margin = new Thickness(0, OverviewRailY - 14, 0, 0);
        _detailHitSurface.Margin = new Thickness(0, DetailRailY - 14, 0, 0);
        var canInteract = IsEnabled && _range?.IsValid == true;
        for (var index = 0; index < _handles.Length; index++)
        {
            // Without a detail rail its two handles are absent, not merely disabled.
            var shown = canInteract && !(IsOverviewOnly && index >= 2);
            _handles[index].Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            _handles[index].IsEnabled = shown;
        }
        _segments.Visibility = canInteract && !IsOverviewOnly ? Visibility.Visible : Visibility.Collapsed;
        _segments.IsEnabled = canInteract && !_dragging;
        if (_range is null || !canInteract)
        {
            _locatorLine.Visibility = _locatorLabel.Visibility = Visibility.Collapsed;
            _originOverview.Visibility = _originDetail.Visibility = Visibility.Collapsed;
            _detailDomain = null;
            ConnectionGeometry = [];
            _drawing.InvalidateVisual(); return;
        }
        if (!_dragging)
        {
            var now = _range.CaptureUtcNow();
            // Follow-now uses the same captured instant for the rail and its end.
            // Repainting must not move the handle or mutate an active request's scope;
            // the next explicit question/refresh resolves the real current time.
            _overviewEndsAtNow = _range.FollowNow || _range.EndUtcExclusive <= now;
            _overviewAnchor = _range.FollowNow || !_overviewEndsAtNow ? _range.EndUtcExclusive : now;
            _overviewMaximumAge = Math.Max(30 * 1440, (_overviewAnchor - _range.StartUtcInclusive).TotalMinutes + 1440);
        }
        if (!_dragging || _detailDomain is null)
        {
            if (_detailDomain is not { } current || current.StartUtc != _range.StartUtcInclusive || current.EndUtc != _range.EndUtcExclusive)
                _detailDomain = new(_range.StartUtcInclusive, _range.EndUtcExclusive);
        }
        for (var index = 0; index < _handles.Length; index++)
        {
            var fine = index >= 2;
            var end = index % 2 == 1;
            var at = _dragging && end != _end ? end ? _originEnd : _originStart
                : end ? _range.EndUtcExclusive : _range.StartUtcInclusive;
            var x = fine ? _dragging && end == _end ? PreviewX(at) : DetailX(at) : OverviewX(at);
            _handles[index].Margin = new Thickness(Math.Max(0, x - 6), (fine ? DetailRailY : OverviewRailY) - 12, 0, 0);
            _handles[index].ToolTip = (end ? "结束 " : "开始 ") + Local(at) + (fine ? " · ←/→ 1 分钟，Shift 15 分钟" : " · ←/→ 15 分钟");
            var linkedActive = _dragging && end == _end;
            _handles[index].Background = linkedActive ? ActiveHandleFill : Brushes.White;
            _handles[index].BorderThickness = new Thickness(linkedActive ? 3 : 2);
        }
        if (_dragging)
        {
            var origin = _end ? _originEndConnection : _originStartConnection;
            _originOverview.Visibility = Visibility.Visible;
            _originDetail.Visibility = IsOverviewOnly ? Visibility.Collapsed : Visibility.Visible;
            _originOverview.Margin = new Thickness(origin.Overview.X - 6, OverviewRailY - 12, 0, 0);
            _originDetail.Margin = new Thickness(origin.Detail.X - 6, DetailRailY - 12, 0, 0);
            ConnectionGeometry = [_originStartConnection, _originEndConnection,
                new(new(OverviewX(ActiveLocatorTime!.Value), OverviewRailY + 12),
                    new(PreviewX(ActiveLocatorTime.Value), DetailRailY - 13), true)];
        }
        else
        {
            _originOverview.Visibility = _originDetail.Visibility = Visibility.Collapsed;
            _segments.Margin = new Thickness(Gutter, DetailRailY - 8, Gutter, 0);
            ConnectionGeometry = [Connection(_range.StartUtcInclusive), Connection(_range.EndUtcExclusive)];
        }
        PositionSegments();
        UpdateLocator();
        _drawing.InvalidateVisual();
    }

    private void PositionSegments()
    {
        if (_detailDomain is null || _dragging) return;
        foreach (Button button in _segments.Children)
        {
            if (button.DataContext is not CoverageTimelineSegment segment) continue;
            var start = segment.StartUtc > _detailDomain.StartUtc ? segment.StartUtc : _detailDomain.StartUtc;
            var end = segment.EndUtc < _detailDomain.EndUtc ? segment.EndUtc : _detailDomain.EndUtc;
            button.Visibility = end > start ? Visibility.Visible : Visibility.Collapsed;
            if (end <= start) continue;
            var left = DetailX(start) - Gutter;
            Canvas.SetLeft(button, left);
            Canvas.SetTop(button, 0);
            button.Width = Math.Max(0, DetailX(end) - Gutter - left);
            button.Height = 16;
        }
    }

    private void UpdateLocator()
    {
        if (ActiveLocatorTime is not { } at)
        { _locatorLine.Visibility = _locatorLabel.Visibility = Visibility.Collapsed; return; }
        if (IsOverviewOnly)
        {
            // The exact time sits just under the upper rail, following the dragged end.
            _locatorLine.Visibility = Visibility.Collapsed;
            _locatorLabel.Visibility = Visibility.Visible;
            _locatorTime.Text = (_end ? "止 " : "起 ") + Local(at);
            AutomationProperties.SetName(_locatorTime, "所选时间 " + _locatorTime.Text);
            _locatorTime.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var width = _locatorTime.DesiredSize.Width + _locatorLabel.Padding.Left + _locatorLabel.Padding.Right +
                _locatorLabel.BorderThickness.Left + _locatorLabel.BorderThickness.Right;
            _locatorLabel.Margin = new Thickness(Math.Clamp(OverviewX(at) - width / 2, 0, Math.Max(0, ActualWidth - width)),
                OverviewRailY + 14, 0, 0);
            return;
        }
        var x = PreviewX(at);
        _locatorLine.Visibility = _locatorLabel.Visibility = Visibility.Visible;
        _locatorLine.Margin = new Thickness(Math.Max(0, x - .75), DetailRailY - 18, 0, 0);
        _locatorLine.Height = IsEmbeddedComposerLayout ? 30 : 36;
        _locatorTime.Text = (_end ? "止 " : "起 ") + Local(at) + (PreviewOutsideRange ? " · 范围外" : string.Empty);
        AutomationProperties.SetName(_locatorTime, "下层对应时间 " + _locatorTime.Text);
        // Border.DesiredSize includes its existing margin. Measure the text so
        // the previous pointer position cannot feed back into label centering.
        _locatorTime.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var labelWidth = _locatorTime.DesiredSize.Width + _locatorLabel.Padding.Left + _locatorLabel.Padding.Right +
            _locatorLabel.BorderThickness.Left + _locatorLabel.BorderThickness.Right;
        var left = Math.Clamp(x - labelWidth / 2, 0, Math.Max(0, ActualWidth - labelWidth));
        _locatorLabel.Margin = new Thickness(left, LocatorLabelY, 0, 0);
    }

    internal void BeginInteraction(bool fine, bool end)
    {
        if (!IsEnabled || _range is null || !_range.IsValid || _dragging) return;
        UpdateGeometry();
        _fine = fine;
        _end = end;
        _originStart = _range.StartUtcInclusive;
        _originEnd = _range.EndUtcExclusive;
        _originFollowNow = _range.FollowNow;
        _interactionChanged = false;
        _interactionRailWidth = AvailableRailWidth;
        _interactionDetailY = LayoutDetailRailY;
        _originStartConnection = Connection(_originStart);
        _originEndConnection = Connection(_originEnd);
        if (_pendingSegments is not null)
        {
            _pendingSegments.Abort(); _pendingSegments = null; _segmentsDirty = true;
        }
        _dragging = true;
        _range.BeginTimelineInteraction();
        UpdateGeometry();
    }
    internal void MoveInteraction(double x)
    {
        if (!_dragging || !IsEnabled || _range is null || !_range.IsValid || !double.IsFinite(x)) return;
        if (!_fine && _end && _overviewEndsAtNow && x >= Gutter + RailWidth - 3)
        {
            // A future start cannot become a valid interval ending now. Keep the
            // other endpoint fixed and apply the same boundary clamp as a drag.
            var now = _range.CaptureUtcNow();
            if (now <= _range.StartUtcInclusive) ApplyDate(now);
            else
            {
                var previousEnd = _range.EndUtcExclusive;
                var previousFollowing = _range.FollowNow;
                if (previousFollowing) _range.RefreshFollowingNow();
                else _range.FollowNow = true;
                _interactionChanged |= previousEnd != _range.EndUtcExclusive || !previousFollowing;
            }
            UpdateGeometry();
            return;
        }
        var fraction = Math.Clamp((x - Gutter) / RailWidth, 0, 1);
        var at = _fine ? _detailDomain!.At(fraction) : OffsetMinutes(_overviewAnchor,
            -TimelineScale.FromFraction(fraction, _overviewMaximumAge));
        // Keep the preview continuous. Minute snapping while held becomes a
        // visible staircase on a magnified detail rail.
        ApplyDate(at);
    }
    internal void EndInteraction()
    {
        if (!_dragging) return;
        if (_interactionChanged && _range?.IsValid == true && !(_end && _range.FollowNow))
            ApplyDate(PrecisionTimelineViewport.WholeMinute(_end ? _range.EndUtcExclusive : _range.StartUtcInclusive));
        _dragging = false;
        _range?.EndTimelineInteraction();
        if (_segmentsDirty) RefreshSegments();
        else UpdateGeometry();
    }
    internal void Nudge(bool fine, bool end, int direction, bool large)
    {
        if (!IsEnabled || _range is null || !_range.IsValid || _dragging || direction == 0) return;
        BeginInteraction(fine, end);
        try
        {
            var at = end ? _range.EndUtcExclusive : _range.StartUtcInclusive;
            ApplyDate(OffsetMinutes(PrecisionTimelineViewport.WholeMinute(at),
                Math.Sign(direction) * (fine && !large ? 1 : 15)));
        }
        finally { EndInteraction(); }
    }
    private void ApplyDate(DateTimeOffset at)
    {
        if (_range is null) return;
        var lower = _range.AvailableStartLocal.UtcTicks;
        var upper = _range.AvailableEndLocal.UtcTicks;
        var previous = _end ? _range.EndUtcExclusive : _range.StartUtcInclusive;
        var previousFollowing = _range.FollowNow;
        if (_end)
        {
            lower = Math.Min(upper, _range.StartUtcInclusive.UtcTicks + TimeSpan.TicksPerMinute);
            at = new DateTimeOffset(Math.Clamp(at.UtcTicks, lower, upper), TimeSpan.Zero);
            _range.EndLocalExclusive = at;
        }
        else
        {
            upper = Math.Max(lower, _range.EndUtcExclusive.UtcTicks - TimeSpan.TicksPerMinute);
            at = new DateTimeOffset(Math.Clamp(at.UtcTicks, lower, upper), TimeSpan.Zero);
            _range.StartLocalInclusive = at;
        }
        _interactionChanged |= previous != (_end ? _range.EndUtcExclusive : _range.StartUtcInclusive) ||
            previousFollowing != _range.FollowNow;
    }
    private static DateTimeOffset OffsetMinutes(DateTimeOffset at, double minutes)
    {
        var offset = minutes * TimeSpan.TicksPerMinute;
        var ticks = offset <= -at.UtcTicks ? 0 :
            offset >= DateTimeOffset.MaxValue.UtcTicks - at.UtcTicks ? DateTimeOffset.MaxValue.UtcTicks :
            at.UtcTicks + (long)offset;
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.Handled || !IsEnabled || _range is null || !_range.IsValid) return;
        var point = e.GetPosition(this);
        var fine = !IsOverviewOnly && Math.Abs(point.Y - DetailRailY) <= 14;
        if (!fine && Math.Abs(point.Y - OverviewRailY) > 14) return;
        var startX = fine ? DetailX(_range.StartUtcInclusive) : OverviewX(_range.StartUtcInclusive);
        var endX = fine ? DetailX(_range.EndUtcExclusive) : OverviewX(_range.EndUtcExclusive);
        Focus();
        BeginInteraction(fine, Math.Abs(point.X - endX) < Math.Abs(point.X - startX));
        CaptureMouse();
        MoveInteraction(point.X);
        e.Handled = true;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed) MoveInteraction(e.GetPosition(this).X);
    }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    { base.OnMouseLeftButtonUp(e); if (IsMouseCaptured) ReleaseMouseCapture(); EndInteraction(); }
    protected override void OnLostMouseCapture(MouseEventArgs e)
    { base.OnLostMouseCapture(e); if (!_handles.Any(handle => handle.IsDragging)) EndInteraction(); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        // Arrow keys on a status button belong to native button navigation.
        // Handle keys are consumed by their own PreviewKeyDown handler.
        if (ReferenceEquals(e.OriginalSource, this) && e.Key is (Key.Left or Key.Right))
        { Nudge(_fine, _end, e.Key == Key.Right ? 1 : -1, (Keyboard.Modifiers & ModifierKeys.Shift) != 0); e.Handled = true; }
        if (e.Key == Key.Escape && _dragging)
        {
            foreach (var handle in _handles.Where(handle => handle.IsDragging)) handle.CancelDrag();
            ReleaseMouseCapture(); EndInteraction(); e.Handled = true;
        }
    }

    private void OnSegmentsChanged(object? value)
    {
        if (_segmentChanges is not null) _segmentChanges.CollectionChanged -= SegmentsChanged;
        _segmentChanges = value as INotifyCollectionChanged;
        if (_segmentChanges is not null) _segmentChanges.CollectionChanged += SegmentsChanged;
        RefreshSegments();
    }
    private void SegmentsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (_dragging) { _segmentsDirty = true; return; }
        _pendingSegments ??= Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
        { _pendingSegments = null; RefreshSegments(); }));
    }
    private void RefreshSegments()
    {
        if (_dragging) { _segmentsDirty = true; return; }
        _segmentsDirty = false;
        var segments = SegmentsSource?.ToArray() ?? [];
        while (_segments.Children.Count > segments.Length) _segments.Children.RemoveAt(_segments.Children.Count - 1);
        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            Button button;
            if (index < _segments.Children.Count) button = (Button)_segments.Children[index];
            else
            {
                var chrome = new FrameworkElementFactory(typeof(Border));
                chrome.SetValue(Border.BackgroundProperty, Brushes.Transparent);
                chrome.SetValue(Border.ClipToBoundsProperty, true);
                var slash = new FrameworkElementFactory(typeof(ShapePath));
                slash.SetValue(ShapePath.DataProperty, Geometry.Parse("M3,0 L6.5,0 L3.5,16 L0,16 Z"));
                slash.SetValue(ShapePath.WidthProperty, 6.5d); slash.SetValue(ShapePath.HeightProperty, 16d);
                slash.SetValue(ShapePath.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                slash.SetValue(ShapePath.VerticalAlignmentProperty, VerticalAlignment.Center);
                slash.SetBinding(ShapePath.FillProperty, new Binding(nameof(Button.Background)) { RelativeSource = RelativeSource.TemplatedParent });
                chrome.AppendChild(slash);
                button = new Button
                {
                    BorderThickness = new Thickness(0), MinHeight = 0, MinWidth = 0,
                    Padding = new Thickness(0), Template = new ControlTemplate(typeof(Button)) { VisualTree = chrome }, Cursor = Cursors.Hand
                };
                button.Click += (_, _) =>
                {
                    if (IsEnabled && !_dragging && _range?.IsValid == true && button.Visibility == Visibility.Visible &&
                        button.DataContext is CoverageTimelineSegment current)
                        SegmentSelected?.Invoke(this, new CoverageSegmentSelectedEventArgs(current));
                };
                _segments.Children.Add(button);
            }
            var sameColor = button.DataContext is CoverageTimelineSegment old && old.State == segment.State;
            button.DataContext = segment;
            if (!sameColor) button.Background = CoverageTimelinePalette.For(segment.State);
            button.ToolTip = $"{Local(segment.StartUtc)} — {Local(segment.EndUtc)}\n{segment.Summary}";
            AutomationProperties.SetName(button, $"{Local(segment.StartUtc)} — {Local(segment.EndUtc)} · {segment.Summary}");
        }
        KeyboardNavigation.SetTabNavigation(_segments, KeyboardNavigationMode.Once);
        KeyboardNavigation.SetDirectionalNavigation(_segments, KeyboardNavigationMode.Cycle);
        _hasLoadingSegments = segments.Any(segment => segment.State == CoverageTimelineState.Loading);
        UpdateGeometry();
        ReportLoading();
    }

    /// <summary>True while loading segments are present and the segment strip is visible.</summary>
    internal bool ShowsLoading => _hasLoadingSegments && _segments.IsVisible;

    private void ReportLoading() => CoverageTimelinePalette.SetLoadingShown(this, ShowsLoading);

    private void Draw(DrawingContext drawing)
    {
        if (_range is null || ActualWidth < 60) return;
        var rail = new Pen(FrozenBrush("#E1DAE1"), 2);
        drawing.DrawLine(rail, new(Gutter, OverviewRailY), new(Gutter + RailWidth, OverviewRailY));
        if (!IsOverviewOnly)
            drawing.DrawLine(new Pen(FrozenBrush("#E7E1E7"), 1), new(Gutter, DetailRailY), new(Gutter + RailWidth, DetailRailY));
        if (!_range.IsValid || _detailDomain is null) return;
        var upperLeft = OverviewX(_dragging ? _originStart : _range.StartUtcInclusive);
        var upperRight = OverviewX(_dragging ? _originEnd : _range.EndUtcExclusive);
        foreach (var connection in IsOverviewOnly ? Array.Empty<TimelineConnection>() : VisibleConnections)
            drawing.DrawLine(new Pen(connection.IsPreview ? Accent : FrozenBrush("#C6A7C2"), connection.IsPreview ? 1.5 : 1),
                connection.Overview, connection.Detail);
        drawing.DrawLine(new Pen(Accent, 3), new(upperLeft, OverviewRailY), new(upperRight, OverviewRailY));
        for (var index = 0; index <= 36; index++)
        {
            var x = Gutter + RailWidth * index / 36;
            drawing.DrawLine(new Pen(FrozenBrush("#D3CAD3"), 1), new(x, OverviewRailY - 4), new(x, OverviewRailY + 4));
        }
        foreach (var (fraction, label) in OverviewMarkers)
            DrawText(drawing, label, Gutter + fraction * RailWidth, 0, centered: true);
        if (IsOverviewOnly) return;
        DrawText(drawing, "起 " + Local(_dragging ? _originStart : _range.StartUtcInclusive), Gutter, CaptionY);
        DrawText(drawing, (_dragging ? _originFollowNow : _range.FollowNow) ? "止 现在" :
            "止 " + Local(_dragging ? _originEnd : _range.EndUtcExclusive), Gutter + RailWidth, CaptionY, alignRight: true);
    }
    private TimelineConnection Connection(DateTimeOffset at) =>
        new(new(OverviewX(at), OverviewRailY + 12), new(DetailX(at), DetailRailY - 13), false);
    private string Local(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, _range?.DisplayTimeZone ?? TimeZoneInfo.Utc)
        .ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    private void DrawText(DrawingContext drawing, string text, double x, double y, bool centered = false, bool alignRight = false)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"), 11, Muted, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var left = centered ? x - formatted.Width / 2 : alignRight ? x - formatted.Width : x;
        drawing.DrawText(formatted, new(Math.Clamp(left, 0, Math.Max(0, ActualWidth - formatted.Width)), y));
    }
    private static Brush FrozenBrush(string color)
    { var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); brush.Freeze(); return brush; }
    private sealed class DrawingSurface(RangeTimeline owner) : FrameworkElement
    { protected override void OnRender(DrawingContext drawing) { base.OnRender(drawing); owner.Draw(drawing); } }
}

internal readonly record struct TimelineConnection(Point Overview, Point Detail, bool IsPreview);
internal readonly record struct TimelineOverviewMarker(double Fraction, string Label);

public sealed class CoverageSegmentSelectedEventArgs(CoverageTimelineSegment segment) : EventArgs
{ public CoverageTimelineSegment Segment { get; } = segment; }
