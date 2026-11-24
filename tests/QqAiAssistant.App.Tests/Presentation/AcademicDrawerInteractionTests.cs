using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    private static void AssertHorizontalScrollBarIsSlimInHeldTray()
    {
        var now = DateTimeOffset.UtcNow;
        var items = Enumerable.Range(0, 8).Select(index => new AcademicItem("held-" + index,
            new($"基础学术英语听说：预习与课堂讨论作业安排第 {index + 1} 项", AcademicItemKind.Task, "请在课前完成预习。"),
            AcademicItemStatus.Active, [new("src-" + index, "synthetic-0", GroupName, now.AddMinutes(-index))])
        {
            Disposition = AcademicItemDisposition.Held
        }).ToArray();
        var workflow = new AcademicWorkflowSnapshot(true, now, [], items, 0, 0, true, true, null, 1);
        var provider = new SyntheticSource(workflow, []);
        var drawer = new AcademicDrawer(provider);
        using var host = new HwndSource(new HwndSourceParameters("Held scrollbar check", 900, 680)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        try
        {
            AsInApplication(() =>
            {
                host.RootVisual = drawer;
                var weekly = Assert.IsType<ToggleButton>(drawer.FindName("WeeklyViewButton"));
                weekly.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, weekly));
                Layout(drawer, 900, 680);

                var scroll = Assert.IsType<ScrollViewer>(drawer.FindName("HeldWeekScroll"));
                Assert.Equal(ScrollBarVisibility.Auto, scroll.HorizontalScrollBarVisibility);
                var bar = Assert.IsType<ScrollBar>(scroll.Template.FindName("PART_HorizontalScrollBar", scroll));
                Assert.Equal(Orientation.Horizontal, bar.Orientation);
                Assert.Equal(Visibility.Visible, bar.Visibility);
                Assert.InRange(bar.ActualHeight, 5.0, 7.5);
                var thumb = Assert.IsType<Thumb>(bar.Template.FindName("PART_Thumb", bar));
                Assert.InRange(thumb.ActualHeight, 4.0, 5.5);
            });
        }
        finally
        {
            drawer.Detach();
            host.RootVisual = null;
        }

        // With a single short item that fits, Auto hides the horizontal scrollbar completely.
        var singleWorkflow = new AcademicWorkflowSnapshot(true, now, [], [items[0] with
        {
            Value = items[0].Value with { Title = "短事项" }
        }], 0, 0, true, true, null, 1);
        var singleDrawer = new AcademicDrawer(new SyntheticSource(singleWorkflow, []));
        using var singleHost = new HwndSource(new HwndSourceParameters("Held scrollbar auto-hide", 900, 680)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        try
        {
            AsInApplication(() =>
            {
                singleHost.RootVisual = singleDrawer;
                var weekly = Assert.IsType<ToggleButton>(singleDrawer.FindName("WeeklyViewButton"));
                weekly.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, weekly));
                Layout(singleDrawer, 900, 680);
                var scroll = Assert.IsType<ScrollViewer>(singleDrawer.FindName("HeldWeekScroll"));
                var bar = Assert.IsType<ScrollBar>(scroll.Template.FindName("PART_HorizontalScrollBar", scroll));
                Assert.Equal(Visibility.Collapsed, bar.Visibility);
            });
        }
        finally
        {
            singleDrawer.Detach();
            singleHost.RootVisual = null;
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
        using var host = new HwndSource(new HwndSourceParameters("Held tray zoom check", 960, 700)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        try
        {
            AsInApplication(() =>
            {
                host.RootVisual = drawer;
                var weekly = Assert.IsType<ToggleButton>(drawer.FindName("WeeklyViewButton"));
                weekly.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, weekly));
                Layout(drawer, 960, 700);
                Drain(drawer.SnapshotRefreshTask);

                var tray = Assert.IsType<ItemsControl>(drawer.FindName("HeldWeekTray"));
                var pill = Assert.Single(Descendants(tray).OfType<Button>());
                var detailsDialog = Assert.IsType<Grid>(drawer.FindName("WeekDetailsDialog"));
                var detailsForm = Assert.IsType<StackPanel>(drawer.FindName("WeekDetailsForm"));

                pill.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, pill));
                Layout(drawer, 960, 700);

                var origin = drawer.VisibleWeekDetailsOriginForTest(pill);
                Assert.NotNull(origin);
                Assert.True(origin!.Value.Width > 10 && origin.Value.Height > 10);
                Assert.Equal(Visibility.Visible, detailsDialog.Visibility);
                var shown = Assert.IsType<AcademicDrawer.AcademicDrawerRow>(detailsForm.DataContext);
                Assert.Equal(heldItem.Id, shown.Item.Id);
                Assert.Equal(heldItem.Id, WeekDetailsSource.GetHiddenItem(tray));
                var placeButton = Assert.Single(Descendants(detailsForm).OfType<Button>(),
                    button => Equals(button.Content, "排入周历"));
                Assert.Equal(Visibility.Visible, placeButton.Visibility);

                // A background refresh while viewing a held tray item must keep its detail card open.
                provider.NotifyChanged();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Drain(drawer.SnapshotRefreshTask);
                Layout(drawer, 960, 700);
                Assert.Equal(Visibility.Visible, detailsDialog.Visibility);

                var closeButton = Assert.IsType<Button>(drawer.FindName("WeekDetailsCloseButton"));
                closeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, closeButton));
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
