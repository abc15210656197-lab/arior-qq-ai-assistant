using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class FrozenBackdropTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void Copy_is_taken_at_half_resolution_and_capped_for_very_large_pages()
    {
        var page = FrozenBackdrop.PixelSize(new Size(1100, 620));
        Assert.True(page.HasValue);
        Assert.Equal((550, 310, 48d), page.Value);

        var capped = FrozenBackdrop.PixelSize(new Size(4000, 1000));
        Assert.True(capped.HasValue);
        var wide = capped.Value;
        Assert.InRange(wide.Width, 1, FrozenBackdrop.MaxPixelSide);
        Assert.InRange(wide.Height, 1, FrozenBackdrop.MaxPixelSide);
        // The DPI keeps the copy's size in device-independent units equal to the page.
        Assert.Equal(4000, wide.Width * 96 / wide.Dpi, precision: 6);
    }

    [Fact]
    public void Nothing_is_copied_before_the_page_has_a_usable_size()
    {
        Assert.Null(FrozenBackdrop.PixelSize(new Size(0, 0)));
        Assert.Null(FrozenBackdrop.PixelSize(new Size(0.5, 400)));
        Assert.Null(FrozenBackdrop.PixelSize(new Size(double.PositiveInfinity, 400)));
    }

    [Fact]
    public void Copy_is_padded_by_one_blur_radius_and_placed_at_scale_one_with_a_negative_margin()
    {
        // 400 x 200 at half resolution: 200 x 100 pixels, 2 units per pixel, so 5 pixels span the 10-unit radius.
        var layout = FrozenBackdrop.PlanCopy(new Size(400, 200));
        Assert.NotNull(layout);
        Assert.Equal(200, layout.Value.Width);
        Assert.Equal(100, layout.Value.Height);
        Assert.Equal(5, layout.Value.Padding);
        Assert.Equal(new Thickness(-FrozenBackdrop.BlurRadius), layout.Value.Margin);

        // Odd sizes and the pixel cap still cover at least the radius on every side, and never shrink the page.
        foreach (var size in new[] { new Size(1101, 621), new Size(4000, 1000), new Size(560.5, 620.25) })
        {
            var odd = FrozenBackdrop.PlanCopy(size);
            Assert.NotNull(odd);
            var margin = odd.Value.Margin;
            Assert.Equal(margin.Left, margin.Right);
            Assert.Equal(margin.Top, margin.Bottom);
            Assert.True(-margin.Left >= FrozenBackdrop.BlurRadius - 1e-9);
            Assert.True(-margin.Top >= FrozenBackdrop.BlurRadius - 1e-9);
            // The margin is the padding in page units: the padding pixels are as wide as the page pixels, so the
            // page area is not scaled by the placement.
            Assert.Equal(odd.Value.Padding * size.Width / odd.Value.Width, -margin.Left, precision: 8);
            Assert.Equal(odd.Value.Padding * size.Height / odd.Value.Height, -margin.Top, precision: 8);
            Assert.InRange(Math.Max(odd.Value.Width, odd.Value.Height) + 2 * odd.Value.Padding, 1, FrozenBackdrop.MaxPixelSide + 2);
        }
        Assert.Null(FrozenBackdrop.PlanCopy(new Size(0, 0)));
        Assert.Null(FrozenBackdrop.PlanCopy(new Size(double.PositiveInfinity, 400)));
    }

    [Fact]
    public void Padding_repeats_the_nearest_edge_pixel_and_corners_repeat_the_corner_pixel()
    {
        // 3 x 2 block, pixel values 10..15 row by row; padding 2 on every side gives 7 x 6.
        var padded = FrozenBackdrop.ExtendEdges([10, 11, 12, 13, 14, 15], 3, 2, 2);
        Assert.Equal(7 * 6, padded.Length);
        int[][] expected =
        [
            [10, 10, 10, 11, 12, 12, 12],
            [10, 10, 10, 11, 12, 12, 12],
            [10, 10, 10, 11, 12, 12, 12],
            [13, 13, 13, 14, 15, 15, 15],
            [13, 13, 13, 14, 15, 15, 15],
            [13, 13, 13, 14, 15, 15, 15]
        ];
        for (var y = 0; y < 6; y++)
            Assert.Equal(expected[y], padded.Skip(y * 7).Take(7).ToArray());
        Assert.Equal(new[] { 5 }, FrozenBackdrop.ExtendEdges([5], 1, 1, 0));
        Assert.Throws<ArgumentException>(() => FrozenBackdrop.ExtendEdges([1, 2, 3], 2, 2, 1));
    }

    [Fact]
    public void Captured_copy_keeps_the_page_unscaled_and_fills_the_padding_from_the_nearest_edge()
    {
        InSta(() =>
        {
            // Left half red, right half blue, with a green top row, so every edge has a distinct colour.
            var grid = new Grid { Width = 400, Height = 200, Background = Brushes.Red };
            grid.Children.Add(new Border { Width = 200, HorizontalAlignment = HorizontalAlignment.Right, Background = Brushes.Blue });
            grid.Children.Add(new Border { Height = 20, VerticalAlignment = VerticalAlignment.Top, Background = Brushes.Lime });
            grid.Measure(new Size(400, 200));
            grid.Arrange(new Rect(0, 0, 400, 200));
            grid.UpdateLayout();

            var copy = FrozenBackdrop.Capture(grid);
            Assert.NotNull(copy);
            var (image, margin) = copy.Value;
            Assert.True(image.IsFrozen);
            Assert.Equal(200 + 10, image.PixelWidth);
            Assert.Equal(100 + 10, image.PixelHeight);
            Assert.Equal(new Thickness(-FrozenBackdrop.BlurRadius), margin);

            var pixels = new int[image.PixelWidth * image.PixelHeight];
            image.CopyPixels(pixels, image.PixelWidth * 4, 0);
            int At(int x, int y) => pixels[y * image.PixelWidth + x];
            const int red = unchecked((int)0xFFFF0000), blue = unchecked((int)0xFF0000FF), lime = unchecked((int)0xFF00FF00);
            // Page area: red on the left, blue on the right, lime in the top 10 pixels (20 units).
            Assert.Equal(red, At(5 + 20, 5 + 60));
            Assert.Equal(blue, At(5 + 180, 5 + 60));
            Assert.Equal(lime, At(5 + 20, 5 + 3));
            // Padding repeats the pixel next to it on that side, at the rows and columns it faces.
            Assert.Equal(red, At(0, 5 + 60));
            Assert.Equal(red, At(4, 5 + 60));
            Assert.Equal(blue, At(image.PixelWidth - 1, 5 + 60));
            Assert.Equal(lime, At(5 + 20, 0));
            Assert.Equal(lime, At(5 + 20, 4));
            Assert.Equal(red, At(5 + 20, image.PixelHeight - 1));
            Assert.Equal(blue, At(5 + 180, image.PixelHeight - 1));
            // Corners repeat the corner pixel; nothing in the padding is transparent.
            Assert.Equal(lime, At(0, 0));
            Assert.Equal(lime, At(image.PixelWidth - 1, 0));
            Assert.Equal(red, At(0, image.PixelHeight - 1));
            Assert.Equal(blue, At(image.PixelWidth - 1, image.PixelHeight - 1));
            Assert.All(pixels, pixel => Assert.Equal(0xFF, (pixel >> 24) & 0xFF));
        });
    }

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Synthetic backdrop capture timed out.");
        failure?.Throw();
    }

    [Fact]
    public void Drawer_blurs_only_a_cached_still_copy_and_never_animates_a_blur()
    {
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AcademicDrawer.layout.xaml"));
        var backdrop = layout.Descendants(Ui + "Border").Single(border =>
            (string?)border.Attribute(Xaml + "Name") == "DialogBackdrop");
        Assert.Equal("False", (string?)backdrop.Attribute("IsHitTestVisible"));
        Assert.Single(backdrop.Elements(Ui + "Border.CacheMode").Elements(Ui + "BitmapCache"));
        var image = Assert.Single(backdrop.Elements(Ui + "Image"));
        // The blurred copy is never enlarged: no transform or fixed size on the image, which fills the border it is
        // clipped by (code applies the negative padding margin).
        Assert.Null(image.Attribute("RenderTransform"));
        Assert.Null(image.Attribute("LayoutTransform"));
        Assert.DoesNotContain(backdrop.Descendants(), element => element.Name.LocalName.EndsWith("Transform", StringComparison.Ordinal));
        Assert.Equal("Fill", (string?)image.Attribute("Stretch"));
        Assert.Equal("True", (string?)backdrop.Attribute("ClipToBounds"));
        // The fixed week-trash glow is decorative and never blurs the drawer content.
        var blur = Assert.Single(layout.Descendants(Ui + "BlurEffect"), effect =>
            !effect.Ancestors(Ui + "Ellipse").Any(ellipse => (string?)ellipse.Attribute(Xaml + "Name") == "WeekTrashBloom"));
        Assert.Same(image, blur.Parent!.Parent);
        Assert.Equal(FrozenBackdrop.BlurRadius, double.Parse((string)blur.Attribute("Radius")!, CultureInfo.InvariantCulture));
        Assert.DoesNotContain(layout.Descendants(), element =>
            ((string?)element.Attribute("Storyboard.TargetProperty"))?.Contains("Radius", StringComparison.Ordinal) == true);
    }
}
