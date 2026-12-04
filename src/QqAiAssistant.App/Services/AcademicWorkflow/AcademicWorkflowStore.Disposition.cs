namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    internal AcademicItem ReadVisibleDispositionItem(string itemId, IReadOnlySet<string> visibleGroups) =>
        TryReadVisibleDispositionItem(itemId, visibleGroups) ??
        throw new InvalidOperationException("这条事项已变化，请刷新后再操作。");

    internal AcademicItem? TryReadVisibleDispositionItem(string itemId, IReadOnlySet<string> visibleGroups)
    {
        lock (_sync)
        {
            var item = Array.Find(_state.Items, candidate => candidate.Id == itemId);
            if (item is null || item.RemovedFromUnrelated || item.Timetable is not null ||
                ProjectAuthorizedItem(item, visibleGroups) is not { } visible)
                return null;
            return CopyItem(visible);
        }
    }

    internal string? ReadItemUnrelatedReason(AcademicItem? item, IReadOnlySet<string> groups)
    {
        if (item is null) return null;
        lock (_sync)
        {
            return AcademicNoticeRelevance.FindReason(item, _state.GroupIds.ToHashSet(StringComparer.Ordinal),
                _state.CommunityGroupIds.ToHashSet(StringComparer.Ordinal), ReadProfileKeptItemIds(),
                item.Value.LearnedRelevance is null ? null : ReadActiveRelevanceRules(groups));
        }
    }

    internal void SetItemDisposition(string itemId, AcademicItemDisposition disposition, string? unrelatedReason = null)
    {
        if (!Enum.IsDefined(disposition)) throw new ArgumentOutOfRangeException(nameof(disposition));
        lock (_sync)
        {
            var (items, index) = FindDispositionItem(itemId);
            var item = items[index];
            var previous = item.GetDisposition(unrelatedReason is not null);
            if (previous == disposition) return;
            if (previous == AcademicItemDisposition.Read)
                throw new InvalidOperationException("请先恢复这条已读事项。");

            items[index] = item with
            {
                Disposition = disposition,
                MarkedUnrelated = disposition == AcademicItemDisposition.Unrelated,
                ReadReturnDisposition = disposition == AcademicItemDisposition.Read ? previous : null,
                CalendarPlacement = disposition == AcademicItemDisposition.Read ? CaptureCalendarPlacement(item) : null,
                Participation = disposition == AcademicItemDisposition.Read ? item.Participation : null
            };
            if (disposition == AcademicItemDisposition.Read)
                items[index] = AcademicSupplementBatch.Acknowledge(items[index], AcademicSupplementBatch.ForItem(item));
            var next = _state with { Items = items };
            if (disposition == AcademicItemDisposition.Unrelated)
                next = WithFeedback(next, item, AcademicFeedbackAction.Ignored, reason: "忽略并移到与我无关", markedUnrelated: true);
            else if (previous == AcademicItemDisposition.Unrelated && disposition == AcademicItemDisposition.Pending &&
                item.Participation != AcademicParticipationDecision.Declined)
                next = WithFeedback(next, item, AcademicFeedbackAction.Accepted, reason: "将与我无关中的事项移回待确认",
                    forceLearningFeedback: true);
            else if (previous == AcademicItemDisposition.Pending &&
                disposition is AcademicItemDisposition.Read or AcademicItemDisposition.Held)
                next = WithInAppLearningComparison(next, item, disposition);
            Persist(next);
        }
    }

    internal void RestoreReadItem(string itemId, AcademicCandidate? recovered = null)
    {
        lock (_sync)
        {
            var (items, index) = FindDispositionItem(itemId);
            var item = items[index];
            if (item.GetDisposition() != AcademicItemDisposition.Read) return;
            var value = item.Value;
            var placement = item.CalendarPlacement;
            // Legacy dismissed records predate the folder field. Their original dated entries were
            // shown on the week even if their other details still needed review.
            if (item.Disposition is null && item.Status == AcademicItemStatus.Dismissed && value.Change == AcademicChange.Create)
            {
                if (value.Date is null && recovered is { HasSingleDayCalendarSchedule: true })
                {
                    ValidateCandidate(recovered, requireEvidence: true);
                    value = recovered;
                }
                placement ??= SourceCalendarPlacement(value);
            }
            var destination = item.ReadReturnDisposition ??
                (placement is null ? AcademicItemDisposition.Pending : AcademicItemDisposition.Held);
            // A cancelled arrangement the user restores comes back for checking, not still cancelled: a Cancelled
            // status could never reach the calendar and left the user with no way forward.
            var restoringCancelled = item.Status == AcademicItemStatus.Cancelled;
            if (restoringCancelled) value = value.RequireReview("这项安排此前被通知取消；恢复后请核对它是否仍然有效。");
            items[index] = item with
            {
                Disposition = destination,
                ReadReturnDisposition = null,
                CalendarPlacement = destination == AcademicItemDisposition.Held ? placement : null,
                Participation = (destination, item.Participation) switch
                {
                    (AcademicItemDisposition.Held, AcademicParticipationDecision.Participating) => item.Participation,
                    (AcademicItemDisposition.Unrelated, AcademicParticipationDecision.Declined) => item.Participation,
                    _ => null
                },
                Value = value,
                Status = restoringCancelled ? AcademicItemStatus.Review
                    : item.Status == AcademicItemStatus.Dismissed
                        ? destination == AcademicItemDisposition.Held && !value.NeedsReview ? AcademicItemStatus.Active : AcademicItemStatus.Review
                        : item.Status
            };
            Persist(_state with { Items = items });
        }
    }

    private static AcademicCalendarPlacement? SourceCalendarPlacement(AcademicCandidate value) =>
        value is { Change: AcademicChange.Create, HasSingleDayCalendarSchedule: true, Date: { } date }
            ? new(date, value.Time) { PreserveSourceTiming = true } : null;

    private HashSet<string> LegacyDismissedItemIds() => (_state.Feedback ?? []).DistinctBy(entry => entry.ItemId)
        .Where(entry => entry is { Action: AcademicFeedbackAction.Ignored, WasPendingReview: true, MarkedUnrelated: false })
        .Select(entry => entry.ItemId).ToHashSet(StringComparer.Ordinal);

    private static bool NeedsLegacyCalendarRepair(AcademicItem item, IReadOnlySet<string> legacyDismissed) =>
        item is { Disposition: AcademicItemDisposition.Held, CalendarPlacement: null, IsManual: false, IsCompleted: false,
            Status: AcademicItemStatus.Review, Value: { Change: AcademicChange.Create, Date: null, DateOptions: null, UnrepresentableRange: null } } &&
        legacyDismissed.Contains(item.Id);

    internal void PlaceHeldItem(string itemId, DateOnly date, TimeOnly? time)
    {
        if (date == default || time == AcademicClockTime.EndOfDay)
            throw new ArgumentException("请指定有效的日期和时刻。");
        lock (_sync)
        {
            var (items, index) = FindDispositionItem(itemId);
            var item = items[index];
            if (item.GetDisposition() != AcademicItemDisposition.Held ||
                item.Status is AcademicItemStatus.Cancelled or AcademicItemStatus.Dismissed)
                throw new InvalidOperationException("请先将事项挂起，再拖入周历。");
            var placement = new AcademicCalendarPlacement(date, time);
            if (item.CalendarPlacement == placement && item.UserSetPlacementTime == true) return;
            items[index] = item with { Disposition = AcademicItemDisposition.Held, CalendarPlacement = placement, UserSetPlacementTime = true };
            Persist(_state with { Items = items });
        }
    }

    internal static (TimeOnly Start, TimeOnly End) ComputeRescheduledRange(TimeOnly targetStart, int durationMinutes)
    {
        var dur = Math.Max(5, durationMinutes);
        var maxEndMins = 23 * 60 + 59;
        var startMins = targetStart.Hour * 60 + targetStart.Minute;
        if (startMins + dur <= maxEndMins)
            return (targetStart, TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(startMins + dur)));
        if (dur < maxEndMins)
        {
            var clampedStart = Math.Max(0, ((maxEndMins - dur) / 5) * 5);
            return (TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(clampedStart)),
                TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(clampedStart + dur)));
        }
        return (TimeOnly.MinValue, new TimeOnly(23, 59));
    }

    internal static AcademicCandidate ComputeRescheduledSchedule(AcademicCandidate current, DateOnly targetDate, TimeOnly? targetTime)
    {
        if (targetTime is null)
        {
            return current.ClearReview() with
            {
                Date = targetDate,
                Time = null,
                EndTime = null,
                DateOptions = null,
                UnrepresentableRange = null,
                ScheduleEvidence = null,
                Change = AcademicChange.Create,
                ScheduleWording = "全天",
                DateRole = current.DateRole is AcademicDateRole.Deadline or AcademicDateRole.ExamStartCutoff
                    ? AcademicDateRole.Unspecified
                    : current.DateRole
            };
        }

        var snapped = targetTime.Value;
        var isCutoffOrDeadline = current.DateRole is AcademicDateRole.Deadline or AcademicDateRole.ExamStartCutoff ||
            (current.DateRole is null && current.Kind == AcademicItemKind.Task && current.EndTime is null);
        if (isCutoffOrDeadline)
        {
            var clamped = snapped == TimeOnly.MinValue ? new TimeOnly(0, 5) : snapped;
            return current.ClearReview() with
            {
                Date = targetDate,
                Time = clamped,
                EndTime = null,
                DateOptions = null,
                UnrepresentableRange = null,
                ScheduleEvidence = null,
                Change = AcademicChange.Create,
                ScheduleWording = null
            };
        }

        if (current.Time is { } oldStart && current.EndTime is { } oldEnd && oldEnd > oldStart)
        {
            var durationMinutes = (int)Math.Round((oldEnd - oldStart).TotalMinutes);
            var (newStart, newEnd) = ComputeRescheduledRange(snapped, durationMinutes);
            return current.ClearReview() with
            {
                Date = targetDate,
                Time = newStart,
                EndTime = newEnd,
                DateOptions = null,
                UnrepresentableRange = null,
                ScheduleEvidence = null,
                Change = AcademicChange.Create,
                ScheduleWording = null,
                DateRole = AcademicDateRole.Start
            };
        }

        return current.ClearReview() with
        {
            Date = targetDate,
            Time = snapped,
            EndTime = null,
            DateOptions = null,
            UnrepresentableRange = null,
            ScheduleEvidence = null,
            Change = AcademicChange.Create,
            ScheduleWording = null,
            DateRole = AcademicDateRole.Start
        };
    }

    internal void RescheduleWeekItem(string itemId, DateOnly date, TimeOnly? time)
    {
        if (date == default || time == AcademicClockTime.EndOfDay)
            throw new ArgumentException("请指定有效的日期和时刻。");
        lock (_sync)
        {
            var (items, index) = FindDispositionItem(itemId);
            var item = items[index];
            if (item.Status is AcademicItemStatus.Preview or AcademicItemStatus.Cancelled)
                throw new InvalidOperationException("这条事项已变化，请刷新后再操作。");

            var displayed = item.GetCalendarItem()?.Value ?? item.Value;
            var edited = ComputeRescheduledSchedule(displayed, date, time);
            if (displayed.Date == edited.Date &&
                displayed.Time == edited.Time &&
                displayed.EndTime == edited.EndTime &&
                string.Equals(displayed.ScheduleWording, edited.ScheduleWording, StringComparison.Ordinal) &&
                displayed.DateRole == edited.DateRole &&
                item.Status == AcademicItemStatus.Active)
                return;

            var keepPlacement = item.Participation == AcademicParticipationDecision.Participating &&
                item.Value.Registration is not null &&
                edited.DateRole != AcademicDateRole.Deadline;
            items[index] = UpdateValue(item, edited, item.Sources, DateTimeOffset.UtcNow) with
            {
                Status = AcademicItemStatus.Active,
                UserSetPrimaryTime = true,
                UserSetPlacementTime = keepPlacement ? true : null,
                Disposition = AcademicItemDisposition.Held,
                ReadReturnDisposition = null,
                CalendarPlacement = keepPlacement ? new AcademicCalendarPlacement(date, edited.Time) : null
            };
            Persist(_state with { Items = items });
        }
    }

    internal void DeleteWeekItem(string itemId)
    {
        lock (_sync)
        {
            var (items, index) = FindDispositionItem(itemId);
            var item = items[index];
            if (item.Sources.Count == 0)
            {
                var nextItems = items.Where((_, i) => i != index).ToArray();
                Persist(_state with { Items = nextItems });
            }
            else
            {
                items[index] = item with
                {
                    Status = AcademicItemStatus.Dismissed,
                    RemovedFromUnrelated = true,
                    Disposition = null,
                    ReadReturnDisposition = null,
                    CalendarPlacement = null
                };
                Persist(_state with { Items = items });
            }
        }
    }

    private (AcademicItem[] Items, int Index) FindDispositionItem(string itemId)
    {
        if (!ValidIdentifier(itemId)) throw new ArgumentException("无效的学业事项标识。", nameof(itemId));
        var index = Array.FindIndex(_state.Items, item => item.Id == itemId && !item.RemovedFromUnrelated && item.Timetable is null);
        if (index < 0) throw new InvalidOperationException("这条事项已变化，请刷新后再操作。");
        return (_state.Items.ToArray(), index);
    }

    private static AcademicCalendarPlacement? CaptureCalendarPlacement(AcademicItem item)
    {
        if (item.CalendarPlacement is { } placement) return placement;
        var existing = item.GetCalendarItem()?.Value;
        return existing?.Date is { } date ? new(date, existing.Time) { PreserveSourceTiming = true } : null;
    }

    private static bool ValidItemDisposition(AcademicItem? item) => item is not null &&
        (item.Disposition is not { } disposition || Enum.IsDefined(disposition)) &&
        (item.Participation is not { } participation || Enum.IsDefined(participation)) &&
        (item.ReadReturnDisposition is null || item.Disposition == AcademicItemDisposition.Read &&
            item.ReadReturnDisposition is AcademicItemDisposition.Pending or AcademicItemDisposition.Unrelated or AcademicItemDisposition.Held) &&
        (item.CalendarPlacement is not { } placed || placed.Date != default &&
            (placed.PreserveSourceTiming || placed.Time != AcademicClockTime.EndOfDay) &&
            (item.Disposition == AcademicItemDisposition.Held || item.Disposition == AcademicItemDisposition.Read &&
                item.ReadReturnDisposition == AcademicItemDisposition.Held));

    private static AcademicItem[] RestoreLegacyAdoptions(AcademicWorkflowState state)
    {
        var reviewed = (state.Feedback ?? []).Where(entry => entry.WasPendingReview &&
                entry.Action == AcademicFeedbackAction.Accepted && entry.Reason != "放回事项")
            .Select(entry => entry.ItemId).ToHashSet(StringComparer.Ordinal);
        return reviewed.Count == 0 ? state.Items : state.Items.Select(item =>
            item.Disposition is null && item.Status == AcademicItemStatus.Active && reviewed.Contains(item.Id)
                ? item with { IsAdopted = true } : item).ToArray();
    }
}
