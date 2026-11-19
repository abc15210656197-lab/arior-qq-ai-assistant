using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace QqAiAssistant.App.Presentation;

internal static class ScrollEdgeFade
{
    private const double FadeHeight = 24;
    private static readonly ConditionalWeakTable<ScrollContentPresenter, LinearGradientBrush> Masks = new();
    private static readonly Lazy<bool> Registration = new(() =>
    {
        EventManager.RegisterClassHandler(typeof(ScrollViewer), ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler(OnScrollChanged), handledEventsToo: true);
        EventManager.RegisterClassHandler(typeof(ScrollViewer), FrameworkElement.SizeChangedEvent,
            new SizeChangedEventHandler(OnSizeChanged));
        return true;
    });

    internal static void Register() => _ = Registration.Value;

    private static void OnScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (ReferenceEquals(sender, args.OriginalSource) &&
            (args.VerticalChange != 0 || args.ExtentHeightChange != 0 || args.ViewportHeightChange != 0))
            Apply((ScrollViewer)sender);
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.HeightChanged) Apply((ScrollViewer)sender);
    }

    private static void Apply(ScrollViewer viewer)
    {
        if (viewer.Template?.FindName("PART_ScrollContentPresenter", viewer) is not ScrollContentPresenter viewport)
            return;

        // Virtualizing item panels can report scroll offsets in items rather than pixels.
        var height = viewport.ActualHeight;
        var unitsToPixels = viewer.ViewportHeight > 0 ? height / viewer.ViewportHeight : 0;
        var above = viewer.VerticalOffset * unitsToPixels;
        var below = (viewer.ScrollableHeight - viewer.VerticalOffset) * unitsToPixels;
        var fade = Math.Min(FadeHeight, height / 3);
        Masks.TryGetValue(viewport, out var mask);
        if (fade <= 0 || viewer.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled ||
            SystemParameters.HighContrast || (above <= 0 && below <= 0))
        {
            if (mask is not null && ReferenceEquals(viewport.OpacityMask, mask))
                viewport.ClearValue(UIElement.OpacityMaskProperty);
            return;
        }
        if (viewport.OpacityMask is not null && !ReferenceEquals(viewport.OpacityMask, mask)) return;

        mask ??= Masks.GetValue(viewport, _ => new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Colors.White, 0), new(Colors.White, 1d / 3),
                new(Colors.White, 2d / 3), new(Colors.White, 1)
            }, new Point(0, 0), new Point(0, height)) { MappingMode = BrushMappingMode.Absolute });

        // Use viewport coordinates even when a realized item's drawing extends past the clip.
        mask.EndPoint = new Point(0, height);
        var stops = mask.GradientStops;
        stops[0].Color = EdgeColor(above, fade);
        stops[1].Offset = fade / height;
        stops[2].Offset = 1 - fade / height;
        stops[3].Color = EdgeColor(below, fade);
        if (!ReferenceEquals(viewport.OpacityMask, mask)) viewport.OpacityMask = mask;
    }

    private static Color EdgeColor(double remainder, double fade) =>
        Color.FromArgb((byte)Math.Round(255 * (1 - Math.Clamp(remainder / fade, 0, 1))), 255, 255, 255);
}
