using System.Windows;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    internal sealed record ScheduleNoticeRow(string ItemId, string Key, string Title,
        LinkedScheduleRow Citation, string Schedule, bool ReminderPending, bool IsCancellation,
        bool Removed = false, string? PreviousSchedule = null, LinkedScheduleRow? PreviousCitation = null,
        bool IsUserSchedule = false, bool CanAdopt = false, bool PreviousTimeSourceUnrecorded = false,
        bool IsPostponement = false, bool ReplacementAdopted = false, bool HasPostponedTime = false,
        bool RequiresCalendarConfirmation = false)
    {
        public bool CanRemove => IsCancellation && !Removed && !ReplacementAdopted;
        public string Heading => IsPostponement ? "延期未定" : IsCancellation ? "安排取消" : "时间更新";
        public string DetailHeading => IsPostponement ? "延期通知" : IsCancellation ? "取消通知" : "本次更新";
        public string PreviousHeading => PreviousTimeSourceUnrecorded ? "原周历时间（来源未记录）" :
            HasPostponedTime ? "延期前的安排" : RequiresCalendarConfirmation ? "周历原时间" :
            IsUserSchedule ? "你设置的时间" : "旧时间";
        public string CurrentHeading => IsUserSchedule ? "群里最新通知" : "新时间";
        public bool HasPreviousCitation => PreviousCitation is not null;
    }

    internal sealed partial class AcademicDrawerRow
    {
        private IReadOnlyList<ScheduleNoticeRow>? _scheduleNotices;
        public IReadOnlyList<ScheduleNoticeRow> ScheduleNotices => _scheduleNotices ??= ScheduleNoticesFor(Item).ToArray();
        public bool HasScheduleNotices => HasNotices(Item);
    }

    internal static IEnumerable<ScheduleNoticeRow> PendingScheduleNotices(IEnumerable<AcademicItem> items) =>
        items.Where(item => !item.RemovedFromUnrelated && item.Status is not (AcademicItemStatus.Cancelled or AcademicItemStatus.Preview))
            .Where(item => item.Participation != AcademicParticipationDecision.Declined ||
                           item.GetDisposition() != AcademicItemDisposition.Unrelated)
            .SelectMany(ScheduleNoticesFor).Where(row => row.ReminderPending && !row.Removed);

    private static bool HasNotices(AcademicItem item) => item.ReadScheduleUpdate is not null ||
        item.CalendarCancellations is { IsDefaultOrEmpty: false } || item.UserScheduleUpdates is { IsDefaultOrEmpty: false };

    private static IEnumerable<ScheduleNoticeRow> ScheduleNoticesFor(AcademicItem item)
    {
        if (!HasNotices(item)) yield break;
        var title = AcademicItemTitle.Display(item);
        if (item.ReadScheduleUpdate is { } update)
            yield return new(item.Id, update.Key, title, Citation("更新时间依据", update.CurrentEvidence),
                Schedule(update.Current), update.ReminderPending, IsCancellation: false,
                PreviousSchedule: Schedule(update.Previous), PreviousCitation: Citation("旧时间依据", update.PreviousEvidence));

        foreach (var cancellation in item.CalendarCancellations ?? [])
            yield return new(item.Id, cancellation.Key, title,
                Citation(cancellation.IsPostponement ? "延期原文" : "取消原文", cancellation.Citation),
                cancellation.ScheduleLabel, cancellation.ReminderPending, IsCancellation: true, Removed: cancellation.Removed,
                IsPostponement: cancellation.IsPostponement, ReplacementAdopted: cancellation.ReplacementAdopted);

        foreach (var manual in item.UserScheduleUpdates ?? [])
            yield return new(item.Id, manual.Key, manual.SessionId is null ? title : manual.Current.Title,
                Citation("群里最新通知", manual.CurrentEvidence), Schedule(manual.Current), manual.ReminderPending,
                IsCancellation: false, PreviousSchedule: Schedule(manual.Previous), IsUserSchedule: true, CanAdopt: manual.CanAdopt,
                PreviousCitation: manual.Previous.ScheduleEvidence is { } prior ? Citation("旧时间依据", prior) : null,
                PreviousTimeSourceUnrecorded: manual.PreviousTimeSourceUnrecorded, HasPostponedTime: manual.PostponementKey is not null,
                RequiresCalendarConfirmation: manual.IsCalendarConfirmation);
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
        RunAsync(() => row switch
        {
            { IsCancellation: true } => _source.AcknowledgeCalendarCancellationAsync(row.ItemId, row.Key),
            { IsUserSchedule: true } => _source.AcknowledgeUserScheduleUpdateAsync(row.ItemId, row.Key),
            _ => _source.AcknowledgeScheduleUpdateAsync(row.ItemId, row.Key)
        }, "提醒未能标为已读，请重试。");

    private async void AdoptUserSchedule_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: ScheduleNoticeRow { CanAdopt: true } row })
            await RunAsync(() => _source.AdoptUserScheduleUpdateAsync(row.ItemId, row.Key), "未能采用新时间，请核对当前安排。");
    }

    private async void RemoveCancelledSchedule_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: ScheduleNoticeRow { CanRemove: true } row })
            await RunAsync(() => _source.RemoveCancelledCalendarItemAsync(row.ItemId, row.Key), "未能从周历移除，请重试。");
    }
}
