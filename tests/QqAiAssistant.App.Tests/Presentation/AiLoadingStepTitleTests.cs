using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class AiLoadingStepTitleTests
{
    [Fact]
    public void OnlyTheVisibleActiveTitleSweepsAndProgressUpdatesKeepTheSameBrush() => InSta(() =>
    {
        var allowMotion = true;
        var title = new AiLoadingStepTitle(() => allowMotion)
        {
            Text = "正在准备图片", IsActive = true, Foreground = Brushes.DarkSlateGray
        };
        var count = new Run("  ·  已处理 2/12") { Foreground = Brushes.SlateGray };
        var text = new TextBlock { Inlines = { title, count } };
        var panel = new StackPanel { Children = { text } };
        Assert.Same(Brushes.DarkSlateGray, title.Foreground);

        const int hiddenPopup = unchecked((int)0x80000000);
        using var source = new HwndSource(new HwndSourceParameters(nameof(AiLoadingStepTitleTests), 400, 80)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = hiddenPopup
        });
        source.RootVisual = panel;
        try
        {
            Drain();
            var brush = Assert.IsType<LinearGradientBrush>(title.Foreground);
            Assert.Collection(brush.GradientStops,
                start => Assert.Equal(Colors.DarkSlateGray, start.Color),
                peak =>
                {
                    Assert.Equal(0.5, peak.Offset);
                    Assert.Equal(Color.FromRgb(255, 255, 255), peak.Color);
                },
                end => Assert.Equal(Colors.DarkSlateGray, end.Color));
            var sweep = Assert.IsType<TranslateTransform>(brush.RelativeTransform);
            Assert.True(sweep.HasAnimatedProperties);
            Assert.Same(Brushes.SlateGray, count.Foreground);

            count.Text = "  ·  已处理 3/12";
            title.Text = "正在准备文件";
            Drain();
            Assert.Same(brush, title.Foreground);
            Assert.True(sweep.HasAnimatedProperties);

            panel.Visibility = Visibility.Collapsed;
            Drain();
            Assert.Same(Brushes.DarkSlateGray, title.Foreground);
            Assert.False(sweep.HasAnimatedProperties);

            allowMotion = false;
            panel.Visibility = Visibility.Visible;
            Drain();
            Assert.Same(Brushes.DarkSlateGray, title.Foreground);

            title.IsActive = false;
            allowMotion = true;
            title.IsActive = true;
            sweep = GetSweep(title);
            title.IsActive = false;
            Assert.Same(Brushes.DarkSlateGray, title.Foreground);
            Assert.False(sweep.HasAnimatedProperties);

            title.IsActive = true;
            sweep = GetSweep(title);
            // Even if the removed item's view model still reports active, it no longer drives a clock.
            panel.Children.Remove(text);
            Drain();
            Assert.True(title.IsActive);
            Assert.IsType<SolidColorBrush>(title.Foreground);
            Assert.False(sweep.HasAnimatedProperties);
        }
        finally
        {
            source.RootVisual = null;
            Drain();
        }
    });

    private static TranslateTransform GetSweep(AiLoadingStepTitle title)
    {
        var sweep = Assert.IsType<TranslateTransform>(Assert.IsType<LinearGradientBrush>(title.Foreground).RelativeTransform);
        Assert.True(sweep.HasAnimatedProperties);
        return sweep;
    }

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The processing-step sweep check timed out.");
        failure?.Throw();
    }
}
