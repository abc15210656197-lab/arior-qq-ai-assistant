using System.IO;
using System.Reflection;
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
    public void ModelMonitorMotion_matches_settings_sidebar_and_content_transitions() => host.Run(() =>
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

        var frames = new List<(string Path, BitmapSource Bitmap)>();
        void Capture(string name) => CaptureMonitorMotionFrame(window, name, frames);
        try
        {
            window.ConfigureModelMonitor(new ModelActivityHub());
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var capsule = Assert.IsType<Button>(window.FindName("ModelMonitorCapsuleButton"));
            Assert.True(capsule.IsVisible);
            var surface = Assert.IsType<Grid>(window.FindName("ModelMonitorHost"));
            var monitor = Assert.IsType<ModelMonitorView>(window.FindName("ModelMonitorPanel"));
            var sidebar = Assert.IsAssignableFrom<FrameworkElement>(monitor.FindName("MonitorSidebarRail"));
            var backdrop = Assert.IsAssignableFrom<FrameworkElement>(monitor.FindName("MonitorSidebarBackdrop"));
            var content = Assert.IsAssignableFrom<FrameworkElement>(monitor.FindName("GalaxyClipHost"));
            var workspaceSidebar = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("WorkspaceSidebarSurface"));

            var settingsMask = SystemParameters.ClientAreaAnimation
                ? CaptureSettingsReference(window, viewModel, workspaceSidebar, Capture)
                : null;

            window.OpenModelMonitor();
            Assert.True(window.IsModelMonitorOpen);
            Assert.True(surface.RenderTransform is MatrixTransform { Matrix.IsIdentity: true });
            if (!SystemParameters.ClientAreaAnimation)
            {
                Assert.Null(surface.Clip);
                Assert.Null(sidebar.OpacityMask);
                Assert.Null(backdrop.OpacityMask);
                Assert.Null(content.OpacityMask);
                Assert.Equal(1, content.Opacity);
                window.CloseModelMonitor();
                Assert.Equal(Visibility.Collapsed, surface.Visibility);
                Assert.Null(workspaceSidebar.OpacityMask);
                return;
            }

            double fadeSample = 0;
            Assert.True(PumpMonitorMotionUntil(() =>
            {
                var opacity = content.Opacity;
                if (sidebar.OpacityMask is null || opacity is <= 0.01 or >= 0.98) return false;
                fadeSample = opacity;
                return true;
            }),
                "The sidebar sweep and the content fade should both be running during opening.");
            var pageSize = surface.RenderSize;
            var sidebarBounds = sidebar.TransformToVisual(surface).TransformBounds(new Rect(sidebar.RenderSize));
            var contentBounds = content.TransformToVisual(surface).TransformBounds(new Rect(content.RenderSize));
            Assert.True(sidebarBounds.Width > 0 && contentBounds.Width > sidebarBounds.Width);
            var mask = AssertSidebarSweep(sidebar, backdrop, complementaryBackdrop: true);
            Assert.NotNull(settingsMask);
            Assert.Equal(settingsMask.MappingMode, mask.MappingMode);
            Assert.Equal(settingsMask.StartPoint, mask.StartPoint);
            Assert.Equal(settingsMask.EndPoint, mask.EndPoint);
            Assert.Equal(settingsMask.GradientStops.Select(stop => (stop.Offset, stop.Color.A)),
                mask.GradientStops.Select(stop => (stop.Offset, stop.Color.A)));
            Assert.Null(surface.Clip);
            Assert.Null(surface.OpacityMask);
            Assert.Equal(1, surface.Opacity);
            Assert.NotNull(content.Clip);
            Assert.Null(content.OpacityMask);
            Assert.True(content.RenderTransform is MatrixTransform { Matrix.IsIdentity: true });
            Capture("monitor-entry-start.png");
            Brush? sweepSample = null;
            Assert.True(PumpMonitorMotionUntil(() =>
            {
                if (content.Opacity < 0.999 || SidebarTravel(sidebar) is not (> 1.1 and < 1.95)) return false;
                sweepSample = sidebar.OpacityMask!.CloneCurrentValue();
                sweepSample.Freeze();
                return true;
            }),
                "The right content should finish before the left sidebar has completed its downward reveal.");
            AssertFixedBounds();
            Capture("monitor-entry-mid.png");
            Assert.True(PumpMonitorMotionUntil(() => sidebar.OpacityMask is null && surface.IsHitTestVisible));
            AssertFixedBounds();
            Assert.Null(backdrop.OpacityMask);
            Assert.Null(workspaceSidebar.OpacityMask);
            Assert.NotNull(sweepSample);
            // Render the values sampled on the live animation with the settled visuals. A bitmap capture can
            // take long enough to miss the sampled frame if the masks are still driven by the clock.
            var contentPixels = CaptureMonitorVisual(content);
            var sidebarPixels = CaptureMonitorVisual(sidebar);
            Assert.InRange(SumMonitorAlpha(RenderMonitorSample(contentPixels, fadeSample)), 1L, SumMonitorAlpha(contentPixels) - 1);
            Assert.InRange(SumMonitorAlpha(RenderMonitorSample(sidebarPixels, mask: sweepSample)), 1L, SumMonitorAlpha(sidebarPixels) - 1);
            Capture("monitor-entry-complete.png");

            window.CloseModelMonitor();
            Assert.False(window.IsModelMonitorOpen);
            Assert.False(surface.IsHitTestVisible);
            Assert.True(PumpMonitorMotionUntil(() => content.Opacity is > 0.01 and < 0.98 &&
                SidebarTravel(sidebar) is { }),
                "The sidebar sweep and content fade should also run during dismissal.");
            AssertFixedBounds();
            var closingMask = Assert.IsType<LinearGradientBrush>(sidebar.OpacityMask);
            Assert.Equal([0, 255], closingMask.GradientStops.Select(stop => (int)stop.Color.A));
            Capture("monitor-exit-mid.png");
            var closingFrame = SidebarTravel(sidebar)!.Value;
            var closingOpacity = content.Opacity;

            window.OpenModelMonitor();
            Assert.Equal(closingFrame, SidebarTravel(sidebar)!.Value, 4);
            Assert.Equal(closingOpacity, content.Opacity, 4);
            Assert.True(PumpMonitorMotionUntil(() => sidebar.OpacityMask is null && surface.IsHitTestVisible));
            AssertFixedBounds();
            Assert.Equal(1, surface.Opacity);
            Assert.Equal(1, content.Opacity);

            window.CloseModelMonitor();
            Assert.True(PumpMonitorMotionUntil(() => content.Opacity <= 0.001 && sidebar.OpacityMask is not null && surface.IsVisible),
                "The right fade-out should finish while the left sidebar is still sweeping back.");
            Assert.True(PumpMonitorMotionUntil(() => surface.Visibility == Visibility.Collapsed));
            Assert.Null(surface.Clip);
            Assert.Null(backdrop.OpacityMask);
            Assert.Null(workspaceSidebar.OpacityMask);

            window.OpenModelMonitor(fromDestination: true);
            Assert.True(PumpMonitorMotionUntil(() => sidebar.OpacityMask is not null && content.Opacity < 0.999),
                "Returning from a destination should use the same split transition.");
            AssertSidebarSweep(sidebar, backdrop, complementaryBackdrop: true);
            Assert.True(PumpMonitorMotionUntil(() => sidebar.OpacityMask is null && surface.IsHitTestVisible));
            Assert.True(window.IsModelMonitorOpen);
            AssertInterruptedMonitorDemoTransition(window);

            void AssertFixedBounds()
            {
                Assert.Equal(pageSize, surface.RenderSize);
                Assert.Equal(sidebarBounds, sidebar.TransformToVisual(surface).TransformBounds(new Rect(sidebar.RenderSize)));
                Assert.Equal(contentBounds, content.TransformToVisual(surface).TransformBounds(new Rect(content.RenderSize)));
            }
        }
        finally
        {
            window.Close();
            // Encode after the observations so compression and disk writes cannot skip a frame under test.
            foreach (var (path, bitmap) in frames)
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(path);
                encoder.Save(output);
            }
        }
    });

    private static LinearGradientBrush CaptureSettingsReference(MainWindow window, MainWindowViewModel viewModel,
        FrameworkElement workspaceSidebar, Action<string> Capture)
    {
        var entranceFinished = typeof(MainWindow).GetField("_shellEntranceFinished", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True(PumpMonitorMotionUntil(() => entranceFinished.GetValue(window) is true, timeoutMilliseconds: 8000),
            "The workspace did not finish opening.");
        var settings = Assert.IsType<Grid>(window.FindName("SettingsHost"));
        var tabs = Assert.IsType<TabControl>(window.FindName("SettingsTabs"));
        tabs.ApplyTemplate();
        var left = Assert.IsAssignableFrom<FrameworkElement>(tabs.Template.FindName("SettingsNavigationRail", tabs));
        var right = Assert.IsAssignableFrom<FrameworkElement>(tabs.Template.FindName("SettingsContentPanel", tabs));

        viewModel.OpenSettingsCommand.Execute(null);
        Assert.True(PumpMonitorMotionUntil(() => left.OpacityMask is not null && right.Opacity is > 0.01 and < 0.98),
            "The settings page should supply a native sidebar sweep and content fade for comparison.");
        var mask = AssertSidebarSweep(left, workspaceSidebar);
        Assert.Null(right.OpacityMask);
        Capture("settings-entry-start.png");
        Assert.True(PumpMonitorMotionUntil(() => right.Opacity >= 0.999 && SidebarTravel(left) is > 1.1 and < 1.95));
        Capture("settings-entry-mid.png");
        Assert.True(PumpMonitorMotionUntil(() => left.OpacityMask is null && settings.IsVisible));
        Capture("settings-entry-complete.png");
        viewModel.CloseSettingsCommand.Execute(null);
        Assert.True(PumpMonitorMotionUntil(() => right.Opacity is > 0.01 and < 0.98 && SidebarTravel(left) is not null));
        Capture("settings-exit-mid.png");
        Assert.True(PumpMonitorMotionUntil(() => !settings.IsVisible && workspaceSidebar.OpacityMask is null));
        return mask;
    }

    private static LinearGradientBrush AssertSidebarSweep(FrameworkElement incoming, FrameworkElement outgoing,
        bool complementaryBackdrop = false)
    {
        var arrivingMask = Assert.IsType<LinearGradientBrush>(incoming.OpacityMask);
        var departingMask = Assert.IsType<LinearGradientBrush>(outgoing.OpacityMask);
        Assert.NotSame(arrivingMask, departingMask);
        Assert.Same(arrivingMask.Transform, departingMask.Transform);
        Assert.Equal(arrivingMask.StartPoint.X, arrivingMask.EndPoint.X);
        Assert.True(arrivingMask.StartPoint.Y < arrivingMask.EndPoint.Y);
        Assert.Equal([255, 0], arrivingMask.GradientStops.Select(stop => (int)stop.Color.A));
        int[] expected = complementaryBackdrop ? [255, 0] : [0, 255];
        Assert.Equal(expected, departingMask.GradientStops.Select(stop => (int)stop.Color.A));
        return arrivingMask;
    }

    private static double? SidebarTravel(FrameworkElement sidebar) =>
        sidebar.OpacityMask?.Transform is TransformGroup group && group.Children[0] is TranslateTransform travel
            ? travel.Y : null;

    private static bool PumpMonitorMotionUntil(Func<bool> condition, int timeoutMilliseconds = 2000)
    {
        if (condition()) return true;
        var frame = new DispatcherFrame();
        var deadline = Environment.TickCount64 + timeoutMilliseconds;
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

    private static BitmapSource RenderMonitorSample(BitmapSource source, double opacity = 1, Brush? mask = null)
    {
        var sample = new DrawingGroup
        {
            Opacity = opacity,
            OpacityMask = mask,
            Children = { new ImageDrawing(source, new Rect(0, 0, source.Width, source.Height)) }
        };
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
            drawing.DrawDrawing(sample);
        var frame = new RenderTargetBitmap(source.PixelWidth, source.PixelHeight, source.DpiX, source.DpiY, PixelFormats.Pbgra32);
        frame.Render(visual);
        return frame;
    }

    private static long SumMonitorAlpha(BitmapSource bitmap)
    {
        var stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        var painted = 0L;
        for (var i = 3; i < pixels.Length; i += 4)
            painted += pixels[i];
        return painted;
    }

    private static void CaptureMonitorMotionFrame(Window window, string name, List<(string Path, BitmapSource Bitmap)> frames)
    {
        if (Environment.GetEnvironmentVariable("ARIOR_CAPTURE_MONITOR_PNG") is not { Length: > 0 } path) return;
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (!folder.StartsWith(@"D:\QQ-AI-Assistant\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The monitor frames must stay in the managed D-drive workspace.");
        for (var directory = new DirectoryInfo(folder); directory is not null; directory = directory.Parent)
            if (directory.Exists) Assert.False(directory.Attributes.HasFlag(FileAttributes.ReparsePoint));
        Directory.CreateDirectory(folder);
        var frame = CaptureMonitorVisual(Assert.IsAssignableFrom<FrameworkElement>(window.Content));
        frames.Add((Path.Combine(folder, name), frame));
    }

    private static RenderTargetBitmap CaptureMonitorVisual(FrameworkElement visual)
    {
        var frame = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth), (int)Math.Ceiling(visual.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        frame.Render(visual);
        return frame;
    }
}
