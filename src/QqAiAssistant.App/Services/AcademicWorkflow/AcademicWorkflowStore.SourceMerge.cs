using System.Collections.Immutable;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private static bool IsSavedComparisonItem(AcademicItem item, IReadOnlySet<string> authorized) =>
        !item.IsManual && item.Timetable is null && !item.RemovedFromUnrelated &&
        item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review &&
        item.GetDisposition() != AcademicItemDisposition.Unrelated &&
        item.Value.Change == AcademicChange.Create && item.Sources.Count != 0 &&
        item.Sources.All(source => authorized.Contains(source.GroupId)) &&
        CandidateScheduleEvidence(item.Value).All(evidence => authorized.Contains(evidence.Source.GroupId));

    private bool TryMergeModelMatchedSource(List<AcademicItem> items, AcademicItem incoming, DateTimeOffset now)
    {
        if (incoming.Value is not { Change: AcademicChange.Create, SameSavedItemId: { } id } ||
            incoming.Sources.FirstOrDefault() is not { } source) return false;
        var index = items.FindIndex(item => item.Id == id);
        if (index < 0) return false;
        var stored = items[index];
        var previous = stored.Value;
        var next = incoming.Value;
        if (!IsSavedComparisonItem(stored, LearningGroups(_state)) || previous.Kind != next.Kind ||
            previous.DateRole is AcademicDateRole.Start or AcademicDateRole.Deadline &&
            next.DateRole is AcademicDateRole.Start or AcademicDateRole.Deadline &&
            previous.DateRole != next.DateRole) return false;

        var venueConflict = !RecheckLocationsCompatible(previous.Location, next.Location);
        var timeConflict = PrimaryScheduleConflicts(previous with { Location = null }, next with { Location = null });
        var proposals = ImmutableArray.CreateBuilder<AcademicScheduleProposal>();
        var title = previous.DisplayTitle ?? previous.Title;
        // A later official message the independent review confirmed as this item's new schedule moves it, keeping
        // the old value in the item's history. A community message must never overwrite an official item's schedule;
        // a schedule the user set or confirmed, an older message, or anything still in review stays a suggestion.
        var crossAuthorityCommunity = source.IsCommunity && !IsCommunityOnly(stored);
        var applyChange = !crossAuthorityCommunity && timeConflict && next.ConfirmedScheduleChange && next.Date is not null && !next.NeedsReview &&
            !stored.IsManual && stored.UserConfirmedScheduleSource is null &&
            stored.Sources.All(saved => saved.SentAtUtc < source.SentAtUtc);
        if (timeConflict && !applyChange && (next.Date is not null || next.Time is not null))
            proposals.Add(new(false, title, next.Date, next.Time, next.EndTime, null,
                next.ScheduleEvidence ?? new(source, next.Evidence), "同一事项有不同的日期或时段，请对照来源。")
                { DateRole = next.DateRole });
        if (venueConflict && next.LocationEvidence is { } venue)
            proposals.Add(new(false, title, null, null, null, next.Location, venue, "同一事项有不同的地点，请对照来源。")
                { LocationEvidence = venue });

        var value = previous;
        if (applyChange)
            value = value with { Date = next.Date, Time = next.Time, EndTime = next.EndTime, DateRole = next.DateRole ?? previous.DateRole,
                DateOptions = null, ScheduleWording = null, UnrepresentableRange = null,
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
        var corroboration = IncludeConflictingSchedules(previous,
            next with { Date = null, Time = null, EndTime = null, Location = null, Registration = registration }, source);
        value = value with { Registration = MergeRegistration(previous.Registration, registration),
            ScheduleProposals = MergeScheduleProposals(previous.ScheduleProposals,
                (corroboration.ScheduleProposals ?? []).Concat(proposals).ToImmutableArray(), stored.ReviewedScheduleProposalIds) };
        // Keep the original evidence's anchor first and make room for the source of any new claim.
        var sources = stored.Sources.Take(1).Concat(incoming.Sources).Concat(stored.Sources.Skip(1))
            .DistinctBy(entry => (entry.GroupId, entry.MessageId))
            .Take(MaximumSourcesPerItem).ToArray();
        items[index] = UpdateValue(stored, value, sources, now);
        return true;
    }
}
