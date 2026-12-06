using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed record AcademicUserScheduleUpdate(string Key, string? SessionId, AcademicCandidate Previous,
    AcademicCandidate Current, AcademicScheduleEvidence CurrentEvidence, bool ReminderPending = true, bool CanAdopt = true)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SessionGroupId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AdoptedSessionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PreviousTimeSourceUnrecorded { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsCalendarConfirmation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PostponementKey { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PostponementGroupId { get; init; }
}

public sealed partial record AcademicItem
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<AcademicUserScheduleUpdate>? UserScheduleUpdates { get; init; }
}

public sealed partial class AcademicWorkflowStore
{
    private bool TryIntegrateRescheduledUserTime(List<AcademicItem> items, AcademicItem incoming, DateTimeOffset now,
        AcademicItem? resolvedTarget = null)
    {
        var change = incoming.Value;
        if (change.Change == AcademicChange.Cancel || change.SourceOnly ||
            incoming.Sources.FirstOrDefault() is not { } source) return false;
        var id = incoming.TargetItemId ?? change.SameSavedItemId ?? resolvedTarget?.Id;
        var index = items.FindIndex(item => item.Id == id);
        if (index < 0) return false;
        var saved = items[index];
        var sessionId = change.RescheduledRegistrationSessionId;
        var postponed = change.DateRole != AcademicDateRole.Deadline && change.Kind == AcademicItemKind.Event &&
            (change.Change == AcademicChange.Update || change.ConfirmedScheduleChange || change.ExplicitScheduleCorrection)
            ? ActivePostponement(saved, sessionId) : null;
        if (!IsSavedComparisonItem(saved, LearningGroups(_state)) || saved.IsCompleted) return postponed is not null;
        if (change.UnresolvedRescheduledRegistrationSession)
        {
            items[index] = ApplyModelFollowUp(saved, saved.Value, incoming, source, now);
            return true;
        }
        var known = saved.UserScheduleUpdates ?? [];
        bool SameScope(AcademicUserScheduleUpdate entry) => entry.SessionId == sessionId ||
            sessionId is not null && entry.AdoptedSessionId == sessionId;
        var earlier = known.FirstOrDefault(SameScope);
        if (earlier is not null && earlier.CurrentEvidence.Source.GroupId == source.GroupId &&
            earlier.CurrentEvidence.Source.MessageId == source.MessageId)
            return true;
        var contentSources = saved.ContentSources();
        var publisher = contentSources.MinBy(prior => prior.SentAtUtc);
        var publisherCorrection = change.ExplicitScheduleCorrection && source.IsCommunity && IsCommunityOnly(saved) &&
            source.PublisherKey is not null && publisher?.PublisherKey == source.PublisherKey && publisher.GroupId == source.GroupId;
        if (change.Change != AcademicChange.Update && !change.ConfirmedScheduleChange && !publisherCorrection) return false;
        var authorized = source.IsCommunity && !IsCommunityOnly(saved)
            ? CurrentAdvancedOptions.CommunityOverOfficial == AcademicCommunityOverOfficial.ApplyWhenReviewAgrees
            : !source.IsCommunity && (IsCommunityOnly(saved) || saved.IsManual && saved.Sources.Count == 0) ||
              contentSources.Any(prior => MayFollowPublisher(prior, source));
        if (postponed is not null)
            return TryQueueCalendarReplacement(items, index, incoming, source, sessionId, authorized, postponed);
        var mismatchedRole = sessionId is null && (saved.Value.Kind != change.Kind ||
            saved.Value.DateRole == AcademicDateRole.Deadline && change.DateRole == AcademicDateRole.Start ||
            saved.Value.DateRole == AcademicDateRole.Start && change.DateRole == AcademicDateRole.Deadline);
        if (mismatchedRole) return false;
        var manual = TimeToCompare(saved, sessionId, out var sourceUnrecorded);
        var autoMoveSession = sessionId is not null && manual is null && postponed is null && !KeepsHeldSchedule(saved);
        if (manual is null && !autoMoveSession && TryQueueCalendarReplacement(items, index, incoming, source, sessionId, authorized)) return true;
        if (change.NeedsReview || change.EvidenceUnverified || change.Date is null) return false;
        if (!authorized) return false;
        if (contentSources.Any(prior => prior.SentAtUtc > source.SentAtUtc))
        {
            if (earlier is null) return false;
            items[index] = saved with { Sources = MergeSources(saved.Sources, incoming.Sources) };
            return true;
        }

        var slots = saved.GetRegistrationSessions();
        var slot = sessionId is not null && slots.Where(s => saved.RegistrationSessionId(s) == sessionId)
            .Take(2).ToArray() is [var only] ? only : null;
        var evidence = change.ScheduleEvidence ?? new(source, change.Evidence);
        var schedule = TimingSnapshot(change, evidence);
        if (earlier is not null && SameNoticeTime(earlier.Current, schedule) &&
            (!earlier.CanAdopt && (sessionId is not null && slot is null || manual is null) ||
            earlier.CanAdopt && manual == ToUserTime(earlier.Previous)))
        {
            items[index] = saved with { Sources = MergeSources(saved.Sources, incoming.Sources) };
            return true;
        }
        if (sessionId is not null && slot is null)
        {
            var stale = incoming with { Value = change.RequireReview("这条通知所指的原场次已变化，请核对新的安排。") };
            items[index] = ApplyModelFollowUp(saved, saved.Value, stale, source, now);
            return true;
        }
        if (manual is not null)
        {
            // A placement can differ from the source even before this notice. Compare against the actual
            // user's times, and retain the notice's literal times without inferring an offset.
            var previous = new AcademicCandidate(slot?.Title ?? saved.Value.DisplayTitle ?? saved.Value.Title,
                slot is null ? saved.Value.Kind : AcademicItemKind.Event, string.Empty,
                Date: manual.Date, Time: manual.Time, EndTime: manual.EndTime);
            if (SameNoticeTime(previous, schedule))
            {
                // The newest notice agrees with the user's choice, superseding any pending alternative.
                items[index] = saved with { UserScheduleUpdates = known.RemoveAll(entry => SameScope(entry)),
                    Sources = MergeSources(saved.Sources, incoming.Sources) };
                return true;
            }
            var update = new AcademicUserScheduleUpdate(NewId(), sessionId, previous, schedule, evidence)
                { SessionGroupId = slot?.Evidence.Source.GroupId, PreviousTimeSourceUnrecorded = sourceUnrecorded };
            var retained = known.RemoveAll(entry => SameScope(entry));
            items[index] = saved with { UserScheduleUpdates = retained.Add(update),
                Sources = MergeSources(saved.Sources, incoming.Sources) };
            return true;
        }
        // Saved title/venue edits and a previous acceptance of published timing do not lock future times.
        // An untouched primary item takes the normal merge route.
        if (sessionId is null && !saved.IsManual && saved.UserConfirmedScheduleSource is null) return false;
        if (slot is null ? saved.GetCalendarItem() is not null :
            !autoMoveSession && saved.GetDisposition() == AcademicItemDisposition.Held && saved.IsRegistrationSessionSelected(slot)) return false;
        if (saved.Sources.Count == 0) return false;
        if (KeepsHeldSchedule(saved))
        {
            if (slot is null) return false;
            var proposal = new AcademicScheduleProposal(true, slot.Title ?? saved.Value.Registration!.ActivityTitle,
                schedule.Date, schedule.Time, schedule.EndTime, slot.Location, evidence, "请核对已排入周历场次的新时间。");
            var value = saved.Value with { ScheduleProposals = MergeScheduleProposals(saved.Value.ScheduleProposals,
                [proposal], saved.ReviewedScheduleProposalIds) };
            items[index] = ApplyModelFollowUp(saved, value, incoming, source, now, slot.Evidence, sessionId);
            return true;
        }
        var moved = ReplacePublishedTime(saved, sessionId, schedule, evidence);
        var result = ApplyModelFollowUp(saved, moved.Value, incoming, source, now, slot?.Evidence, sessionId);
        moved = moved with { Sources = result.Sources, PreviousValues = result.PreviousValues };
        items[index] = sessionId is null ? TrackReadScheduleUpdate(saved, moved, change, source)
            : TrackReadSessionScheduleUpdate(saved, moved, slot!, change, evidence);
        return true;
    }

    private static AcademicUserTime ToUserTime(AcademicCandidate schedule) => new(schedule.Date, schedule.Time, schedule.EndTime);

    private static AcademicUserTime? TimeToCompare(AcademicItem item, string? sessionId, out bool sourceUnrecorded)
    {
        var manual = item.UserTimeFor(sessionId);
        sourceUnrecorded = manual is null && sessionId is null && item.HasUnattributedCalendarPlacement;
        if (!sourceUnrecorded) return manual;
        var placed = item.CalendarPlacement!;
        var projected = (item with { Disposition = AcademicItemDisposition.Held }).GetCalendarItem();
        return new(placed.Date, placed.Time, projected?.Value.EndTime);
    }

    private bool TryAttachRepeatedUserSchedule(List<AcademicItem> items, AcademicItem incoming,
        string targetId, IReadOnlyList<AcademicItem>? captured, DateTimeOffset now)
    {
        if (captured?.FirstOrDefault(item => item.Id == targetId) is not { } prior ||
            items.FirstOrDefault(item => item.Id == targetId) is not { } saved) return false;
        var sessionId = incoming.Value.RescheduledRegistrationSessionId;
        var repeated = saved.UserScheduleUpdates?.Any(entry => entry.SessionId == sessionId &&
            SameNoticeTime(entry.Current, incoming.Value)) == true;
        var changesHeldTime = saved.Status == prior.Status && saved.Value == prior.Value &&
            (HeldTime(saved, sessionId) is not null || ActivePostponement(saved, sessionId) is not null);
        if (!repeated && !changesHeldTime) return false;
        return TryIntegrateRescheduledUserTime(items, incoming, now, saved);
    }

    private static bool SameNoticeTime(AcademicCandidate left, AcademicCandidate right) =>
        left.Date == right.Date && left.Time == right.Time && left.EndTime == right.EndTime;

    private static AcademicItem ReplacePublishedTime(AcademicItem item, string? sessionId, AcademicCandidate time,
        AcademicScheduleEvidence evidence)
    {
        if (sessionId is null)
        {
            var value = item.Value with { Date = time.Date, Time = time.Time, EndTime = time.EndTime,
                DateRole = time.DateRole ?? item.Value.DateRole, DateOptions = null, ScheduleWording = time.ScheduleWording,
                UnrepresentableRange = null, ScheduleEvidence = evidence };
            var changed = item with { Value = value,
                CalendarPlacement = item.CalendarPlacement is null ? null :
                    new(time.Date!.Value, time.Time) { PreserveSourceTiming = true } };
            // A direct event can have one implicit registration slot. Explicit slots have their
            // own identities: moving the primary time must not move one merely because its clock matches.
            if (item.Value is { Kind: AcademicItemKind.Event, Registration: { } direct } && direct.GetSessions().Count == 0 &&
                item.GetRegistrationSessions() is [var prior] && item.IsRegistrationSessionSelected(prior) &&
                changed.GetRegistrationSessions() is [var replacementSlot])
                changed = changed with { ConfirmedRegistrationSessionIds = [changed.RegistrationSessionId(replacementSlot)] };
            return changed;
        }
        var registration = item.Value.Registration!;
        var original = item.GetRegistrationSessions().Single(slot => item.RegistrationSessionId(slot) == sessionId);
        if (registration.GetSessions().Count == 0)
            return ReplacePublishedTime(item, null, time, evidence);
        var replacement = original with { Date = time.Date!.Value, Time = time.Time, EndTime = time.EndTime,
            ScheduleWording = time.ScheduleWording, Evidence = evidence };
        var updated = registration with { Session = registration.Session == original ? replacement : registration.Session,
            Sessions = registration.Sessions?.Select(slot => slot == original ? replacement : slot).ToImmutableArray() };
        var changedSlot = item with { Value = item.Value with { Registration = updated } };
        if (item.IsRegistrationSessionSelected(original))
            changedSlot = changedSlot with { ConfirmedRegistrationSessionIds = item.ConfirmedRegistrationSessionIds!.Value
                .Select(id => id == sessionId ? changedSlot.RegistrationSessionId(replacement) : id).Distinct().ToImmutableArray() };
        return changedSlot;
    }

    private static AcademicItem ScopeUserScheduleUpdates(AcademicItem item, IReadOnlySet<string> groups)
    {
        if (item.UserScheduleUpdates is not { IsDefaultOrEmpty: false } updates) return item;
        var visible = updates.Where(entry => NoticeVisible(entry, groups)).ToImmutableArray();
        return visible.Length == updates.Length ? item : item with { UserScheduleUpdates = visible.IsEmpty ? null : visible };
    }

    private static bool NoticeVisible(AcademicUserScheduleUpdate update, IReadOnlySet<string> groups) =>
        groups.Contains(update.CurrentEvidence.Source.GroupId) &&
        (update.SessionGroupId is null || groups.Contains(update.SessionGroupId)) &&
        (update.PostponementGroupId is null || groups.Contains(update.PostponementGroupId));

    private AcademicWorkflowState RefreshUserScheduleComparisons(AcademicWorkflowState next)
    {
        if (ReferenceEquals(next.Items, _state.Items)) return next;
        AcademicItem[]? changed = null;
        for (var i = 0; i < next.Items.Length; i++)
        {
            var item = next.Items[i];
            if (item.UserScheduleUpdates is not { IsDefaultOrEmpty: false } entries ||
                i < _state.Items.Length && ReferenceEquals(item, _state.Items[i])) continue;
            var updated = entries;
            foreach (var entry in entries.Where(entry => entry.CanAdopt))
            {
                if (entry.IsCalendarConfirmation)
                {
                    var prior = entry.PostponementKey is null ? HeldTime(item, entry.SessionId) :
                        ActivePostponement(item, entry.SessionId) is { } postponement && postponement.Key == entry.PostponementKey
                            ? PostponedTime(item, postponement, entry.SessionId) : null;
                    if (prior is null || !SameNoticeTime(prior, entry.Previous))
                        updated = updated.Replace(entry, entry with { ReminderPending = false, CanAdopt = false });
                    continue;
                }
                var manual = TimeToCompare(item, entry.SessionId, out var sourceUnrecorded);
                if (manual == ToUserTime(entry.Previous) && entry.PreviousTimeSourceUnrecorded == sourceUnrecorded) continue;
                // A later manual choice invalidates the old button. The user can still open the
                // original card to compare their new time with the same published notice.
                var comparison = entry with { Key = NewId(), ReminderPending = false, PreviousTimeSourceUnrecorded = sourceUnrecorded,
                    CanAdopt = manual is not null && manual != ToUserTime(entry.Current) };
                if (manual is not null)
                    comparison = comparison with { Previous = entry.Previous with
                        { Date = manual.Date, Time = manual.Time, EndTime = manual.EndTime } };
                updated = updated.Replace(entry, comparison);
            }
            if (updated == entries) continue;
            changed ??= next.Items.ToArray();
            changed[i] = item with { UserScheduleUpdates = updated };
        }
        return changed is null ? next : next with { Items = changed };
    }

    internal void AdoptUserScheduleUpdate(string itemId, string key, IReadOnlySet<string>? availableGroups = null) =>
        RespondToUserScheduleUpdate(itemId, key, adopt: true, availableGroups);

    internal void AcknowledgeUserScheduleUpdate(string itemId, string key, IReadOnlySet<string>? availableGroups = null) =>
        RespondToUserScheduleUpdate(itemId, key, adopt: false, availableGroups);

    private void RespondToUserScheduleUpdate(string itemId, string key, bool adopt, IReadOnlySet<string>? groups)
    {
        lock (_sync)
        {
            var (items, index) = FindDispositionItem(itemId);
            var saved = items[index];
            var entries = saved.UserScheduleUpdates ?? [];
            var notice = entries.FirstOrDefault(entry => entry.Key == key);
            if (notice is null || !notice.CanAdopt || !adopt && !notice.ReminderPending) return;
            if (groups is not null && !NoticeVisible(notice, groups) ||
                !IsRecheckSourceAuthorized(notice.CurrentEvidence.Source))
                throw new InvalidOperationException("这条通知的读取范围已变化，请刷新。");
            string? adoptedSessionId = null;
            if (adopt)
            {
                AcademicItem moved;
                if (notice.PostponementKey is { } postponementKey)
                {
                    if (ActivePostponement(saved, notice.SessionId) is not { } postponement || postponement.Key != postponementKey ||
                        !CanSeeCancellation(postponement, groups) || !IsRecheckSourceAuthorized(postponement.Citation.Source))
                        throw new InvalidOperationException("延期通知已变化，请刷新后再操作。");
                    moved = AdoptPostponedReplacement(saved, notice, postponement);
                }
                else if (notice.IsCalendarConfirmation)
                {
                    if (HeldTime(saved, notice.SessionId) is not { } previous || !SameNoticeTime(previous, notice.Previous))
                        throw new InvalidOperationException("周历安排已变化，请核对当前安排。");
                    moved = ReplacePublishedTime(saved, notice.SessionId, notice.Current, notice.CurrentEvidence);
                }
                else
                {
                    if (TimeToCompare(saved, notice.SessionId, out var unrecorded) != ToUserTime(notice.Previous) ||
                        unrecorded != notice.PreviousTimeSourceUnrecorded)
                        throw new InvalidOperationException("你设置的时间已变化，请核对当前安排。");
                    moved = ReplacePublishedTime(saved, notice.SessionId, notice.Current, notice.CurrentEvidence);
                }
                if (notice.SessionId is not null && moved.GetRegistrationSessions().Where(slot =>
                        slot.Evidence == notice.CurrentEvidence && slot.Date == notice.Current.Date && slot.Time == notice.Current.Time &&
                        slot.EndTime == notice.Current.EndTime).Take(2).ToArray() is [var replacement])
                    adoptedSessionId = moved.RegistrationSessionId(replacement);
                var history = UpdateValue(saved, moved.Value, saved.Sources, DateTimeOffset.UtcNow);
                saved = moved.ClearUserTime(notice.SessionId) with { PreviousValues = history.PreviousValues };
            }
            items[index] = saved with { UserScheduleUpdates = entries.Replace(notice, notice with
                { ReminderPending = false, CanAdopt = !adopt, AdoptedSessionId = adoptedSessionId }) };
            Persist(_state with { Items = items });
        }
    }
}
