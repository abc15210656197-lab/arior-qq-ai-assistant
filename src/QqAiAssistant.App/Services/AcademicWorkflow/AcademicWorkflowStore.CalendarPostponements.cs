namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private static AcademicCalendarCancellation? ActivePostponement(AcademicItem item, string? sessionId) =>
        (item.CalendarCancellations ?? []).LastOrDefault(notice => notice.IsPostponement && !notice.ReplacementAdopted &&
            (notice.SessionId == sessionId || notice.SessionId is null && sessionId is not null &&
                notice.AffectedSessionIds.Contains(sessionId)));

    private bool TryQueueCalendarReplacement(List<AcademicItem> items, int index, AcademicItem incoming,
        AcademicSource source, string? sessionId, bool authorized, AcademicCalendarCancellation? postponement = null)
    {
        var saved = items[index];
        var change = incoming.Value;
        var previous = postponement is null ? HeldTime(saved, sessionId) : PostponedTime(saved, postponement, sessionId);
        if (postponement is null && previous is null) return false;
        if (postponement is not null && source.SentAtUtc <= postponement.Citation.Source.SentAtUtc) return true;
        if (postponement is null && previous?.Date is { } heldDate && change is
            { Date: null, Time: not null, DateOptions: null, UnrepresentableRange: null })
            change = change with { Date = heldDate };

        var updates = saved.UserScheduleUpdates ?? [];
        bool SameTarget(AcademicUserScheduleUpdate update) => update.IsCalendarConfirmation &&
            update.SessionId == sessionId && update.PostponementKey == postponement?.Key;
        var prior = updates.LastOrDefault(SameTarget);
        if (postponement is null && !ReplacesExistingTime(previous!, change))
        {
            // A newer confirmed notice can restore the original time before the user adopts a pending choice.
            if (prior is not { CanAdopt: true } || !authorized || change.NeedsReview || change.EvidenceUnverified ||
                !SameNoticeTime(previous!, change) || source.SentAtUtc <= prior.CurrentEvidence.Source.SentAtUtc) return false;
            items[index] = saved with { Sources = MergeSources(saved.Sources, incoming.Sources),
                UserScheduleUpdates = updates.Replace(prior, prior with { ReminderPending = false, CanAdopt = false }) };
            return true;
        }
        if (prior?.CurrentEvidence.Source == source) return true;
        if (prior?.CurrentEvidence.Source.SentAtUtc >= source.SentAtUtc ||
            saved.ContentSources().Any(previous => previous.SentAtUtc > source.SentAtUtc)) return true;

        if (!authorized || previous is null || change.NeedsReview || change.EvidenceUnverified ||
            !change.HasSingleDayCalendarSchedule)
        {
            AddReview(items, incoming with { Value = change.RequireReview(change.ReviewReason ??
                "请核对这条消息是否确定了周历安排的新时间。") }, saved.Id);
            return true;
        }
        var evidence = change.ScheduleEvidence ?? new(source, change.Evidence);
        var current = TimingSnapshot(change, evidence) with { Title = previous.Title };
        if (prior is { CanAdopt: true } && SameNoticeTime(prior.Previous, previous) &&
            SameNoticeTime(prior.Current, current) && prior.Current.ScheduleWording == current.ScheduleWording)
        {
            items[index] = saved with { Sources = MergeSources(saved.Sources, incoming.Sources) };
            return true;
        }
        items[index] = saved with
        {
            Sources = MergeSources(saved.Sources, incoming.Sources),
            UserScheduleUpdates = updates.RemoveAll(SameTarget)
                .Add(new(NewId(), sessionId, previous, current, evidence)
                {
                    SessionGroupId = previous.ScheduleEvidence?.Source.GroupId,
                    IsCalendarConfirmation = true,
                    PostponementKey = postponement?.Key,
                    PostponementGroupId = postponement?.Citation.Source.GroupId
                })
        };
        return true;
    }

    private static AcademicCandidate? PostponedTime(AcademicItem saved, AcademicCalendarCancellation postponement, string? sessionId)
    {
        if ((saved.CalendarCancellations ?? []).Any(notice => !notice.IsPostponement &&
                notice.Citation.Source.SentAtUtc >= postponement.Citation.Source.SentAtUtc &&
                (notice.SessionId == sessionId || notice.SessionId is null))) return null;

        if (sessionId is null && (!postponement.IncludesPrimary || postponement.PrimaryScheduleKey != saved.WholeCalendarCancellationKey() ||
                saved.Value.DateRole == AcademicDateRole.Deadline)) return null;

        var original = RestorePostponedSelection(saved, postponement);
        original = original with { CalendarCancellations = (original.CalendarCancellations ?? [])
            .RemoveAll(notice => notice.Key == postponement.Key) };
        return HeldTime(original, sessionId);
    }

    private static AcademicCandidate? HeldTime(AcademicItem saved, string? sessionId)
    {
        if (saved.GetDisposition() != AcademicItemDisposition.Held) return null;

        if (sessionId is not null)
        {
            if (saved.GetRegistrationSessions().Where(session => saved.RegistrationSessionId(session) == sessionId)
                    .Take(2).ToArray() is not [var slot] || !saved.IsRegistrationSessionSelected(slot)) return null;
            var slotEvidence = saved.UserTimeFor(sessionId) is null ? slot.Evidence : null;
            return new(slot.Title ?? saved.Value.Title, AcademicItemKind.Event, slotEvidence?.Quote ?? string.Empty,
                Date: slot.Date, Time: slot.Time, EndTime: slot.EndTime, ScheduleEvidence: slotEvidence, DateRole: AcademicDateRole.Start)
                { ScheduleWording = slot.ScheduleWording };
        }
        var placed = saved.GetCalendarItem()?.Value;
        if (placed is null) return null;
        var evidence = placed.ScheduleEvidence;
        if (evidence is null && SameNoticeTime(placed, saved.Value) && !saved.Value.EvidenceUnverified &&
            saved.Sources.MinBy(source => source.SentAtUtc) is { } source)
            evidence = new(source, saved.Value.Evidence);
        if (saved.UserTimeFor() is not null) evidence = null;
        return new(placed.DisplayTitle ?? placed.Title, placed.Kind, evidence?.Quote ?? string.Empty,
            Date: placed.Date, Time: placed.Time, EndTime: placed.EndTime, ScheduleEvidence: evidence, DateRole: placed.DateRole)
            { ScheduleWording = placed.ScheduleWording };
    }

    private static AcademicItem RestorePostponedSelection(AcademicItem item, AcademicCalendarCancellation postponement) =>
        postponement.Removed && item.Participation == AcademicParticipationDecision.Participating
            ? item with { ConfirmedRegistrationSessionIds = [.. (item.ConfirmedRegistrationSessionIds ?? [])
                .Union(postponement.AffectedSessionIds, StringComparer.Ordinal)] }
            : item;

    private static AcademicItem AdoptPostponedReplacement(AcademicItem saved, AcademicUserScheduleUpdate update,
        AcademicCalendarCancellation postponement)
    {
        if (PostponedTime(saved, postponement, update.SessionId) is not { } previous || !SameNoticeTime(previous, update.Previous))
            throw new InvalidOperationException("已延期的原安排已经变化，请核对当前安排。");

        var moved = ReplacePublishedTime(RestorePostponedSelection(saved, postponement), update.SessionId,
            update.Current, update.CurrentEvidence);
        return moved with { CalendarCancellations = moved.CalendarCancellations!.Value.Replace(postponement,
            postponement with { ReplacementAdopted = true, ReminderPending = false }) };
    }
}
