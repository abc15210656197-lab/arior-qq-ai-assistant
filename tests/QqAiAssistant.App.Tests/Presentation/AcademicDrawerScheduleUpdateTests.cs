using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicDrawerScheduleUpdateTests
{
    internal static readonly DateOnly Day = new(2027, 4, 15);

    internal static AcademicItem ChangedEvent()
    {
        var original = new AcademicScheduleEvidence(new("original", "10031", "课程通知", DateTimeOffset.UnixEpoch),
            "交流会安排在上午九点。");
        var replacement = new AcademicScheduleEvidence(original.Source with { MessageId = "revised", SentAtUtc = DateTimeOffset.UnixEpoch.AddDays(1) },
            "交流会改到次日下午两点。");
        var previous = new AcademicCandidate("交流会", AcademicItemKind.Event, original.Quote, Date: Day,
            Time: new(9, 0), EndTime: new(10, 0));
        var current = previous with { Date = Day.AddDays(1), Time = new(14, 0), EndTime = new(15, 0), Evidence = replacement.Quote };
        return new("read-event", current, AcademicItemStatus.Dismissed, [original.Source, replacement.Source])
        {
            ReadScheduleUpdate = new("time-update", previous, current, original, replacement, true)
        };
    }

    internal static AcademicItem CancelledEvent()
    {
        var source = new AcademicSource("status", "10031", "课程通知", DateTimeOffset.UnixEpoch.AddDays(2));
        var value = new AcademicCandidate("研讨会", AcademicItemKind.Event, "研讨会下午三点开始。", Date: Day, Time: new(15, 0));
        var item = new AcademicItem("held-event", value, AcademicItemStatus.Active, [source])
            { Disposition = AcademicItemDisposition.Held };
        return item with { CalendarCancellations = [new(item.WholeCalendarCancellationKey(), null, "研讨会 · 15:00",
            new(source, "研讨会取消。"), [source.GroupId], [], IncludesPrimary: true)] };
    }

    [Fact]
    public void PendingTimelineShowsReferencesAndOriginalCardRetainsBothTimesAfterAcknowledgment()
    {
        var item = ChangedEvent();
        var cancelled = CancelledEvent();
        var notices = AcademicDrawer.PendingScheduleNotices([item, cancelled]).ToArray();
        var rows = AcademicDrawer.MergePendingTimelineRows([], [], scheduleNotices: notices).ToArray();
        Assert.Collection(rows,
            row => Assert.Equal(cancelled.Id, Assert.IsType<AcademicDrawer.ScheduleNoticeRow>(row).ItemId),
            row => Assert.Equal(item.Id, Assert.IsType<AcademicDrawer.ScheduleNoticeRow>(row).ItemId));
        var read = item with { ReadScheduleUpdate = item.ReadScheduleUpdate! with { ReminderPending = false } };
        Assert.Empty(AcademicDrawer.PendingScheduleNotices([read]));
        var original = new AcademicDrawer.AcademicDrawerRow(read, null);
        var change = Assert.Single(original.ScheduleNotices);
        Assert.Equal(AcademicItemDisposition.Read, original.Folder);
        Assert.Contains("09:00–10:00", change.PreviousSchedule);
        Assert.Contains("14:00–15:00", change.Schedule);
        Assert.Equal("original", change.PreviousCitation!.Source.MessageId);
        Assert.Equal("revised", change.Citation.Source.MessageId);

        var declined = item with { Participation = AcademicParticipationDecision.Declined, Disposition = AcademicItemDisposition.Unrelated };
        Assert.Empty(AcademicDrawer.PendingScheduleNotices([declined]));
        Assert.Equal(item.Id, Assert.Single(new AcademicDrawer.AcademicDrawerRow(declined, null).ScheduleNotices).ItemId);
    }
}

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void ScheduleNoticeOpensItsOriginalAndRemovingRequiresAnExplicitAction() => host.Run(AssertScheduleNoticeNavigation);

    [Fact]
    public void UserScheduleNoticePreservesManualTimeUntilAdopted() => host.Run(AssertUserScheduleNoticeActions);

    private static void AssertScheduleNoticeNavigation()
    {
        var folder = Path.Combine(FixedRuntimeLayout.ProductionRoot, "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        var revised = AcademicDrawerScheduleUpdateTests.ChangedEvent();
        var cancelled = AcademicDrawerScheduleUpdateTests.CancelledEvent();
        try
        {
            using var source = AcademicReplayDrawerSource.Open(folder, [revised, cancelled], []);
            var drawer = new AcademicDrawer(source);
            try
            {
                AsInApplication(() =>
                {
                    var list = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
                    void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
                    Button Action(string itemId, string label) => Assert.Single(Descendants(list).OfType<Button>(),
                        button => Equals(button.Content, label) &&
                            button.DataContext is AcademicDrawer.ScheduleNoticeRow row && row.ItemId == itemId);
                    void Wait(Func<bool> completed)
                    {
                        var limit = DateTime.UtcNow.AddSeconds(5);
                        while (!completed() && DateTime.UtcNow < limit)
                            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                        Assert.True(completed(), "改期或取消操作未完成。");
                        Layout(drawer);
                    }

                    var agenda = Assert.IsType<ToggleButton>(drawer.FindName("AllAgendaTab"));
                    Click(agenda);
                    Layout(drawer);
                    Click(Action(revised.Id, "查看原卡"));
                    Wait(() => list.Items.OfType<AcademicDrawer.AcademicDrawerRow>().Any(row => row.Item.Id == revised.Id));
                    var original = Assert.IsType<AcademicDrawer.AcademicDrawerRow>(Assert.Single(list.Items));
                    Assert.Equal(AcademicItemDisposition.Read, original.Folder);
                    Assert.True(original.IsDetailsExpanded);
                    Assert.Equal(2, Descendants(list).OfType<TextBlock>().Count(block => block.Text is "旧时间" or "新时间"));

                    Click(agenda);
                    Layout(drawer);
                    var remaining = Assert.IsType<AcademicDrawer.ScheduleNoticeRow>(Assert.Single(list.Items));
                    Assert.Equal("研讨会取消。", remaining.Citation.Quote);
                    Click(Action(cancelled.Id, "已读"));
                    Wait(() => list.Items.IsEmpty);
                    Assert.Equal(cancelled.Id, Assert.Single(AcademicDrawer.PlacedCalendarItems(source.GetSnapshot())).Id);
                    drawer.FocusItem(cancelled.Id);
                    Layout(drawer);
                    Click(Action(cancelled.Id, "从周历移除"));
                    Wait(() => source.GetSnapshot().Workflow!.Items.Single(item => item.Id == cancelled.Id)
                        .CalendarCancellations!.Value[0].Removed);
                    Assert.Empty(AcademicDrawer.PlacedCalendarItems(source.GetSnapshot()));
                    Assert.Equal(2, source.GetSnapshot().Workflow!.Items.Count);
                    Drain(drawer.SnapshotRefreshTask);
                });
            }
            finally { drawer.Detach(); }
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }
}
