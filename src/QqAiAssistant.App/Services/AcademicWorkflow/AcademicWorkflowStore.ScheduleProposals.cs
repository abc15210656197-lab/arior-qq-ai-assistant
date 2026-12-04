using System.Collections.Immutable;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed record AcademicScheduleCorrection(string Title, DateOnly? Date, TimeOnly? Time, TimeOnly? EndTime, string? Location);

public sealed partial class AcademicWorkflowStore
{
    internal void ResolveScheduleProposal(string itemId, string proposalId, bool accept, IReadOnlySet<string> availableGroups,
        AcademicScheduleCorrection? correction = null)
    {
        ArgumentNullException.ThrowIfNull(availableGroups);
        lock (_sync)
        {
            var (items, index) = FindDispositionItem(itemId);
            var item = items[index];
            bool Visible(AcademicSource source) => availableGroups.Contains(source.GroupId) && IsRecheckSourceAuthorized(source);
            if (!item.Sources.Any(Visible) || item.Status is not (AcademicItemStatus.Active or AcademicItemStatus.Review))
                throw new InvalidOperationException("这条事项或它的读取范围已变化，请刷新后再操作。");
            var reviewed = item.ReviewedScheduleProposalIds ?? [];
            if (reviewed.Contains(proposalId, StringComparer.Ordinal)) return;
            var proposals = item.Value.ScheduleProposals ?? [];
            var proposal = proposals.FirstOrDefault(entry => entry.Id == proposalId);
            if (proposal is null || !Visible(proposal.Evidence.Source) ||
                !item.Sources.Any(source => source.GroupId == proposal.Evidence.Source.GroupId) ||
                proposal.LocationEvidence is { } venue && !Visible(venue.Source))
                throw new InvalidOperationException("找不到当前读取范围内的这条建议，请刷新后再操作。");
            if (!accept && correction is not null)
                throw new ArgumentException("跳过建议时不能同时保存修改。", nameof(correction));

            var remaining = proposals.Where(entry => entry.Id != proposalId).ToImmutableArray();
            var value = item.Value with { ScheduleProposals = remaining.IsEmpty ? null : remaining };
            if (accept)
            {
                if (correction is null && proposal.UnparsedModelTiming is not null)
                    throw new ArgumentException("请核对模型给出的日期和时间，再保存。", nameof(correction));
                var chosen = correction ?? new(proposal.Title, proposal.Date, proposal.Time, proposal.EndTime, proposal.Location);
                var userEnteredTime = correction is not null && (chosen.Date, chosen.Time, chosen.EndTime) !=
                    (proposal.Date, proposal.Time, proposal.EndTime);
                if (!userEnteredTime && !proposal.IsRegistrationSession)
                {
                    // A suggestion may describe just the venue or clock of an already dated event.
                    var sameDay = chosen.Date is null || chosen.Date == value.Date;
                    var sameStart = chosen.Time is null || chosen.Time == value.Time;
                    chosen = chosen with
                    {
                        Date = chosen.Date ?? value.Date,
                        Time = chosen.Time ?? (sameDay ? value.Time : null),
                        EndTime = chosen.EndTime ?? (sameDay && sameStart ? value.EndTime : null),
                        Location = chosen.Location ?? value.Location
                    };
                }
                if (chosen.Time is not null && chosen.Date is null)
                    throw new ArgumentException("要采用这个时刻，请先补充日期。", nameof(correction));
                if (string.IsNullOrWhiteSpace(chosen.Title) || chosen.Title.Any(char.IsControl) ||
                    chosen.Title.Length > (proposal.IsRegistrationSession ? 160 : 200) ||
                    chosen.Date == default(DateOnly) ||
                    chosen.EndTime is { } end && (chosen.Time is not { } start || end <= start) ||
                    chosen.Location is { } place && (place.Length > 200 || place.Any(char.IsControl)))
                    throw new ArgumentException("请核对建议的标题、日期、起止时间和地点。", nameof(correction));
                var evidence = proposal.Evidence with { IsUserCorrected = true };
                var locationEvidence = chosen.Location is null ? null :
                    proposal.Location == chosen.Location ? (proposal.LocationEvidence ?? proposal.Evidence) with { IsUserCorrected = true } :
                    value.Location == chosen.Location ? value.LocationEvidence : null;
                if (proposal.IsRegistrationSession)
                {
                    var change = WithAcceptedSession(value, chosen, evidence,
                        proposal.Location == chosen.Location ? locationEvidence : null,
                        item.GetScheduleProposalConflict(proposal));
                    value = change.Value;
                    var slotId = (item with { Value = value }).RegistrationSessionId(change.Session);
                    if (change.Previous is { } priorSlot && item.RegistrationSessionId(priorSlot) != slotId)
                        item = item.ClearUserTime(item.RegistrationSessionId(priorSlot));
                    if (userEnteredTime || change.Previous is null || change.Previous.EndTime != change.Session.EndTime)
                        item = item.WithSessionUserTime(slotId, userEnteredTime);
                    // This explicit decision amends the end or fills the missing venue of a slot the user already chose.
                    // A different start, venue or date is a new occurrence and receives no choice.
                    if (change.Previous is { } prior && item.IsRegistrationSessionSelected(prior))
                    {
                        var oldId = item.RegistrationSessionId(prior);
                        var newId = (item with { Value = value }).RegistrationSessionId(change.Session);
                        if (oldId != newId)
                            item = item with { ConfirmedRegistrationSessionIds = item.ConfirmedRegistrationSessionIds!.Value
                                .Select(id => id == oldId ? newId : id).Distinct(StringComparer.Ordinal).ToImmutableArray() };
                    }
                }
                else
                {
                    var changesTiming = userEnteredTime || proposal.Date is not null || proposal.Time is not null ||
                        proposal.EndTime is not null || proposal.DateRole is { } role && role != value.DateRole;
                    value = WithAcceptedMainSchedule(value, chosen, evidence, changesTiming, proposal.DateRole) with
                        { LocationEvidence = locationEvidence };
                    if (value.Change == AcademicChange.Create && !value.HasUnresolvedScheduleChange &&
                        value.ReviewReason != AcademicCandidate.CommunityReviewReason &&
                        value.ReviewReason == proposal.Reason && remaining.All(other => other.IsRegistrationSession))
                        value = value.ClearReview();
                    // Follow a corrected source placement while keeping any date the user previously dragged to.
                    var sourcePlacement = value.Date is { } date
                        ? new AcademicCalendarPlacement(date, value.Time) { PreserveSourceTiming = true } : null;
                    item = item with
                    {
                        UserConfirmedScheduleSource = evidence.Source,
                        UserSetPrimaryTime = userEnteredTime ? chosen.Date is not null :
                            (item.Value.Date, item.Value.Time, item.Value.EndTime) != (value.Date, value.Time, value.EndTime)
                                ? false : item.UserSetPrimaryTime,
                        CalendarPlacement = changesTiming && value.Change == AcademicChange.Create &&
                            item.CalendarPlacement is { PreserveSourceTiming: true }
                            ? sourcePlacement : item.CalendarPlacement
                    };
                }
                ValidateCandidate(value, requireEvidence: !item.IsManual || !string.IsNullOrWhiteSpace(value.Evidence));
            }
            item = accept ? UpdateValue(item, value, item.Sources, DateTimeOffset.UtcNow) : item with { Value = value };
            items[index] = item with { ReviewedScheduleProposalIds = reviewed.Add(proposalId) };
            Persist(_state with { Items = items });
        }
    }

    private static AcademicCandidate WithAcceptedMainSchedule(AcademicCandidate value, AcademicScheduleCorrection chosen,
        AcademicScheduleEvidence evidence, bool changesTiming, AcademicDateRole? dateRole)
    {
        var title = chosen.Title.Trim();
        var result = value with
        {
            Title = title,
            DisplayTitle = null,
            SubjectEvidence = title == (value.DisplayTitle ?? value.Title) ? value.SubjectEvidence : null,
            Location = chosen.Location
        };
        if (!changesTiming) return result;
        var confirmed = result with
        {
            Date = chosen.Date,
            Time = chosen.Time,
            EndTime = chosen.EndTime,
            DateRole = chosen.Date is null ? null : dateRole is AcademicDateRole.Start or AcademicDateRole.Deadline
                ? dateRole : value.DateRole,
            DateOptions = null,
            ScheduleWording = null,
            UnrepresentableRange = null,
            ScheduleEvidence = chosen.Date is null ? null : evidence
        };
        return confirmed with { LearnedRelevance = AcademicNoticeRelevance.CarryLearnedHint(confirmed, confirmed.LearnedRelevance) };
    }

    private static (AcademicCandidate Value, AcademicRegistrationSession? Previous, AcademicRegistrationSession Session)
        WithAcceptedSession(AcademicCandidate value, AcademicScheduleCorrection chosen, AcademicScheduleEvidence evidence,
            AcademicScheduleEvidence? locationEvidence, AcademicScheduleProposalConflict? conflict)
    {
        if (value.Registration is not { } registration || value.Kind != AcademicItemKind.Task)
            throw new InvalidOperationException("这条报名事项已变化，请刷新后再操作。");
        if (chosen.Date is not { } date)
            throw new ArgumentException("请为报名场次确认具体日期，再保存。", nameof(chosen));
        var accepted = new AcademicRegistrationSession(date, chosen.Time, chosen.EndTime, chosen.Location, null, evidence)
            { Title = chosen.Title.Trim(), LocationEvidence = locationEvidence };
        var sessions = registration.GetSessions().Select(prior =>
            prior.Title is null ? prior with { Title = registration.ActivityTitle } : prior).ToList();
        var index = sessions.FindIndex(known => known.TitleIdentity(registration.ActivityTitle) == accepted.TitleIdentity(registration.ActivityTitle)
            && known.Date == accepted.Date && known.Time == accepted.Time && Normalize(known.Location) == Normalize(accepted.Location));
        // A known occurrence with an unstated venue still has the same identity when the new source names it.
        if (index < 0 && conflict is { OriginalLocation: null or "" } &&
            conflict.OriginalDate == accepted.Date && conflict.OriginalTime == accepted.Time && accepted.Time is not null &&
            Normalize(conflict.OriginalTitle) == accepted.TitleIdentity(registration.ActivityTitle))
        {
            index = sessions.FindIndex(known => known.Title == conflict.OriginalTitle && known.Date == conflict.OriginalDate &&
                known.Time == conflict.OriginalTime && known.EndTime == conflict.OriginalEndTime && known.Location == conflict.OriginalLocation);
        }
        var previous = index >= 0 ? registration.GetSessions()[index] : null;
        if (index >= 0) sessions[index] = accepted;
        else sessions.Add(accepted);
        var updated = value with { Registration = registration with { Sessions = sessions.ToImmutableArray() } };
        return (updated, previous, accepted);
    }
}
