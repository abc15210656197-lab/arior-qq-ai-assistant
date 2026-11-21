using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class StartupWindowLayoutTests
{
    [Theory]
    [InlineData(1920, 1040)]
    [InlineData(1040, 1920)]
    [InlineData(800, 480)]
    public void The_pounce_covers_the_window_viewport_at_its_peak(double width, double height)
    {
        var side = Math.Min(535, Math.Min(width, height));
        var scaledSide = side * StartupWindow.PounceCoverScale(new Size(width, height));
        Assert.True(scaledSide >= width && scaledSide >= height);
    }

    [Fact]
    public void Creating_the_native_startup_window_keeps_windowed_bounds_and_its_opaque_background() => InSta(() =>
    {
        var window = new StartupWindow();
        try
        {
            var configuredSize = new Size(window.Width, window.Height);
            var handle = new WindowInteropHelper(window).EnsureHandle();
            Assert.NotEqual(IntPtr.Zero, handle);
            Assert.Equal(WindowState.Normal, window.WindowState);
            Assert.Equal(configuredSize, new Size(window.Width, window.Height));
            var target = HwndSource.FromHwnd(handle)?.CompositionTarget;
            Assert.NotNull(target);
            Assert.Equal(((SolidColorBrush)window.Background).Color, target.BackgroundColor);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void The_landmark_starts_after_the_terminal_pounce_and_finishes_drawing_before_handoff() => InSta(() =>
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            // Reduced motion has its own contract: hand off at once, with no pounce or landmark playing.
            var still = new StartupWindow();
            try
            {
                var stillRoot = Assert.IsType<Grid>(still.Content);
                Layout(stillRoot, 1280, 760);
                var immediate = still.WaitForEntranceAsync(CancellationToken.None);
                Assert.True(immediate.IsCompletedSuccessfully);
                Assert.Null(Assert.IsType<Image>(Find(stillRoot, "StartupPounce")).Source);
                Assert.NotEqual(Visibility.Visible, Assert.IsType<StartupLandmarkView>(Find(stillRoot, "StartupLandmarks")).Visibility);
                Assert.Null(still.AnimationFailure);
            }
            finally { still.Close(); }
            return;
        }

        using var renderHost = new HwndSource(new HwndSourceParameters("Startup ordering test")
        {
            Width = 1, Height = 1, WindowStyle = unchecked((int)0x80000000)
        }) { RootVisual = new Border() };
        var window = new StartupWindow();
        var root = Assert.IsType<Grid>(window.Content);
        Layout(root, 1280, 760);
        var pounce = Assert.IsType<Image>(Find(root, "StartupPounce"));
        var landmark = Assert.IsType<StartupLandmarkView>(Find(root, "StartupLandmarks"));
        var terminal = BrandMotionPlayer.LoadEntranceAsync().GetAwaiter().GetResult()[^1];
        var landmarkRendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalRendered = false;
        var earlyLandmark = false;
        var handoffBeforeFirstLandmarkRender = false;
        Task? handoff = null;
        void ObserveRender(object? sender, EventArgs args)
        {
            if (landmark.Visibility == Visibility.Visible && landmark.Frame is not null)
            {
                earlyLandmark |= !terminalRendered || pounce.Source is not null;
                if (!landmarkRendered.Task.IsCompleted)
                    handoffBeforeFirstLandmarkRender = handoff?.IsCompleted == true;
                landmarkRendered.TrySetResult();
            }
            terminalRendered |= ReferenceEquals(pounce.Source, terminal);
        }

        CompositionTarget.Rendering += ObserveRender;
        try
        {
            handoff = window.WaitForEntranceAsync(CancellationToken.None);
            DrainUntil(Task.WhenAll(handoff, landmarkRendered.Task), timeoutSeconds: 12);
            handoff.GetAwaiter().GetResult();
            Assert.True(terminalRendered);
            Assert.False(earlyLandmark);
            Assert.False(handoffBeforeFirstLandmarkRender);
            Assert.Null(window.AnimationFailure);
            var rendered = Assert.IsType<WriteableBitmap>(landmark.Frame);
            var frameBytes = new byte[rendered.PixelWidth * rendered.PixelHeight];
            rendered.CopyPixels(frameBytes, rendered.PixelWidth, 0);
            using var resource = typeof(StartupLandmarkLoop).Assembly.GetManifestResourceStream("landmarks.StartupLoop.zip")!;
            using var archive = new ZipArchive(resource, ZipArchiveMode.Read);
            using var completedBuilding = archive.GetEntry("942.raw")!.Open();
            var expected = new byte[frameBytes.Length];
            completedBuilding.ReadExactly(expected);
            Assert.True(expected.AsSpan().SequenceEqual(frameBytes), "Handoff cut the first landmark short of its authored hold frame.");
        }
        finally
        {
            CompositionTarget.Rendering -= ObserveRender;
            window.Close();
        }
    });

    [Theory]
    [InlineData(858, 617.76)]
    [InlineData(1280, 760)]
    public void Landmark_canvas_reaches_both_edges_at_the_original_building_scale(int width, double stageWidth) =>
        InSta(() =>
        {
            const int height = 400;
            const int frameWidth = 128;
            const int frameHeight = 42;
            var pixels = new byte[frameWidth * frameHeight * 4];
            for (var y = 18; y < 24; y++)
            {
                for (var x = 0; x < frameWidth; x++)
                {
                    if (x is >= 4 and < frameWidth - 4) continue;
                    var offset = (y * frameWidth + x) * 4;
                    pixels[offset + 2] = pixels[offset + 3] = 255;
                }
            }
            var view = new StartupLandmarkView
            {
                Frame = BitmapSource.Create(frameWidth, frameHeight, 96, 96, PixelFormats.Bgra32, null,
                    pixels, frameWidth * 4)
            };
            Layout(view, width, height);
            var output = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            output.Render(view);
            Assert.Equal(stageWidth, StartupLandmarkView.StageWidth(view.RenderSize), precision: 2);
            var scanline = new byte[width * 4];
            output.CopyPixels(new Int32Rect(0, height / 2, width, 1), scanline, width * 4, 0);
            Assert.Equal(255, scanline[3]);
            Assert.Equal(255, scanline[^1]);
        });

    [Theory]
    [InlineData(980, 600)]
    [InlineData(1280, 780)]
    [InlineData(780, 500)]
    public void Prompt_visibility_and_long_text_never_move_the_animation_or_skip_button(
        double width, double height) => InSta(() =>
    {
        var window = new StartupWindow();
        try
        {
            var root = Assert.IsType<Grid>(window.Content);
            Layout(root, width, height);
            var animation = Find(root, "StartupAnimation");
            var skip = Find(root, "StartupSkip");
            var originalAnimation = BoundsIn(animation, root);
            var originalSkip = BoundsIn(skip, root);
            var logo = Find(root, "StartupLogo");
            logo.Visibility = Visibility.Collapsed;
            Layout(root, width, height);
            Assert.Equal(originalAnimation, BoundsIn(animation, root));
            Assert.Equal(originalSkip, BoundsIn(skip, root));
            Assert.Equal(280, root.RowDefinitions[2].ActualHeight);
            Assert.True(originalAnimation.Height >= 120);
            foreach (var message in new[] { "QQ 登录未就绪，请选择下一步。", new string('好', 600) })
            {
                var task = window.PromptAsync(new StartupPromptOptions(message, CanSignIn: true), CancellationToken.None);
                Assert.False(task.IsCompleted);
                Layout(root, width, height);
                Assert.Equal(originalAnimation, BoundsIn(animation, root));
                Assert.Equal(originalSkip, BoundsIn(skip, root));
                Assert.Equal(Visibility.Hidden, skip.Visibility);
                var footer = Find(root, "StartupFooter");
                Assert.Equal(1, footer.Opacity);
                Assert.True(BoundsIn(footer, root).Top >= originalAnimation.Bottom);
                Assert.True(originalSkip.Bottom <= height);
                var scroll = Assert.IsType<ScrollViewer>(Find(root, "StartupPromptScroll"));
                Assert.Equal(ScrollBarVisibility.Auto, scroll.VerticalScrollBarVisibility);
                if (message.Length == 600) Assert.True(scroll.ExtentHeight > scroll.ViewportHeight);
                // Every choice stays fully visible however long the message is; only the text scrolls.
                var buttons = Descendants(Find(root, "StartupPromptButtons")).OfType<Button>().ToArray();
                Assert.NotEmpty(buttons);
                var scrollBounds = BoundsIn(scroll, root);
                foreach (var button in buttons)
                {
                    Assert.DoesNotContain(button, Descendants(scroll));
                    var bounds = BoundsIn(button, root);
                    Assert.True(bounds.Height >= 30, "A startup choice was squeezed.");
                    Assert.True(bounds.Top >= scrollBounds.Bottom - 0.5 && bounds.Bottom <= originalSkip.Top + 0.5,
                        "A startup choice is outside the visible footer.");
                    Assert.True(bounds.Left >= 0 && bounds.Right <= width, "A startup choice is cut off horizontally.");
                }
                var offline = Assert.IsType<Button>(Find(root, "StartupOffline"));
                offline.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                DrainUntil(task);
                Assert.Equal(StartupPromptChoice.Offline, task.GetAwaiter().GetResult());
                Layout(root, width, height);
                Assert.Equal(originalAnimation, BoundsIn(animation, root));
                Assert.Equal(originalSkip, BoundsIn(skip, root));
                Assert.Equal(Visibility.Visible, skip.Visibility);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public void First_frame_aligns_the_loading_logo_with_the_opening_axis() => InSta(() =>
    {
        var window = new StartupWindow();
        try
        {
            var root = Assert.IsType<Grid>(window.Content);
            Layout(root, 980, 600);
            var logo = Assert.IsType<Image>(Find(root, "StartupLogo"));
            Assert.Equal(Visibility.Visible, logo.Visibility);
            Assert.Equal("Arior", AutomationProperties.GetName(logo));
            Assert.Equal(192, Assert.IsAssignableFrom<BitmapSource>(logo.Source).PixelWidth);
            Assert.Equal(170, logo.MaxWidth);
            Assert.False(logo.IsHitTestVisible);
            var bounds = BoundsIn(logo, root);
            Assert.InRange(Math.Abs(bounds.Left + bounds.Width * StartupWindow.LoadingFocus.X - root.ActualWidth / 2), 0, 0.1);
            Assert.InRange(Math.Abs(bounds.Top + bounds.Height * StartupWindow.LoadingFocus.Y - root.ActualHeight / 2), 0, 0.1);
            var footer = Find(root, "StartupFooter");
            Assert.Equal(0, footer.Opacity);
            Assert.False(footer.IsHitTestVisible);
            Assert.DoesNotContain(Descendants(root).OfType<TextBlock>(), text =>
                text.Text.Contains("载入地标动画", StringComparison.Ordinal) ||
                text.Text.Contains("加载动画中", StringComparison.Ordinal));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void The_waiting_wordmark_uses_the_larger_vector_brand() => InSta(() =>
    {
        var window = new StartupWindow();
        try
        {
            var root = Assert.IsType<Grid>(window.Content);
            var brand = Assert.IsType<StackPanel>(Find(root, "StartupWaitingBrand"));
            var mark = Assert.IsType<Image>(brand.Children[0]);
            Assert.IsType<DrawingImage>(mark.Source);
            Assert.Equal(50, mark.Height);
            Assert.Equal(37, Assert.IsType<TextBlock>(brand.Children[1]).FontSize);
        }
        finally { window.Close(); }
    });

    private static FrameworkElement Find(DependencyObject root, string id) =>
        Descendants(root).OfType<FrameworkElement>().Single(element => AutomationProperties.GetAutomationId(element) == id);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static Rect BoundsIn(FrameworkElement element, Visual ancestor) =>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

    private static void Layout(FrameworkElement element, double width, double height)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }

    private static void DrainUntil(Task task, int timeoutSeconds = 5)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        timer.Tick += (_, _) => { if (task.IsCompleted || DateTime.UtcNow >= deadline) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(task.IsCompleted, "The synthetic startup choice did not settle.");
    }

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try { action(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic startup layout check timed out.");
        failure?.Throw();
    }
}
