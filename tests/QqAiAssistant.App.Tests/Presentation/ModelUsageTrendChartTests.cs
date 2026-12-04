using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Media;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelUsageTrendChartTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Small_stacked_segments_keep_equal_totals_at_equal_heights(bool callsMode)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                AssertProportionalBars(callsMode);
            }
            catch (Exception failure)
            {
                error = ExceptionDispatchInfo.Capture(failure);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        error?.Throw();
    }

    private static void AssertProportionalBars(bool callsMode)
    {
        var chart = new ModelUsageTrendChart
        {
            IsCallsMode = callsMode,
            Buckets =
            [
                new("08", "08:00", 1_000, 1, 0, 999, 0, 999, 1, 1_000, null, ""),
                new("09", "09:00", 1_000, 0, 0, 1_000, 0, 1_000, 0, 1_000, null, "")
            ]
        };
        var size = new Size(500, 195);
        chart.Measure(size);
        chart.Arrange(new Rect(size));
        chart.UpdateLayout();

        var drawing = Assert.IsType<DrawingGroup>(VisualTreeHelper.GetDrawing(chart));
        var incidentColor = Color.FromRgb(0xC4, 0x45, 0x4D);
        var topColor = callsMode ? incidentColor : Color.FromRgb(0xD8, 0x96, 0x3B);
        var rectangles = drawing.Children.OfType<GeometryDrawing>()
            .Where(part => part.Geometry is RectangleGeometry)
            .ToArray();
        var top = Assert.Single(rectangles, part => HasColor(part, topColor)).Geometry.Bounds;
        var lower = rectangles
            .Where(part => HasColor(part, Color.FromRgb(0x6A, 0x00, 0x5E)))
            .Select(part => part.Geometry.Bounds)
            .OrderBy(bounds => bounds.X)
            .ToArray();
        Assert.Equal(2, lower.Length);
        Assert.Equal(lower[0].Top, top.Bottom, precision: 6);
        Assert.Equal(lower[1].Top, top.Top, precision: 6);
        Assert.Equal(lower[1].Height / 1_000, top.Height, precision: 6);

        var marker = Assert.Single(drawing.Children.OfType<GeometryDrawing>(), part =>
            part.Geometry is EllipseGeometry && HasColor(part, incidentColor));
        Assert.True(marker.Geometry.Bounds.Bottom < top.Top);
    }

    private static bool HasColor(GeometryDrawing drawing, Color color) =>
        drawing.Brush is SolidColorBrush brush && brush.Color == color;
}
