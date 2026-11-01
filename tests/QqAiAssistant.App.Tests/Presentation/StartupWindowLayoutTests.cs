using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class StartupWindowLayoutTests
{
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
            var emblem = Find(root, "StartupEmblem");
            emblem.Visibility = Visibility.Collapsed;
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
                var footer = Find(root, "StartupFooter");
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
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public void First_frame_has_the_bundled_emblem_and_no_animation_loading_placeholder() => InSta(() =>
    {
        var window = new StartupWindow();
        try
        {
            var root = Assert.IsType<Grid>(window.Content);
            Layout(root, 980, 600);
            var emblem = Assert.IsType<Rectangle>(Find(root, "StartupEmblem"));
            Assert.Equal(Visibility.Visible, emblem.Visibility);
            Assert.Equal("南京大学校徽", AutomationProperties.GetName(emblem));
            Assert.IsType<ImageBrush>(emblem.OpacityMask);
            Assert.False(emblem.IsHitTestVisible);
            var surface = Assert.IsType<Grid>(Find(root, "StartupAnimation"));
            var bounds = BoundsIn(emblem, surface);
            Assert.InRange(Math.Abs(bounds.Left + bounds.Width / 2 - surface.ActualWidth / 2), 0, 0.1);
            Assert.InRange(Math.Abs(bounds.Top + bounds.Height / 2 - surface.ActualHeight / 2), 0, 0.1);
            Assert.DoesNotContain(Descendants(root).OfType<TextBlock>(), text =>
                text.Text.Contains("载入地标动画", StringComparison.Ordinal) ||
                text.Text.Contains("加载动画中", StringComparison.Ordinal));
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

    private static void DrainUntil(Task task)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        var deadline = DateTime.UtcNow.AddSeconds(5);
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
