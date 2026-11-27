using System.Windows;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    internal sealed record ScheduleNoticeRow(string ItemId, string Key, string Title,
        LinkedScheduleRow Citation, string Schedule, bool ReminderPending, bool IsCancellation,
        bool Removed = false, string? PreviousSchedule = null, LinkedScheduleRow? PreviousCitation = null)
    {
        public bool CanRemove => IsCancellation && !Removed;
        public string Heading => IsCancellation ? "安排取消" : "时间更新";
        public string DetailHeading => IsCancellation ? "取消通知" : "本次更新";
    }

    internal sealed partial class AcademicDrawerRow
    {
        public IReadOnlyList<ScheduleNoticeRow> ScheduleNotices { get; } = ScheduleNoticesFor(item).ToArray();
        public bool HasScheduleNotices => ScheduleNotices.Count != 0;
    }

    internal static IEnumerable<ScheduleNoticeRow> PendingScheduleNotices(IEnumerable<AcademicItem> items) =>
        items.Where(item => !item.RemovedFromUnrelated && item.Status is not (AcademicItemStatus.Cancelled or AcademicItemStatus.Preview))
            .SelectMany(ScheduleNoticesFor).Where(row => row.ReminderPending && !row.Removed);

    private static IEnumerable<ScheduleNoticeRow> ScheduleNoticesFor(AcademicItem item)
    {
        if (item.ReadScheduleUpdate is null && item.CalendarCancellations is not { IsDefaultOrEmpty: false }) yield break;
        var title = AcademicItemTitle.Display(item);
        if (item.ReadScheduleUpdate is { } update)
            yield return new(item.Id, update.Key, title, Citation("更新时间依据", update.CurrentEvidence),
                Schedule(update.Current), update.ReminderPending, IsCancellation: false,
                PreviousSchedule: Schedule(update.Previous), PreviousCitation: Citation("旧时间依据", update.PreviousEvidence));

        foreach (var cancellation in item.CalendarCancellations ?? [])
            yield return new(item.Id, cancellation.Key, title, Citation("取消原文", cancellation.Citation),
                cancellation.ScheduleLabel, cancellation.ReminderPending, IsCancellation: true, Removed: cancellation.Removed);
    }

    private static LinkedScheduleRow Citation(string heading, AcademicScheduleEvidence citation) =>
        new(heading, citation.Quote, citation.LinkedMaterial, citation.Source);

    private static string Schedule(AcademicCandidate value)
    {
        var time = ScheduleTimeLabel(value.Time is not null && value.ScheduleWording is not null
            ? value with { ScheduleWording = null } : value);
        return value.Date is { } date ? $"{FormatDay(date)} · {time}" : time;
    }

    private async void OpenScheduleNotice_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ScheduleNoticeRow row }) return;
        var navigation = _navigationRevision;
        if (await AcknowledgeScheduleNoticeAsync(row) && !_detached && navigation == _navigationRevision)
            FocusItem(row.ItemId);
    }

    private async void AcknowledgeScheduleNotice_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: ScheduleNoticeRow row })
            await AcknowledgeScheduleNoticeAsync(row);
    }

    private Task<bool> AcknowledgeScheduleNoticeAsync(ScheduleNoticeRow row) =>
        RunAsync(() => row.IsCancellation ? _source.AcknowledgeCalendarCancellationAsync(row.ItemId, row.Key) :
            _source.AcknowledgeScheduleUpdateAsync(row.ItemId, row.Key), "提醒未能标为已读，请重试。");

    private async void RemoveCancelledSchedule_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: ScheduleNoticeRow { CanRemove: true } row })
            await RunAsync(() => _source.RemoveCancelledCalendarItemAsync(row.ItemId, row.Key), "未能从周历移除，请重试。");
    }
}
