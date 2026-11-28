using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void Academic_update_history_focus_and_expansion_keep_the_footer_borderless() => host.Run(() =>
    {
        var drawer = new AcademicDrawer(new SyntheticSource());
        // The history binds to its card: a header label and at least one timeline entry make it visible.
        var history = new AcademicCardUpdateHistory
        {
            DataContext = new
            {
                HasUpdateTimeline = true, UpdateCountLabel = "更新记录 · 1 次", HasUnseenUpdates = false,
                UpdateTimeline = new[] { new { TimeLabel = "11 月 27 日", KindLabel = "补充", KindVariant = "Plain",
                    ChangeLines = new[] { "活动增加了一个场次。" }, OriginalEvidenceBadge = (AcademicEvidenceBadgeEntry?)null,
                    IsCurrent = true, IsUnseen = false,
                    ShowsSeenDivider = false, ShowsSnapshot = false } }
            }
        };
        var panel = new StackPanel();
        panel.Resources.MergedDictionaries.Add(drawer.Resources);
        var other = new Button { Content = "事项" };
        panel.Children.Add(other);
        panel.Children.Add(history);
        var window = new Window { Content = panel, Width = 400, Height = 230, Left = -10000, Top = -10000,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            window.Show();
            Layout(panel, 400, 230);
            var expander = Assert.IsType<Expander>(history.FindName("HistoryExpander"));
            var header = Assert.IsType<ToggleButton>(expander.Template.FindName("HeaderSite", expander));
            var arrow = Assert.IsType<System.Windows.Shapes.Path>(expander.Template.FindName("Chevron", expander));
            var body = Assert.IsType<Border>(expander.Template.FindName("ExpandedPanel", expander));
            other.Focus();
            var unfocusedWeight = header.FontWeight;
            var unfocusedInk = arrow.Stroke;
            var closedDirection = ArrowDirection();
            Assert.Equal(Visibility.Collapsed, body.Visibility);
            NoSurroundingFrame();
            CaptureWhenRequested(panel, "academic-history-idle.png");

            Assert.Same(header, Keyboard.Focus(header));
            Assert.True(header.IsKeyboardFocused);
            Assert.True(header.FontWeight != unfocusedWeight || !Equals(arrow.Stroke, unfocusedInk));
            var toggle = Assert.IsAssignableFrom<IToggleProvider>(
                new ToggleButtonAutomationPeer(header).GetPattern(PatternInterface.Toggle));
            toggle.Toggle();
            Layout(panel, 400, 230);
            Assert.True(expander.IsExpanded);
            Assert.True(body.IsVisible);
            Assert.NotEqual(closedDirection, ArrowDirection());
            NoSurroundingFrame();
            CaptureWhenRequested(panel, "academic-history-expanded-focus.png");

            toggle.Toggle();
            Layout(panel, 400, 230);
            Assert.False(expander.IsExpanded);
            Assert.Equal(Visibility.Collapsed, body.Visibility);
            Assert.Equal(closedDirection, ArrowDirection());
            NoSurroundingFrame();
            CaptureWhenRequested(panel, "academic-history-collapsed-focus.png");

            string ArrowDirection() => $"{arrow.Data}|{arrow.RenderTransform.Value}";

            void NoSurroundingFrame()
            {
                var frame = Assert.IsType<Border>(VisualTreeHelper.GetChild(expander, 0));
                Assert.Equal(new Thickness(0), frame.BorderThickness);
                Assert.True(frame.RenderTransform.Value.IsIdentity);
                Assert.Null(header.FocusVisualStyle);
                Assert.DoesNotContain(Descendants(header).OfType<Border>(), border =>
                    border.BorderThickness.Left > 0 && border.BorderThickness.Right > 0 &&
                    border.BorderBrush is { Opacity: > 0 } brush &&
                    (brush is not SolidColorBrush solid || solid.Color.A > 0));
            }
        }
        finally { window.Close(); drawer.Detach(); }
    });
}
