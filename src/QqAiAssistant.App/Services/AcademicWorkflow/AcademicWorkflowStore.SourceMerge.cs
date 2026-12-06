using System.Collections.Immutable;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private static bool IsSavedComparisonItem(AcademicItem item, IReadOnlySet<string> authorized) =>
        item.Timetable is null && !item.RemovedFromUnrelated &&
        (item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review || IsLegacyReadEvent(item)) &&
        (item.GetDisposition() != AcademicItemDisposition.Unrelated || IsDeclinedRegistration(item)) &&
        item.Value.Change == AcademicChange.Create &&
        (item.IsManual && item.Sources.Count == 0 ||
            item.Sources.Count != 0 && item.Sources.All(source => authorized.Contains(source.GroupId))) &&
        CandidateScheduleEvidence(item.Value).All(evidence => authorized.Contains(evidence.Source.GroupId));

    private bool TryMergeModelMatchedSource(List<AcademicItem> items, AcademicItem incoming, DateTimeOffset now,
        Action<AcademicRepostProof>? recordRepost = null)
    {
        if (TryAttachDeclinedRegistrationSource(items, incoming, now)) return true;
        if (TryAttachConfirmedCalendarCancellation(items, incoming)) return true;
        if (incoming.Value is not { Change: AcademicChange.Create, SameSavedItemId: { } id } ||
            incoming.Sources.FirstOrDefault() is not { } source) return TryIntegrateRescheduledUserTime(items, incoming, now);
        var index = items.FindIndex(item => item.Id == id);
        if (index < 0) return false;
        var stored = items[index];
        var previous = stored.Value;
        var next = incoming.Value;
        var authorized = LearningGroups(_state);
        if (!authorized.Contains(source.GroupId) || ProjectAuthorizedItem(stored, authorized) is not { } visible ||
            !IsSavedComparisonItem(visible, authorized)) return TryIntegrateRescheduledUserTime(items, incoming, now);
        if (visible.Sources.Count == stored.Sources.Count &&
            RecordRepeatedAnnouncement(stored, next, source, authorized, now) is { } repeated)
        {
            items[index] = repeated.Item;
            recordRepost?.Invoke(repeated.Proof);
            return true;
        }
        // A task can refer to an existing signup without claiming its primary deadline or venue.
        var signupFollowUp = previous is { Kind: AcademicItemKind.Task, Registration: not null } &&
            next is { Kind: AcademicItemKind.Task, Registration: null, DateRole: not AcademicDateRole.Deadline,
                ExplicitScheduleCorrection: false, RescheduledRegistrationSessionId: null, UnresolvedRescheduledRegistrationSession: false };
        if (!signupFollowUp && TryIntegrateRescheduledUserTime(items, incoming, now))
        {
            // A timing decision, including keeping the same clock, does not decide a separately cited venue.
            if (visible.Sources.Count == stored.Sources.Count && previous.Kind == next.Kind &&
                next is { ConfirmedScheduleChange: true, NeedsReview: false, EvidenceUnverified: false,
                    RescheduledRegistrationSessionId: null, UnresolvedRescheduledRegistrationSession: false } &&
                MatchedVenueProposal(previous, next) is { } venueProposal)
            {
                var timed = items[index];
                items[index] = timed with { Value = timed.Value with { ScheduleProposals = MergeScheduleProposals(
                    timed.Value.ScheduleProposals, [venueProposal], timed.ReviewedScheduleProposalIds) } };
            }
            return true;
        }
        // A match against a partial view can add its own source, but cannot replace a field the model never saw.
        if (visible.Sources.Count != stored.Sources.Count || next.SourceOnly || next.Kind == AcademicItemKind.Notice && previous.Kind != next.Kind)
        {
            items[index] = ApplyModelFollowUp(stored, previous, incoming, source, now,
                rebuildCardText: visible.Sources.Count == stored.Sources.Count && next.SourceOnly);
            return true;
        }
        if (signupFollowUp)
        {
            var relevantProposals = (next.ScheduleProposals ?? []).Where(proposal =>
                proposal.IsRegistrationSession || proposal.DateRole == AcademicDateRole.Deadline).ToImmutableArray();
            if (MatchedVenueProposal(previous, next) is { } signupVenue) relevantProposals = relevantProposals.Add(signupVenue);
            var signupValue = previous with { ScheduleProposals = MergeScheduleProposals(previous.ScheduleProposals, relevantProposals,
                stored.ReviewedScheduleProposalIds) };
            items[index] = ApplyModelFollowUp(stored, signupValue, incoming, source, now);
            return true;
        }
        if (previous.Kind != next.Kind)
        {
            // The model matched an update about an occurrence, while the saved parent is the signup task.
            // Compare against the selected slot instead of its separate signup deadline.
            if (next is { HasUnresolvedScheduleChange: true, Kind: AcademicItemKind.Event, DateRole: not AcademicDateRole.Deadline,
                    Registration: null, EvidenceUnverified: false } && previous.Registration is { } signup &&
                signup.GetSessions().Count > 0 && Normalize(signup.ActivityTitle) is { Length: > 0 } activity &&
                (activity == Normalize(next.Title) || activity == Normalize(next.DisplayTitle)))
            {
                const string pendingSlot = "这条通知对应的原场次尚未核实，请对照原文确认新时间或地点。";
                var reason = next.ModelReason is { } concern ? pendingSlot + "\n" + concern : pendingSlot;
                items[index] = ApplyModelFollowUp(stored, previous, incoming, source, now, reviewReason: reason);
                return true;
            }
            if (stored.GetDisposition() != AcademicItemDisposition.Held || previous.Registration is null ||
                next.Kind != AcademicItemKind.Event || next.DateRole == AcademicDateRole.Deadline ||
                next is not { Date: not null, Time: not null, EvidenceUnverified: false } || next.Registration is not null ||
                next.HasUnresolvedScheduleChange || next.ScheduleProposals is { IsDefaultOrEmpty: false })
                return false;
            var slots = stored.GetRegistrationSessions().Where(session => stored.IsRegistrationSessionSelected(session) &&
                session.Date == next.Date && session.Time == next.Time &&
                (next.EndTime is null || session.EndTime == next.EndTime)).ToArray();
            if (slots.Length == 0) return false;
            var slot = slots is [var only] ? only : slots.Where(session => session.Location is not null &&
                session.Location == (next.ConflictingSavedLocation ?? next.Location)).Take(2).ToArray() is [var matched] ? matched : null;
            var parent = previous;
            if (slot is not null && next.LocationEvidence is { } newVenue &&
                ModelReportsLocationConflict(slot.Location, next.Location, next.ConflictingSavedLocation))
            {
                var proposal = new AcademicScheduleProposal(true, slot.Title ?? previous.Registration.ActivityTitle, slot.Date,
                    slot.Time, slot.EndTime, next.Location, next.ScheduleEvidence ?? new(source, next.Evidence),
                    "同一场次有不同的地点，请对照来源。") { LocationEvidence = newVenue };
                parent = parent with { ScheduleProposals = MergeScheduleProposals(previous.ScheduleProposals, [proposal],
                    stored.ReviewedScheduleProposalIds) };
            }
            items[index] = ApplyModelFollowUp(stored, parent, incoming, source, now,
                slot?.Evidence, slot is null ? null : stored.RegistrationSessionId(slot), rebuildCardText: false);
            return true;
        }
        if (previous.DateRole is AcademicDateRole.Start or AcademicDateRole.Deadline &&
            next.DateRole is AcademicDateRole.Start or AcademicDateRole.Deadline &&
            previous.DateRole != next.DateRole)
        {
            if (!TryAddRegistrationDeadline(stored, next, out var registrationValue)) return false;

            items[index] = ApplyModelFollowUp(stored, registrationValue, incoming, source, now);
            return true;
        }

        var venueConflict = ModelReportsLocationConflict(previous.Location, next.Location, next.ConflictingSavedLocation);
        var timeConflict = PrimaryScheduleConflicts(previous with { Location = null }, next with { Location = null }) ||
            stored.GetDisposition() == AcademicItemDisposition.Read && (next.ConfirmedScheduleChange || next.ExplicitScheduleCorrection) &&
            ChangesBetweenClockAndWording(previous, next);
        var proposals = ImmutableArray.CreateBuilder<AcademicScheduleProposal>();
        var title = previous.DisplayTitle ?? previous.Title;
        // A later message the model confirmed as this item's new schedule moves it, keeping the old
        // value in the item's history, when its sender may change the item: an official message may always correct a
        // lead only other group chats gave; another group chat's message moves an official item only when the advanced
        // option allows it; otherwise the publisher option decides (by default any official group, but only the
        // publisher in another group chat). A schedule the user set or confirmed, an item the option keeps in the week
        // calendar, an older message, or anything still in review stays a suggestion.
        var permitted = source.IsCommunity && !IsCommunityOnly(stored)
            ? CurrentAdvancedOptions.CommunityOverOfficial == AcademicCommunityOverOfficial.ApplyWhenReviewAgrees
            : !source.IsCommunity && IsCommunityOnly(stored) || stored.ContentSources().Any(saved => MayFollowPublisher(saved, source));
        // Without optional independent review, only the original publisher in the same ordinary group
        // can move their own event when the extraction found an explicit correction in their new message.
        var publisherCorrection = next.ExplicitScheduleCorrection && source.IsCommunity && IsCommunityOnly(stored) &&
            source.PublisherKey is not null && stored.Sources.Count > 0 &&
            stored.Sources[0].PublisherKey == source.PublisherKey &&
            stored.Sources[0].GroupId == source.GroupId;
        var applyChange = permitted && !KeepsHeldSchedule(stored) && timeConflict &&
            (next.ConfirmedScheduleChange || publisherCorrection) &&
            next.Date is not null && !next.NeedsReview && !stored.IsManual && stored.UserConfirmedScheduleSource is null &&
            stored.ContentSources().All(saved => saved.SentAtUtc < source.SentAtUtc);
        if (timeConflict && !applyChange && (next.Date is not null || next.Time is not null))
            proposals.Add(new(false, title, next.Date, next.Time, next.EndTime, null,
                next.ScheduleEvidence ?? new(source, next.Evidence), "同一事项有不同的日期或时段，请对照来源。")
                { DateRole = next.DateRole });
        if (MatchedVenueProposal(previous, next) is { } venue)
            proposals.Add(venue);

        var value = previous;
        if (applyChange)
            value = value with { Date = next.Date, Time = next.Time, EndTime = next.EndTime, DateRole = next.DateRole ?? previous.DateRole,
                DateOptions = null, ScheduleWording = next.ScheduleWording, UnrepresentableRange = null,
                DisplayTitle = title == "日程待核对" && (next.DisplayTitle ?? next.Title) != title
                    ? next.DisplayTitle ?? next.Title : previous.DisplayTitle,
                ScheduleEvidence = next.ScheduleEvidence ?? new(source, next.Evidence) };
        if (!timeConflict && !next.HasUnresolvedScheduleChange && HasNoTiming(previous) && !HasNoTiming(next))
            value = value with { Date = next.Date, Time = next.Time, EndTime = next.EndTime, DateRole = next.DateRole ?? previous.DateRole,
                DateOptions = next.DateOptions, ScheduleWording = next.ScheduleWording, UnrepresentableRange = next.UnrepresentableRange,
                ScheduleEvidence = next.ScheduleEvidence ?? (next.Date is not null || next.DateOptions is not null ||
                    next.UnrepresentableRange is not null ? new(source, next.Evidence) : null) };
        else if (!timeConflict && !next.HasUnresolvedScheduleChange && previous.Date == next.Date && next.Date is not null)
        {
            var time = previous.Time ?? next.Time;
            var end = previous.EndTime ?? next.EndTime;
            if (time != previous.Time || end != previous.EndTime)
                value = value with { Time = time, EndTime = end, ScheduleWording = null,
                    ScheduleEvidence = next.ScheduleEvidence ?? new(source, next.Evidence) };
        }
        if (!venueConflict && next.LocationEvidence is { } locationEvidence && !next.HasUnresolvedScheduleChange &&
            (previous.Location is null || previous.LocationEvidence is null && previous.Location == next.Location))
            value = value with { Location = next.Location, LocationEvidence = locationEvidence };

        var registration = next.Registration;
        if (previous.Registration is { } oldRegistration && registration is not null)
            registration = registration with { ActivityTitle = oldRegistration.ActivityTitle };
        var applySessionChange = permitted && !KeepsHeldSchedule(stored) && next.ConfirmedScheduleChange &&
            !next.NeedsReview && !stored.IsManual &&
            stored.ContentSources().All(saved => saved.SentAtUtc < source.SentAtUtc) &&
            RegistrationSchedulesConflict(previous.Registration, registration);
        var corroboration = IncludeConflictingSchedules(previous,
            next with { Date = null, Time = null, EndTime = null, Location = null, Registration = applySessionChange ? null : registration }, source);
        value = value with { Registration = MergeRegistration(previous.Registration, registration, replaceMatchingSchedule: applySessionChange),
            ScheduleProposals = MergeScheduleProposals(previous.ScheduleProposals,
                (corroboration.ScheduleProposals ?? []).Concat(proposals).ToImmutableArray(), stored.ReviewedScheduleProposalIds) };
        var filledLocation = !venueConflict && previous.Location is null && value.Location is not null;
        var filledTiming = !timeConflict && HasNoTiming(previous) && !HasNoTiming(value);
        var canResolveReview = (stored.Status == AcademicItemStatus.Review || previous.NeedsReview) &&
            !stored.IsManual && !next.NeedsReview && !next.EvidenceUnverified &&
            (!timeConflict || applyChange) && !venueConflict && proposals.Count == 0 &&
            permitted && stored.ContentSources().All(saved => saved.SentAtUtc <= source.SentAtUtc) &&
            (next.ResolvedSavedReviewConcern ||
             (filledLocation || filledTiming) && previous.ReviewReasonOrigin == AcademicReviewReasonOrigin.Model && !HasNoTiming(value) ||
             filledTiming && previous.ReviewReason == AcademicNoticeExtractor.UngroundedDateReviewReason);
        var reviveDismissed = stored.Status == AcademicItemStatus.Dismissed && !stored.RemovedFromUnrelated &&
            !stored.IsManual && !stored.IsCompleted && permitted && !next.NeedsReview && !next.EvidenceUnverified &&
            (!timeConflict || applyChange) && !venueConflict && proposals.Count == 0 &&
            stored.ContentSources().All(saved => saved.SentAtUtc <= source.SentAtUtc) &&
            (HasNoTiming(previous) || previous.NeedsReview) &&
            (!HasNoTiming(value) || next.ResolvedSavedReviewConcern);
        if (canResolveReview || reviveDismissed)
        {
            value = value.ClearReview();
            if (!string.IsNullOrWhiteSpace(next.Details))
                value = value with { Details = next.Details };
        }
        var updated = ApplyModelFollowUp(stored, value, incoming, source, now,
            rebuildCardText: (!timeConflict || applyChange) && !venueConflict);
        if (reviveDismissed)
            updated = updated with { Status = AcademicItemStatus.Active, Disposition = null, ReadReturnDisposition = null };
        else if (canResolveReview && updated.Status == AcademicItemStatus.Review)
            updated = updated with { Status = AcademicItemStatus.Active };
        items[index] = applyChange && !reviveDismissed ? TrackReadScheduleUpdate(stored, updated, next, source) : updated;
        return true;
    }

    private static AcademicScheduleProposal? MatchedVenueProposal(AcademicCandidate saved, AcademicCandidate incoming) =>
        incoming.LocationEvidence is { } evidence && ModelReportsLocationConflict(saved.Location, incoming.Location, incoming.ConflictingSavedLocation)
            ? new(false, saved.DisplayTitle ?? saved.Title, null, null, null, incoming.Location, evidence,
                "同一事项有不同的地点，请对照来源。") { LocationEvidence = evidence }
            : null;

    private static bool TryAddRegistrationDeadline(AcademicItem stored, AcademicCandidate next, out AcademicCandidate value)
    {
        var previous = stored.Value;
        value = previous;
        // An older signup task can have stored the activity's start as its primary date.
        // If the model links the same signup and cites that occurrence as a session, both times can be kept.
        if (previous is not { Kind: AcademicItemKind.Task, DateRole: AcademicDateRole.Start, Date: { } activityDate,
                Registration: null, DateOptions: null, UnrepresentableRange: null } ||
            next is not { Kind: AcademicItemKind.Task, DateRole: AcademicDateRole.Deadline, Date: not null,
                Registration: { } registration, ScheduleEvidence: not null, NeedsReview: false, EvidenceUnverified: false } ||
            stored.UserConfirmedScheduleSource is not null || stored.GetCalendarItem() is not null ||
            !registration.GetSessions().Any(session => session.Date == activityDate &&
                (previous.Time is null || previous.Time == session.Time) &&
                (previous.EndTime is null || previous.EndTime == session.EndTime) &&
                (previous.Time is not null || previous.ScheduleWording is null || previous.ScheduleWording == session.ScheduleWording) &&
                !ModelReportsLocationConflict(previous.Location, session.Location, session.ConflictingSavedLocation) &&
                stored.Sources.Any(source => source.GroupId == session.Evidence.Source.GroupId &&
                    source.MessageId == session.Evidence.Source.MessageId))) return false;

        value = previous with
        {
            Date = next.Date, Time = next.Time, EndTime = next.EndTime, DateRole = next.DateRole,
            ScheduleEvidence = next.ScheduleEvidence, ScheduleWording = next.ScheduleWording, Registration = registration
        };
        return true;
    }

    private static AcademicItem ApplyModelFollowUp(AcademicItem stored, AcademicCandidate value, AcademicItem incoming,
        AcademicSource source, DateTimeOffset now, AcademicScheduleEvidence? earlier = null, string? sessionId = null,
        string? reviewReason = null, bool rebuildCardText = true)
    {
        var original = stored.Sources.FirstOrDefault();
        // Keep the original evidence's anchor first and make room for the source of any new claim.
        var sources = stored.Sources.Take(1).Concat(incoming.Sources).Concat(stored.Sources.Skip(1))
            .DistinctBy(entry => (entry.GroupId, entry.MessageId, entry.SentAtUtc))
            .Take(MaximumSourcesPerItem).ToArray();
        var next = incoming.Value;
        var repeatedSource = stored.Sources.Any(saved => saved.GroupId == source.GroupId &&
            saved.MessageId == source.MessageId && saved.SentAtUtc == source.SentAtUtc);
        if (next.HasLayeredModelOutput)
        {
            // Only verified card text replaces the card's own. When the update's text failed the check even after its
            // rewrite, next carries just an excerpt of this one message, so the card keeps what it said; the update's
            // wording is still shown in its history entry (FollowUp summary below).
            var authoritative = rebuildCardText && !stored.IsManual && !repeatedSource && !next.NeedsReview &&
                reviewReason is null && next.LayeredText is not null &&
                stored.ContentSources().All(saved => saved.SentAtUtc <= source.SentAtUtc);
            var cardText = authoritative ? next : stored.Value;
            value = value with { LayeredText = cardText.LayeredText, OriginalDetails = cardText.OriginalDetails,
                LayeredTextEvidence = cardText.LayeredTextEvidence, ChangeDescription = null };
        }
        var updated = UpdateValue(stored, value, sources, now);
        if (repeatedSource)
            return updated;

        earlier ??= original is not null ? new(original, stored.Value.Evidence) : null;
        // An image with imperfect OCR can still be opened as an original source.
        // Never display the model's unverified transcription as a direct quotation.
        var current = new AcademicScheduleEvidence(source, next.EvidenceUnverified ? string.Empty : next.Evidence);
        var summary = next.OriginalDetails ?? (string.IsNullOrWhiteSpace(next.Details)
            ? SupplementTitle(next.DisplayTitle) ?? SupplementTitle(next.Title) : next.Details);
        var revision = new AcademicRevision(stored.Value, earlier?.Source ?? source, now)
        {
            ValueGroupIds = stored.ContentSources().Select(s => s.GroupId)
                .Concat(CandidateScheduleEvidence(stored.Value).Select(e => e.Source.GroupId)).Distinct(StringComparer.Ordinal).ToImmutableArray(),
            ResultValue = updated.Value,
            ChangeDescription = next.ChangeDescription,
            FollowUp = new(earlier, current, summary, reviewReason ?? next.ModelReason ?? next.SourceMatchReason ?? next.ReviewReason, sessionId)
        };
        return updated with { PreviousValues = RetainAcademicRevisions(new[] { revision }.Concat(stored.PreviousValues ?? [])) };

        string? SupplementTitle(string? value)
        {
            var title = value?.Trim();
            return string.IsNullOrEmpty(title) || title == next.Evidence.Trim() || title == stored.Value.Title.Trim() ||
                title == stored.Value.DisplayTitle?.Trim() ? null : title;
        }
    }
}
