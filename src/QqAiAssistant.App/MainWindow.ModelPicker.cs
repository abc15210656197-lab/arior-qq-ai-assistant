using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private void ComposerContextRing_OnLoaded(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is ContentControl host) InstallContextRing(host);
    }

    internal static ContextUsageRing InstallContextRing(ContentControl host)
    {
        if (host.Content is ContextUsageRing existing) return existing;
        var ring = new ContextUsageRing();
        ring.SetBinding(ContextUsageRing.FractionProperty, new Binding(nameof(MainWindowViewModel.ContextUsageFraction)) { Mode = BindingMode.OneWay });
        ring.SetBinding(ContextUsageRing.UsedTokensProperty, new Binding(nameof(MainWindowViewModel.ContextUsedTokens)) { Mode = BindingMode.OneWay });
        ring.SetBinding(ContextUsageRing.IsEstimatedProperty, new Binding(nameof(MainWindowViewModel.ContextUsageIsEstimated)) { Mode = BindingMode.OneWay });
        ring.SetResourceReference(ContextUsageRing.ProgressBrushProperty, "AccentBrush");
        ring.SetResourceReference(ContextUsageRing.TrackBrushProperty, "LineBrush");
        host.Content = ring;
        return ring;
    }

    private void ComposerModelPopup_OnOpened(object? sender, EventArgs eventArgs)
    {
        ComposerPlusToggle.IsChecked = false;
        if (DataContext is MainWindowViewModel viewModel) viewModel.OpenComposerModelPicker();
    }
}

/// <summary>Draws only a known per-request context fraction; unknown usage stays an empty outline.</summary>
public sealed class ContextUsageRing : FrameworkElement
{
    public static readonly DependencyProperty FractionProperty = DependencyProperty.Register(nameof(Fraction), typeof(double),
        typeof(ContextUsageRing), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender,
            null, (_, value) => double.IsFinite((double)value) ? Math.Clamp((double)value, 0d, 1d) : 0d));
    public static readonly DependencyProperty UsedTokensProperty = DependencyProperty.Register(nameof(UsedTokens), typeof(long?),
        typeof(ContextUsageRing), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty IsEstimatedProperty = DependencyProperty.Register(nameof(IsEstimated), typeof(bool),
        typeof(ContextUsageRing), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ProgressBrushProperty = DependencyProperty.Register(nameof(ProgressBrush), typeof(Brush),
        typeof(ContextUsageRing), new FrameworkPropertyMetadata(Brushes.Purple, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(nameof(TrackBrush), typeof(Brush),
        typeof(ContextUsageRing), new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Fraction { get => (double)GetValue(FractionProperty); set => SetValue(FractionProperty, value); }
    public long? UsedTokens { get => (long?)GetValue(UsedTokensProperty); set => SetValue(UsedTokensProperty, value); }
    public bool IsEstimated { get => (bool)GetValue(IsEstimatedProperty); set => SetValue(IsEstimatedProperty, value); }
    public Brush ProgressBrush { get => (Brush)GetValue(ProgressBrushProperty); set => SetValue(ProgressBrushProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }

    internal Geometry? UsageArc(Size size)
    {
        if (UsedTokens is null or < 0 || Fraction <= 0) return null;
        var radius = Math.Max(0, Math.Min(size.Width, size.Height) / 2 - 3);
        if (radius == 0) return null;
        var center = new Point(size.Width / 2, size.Height / 2);
        if (Fraction >= 1) return new EllipseGeometry(center, radius, radius);
        var angle = Fraction * 2 * Math.PI;
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(new(center.X, center.Y - radius), false, false);
            path.ArcTo(new(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle)),
                new(radius, radius), 0, Fraction > .5, SweepDirection.Clockwise, true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var center = new Point(RenderSize.Width / 2, RenderSize.Height / 2);
        var radius = Math.Max(0, Math.Min(RenderSize.Width, RenderSize.Height) / 2 - 3);
        drawingContext.DrawEllipse(Brushes.Transparent, new(TrackBrush, 1.7), center, radius, radius);
        if (UsageArc(RenderSize) is { } arc)
        {
            var pen = new Pen(ProgressBrush, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (IsEstimated) pen.DashStyle = new DashStyle([1.5, 1], 0);
            drawingContext.DrawGeometry(null, pen, arc);
        }
    }
}
