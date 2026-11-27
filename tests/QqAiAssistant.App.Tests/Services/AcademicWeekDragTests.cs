using System.IO;
using System.Security.Cryptography;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicWeekDragTests : IDisposable
{
    private readonly string _tempDir;
    private readonly EncryptedMessageArchive _archive;
    private readonly AcademicWorkflowStore _store;

    public AcademicWeekDragTests()
    {
        _tempDir = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-week-drag-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        var key = RandomNumberGenerator.GetBytes(32);
        _archive = EncryptedMessageArchive.OpenForTests(Path.Combine(_tempDir, "archive.db"), key);
        _archive.BindAccount("20260001");
        _store = new AcademicWorkflowStore(_archive, "20260001");
    }

    public void Dispose()
    {
        _archive.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch { /* Best-effort cleanup */ }
    }

    [Fact]
    public void RescheduleWeekItem_preserves_range_duration_and_supports_undo_redo()
    {
        _store.SaveManual(null, new AcademicCandidate(
            "组会讨论", AcademicItemKind.Event, "", null,
            new DateOnly(2026, 12, 1), new TimeOnly(14, 0), "仙林校区",
            EndTime: new TimeOnly(15, 30), DateRole: AcademicDateRole.Start));
        var item = Assert.Single(_store.Snapshot().Items);

        _store.RecordUserChange("调整周历时间", () =>
            _store.RescheduleWeekItem(item.Id, new DateOnly(2026, 12, 3), new TimeOnly(9, 15)));

        var moved = Assert.Single(_store.Snapshot().Items);
        Assert.Equal(new DateOnly(2026, 12, 3), moved.Value.Date);
        Assert.Equal(new TimeOnly(9, 15), moved.Value.Time);
        Assert.Equal(new TimeOnly(10, 45), moved.Value.EndTime);
        Assert.Equal(AcademicItemDisposition.Held, moved.Disposition);
        Assert.Equal("调整周历时间", _store.GetUndoState().UndoLabel);

        Assert.Equal("调整周历时间", _store.Undo());
        var undone = Assert.Single(_store.Snapshot().Items);
        Assert.Equal(new DateOnly(2026, 12, 1), undone.Value.Date);
        Assert.Equal(new TimeOnly(14, 0), undone.Value.Time);
        Assert.Equal(new TimeOnly(15, 30), undone.Value.EndTime);

        Assert.Equal("调整周历时间", _store.Redo());
        var redone = Assert.Single(_store.Snapshot().Items);
        Assert.Equal(new DateOnly(2026, 12, 3), redone.Value.Date);
        Assert.Equal(new TimeOnly(9, 15), redone.Value.Time);
        Assert.Equal(new TimeOnly(10, 45), redone.Value.EndTime);
    }

    [Fact]
    public void RescheduleWeekItem_clamps_late_night_range_within_day_without_wrapping()
    {
        var (start, end) = AcademicWorkflowStore.ComputeRescheduledRange(new TimeOnly(23, 30), 90);
        Assert.Equal(new TimeOnly(22, 25), start);
        Assert.Equal(new TimeOnly(23, 55), end);

        _store.SaveManual(null, new AcademicCandidate(
            "夜间答疑", AcademicItemKind.Event, "", null,
            new DateOnly(2026, 12, 1), new TimeOnly(10, 0), null,
            EndTime: new TimeOnly(11, 30), DateRole: AcademicDateRole.Start));
        var item = Assert.Single(_store.Snapshot().Items);

        _store.RecordUserChange("调整周历时间", () =>
            _store.RescheduleWeekItem(item.Id, new DateOnly(2026, 12, 1), new TimeOnly(23, 30)));

        var moved = Assert.Single(_store.Snapshot().Items);
        Assert.Equal(new TimeOnly(22, 25), moved.Value.Time);
        Assert.Equal(new TimeOnly(23, 55), moved.Value.EndTime);
    }

    [Fact]
    public void RescheduleWeekItem_preserves_deadline_role_on_cutoff_task_and_supports_undo()
    {
        _store.SaveManual(null, new AcademicCandidate(
            "提交数分作业", AcademicItemKind.Task, "", "数学分析",
            new DateOnly(2026, 12, 2), new TimeOnly(18, 0), null,
            DateRole: AcademicDateRole.Deadline));
        var item = Assert.Single(_store.Snapshot().Items);

        _store.RecordUserChange("调整周历时间", () =>
            _store.RescheduleWeekItem(item.Id, new DateOnly(2026, 12, 4), new TimeOnly(23, 59)));

        var moved = Assert.Single(_store.Snapshot().Items);
        Assert.Equal(new DateOnly(2026, 12, 4), moved.Value.Date);
        Assert.Equal(new TimeOnly(23, 59), moved.Value.Time);
        Assert.Null(moved.Value.EndTime);
        Assert.Equal(AcademicDateRole.Deadline, moved.Value.DateRole);

        Assert.Equal("调整周历时间", _store.Undo());
        var reverted = Assert.Single(_store.Snapshot().Items);
        Assert.Equal(new DateOnly(2026, 12, 2), reverted.Value.Date);
        Assert.Equal(new TimeOnly(18, 0), reverted.Value.Time);
        Assert.Equal(AcademicDateRole.Deadline, reverted.Value.DateRole);
    }

    [Fact]
    public void RescheduleWeekItem_converts_between_all_day_and_timed_and_ignores_no_op()
    {
        _store.SaveManual(null, new AcademicCandidate(
            "提交材料", AcademicItemKind.Task, "", null,
            new DateOnly(2026, 12, 2), new TimeOnly(14, 0), null,
            DateRole: AcademicDateRole.Deadline));
        var item = Assert.Single(_store.Snapshot().Items);

        // Timed -> All-day
        _store.RecordUserChange("调整周历时间", () =>
            _store.RescheduleWeekItem(item.Id, new DateOnly(2026, 12, 5), null));
        var allDay = Assert.Single(_store.Snapshot().Items);
        Assert.Equal(new DateOnly(2026, 12, 5), allDay.Value.Date);
        Assert.Null(allDay.Value.Time);
        Assert.Equal("全天", allDay.Value.ScheduleWording);
        Assert.True(AcademicWeekLayout.IsAllDay(allDay.Value));

        // Dropping again onto same All-day cell must not push a duplicate undo record
        _store.RecordUserChange("调整周历时间", () =>
            _store.RescheduleWeekItem(item.Id, new DateOnly(2026, 12, 5), null));
        Assert.Equal("调整周历时间", _store.Undo());
        Assert.False(_store.GetUndoState().CanUndo);
        Assert.Equal("调整周历时间", _store.Redo());

        // All-day -> Timed
        _store.RecordUserChange("调整周历时间", () =>
            _store.RescheduleWeekItem(item.Id, new DateOnly(2026, 12, 6), new TimeOnly(9, 30)));
        var timed = Assert.Single(_store.Snapshot().Items);
        Assert.Equal(new DateOnly(2026, 12, 6), timed.Value.Date);
        Assert.Equal(new TimeOnly(9, 30), timed.Value.Time);
        Assert.Null(timed.Value.ScheduleWording);
        Assert.False(AcademicWeekLayout.IsAllDay(timed.Value));
    }

    [Fact]
    public void DeleteWeekItem_removes_manual_item_and_supports_undo_redo()
    {
        _store.SaveManual(null, new AcademicCandidate(
            "自建复习计划", AcademicItemKind.Task, "", null,
            new DateOnly(2026, 12, 3), new TimeOnly(19, 0)));
        var item = Assert.Single(_store.Snapshot().Items);

        _store.RecordUserChange("删除周历事项", () => _store.DeleteWeekItem(item.Id));
        Assert.Empty(_store.Snapshot().Items);

        Assert.Equal("删除周历事项", _store.Undo());
        var restored = Assert.Single(_store.Snapshot().Items);
        Assert.Equal(item.Id, restored.Id);
        Assert.Equal("自建复习计划", restored.Value.Title);

        Assert.Equal("删除周历事项", _store.Redo());
        Assert.Empty(_store.Snapshot().Items);
    }

    [Fact]
    public void DeleteWeekItem_suppresses_qq_sourced_item_without_reappearing_and_supports_undo_redo()
    {
        var now = new DateTimeOffset(2026, 11, 27, 8, 0, 0, TimeSpan.Zero);
        _store.Enable(["g1"], now);
        var source = new AcademicSource("m-1", "g1", "2026级通知群", now);
        var incoming = new AcademicCandidate(
            "院级讲座", AcademicItemKind.Event, "周五下午两点讲座", null,
            new DateOnly(2026, 12, 4), new TimeOnly(14, 0), "仙一101",
            DateRole: AcademicDateRole.Start);
        _store.Enqueue(source);
        _store.Apply(Assert.Single(_store.GetDueJobs(now, 1)), [incoming], now);
        var item = Assert.Single(_store.Snapshot().Items);
        _store.SetItemDisposition(item.Id, AcademicItemDisposition.Held);

        _store.RecordUserChange("删除周历事项", () => _store.DeleteWeekItem(item.Id));

        // Hidden from visible Snapshot items
        Assert.Empty(_store.Snapshot().Items);

        // Reposting the same notification from QQ must stay suppressed
        _store.Enqueue(new AcademicSource("m-2", "g1", "2026级通知群", now.AddMinutes(5)));
        _store.Apply(Assert.Single(_store.GetDueJobs(now.AddMinutes(5), 1)), [incoming], now.AddMinutes(5));
        Assert.Empty(_store.Snapshot().Items);

        // Undo restores the QQ item verbatim
        Assert.Equal("删除周历事项", _store.Undo());
        var restored = Assert.Single(_store.Snapshot().Items);
        Assert.Equal(item.Id, restored.Id);
        Assert.Equal(AcademicItemStatus.Active, restored.Status);
        Assert.Equal(AcademicItemDisposition.Held, restored.Disposition);

        // Redo hides it again
        Assert.Equal("删除周历事项", _store.Redo());
        Assert.Empty(_store.Snapshot().Items);
    }

    [Fact]
    public void SnapWeekCutoffTime_clamps_near_midnight_to_23_59_and_minimum_to_00_05()
    {
        var start = new TimeOnly(8, 0);
        Assert.Equal(new TimeOnly(0, 5), AcademicDrawer.SnapWeekCutoffTime(start, -600));
        Assert.Equal(new TimeOnly(10, 15), AcademicDrawer.SnapWeekCutoffTime(start, 52 * 2.25));
        // 23:55 -> 15h55m from 08:00, ~16h is 24:00 which snaps to 23:59
        Assert.Equal(new TimeOnly(23, 59), AcademicDrawer.SnapWeekCutoffTime(start, 52 * 16));
    }

    [Fact]
    public void Timetable_items_cannot_be_dragged_or_deleted_in_week_calendar()
    {
        var course = new AcademicItem(
            "tt-1",
            new AcademicCandidate("线性代数", AcademicItemKind.Event, "", "线性代数",
                new DateOnly(2026, 12, 1), new TimeOnly(8, 0), "逸B-101",
                EndTime: new TimeOnly(9, 50), DateRole: AcademicDateRole.Start),
            AcademicItemStatus.Active, [],
            Timetable: new AcademicCourseOrigin("term-1", "2026秋", "https://ehall.example", DateTimeOffset.UtcNow,
                new AcademicCourseOccurrence("线性代数", new DateOnly(2026, 12, 1), new TimeOnly(8, 0), new TimeOnly(9, 50), "逸B-101")));

        var row = new AcademicDrawer.AcademicDrawerRow(course, null);
        Assert.False(row.CanDragInWeek);
    }

    [Fact]
    public void AcademicDrawer_xaml_wires_week_card_drag_handlers_and_bottom_trash_overlay()
    {
        var path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..",
            "src", "QqAiAssistant.App", "Presentation", "AcademicDrawer.xaml"));
        if (!File.Exists(path)) return;

        var doc = XDocument.Load(path);
        var elements = doc.Descendants().ToList();

        var timedCard = elements.Single(e => (string?)e.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")) == "WeekTimedCard");
        Assert.Equal("WeekCard_OnPreviewMouseLeftButtonDown", (string?)timedCard.Attribute("PreviewMouseLeftButtonDown"));
        Assert.Equal("WeekCard_OnPreviewMouseMove", (string?)timedCard.Attribute("PreviewMouseMove"));

        var untimedCard = elements.Single(e => (string?)e.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")) == "WeekUntimedCard");
        Assert.Equal("WeekCard_OnPreviewMouseLeftButtonDown", (string?)untimedCard.Attribute("PreviewMouseLeftButtonDown"));
        Assert.Equal("WeekCard_OnPreviewMouseMove", (string?)untimedCard.Attribute("PreviewMouseMove"));

        var trashOverlay = elements.Single(e => (string?)e.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")) == "WeekTrashOverlay");
        Assert.Equal("Collapsed", (string?)trashOverlay.Attribute("Visibility"));

        var dropZone = elements.Single(e => (string?)e.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")) == "WeekTrashDropZone");
        Assert.Equal("True", (string?)dropZone.Attribute("AllowDrop"));
        Assert.Equal("WeekTrash_OnDrop", (string?)dropZone.Attribute("Drop"));
    }
}
