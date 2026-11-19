using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Presentation;

/// <summary>One set of brushes for every coverage bar and its legend, so a legend swatch always matches the bar.</summary>
public static class CoverageTimelinePalette
{
    private static readonly IReadOnlyDictionary<CoverageTimelineState, Brush> Brushes = new Dictionary<CoverageTimelineState, Brush>
    {
        [CoverageTimelineState.Unknown] = Solid(CoverageTimelineState.Unknown),
        [CoverageTimelineState.Archived] = Solid(CoverageTimelineState.Archived),
        [CoverageTimelineState.Synchronizing] = Solid(CoverageTimelineState.Synchronizing),
        [CoverageTimelineState.RequestFinished] = Solid(CoverageTimelineState.RequestFinished),
        [CoverageTimelineState.NeedsContinuation] = Solid(CoverageTimelineState.NeedsContinuation),
        [CoverageTimelineState.Failed] = Solid(CoverageTimelineState.Failed)
    };

    // One animated brush per UI thread: a Freezable that is animated cannot be frozen, so it cannot be shared across threads.
    [ThreadStatic] private static CoverageLoadingShimmer? _shimmer;
    private const string LoadingBase = CoverageTimelineSegment.LoadingColor;
    private const string LoadingHighlight = "#E6EFF8";

    /// <summary>Legend order and wording; the bars use the same states.</summary>
    public static IReadOnlyList<(CoverageTimelineState State, string Label)> LegendItems { get; } =
    [
        (CoverageTimelineState.Unknown, "未核对"),
        (CoverageTimelineState.Archived, "有归档"),
        (CoverageTimelineState.Synchronizing, "正在同步"),
        (CoverageTimelineState.RequestFinished, "核对结束"),
        (CoverageTimelineState.NeedsContinuation, "待续查/冲突"),
        (CoverageTimelineState.Failed, "失败"),
        (CoverageTimelineState.Loading, "加载中")
    ];

    public static Brush For(CoverageTimelineState state) =>
        state == CoverageTimelineState.Loading ? Shimmer.Brush :
        Brushes.TryGetValue(state, out var brush) ? brush : Brushes[CoverageTimelineState.Unknown];

    /// <summary>
    /// Reports whether <paramref name="consumer"/> currently shows a loading block on screen. The shimmer runs only
    /// while at least one consumer does; otherwise the loading brush rests as the plain loading colour.
    /// </summary>
    /// <remarks>Call it on the consumer's UI thread whenever its visibility or its loading blocks change.</remarks>
    public static void SetLoadingShown(object consumer, bool shown) => Shimmer.SetShown(consumer, shown);

    /// <summary>Whether the loading sweep's clock is running on this thread.</summary>
    internal static bool IsLoadingShimmerRunning => _shimmer?.IsRunning == true;

    /// <summary>Replaces this thread's loading brush; lets a test choose animation regardless of the Windows setting.</summary>
    internal static void UseLoadingShimmer(bool animate) => _shimmer = CreateShimmer(animate);

    private static CoverageLoadingShimmer Shimmer => _shimmer ??= CreateShimmer(SystemParameters.ClientAreaAnimation);

    private static Brush Solid(CoverageTimelineState state)
    {
        var brush = new SolidColorBrush(Parse(Color(state)));
        brush.Freeze();
        return brush;
    }

    // With animations off in Windows (reduced motion) the same light blue is drawn still.
    internal static Brush CreateLoading(bool animate) => CreateShimmer(animate).Brush;

    internal static CoverageLoadingShimmer CreateShimmer(bool animate) => new(animate, Parse(LoadingBase), Parse(LoadingHighlight));

    private static string Color(CoverageTimelineState state) =>
        new CoverageTimelineSegment(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(1), state, []).Color;

    private static Color Parse(string color) => (Color)ColorConverter.ConvertFromString(color);
}

/// <summary>
/// The loading brush: a soft light-blue fill with a pale highlight that sweeps across it. The gradient repeats, so
/// shifting it by one full width loops seamlessly; drawn bars pick up the shift without re-running OnRender.
/// </summary>
/// <remarks>
/// The sweep's clock runs only while some element reports a loading block on screen. A running clock makes WPF render a
/// frame 30 times a second and marks every visual drawn with this brush dirty on each frame, including bars on a hidden
/// settings page, so it is stopped as soon as nothing loading can be seen. At rest the highlight takes the base colour.
/// </remarks>
internal sealed class CoverageLoadingShimmer
{
    private static readonly Duration SweepDuration = new(TimeSpan.FromMilliseconds(1800));
    private readonly HashSet<object> _shown = new(ReferenceEqualityComparer.Instance);
    private readonly TranslateTransform? _shift;
    private readonly GradientStop? _highlight;
    private readonly Color _baseColor;
    private readonly Color _highlightColor;

    internal CoverageLoadingShimmer(bool animate, Color baseColor, Color highlightColor)
    {
        _baseColor = baseColor;
        _highlightColor = highlightColor;
        if (!animate)
        {
            var still = new SolidColorBrush(baseColor);
            still.Freeze();
            Brush = still;
            return;
        }
        _shift = new TranslateTransform();
        _highlight = new GradientStop(baseColor, .5);
        Brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox, SpreadMethod = GradientSpreadMethod.Repeat,
            StartPoint = new Point(0, 0), EndPoint = new Point(1, 0),
            GradientStops =
            {
                new GradientStop(baseColor, 0), new GradientStop(baseColor, .3), _highlight,
                new GradientStop(baseColor, .7), new GradientStop(baseColor, 1)
            },
            RelativeTransform = _shift
        };
    }

    internal Brush Brush { get; }

    /// <summary>True while the sweep's clock runs; never true for the still brush.</summary>
    internal bool IsRunning { get; private set; }

    /// <summary>Elements that currently report a loading block on screen.</summary>
    internal int ShownCount => _shown.Count;

    internal void SetShown(object consumer, bool shown)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        if (!(shown ? _shown.Add(consumer) : _shown.Remove(consumer))) return;
        var run = _shown.Count > 0;
        if (_shift is null || _highlight is null || run == IsRunning) return;
        IsRunning = run;
        if (run)
        {
            _highlight.Color = _highlightColor;
            var sweep = new DoubleAnimation(0, 1, SweepDuration) { RepeatBehavior = RepeatBehavior.Forever };
            // 30 frames a second is plenty for a slow shimmer and halves the timing work.
            Timeline.SetDesiredFrameRate(sweep, 30);
            _shift.BeginAnimation(TranslateTransform.XProperty, sweep);
        }
        else
        {
            // A null animation removes the clock; the shift returns to its base value and nothing ticks any more.
            _shift.BeginAnimation(TranslateTransform.XProperty, null);
            _highlight.Color = _baseColor;
        }
    }
}

/// <summary>A permanent legend built from <see cref="CoverageTimelinePalette"/>.</summary>
public sealed class CoverageLegend : WrapPanel
{
    public CoverageLegend()
    {
        Orientation = Orientation.Horizontal;
        IsHitTestVisible = false;
        AutomationProperties.SetName(this, "彩条图例：" + string.Join("、", CoverageTimelinePalette.LegendItems.Select(item => item.Label)));
        foreach (var (state, label) in CoverageTimelinePalette.LegendItems)
        {
            var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 10, 2) };
            item.Children.Add(new Border
            {
                Width = 10, Height = 10, CornerRadius = new CornerRadius(2), Background = CoverageTimelinePalette.For(state),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0)
            });
            // Font size and colour inherit from the legend itself.
            item.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            Children.Add(item);
        }
    }

    public static readonly DependencyProperty FontSizeProperty = TextElement.FontSizeProperty.AddOwner(typeof(CoverageLegend));
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(CoverageLegend));
    public double FontSize { get => (double)GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
}
