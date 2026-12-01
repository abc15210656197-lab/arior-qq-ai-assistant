using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void ModelMonitorMotion_expands_from_capsule_at_constant_page_size_and_can_reverse_close() => host.Run(() =>
    {
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()), [],
            new(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(7), TimeZoneInfo.Utc));
        var window = new MainWindow
        {
            DataContext = viewModel,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false,
            ShowActivated = false
        };

        try
        {
            window.ConfigureModelMonitor(new ModelActivityHub());
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var capsule = Assert.IsType<Button>(window.FindName("ModelMonitorCapsuleButton"));
            Assert.True(capsule.IsVisible);
            var surface = Assert.IsType<Grid>(window.FindName("ModelMonitorHost"));
            var content = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("ModelMonitorPanel"));

            window.OpenModelMonitor();
            Assert.True(window.IsModelMonitorOpen);
            Assert.True(surface.RenderTransform is MatrixTransform { Matrix.IsIdentity: true });
            if (!SystemParameters.ClientAreaAnimation)
            {
                Assert.Null(surface.Clip);
                Assert.Equal(1, surface.Opacity);
                window.CloseModelMonitor();
                Assert.Equal(Visibility.Collapsed, surface.Visibility);
                return;
            }

            var pageSize = surface.RenderSize;
            var contentSize = content.RenderSize;
            var capsuleBounds = capsule.TransformToVisual(surface).TransformBounds(new Rect(capsule.RenderSize));
            capsuleBounds.Intersect(new Rect(pageSize));
            var opening = Assert.IsType<RectangleGeometry>(surface.Clip);
            Assert.Equal(capsuleBounds, opening.Rect);
            Assert.Equal(capsuleBounds.Height / 2, opening.RadiusX);
            Assert.True(pageSize.Width > capsuleBounds.Width * 3);
            Assert.True(contentSize.Width > capsuleBounds.Width * 3);
            Assert.True(PumpMonitorMotionUntil(() => opening.Rect.Height > capsuleBounds.Height &&
                opening.Rect.Width < pageSize.Width * 0.35));
            var firstPaintedPixels = CountMonitorPaintedPixels(surface);
            SaveMonitorMotionFrame(window, "monitor-entry-start.png");
            Assert.True(PumpMonitorMotionUntil(() => opening.Rect.Width > pageSize.Width * 0.4 &&
                opening.Rect.Width < pageSize.Width * 0.90));
            Assert.Equal(pageSize, surface.RenderSize);
            Assert.Equal(contentSize, content.RenderSize);
            var middlePaintedPixels = CountMonitorPaintedPixels(surface);
            SaveMonitorMotionFrame(window, "monitor-entry-mid.png");
            Assert.True(PumpMonitorMotionUntil(() => surface.Clip is null));
            Assert.Equal(pageSize, surface.RenderSize);
            Assert.Equal(contentSize, content.RenderSize);
            var completePaintedPixels = CountMonitorPaintedPixels(surface);
            Assert.InRange(firstPaintedPixels, 1, completePaintedPixels / 6);
            Assert.InRange(middlePaintedPixels, firstPaintedPixels * 2, completePaintedPixels * 9 / 10);
            SaveMonitorMotionFrame(window, "monitor-entry-complete.png");

            window.CloseModelMonitor();
            Assert.False(window.IsModelMonitorOpen);
            Assert.False(surface.IsHitTestVisible);
            var closing = Assert.IsType<RectangleGeometry>(surface.Clip);
            Assert.True(PumpMonitorMotionUntil(() => closing.Rect.Width < pageSize.Width * 0.8));
            var closingFrame = closing.Rect;

            window.OpenModelMonitor();
            Assert.Equal(closingFrame, Assert.IsType<RectangleGeometry>(surface.Clip).Rect);
            Assert.True(PumpMonitorMotionUntil(() => surface.Clip is null));
            Assert.Equal(pageSize, surface.RenderSize);
            Assert.Equal(1, surface.Opacity);
            Assert.True(surface.IsHitTestVisible);

            window.CloseModelMonitor();
            Assert.True(PumpMonitorMotionUntil(() => surface.Visibility == Visibility.Collapsed));
            Assert.Null(surface.Clip);

            window.OpenModelMonitor(fromDestination: true);
            Assert.Null(surface.Clip);
            Assert.True(surface.RenderTransform is MatrixTransform { Matrix.IsIdentity: true });
            Assert.True(PumpMonitorMotionUntil(() => surface.Opacity == 1));
            Assert.True(window.IsModelMonitorOpen);
            AssertInterruptedMonitorDemoTransition(window);
        }
        finally { window.Close(); }
    });

    private static bool PumpMonitorMotionUntil(Func<bool> condition)
    {
        if (condition()) return true;
        var frame = new DispatcherFrame();
        var deadline = Environment.TickCount64 + 2000;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(5) };
        timer.Tick += (_, _) =>
        {
            if (condition() || Environment.TickCount64 >= deadline) frame.Continue = false;
        };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        return condition();
    }

    private static void AssertInterruptedMonitorDemoTransition(MainWindow window)
    {
        var monitor = Assert.IsType<ModelMonitorView>(window.FindName("ModelMonitorPanel"));
        var inbox = Assert.IsType<ModelMonitorDemoInbox>(window.FindName("ModelMonitorDemoInboxPanel"));
        monitor.SelectDemoScenario("single");
        var detail = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Material, Material: ModelMaterialKind.QqMessages));
        var groups = Assert.IsType<StackPanel>(detail.FindName("MaterialQqGroupsHost"));
        var row = Assert.Single(groups.Children.OfType<Button>());
        var normalTabMode = KeyboardNavigation.GetTabNavigation(monitor);

        row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, row));
        Assert.True(window.IsModelMonitorDemoInboxOpen);
        Assert.True(inbox.IsVisible);
        Assert.True(monitor.IsVisible);
        Assert.False(monitor.IsHitTestVisible);
        Assert.Equal(KeyboardNavigationMode.None, KeyboardNavigation.GetTabNavigation(monitor));
        var entranceFrame = inbox.Opacity;

        Assert.True(window.ReturnToModelMonitor());
        if (inbox.IsVisible) Assert.Equal(entranceFrame, inbox.Opacity, 6);
        Assert.False(inbox.IsHitTestVisible);
        Assert.True(monitor.IsHitTestVisible);
        Assert.Equal(normalTabMode, KeyboardNavigation.GetTabNavigation(monitor));
        row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, row));
        Assert.True(PumpMonitorMotionUntil(() => monitor.Visibility == Visibility.Hidden));
        Assert.True(window.IsModelMonitorDemoInboxOpen);
        Assert.True(inbox.IsHitTestVisible);
        Assert.Equal(1, inbox.Opacity);
        Assert.NotEmpty(Assert.IsType<ListBox>(inbox.FindName("DemoInboxMessagesList")).Items);

        Assert.True(window.ReturnToModelMonitor());
        Assert.True(PumpMonitorMotionUntil(() => inbox.Visibility == Visibility.Collapsed));
        Assert.True(detail.IsVisible);
        Assert.True(monitor.IsHitTestVisible);
    }

    private static int CountMonitorPaintedPixels(FrameworkElement surface)
    {
        var bitmap = CaptureMonitorVisual(surface);
        var stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        var painted = 0;
        for (var i = 3; i < pixels.Length; i += 4)
            if (pixels[i] >= 128) painted++;
        return painted;
    }

    private static void SaveMonitorMotionFrame(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("ARIOR_CAPTURE_MONITOR_PNG") is not { Length: > 0 } path) return;
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (!folder.StartsWith(@"D:\QQ-AI-Assistant\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The monitor frames must stay in the managed D-drive workspace.");
        for (var directory = new DirectoryInfo(folder); directory is not null; directory = directory.Parent)
            if (directory.Exists) Assert.False(directory.Attributes.HasFlag(FileAttributes.ReparsePoint));
        Directory.CreateDirectory(folder);
        var frame = CaptureMonitorVisual(Assert.IsAssignableFrom<FrameworkElement>(window.Content));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(frame));
        using var output = File.Create(Path.Combine(folder, name));
        encoder.Save(output);
    }

    private static RenderTargetBitmap CaptureMonitorVisual(FrameworkElement visual)
    {
        var frame = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth), (int)Math.Ceiling(visual.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        frame.Render(visual);
        return frame;
    }
}
