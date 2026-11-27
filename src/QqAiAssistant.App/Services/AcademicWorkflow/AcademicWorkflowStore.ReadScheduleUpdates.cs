using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed record AcademicReadScheduleUpdate(string Key, AcademicCandidate Previous, AcademicCandidate Current,
    AcademicScheduleEvidence PreviousEvidence, AcademicScheduleEvidence CurrentEvidence, bool ReminderPending);

public sealed partial record AcademicItem
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AcademicReadScheduleUpdate? ReadScheduleUpdate { get; init; }
}

public sealed partial class AcademicWorkflowStore
{
    internal static bool IsLegacyReadEvent(AcademicItem item) =>
        item.Status == AcademicItemStatus.Dismissed && item.GetDisposition() == AcademicItemDisposition.Read &&
        !item.RemovedFromUnrelated && item.Value.Change == AcademicChange.Create &&
        (item.Value.Kind == AcademicItemKind.Event || item.Value.Registration is not null);

    // Both extraction routes call this only after accepting a replacement schedule for this saved item.
    // A new source or another wording of the same times does not create a second notification.
    private static AcademicItem TrackReadScheduleUpdate(AcademicItem original, AcademicItem updated,
        AcademicCandidate change, AcademicSource source)
    {
        var previous = original.Value;
        var current = updated.Value;
        if (original.GetDisposition() != AcademicItemDisposition.Read ||
            previous is not { Kind: AcademicItemKind.Event, Date: not null } || current.Date is not { } date ||
            change.EvidenceUnverified && change.ScheduleEvidence is null ||
            !ReplacesExistingTime(previous, current) ||
            original.Sources.FirstOrDefault() is not { } originalSource) return updated;

        var before = previous.ScheduleEvidence ?? new(originalSource, previous.EvidenceUnverified ? string.Empty : previous.Evidence);
        var after = change.ScheduleEvidence ?? new(source, change.EvidenceUnverified ? string.Empty : change.Evidence);
        updated = updated with
        {
            ReadScheduleUpdate = new(NewId(), TimingSnapshot(previous, before), TimingSnapshot(current, after),
                before, after, change.ScheduleChangeAffectsPlans),
            Value = current.ScheduleEvidence is null ? current with { ScheduleEvidence = after } : current,
            CalendarPlacement = original.CalendarPlacement is null ? null :
                new(date, current.Time) { PreserveSourceTiming = true }
        };
        // Events can have one implicit signup occurrence. The selected occurrence follows its
        // new time only when it was already selected; merely publishing a time never opts anyone in.
        if (original.GetRegistrationSessions() is [var prior] && original.IsRegistrationSessionSelected(prior) &&
            updated.GetRegistrationSessions() is [var moved])
            updated = updated with { ConfirmedRegistrationSessionIds = [updated.RegistrationSessionId(moved)] };
        return updated;
    }

    private static bool ReplacesExistingTime(AcademicCandidate previous, AcademicCandidate current) =>
        PrimaryScheduleConflicts(previous with { Location = null }, current with { Location = null }) ||
        ChangesBetweenClockAndWording(previous, current);

    private static bool ChangesBetweenClockAndWording(AcademicCandidate previous, AcademicCandidate current) =>
        previous.Date == current.Date && (previous.Time is not null && current.Time is null && current.ScheduleWording is not null ||
            previous.Time is null && previous.ScheduleWording is not null && current.Time is not null);

    // Two messages in a single extraction may both refer to the original snapshot. After the first moves
    // the read event, the second is safe to attach only if it confirms the same, now-current schedule.
    private bool TryAttachRepeatedReadSchedule(List<AcademicItem> items, AcademicItem incoming, string id,
        IReadOnlyList<AcademicItem>? captured, DateTimeOffset now)
    {
        if (incoming.Value is not { Change: AcademicChange.Update, Date: not null, NeedsReview: false, EvidenceUnverified: false } value ||
            captured?.Any(item => item.Id == id && item.GetDisposition() == AcademicItemDisposition.Read) != true ||
            items.FirstOrDefault(item => item.Id == id) is not { ReadScheduleUpdate: not null } current ||
            current.GetDisposition() != AcademicItemDisposition.Read || current.RemovedFromUnrelated ||
            current.Value.Date != value.Date || current.Value.Time != value.Time || current.Value.EndTime != value.EndTime ||
            value.Location is not null && value.Location != current.Value.Location || value.Registration is not null ||
            !HasMatchingPublisher(current, incoming) || !current.Sources.Any(saved => !saved.IsCommunity &&
                saved.GroupId == incoming.Sources[0].GroupId && saved.SentAtUtc <= incoming.Sources[0].SentAtUtc)) return false;
        items[items.IndexOf(current)] = ApplyModelFollowUp(current, current.Value, incoming, incoming.Sources[0], now);
        return true;
    }

    private static AcademicCandidate TimingSnapshot(AcademicCandidate value, AcademicScheduleEvidence evidence) =>
        new(value.Title, value.Kind, evidence.Quote, Date: value.Date, Time: value.Time, EndTime: value.EndTime,
            ScheduleEvidence: evidence, DateRole: value.DateRole)
        { ScheduleWording = value.ScheduleWording };

    private static AcademicItem TrackReadSessionScheduleUpdate(AcademicItem original, AcademicItem updated,
        AcademicRegistrationSession slot, AcademicCandidate change, AcademicScheduleEvidence currentEvidence)
    {
        if (original.GetDisposition() != AcademicItemDisposition.Read) return updated;
        var previous = new AcademicCandidate(slot.Title ?? original.Value.Title, AcademicItemKind.Event, slot.Evidence.Quote,
            Date: slot.Date, Time: slot.Time, EndTime: slot.EndTime, ScheduleEvidence: slot.Evidence, DateRole: AcademicDateRole.Start)
            { ScheduleWording = slot.ScheduleWording };
        if (!ReplacesExistingTime(previous, change)) return updated;
        return updated with { ReadScheduleUpdate = new(NewId(), previous, TimingSnapshot(change, currentEvidence),
            slot.Evidence, currentEvidence, change.ScheduleChangeAffectsPlans) };
    }

    internal void AcknowledgeScheduleUpdate(string itemId, string updateKey, IReadOnlySet<string>? visibleGroups = null)
    {
        lock (_sync)
        {
            var (items, index) = FindDispositionItem(itemId);
            var item = items[index];
            if (item.ReadScheduleUpdate is not { ReminderPending: true } update || update.Key != updateKey) return;
            if (visibleGroups is not null && (!visibleGroups.Contains(update.PreviousEvidence.Source.GroupId) ||
                    !visibleGroups.Contains(update.CurrentEvidence.Source.GroupId)))
                throw new InvalidOperationException("这条更新提醒已变化，请刷新后再操作。");
            items[index] = item with { ReadScheduleUpdate = update with { ReminderPending = false } };
            Persist(_state with { Items = items });
        }
    }
}
