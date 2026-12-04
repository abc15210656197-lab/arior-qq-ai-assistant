using System.Collections.Immutable;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void AcademicDrawer_detach_stops_the_held_week_preview_timer() => host.Run(() =>
    {
        var drawer = new AcademicDrawer(new SyntheticSource());
        var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromSeconds(10) };
        typeof(AcademicDrawer).GetField("_heldWeekScrollTimer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(drawer, timer);
        timer.Start();
        try
        {
            Assert.True(timer.IsEnabled);
            drawer.Detach();
            Assert.False(timer.IsEnabled);
        }
        finally { timer.Stop(); }
    });

    private static Grid HostDrawerWithSidebar(AcademicDrawer drawer)
    {
        var shell = new Grid();
        shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
        shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var rail = new Border { Background = new SolidColorBrush(Color.FromRgb(0x5C, 0x1B, 0x5B)), Padding = new Thickness(18, 6, 14, 14), Child = drawer.SidebarContent };
        Grid.SetColumn(rail, 0);
        Grid.SetColumn(drawer, 1);
        shell.Children.Add(rail);
        shell.Children.Add(drawer);
        return shell;
    }

    private static void WaitForWeekSidebarSweep(AcademicDrawer drawer)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (drawer.ActiveWeekSidebarSweepForTest is not null && DateTime.UtcNow < deadline)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Thread.Sleep(15);
        }
        Assert.Null(drawer.ActiveWeekSidebarSweepForTest);
    }

    private static void AssertHorizontalScrollBarIsSlimInHeldTray()
    {
        // Global horizontal ScrollBar must stay slim (<= 7.5 px) and never inflate to 24 px.
        var wideContent = new Border { Width = 1400, Height = 28 };
        var scroller = new ScrollViewer
        {
            Width = 360,
            Height = 40,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = wideContent
        };
        using var scrollHost = new HwndSource(new HwndSourceParameters("Horizontal scrollbar check", 420, 120)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        try
        {
            AsInApplication(() =>
            {
                scrollHost.RootVisual = scroller;
                Layout(scroller, 360, 40);
                var bar = Assert.IsType<ScrollBar>(scroller.Template.FindName("PART_HorizontalScrollBar", scroller));
                Assert.Equal(Orientation.Horizontal, bar.Orientation);
                Assert.Equal(Visibility.Visible, bar.Visibility);
                Assert.InRange(bar.ActualHeight, 5.0, 7.5);
                var thumb = Assert.IsType<Thumb>(bar.Template.FindName("PART_Thumb", bar));
                Assert.InRange(thumb.ActualHeight, 4.0, 5.5);

                wideContent.Width = 120;
                Layout(scroller, 360, 40);
                Assert.Equal(Visibility.Collapsed, bar.Visibility);
            });
        }
        finally
        {
            scrollHost.RootVisual = null;
        }

        // Entering Week View sweeps the left purple sidebar below "学业日程" to a vertical stack of draggable cards.
        var now = DateTimeOffset.UtcNow;
        var items = Enumerable.Range(0, 8).Select(index => new AcademicItem("held-" + index,
            new($"基础学术英语听说：预习与课堂讨论作业安排第 {index + 1} 项", AcademicItemKind.Task, "请在课前完成预习。"),
            AcademicItemStatus.Active, [new("src-" + index, "synthetic-0", GroupName, now.AddMinutes(-index))])
        {
            Disposition = AcademicItemDisposition.Held
        }).ToArray();
        var workflow = new AcademicWorkflowSnapshot(true, now, [], items, 0, 0, true, true, null, 1);
        var drawer = new AcademicDrawer(new SyntheticSource(workflow, []));
        var shell = HostDrawerWithSidebar(drawer);
        using var host = new HwndSource(new HwndSourceParameters("Sidebar vertical tray check", 1120, 700)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        try
        {
            AsInApplication(() =>
            {
                host.RootVisual = shell;
                Layout(shell, 1120, 700);
                var navScroll = Assert.IsType<ScrollViewer>(drawer.FindName("AcademicSidebarNavScroll"));
                var traySurface = Assert.IsType<Grid>(drawer.FindName("HeldWeekTraySurface"));
                var trayScroll = Assert.IsType<ScrollViewer>(drawer.FindName("HeldWeekScroll"));
                var tray = Assert.IsType<ItemsControl>(drawer.FindName("HeldWeekTray"));
                var trayCount = Assert.IsType<TextBlock>(drawer.FindName("HeldWeekTrayCount"));
                Assert.Equal(Visibility.Visible, navScroll.Visibility);
                Assert.Equal(Visibility.Hidden, traySurface.Visibility);

                var weekly = Assert.IsType<ToggleButton>(drawer.FindName("WeeklyViewButton"));
                weekly.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, weekly));
                Layout(shell, 1120, 700);
                if (SystemParameters.ClientAreaAnimation)
                    Assert.NotNull(drawer.ActiveWeekSidebarSweepForTest);
                WaitForWeekSidebarSweep(drawer);
                Layout(shell, 1120, 700);

                Assert.Equal(Visibility.Visible, traySurface.Visibility);
                Assert.Equal(Visibility.Hidden, navScroll.Visibility);
                Assert.Equal(ScrollBarVisibility.Auto, trayScroll.VerticalScrollBarVisibility);
                Assert.Equal(ScrollBarVisibility.Disabled, trayScroll.HorizontalScrollBarVisibility);
                Assert.Equal("8 项", trayCount.Text);
                Assert.Equal(8, tray.Items.Count);

                var cards = Descendants(tray).OfType<Button>().ToArray();
                Assert.Equal(8, cards.Length);
                var firstTop = cards[0].TransformToVisual(tray).Transform(new Point(0, 0)).Y;
                var secondTop = cards[1].TransformToVisual(tray).Transform(new Point(0, 0)).Y;
                Assert.True(secondTop > firstTop + 20, "Sidebar held cards must stack vertically.");

                // Returning to pending list sweeps the left purple sidebar back to clock/weather/tabs.
                var timeline = Assert.IsType<ToggleButton>(drawer.FindName("TimelineViewButton"));
                timeline.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, timeline));
                Layout(shell, 1120, 700);
                WaitForWeekSidebarSweep(drawer);
                Assert.Equal(Visibility.Visible, navScroll.Visibility);
                Assert.Equal(Visibility.Hidden, traySurface.Visibility);
            });
        }
        finally
        {
            drawer.Detach();
            host.RootVisual = null;
        }
    }

    private static void AssertHeldTrayItemClicksIntoZoomingWeekDetailsAndSurvivesRefresh()
    {
        var now = DateTimeOffset.UtcNow;
        var heldItem = new AcademicItem("held-detail",
            new("微积分习题 3.2", AcademicItemKind.Task, "本周五课前完成习题 3.2 第 1、3、5 题。"),
            AcademicItemStatus.Active, [new("src-held", "synthetic-0", GroupName, now)])
        {
            Disposition = AcademicItemDisposition.Held
        };
        var workflow = new AcademicWorkflowSnapshot(true, now, [], [heldItem], 0, 0, true, true, null, 1);
        var provider = new SyntheticSource(workflow, []);
        var drawer = new AcademicDrawer(provider);
        var shell = HostDrawerWithSidebar(drawer);
        using var host = new HwndSource(new HwndSourceParameters("Held tray zoom check", 1160, 700)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        try
        {
            AsInApplication(() =>
            {
                host.RootVisual = shell;
                var weekly = Assert.IsType<ToggleButton>(drawer.FindName("WeeklyViewButton"));
                weekly.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, weekly));
                Layout(shell, 1160, 700);
                WaitForWeekSidebarSweep(drawer);
                Drain(drawer.SnapshotRefreshTask);
                Layout(shell, 1160, 700);

                var tray = Assert.IsType<ItemsControl>(drawer.FindName("HeldWeekTray"));
                var card = Assert.Single(Descendants(tray).OfType<Button>());
                var detailsDialog = Assert.IsType<Grid>(drawer.FindName("WeekDetailsDialog"));
                var detailsForm = Assert.IsType<StackPanel>(drawer.FindName("WeekDetailsForm"));

                card.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, card));
                Layout(shell, 1160, 700);

                // Held tray cards open centered with fade-in and keep the original sidebar card visible.
                Assert.Null(drawer.VisibleWeekDetailsOriginForTest(card));
                Assert.Equal(Visibility.Visible, detailsDialog.Visibility);
                var shown = Assert.IsType<AcademicDrawer.AcademicDrawerRow>(detailsForm.DataContext);
                Assert.Equal(heldItem.Id, shown.Item.Id);
                Assert.Null(WeekDetailsSource.GetHiddenItem(tray));
                var placeButton = Assert.Single(Descendants(detailsForm).OfType<Button>(),
                    button => Equals(button.Content, "排入周历"));
                Assert.Equal(Visibility.Visible, placeButton.Visibility);

                // A background refresh while viewing a held tray item must keep its detail card open.
                provider.NotifyChanged();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Drain(drawer.SnapshotRefreshTask);
                Layout(shell, 1160, 700);
                Assert.Equal(Visibility.Visible, detailsDialog.Visibility);

                var detailsContent = Assert.IsType<ScrollViewer>(drawer.FindName("WeekDetailsContent"));
                if (SystemParameters.ClientAreaAnimation)
                {
                    var revealDeadline = DateTime.UtcNow.AddSeconds(2);
                    while (detailsContent.Opacity < 0.5 && DateTime.UtcNow < revealDeadline)
                    {
                        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                        Thread.Sleep(15);
                    }
                    Assert.True(detailsContent.Opacity >= 0.5);
                }
                var closeButton = Assert.IsType<Button>(drawer.FindName("WeekDetailsCloseButton"));
                closeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, closeButton));
                if (SystemParameters.ClientAreaAnimation)
                    Assert.True(detailsContent.HasAnimatedProperties);
                var waitUntil = DateTime.UtcNow.AddSeconds(3);
                while (detailsDialog.Visibility == Visibility.Visible && DateTime.UtcNow < waitUntil)
                {
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    Thread.Sleep(15);
                }
                Assert.Equal(Visibility.Collapsed, detailsDialog.Visibility);
                Assert.Null(WeekDetailsSource.GetHiddenItem(tray));
            });
        }
        finally
        {
            drawer.Detach();
            host.RootVisual = null;
        }
    }

    private static void AssertProposalResolutionRemovesRowImmediatelyWithoutDoubleSnapshotRead()
    {
        var now = DateTimeOffset.UtcNow;
        var day = AcademicScheduleClock.BeijingNow(now).Today.AddDays(2);
        var source = new AcademicSource("proposal-msg", "synthetic-0", GroupName, now);
        var evidence = new AcademicScheduleEvidence(source, "11月25日16:00大礼堂报告会，报名截止11月24日16:00。");
        var deadline = new AcademicScheduleProposal(false, "学术报告会报名", day, new(16, 0), null, null, evidence, "核对截止时刻")
        {
            DateRole = AcademicDateRole.Deadline
        };
        var session = new AcademicScheduleProposal(true, "学术报告会", day.AddDays(1), new(16, 0), null, "大礼堂", evidence, "核对活动时刻");
        var item = new AcademicItem("proposal-parent",
            new("学术报告会报名", AcademicItemKind.Task, evidence.Quote, DateRole: AcademicDateRole.Deadline)
            {
                Registration = new("学术报告会"),
                ScheduleProposals = ImmutableArray.Create(deadline, session)
            }, AcademicItemStatus.Review, [source]);
        var workflow = new AcademicWorkflowSnapshot(true, now, [], [item], 0, 0, true, true, null, 1);
        var provider = new SyntheticSource(workflow, []);
        var drawer = new AcademicDrawer(provider);
        using var host = new HwndSource(new HwndSourceParameters("Proposal click check", 980, 700)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        var snapshotStarted = new TaskCompletionSource();
        var releaseSnapshot = new TaskCompletionSource();
        try
        {
            AsInApplication(() =>
            {
                host.RootVisual = drawer;
                Layout(drawer, 980, 700);
                Drain(drawer.SnapshotRefreshTask);

                var rows = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
                Assert.IsType<AcademicDrawer.ProposalGroupRow>(Assert.Single(rows.Items));
                var acceptButton = Descendants(rows).OfType<Button>().First(button => Equals(button.Content, "采用"));

                var readsBefore = provider.SnapshotReads;
                provider.DuringSnapshotRead = () =>
                {
                    snapshotStarted.TrySetResult();
                    releaseSnapshot.Task.Wait(TimeSpan.FromSeconds(10));
                };

                acceptButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, acceptButton));
                Drain(snapshotStarted.Task);

                // Even before the post-write snapshot read returns, the resolved proposal row is already gone
                // and the group unwraps cleanly to the single remaining proposal.
                var remaining = Assert.IsType<AcademicDrawer.ProposalRow>(Assert.Single(rows.Items));
                Assert.Equal(session.Id, remaining.Proposal.Id);

                provider.DuringSnapshotRead = null;
                releaseSnapshot.TrySetResult();
                Drain(drawer.SnapshotRefreshTask);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Drain(drawer.SnapshotRefreshTask);

                // Changed?.Invoke() during the write must not trigger a redundant second snapshot read.
                Assert.Equal(readsBefore + 1, provider.SnapshotReads);
            });
        }
        finally
        {
            provider.DuringSnapshotRead = null;
            releaseSnapshot.TrySetResult();
            drawer.Detach();
            host.RootVisual = null;
        }
    }
}
