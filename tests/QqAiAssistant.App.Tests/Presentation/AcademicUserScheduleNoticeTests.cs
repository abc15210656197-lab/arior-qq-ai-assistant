using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicUserScheduleNoticeTests
{
    internal static AcademicItem Pending(string id = "manual-schedule")
    {
        var date = new DateOnly(2027, 3, 23);
        var original = new AcademicSource(id + "-original", "10117", "课程群", DateTimeOffset.UnixEpoch);
        var citation = new AcademicScheduleEvidence(original with { MessageId = id + "-replacement", SentAtUtc = original.SentAtUtc.AddDays(1) },
            "讲座改到次日上午十一点，十二点结束。");
        var prior = new AcademicCandidate("讲座", AcademicItemKind.Event, "原始群通知", Date: date, Time: new(9, 0),
            EndTime: new(10, 0), DateRole: AcademicDateRole.Start);
        var current = prior with { Date = date.AddDays(1), Time = new(11, 0), EndTime = new(12, 0),
            ScheduleEvidence = citation, Evidence = citation.Quote };
        return new(id, prior, AcademicItemStatus.Active, [original, citation.Source])
        {
            Disposition = AcademicItemDisposition.Held,
            CalendarPlacement = new(date, prior.Time) { PreserveSourceTiming = false },
            UserSetPlacementTime = true,
            UserScheduleUpdates = [new(Guid.NewGuid().ToString("N"), null, prior, current, citation)]
        };
    }

    [Fact]
    public void AcknowledgedSuggestionKeepsBothTimeLabelsAndItsActionOnTheSameCard()
    {
        var item = Pending();
        var update = Assert.Single(item.UserScheduleUpdates!.Value);
        var notice = Assert.Single(AcademicDrawer.PendingScheduleNotices([item]));
        Assert.Equal(item.Id, notice.ItemId);
        Assert.Equal("你设置的时间", notice.PreviousHeading);
        Assert.Equal("群里最新通知", notice.CurrentHeading);
        Assert.Null(notice.PreviousCitation);
        Assert.Equal(update.CurrentEvidence.Source, notice.Citation.Source);
        Assert.Contains("09:00", notice.PreviousSchedule);
        Assert.Contains("11:00", notice.Schedule);
        var read = item with { UserScheduleUpdates = [update with { ReminderPending = false }] };
        Assert.Empty(AcademicDrawer.PendingScheduleNotices([read]));
        var retained = Assert.Single(new AcademicDrawer.AcademicDrawerRow(read, null).ScheduleNotices);
        Assert.True(retained.CanAdopt);
        Assert.Equal(notice.Key, retained.Key);
    }

    [Fact]
    public void OlderCalendarPlacementWithNoRecordedOriginKeepsANeutralTimeLabel()
    {
        var item = Pending();
        var update = Assert.Single(item.UserScheduleUpdates!.Value);
        var legacy = item with { UserSetPlacementTime = null,
            UserScheduleUpdates = [update with { PreviousTimeSourceUnrecorded = true }] };
        var notice = Assert.Single(AcademicDrawer.PendingScheduleNotices([legacy]));
        Assert.Equal("原周历时间（来源未记录）", notice.PreviousHeading);
        Assert.Equal("群里最新通知", notice.CurrentHeading);
        Assert.Null(notice.PreviousCitation);
        Assert.Equal(update.CurrentEvidence.Source, notice.Citation.Source);
    }
}

public sealed partial class GroupMemoryManagementRenderTests
{
    private static void AssertUserScheduleNoticeActions()
    {
        var folder = Path.Combine(FixedRuntimeLayout.ProductionRoot, "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        var item = AcademicUserScheduleNoticeTests.Pending();
        var readOnly = AcademicUserScheduleNoticeTests.Pending("acknowledge-only");
        var inboxAdoption = AcademicUserScheduleNoticeTests.Pending("adopt-in-agenda");
        var update = Assert.Single(item.UserScheduleUpdates!.Value);
        try
        {
            using var source = AcademicReplayDrawerSource.Open(folder, [item, readOnly, inboxAdoption], []);
            AsInApplication(() =>
            {
                var drawer = new AcademicDrawer(source);
                using var host = new HwndSource(new HwndSourceParameters("Manual schedule fixture", 1040, 760)
                    { PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000) });
                try
                {
                    host.RootVisual = drawer;
                    var list = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
                    Assert.IsType<ToggleButton>(drawer.FindName("AllAgendaTab")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Layout(drawer);
                    Click(readOnly.Id, "已读");
                    Wait(() => list.Items.OfType<AcademicDrawer.ScheduleNoticeRow>().All(row => row.ItemId != readOnly.Id));
                    Assert.Equal((readOnly.Value.Date, readOnly.Value.Time), WeekTime(readOnly.Id));
                    Click(inboxAdoption.Id, "采用新时间");
                    Wait(() => list.Items.OfType<AcademicDrawer.ScheduleNoticeRow>().All(row => row.ItemId != inboxAdoption.Id));
                    Assert.Equal((update.Current.Date, update.Current.Time), WeekTime(inboxAdoption.Id));
                    Click(item.Id, "查看原卡");
                    Wait(() => list.Items.OfType<AcademicDrawer.AcademicDrawerRow>().Any(row => row.Item.Id == item.Id && row.IsDetailsExpanded));
                    Assert.Equal((update.Previous.Date, update.Previous.Time), WeekTime(item.Id));
                    Assert.Empty(AcademicDrawer.PendingScheduleNotices(source.GetSnapshot().Workflow!.Items));
                    Click(item.Id, "采用新时间");
                    Wait(() => WeekTime(item.Id) == (update.Current.Date, update.Current.Time));
                    var items = source.GetSnapshot().Workflow!.Items;
                    Assert.Equal(3, items.Count);
                    var saved = Assert.Single(items, candidate => candidate.Id == item.Id);
                    Assert.Equal(item.Id, saved.Id);
                    Assert.Equal(AcademicItemDisposition.Held, saved.GetDisposition());
                    Assert.Null(saved.Participation);
                    Assert.Empty(AcademicDrawer.PendingScheduleNotices([saved]));
                    Drain(drawer.SnapshotRefreshTask);

                    void Click(string itemId, string label)
                    {
                        var button = Assert.Single(Descendants(list).OfType<Button>(), button =>
                            Equals(button.Content, label) && button.IsVisible &&
                            button.DataContext is AcademicDrawer.ScheduleNoticeRow row && row.ItemId == itemId);
                        Assert.True(button.IsEnabled);
                        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
                    }
                    (DateOnly?, TimeOnly?) WeekTime(string itemId)
                    {
                        var entry = Assert.Single(AcademicDrawer.PlacedCalendarItems(source.GetSnapshot()), row => row.Id == itemId);
                        return (entry.Value.Date, entry.Value.Time);
                    }
                    void Wait(Func<bool> done)
                    {
                        var stop = DateTime.UtcNow.AddSeconds(10);
                        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
                        var frame = new DispatcherFrame();
                        timer.Tick += (_, _) => { if (done() || DateTime.UtcNow >= stop) frame.Continue = false; };
                        timer.Start();
                        try { Dispatcher.PushFrame(frame); }
                        finally { timer.Stop(); }
                        Assert.True(done());
                        Layout(drawer);
                    }
                }
                finally { drawer.Detach(); host.RootVisual = null; }
            });
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }
}
