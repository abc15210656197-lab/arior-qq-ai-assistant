using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void Academic_update_notes_and_saved_cards_render_inside_one_frame_per_entry() => host.Run(() =>
    {
        var day = new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero);
        var origin = new AcademicSource("original", "synthetic-0", GroupName, day);
        var initial = new AcademicCandidate("领取材料", AcademicItemKind.Task, "请按通知领取",
            Date: new(2026, 12, 3), Location: "原教室");
        var moved = initial with { Date = new(2026, 12, 4), Location = "新教室" };
        var supplemented = moved with { Details = "带学生证到场。" };
        var current = supplemented with { Details = "请带学生证和校园卡。" };
        var revisions = new[]
        {
            Revision(3, supplemented, current, "请同时带校园卡"),
            Revision(2, moved, supplemented, "请带学生证"),
            Revision(1, initial, moved, "领取地点和日期调整")
        };
        var item = new AcademicItem("history-card", current, AcademicItemStatus.Active,
            [origin, .. revisions.Select(revision => revision.FollowUp!.Current.Source)], PreviousValues: revisions);
        var workflow = new AcademicWorkflowSnapshot(true, day, [], [item], 0, 0, true, true, null, 1);
        var drawer = new AcademicDrawer(new SyntheticSource(workflow));
        var window = new Window { Content = drawer, Width = 1080, Height = 820, Left = -10000, Top = -10000,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            window.Show();
            Layout(drawer, 1080, 820);
            var activeCard = Assert.Single(Descendants(drawer).OfType<Border>(), border => border.Name == "ChecklistRowSurface");
            Assert.Equal(new Thickness(1), activeCard.BorderThickness);
            var history = Assert.Single(Descendants(activeCard).OfType<AcademicCardUpdateHistory>());
            Assert.IsType<Expander>(history.FindName("HistoryExpander")).IsExpanded = true;
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Layout(drawer, 1080, 820);

            var frames = Descendants(history).OfType<Border>().Where(border => border.Name == "HistoryEntryFrame").ToArray();
            var latest = Assert.Single(frames, frame => frame.DataContext is AcademicTimelineEntry { IsCurrent: true });
            Assert.Equal(new Thickness(1), latest.BorderThickness);
            Assert.Contains("请同时带校园卡", TextInside(latest));
            Assert.DoesNotContain(Descendants(latest).OfType<Border>(), border => border.Name == "ChecklistRowSurface");

            var supplement = FrameFor("2");
            Assert.Single(TextInside(supplement), text => text == "请带学生证");
            var rescheduled = FrameFor("1");
            Assert.Contains("截止 12-03 → 12-04", TextInside(rescheduled));
            Assert.Contains("地点 原教室 → 新教室", TextInside(rescheduled));
            foreach (var frame in new[] { supplement, rescheduled })
            {
                Assert.Equal(new Thickness(1), frame.BorderThickness);
                var card = Assert.Single(Descendants(frame).OfType<Border>(), border => border.Name == "ChecklistRowSurface");
                Assert.Equal(new Thickness(0), card.BorderThickness);
                Assert.Equal(new Thickness(0), card.Margin);
                Assert.Equal(frame.ActualWidth - 2, card.ActualWidth, 1);
                Assert.Contains(Descendants(card).OfType<Button>(), button => Equals(button.Content, "依据") && button.IsVisible);
            }
            CaptureWhenRequested(drawer, "academic-history-single-frame.png");

            Border FrameFor(string messageId) => Assert.Single(frames, frame =>
                ((AcademicTimelineEntry)frame.DataContext).Version.Source?.MessageId == messageId);
        }
        finally { window.Close(); drawer.Detach(); }

        AcademicRevision Revision(int number, AcademicCandidate before, AcademicCandidate after, string summary)
        {
            var source = origin with { MessageId = number.ToString(), SentAtUtc = day.AddMinutes(number) };
            return new(before, origin, day.AddHours(number))
            {
                ResultValue = after,
                FollowUp = new(null, new(source, summary), summary, null)
            };
        }

        static string[] TextInside(Border border) => Descendants(border).OfType<TextBlock>()
            .Where(text => text.IsVisible).Select(text => LinkText.GetText(text) ?? text.Text).ToArray();
    });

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
