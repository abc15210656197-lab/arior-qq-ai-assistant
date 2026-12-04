using System.Collections.Immutable;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private static bool ValidScheduleProposals(AcademicCandidate value) =>
        value.ScheduleProposals is not { } proposals || !proposals.IsDefault &&
        proposals.All(proposal => proposal is not null && ValidProposalText(proposal.Title, 200) &&
            ValidProposalText(proposal.Reason, AcademicCandidate.MaximumReviewReasonLength) &&
            (proposal.DateRole is not { } role || Enum.IsDefined(role)) &&
            (proposal.Location is null || ValidProposalText(proposal.Location, 200)) &&
            (proposal.UnparsedModelTiming is null || ValidProposalText(proposal.UnparsedModelTiming, 80)) &&
            IsScheduleEvidenceValid(proposal.Evidence) && HasValidSourceMetadata(proposal.Evidence.Source) &&
            (proposal.LocationEvidence is not { } venue || IsScheduleEvidenceValid(venue) && HasValidSourceMetadata(venue.Source)));

    private static bool ValidProposalText(string? text, int maximum) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= maximum && !text.Any(char.IsControl);

    private static bool ValidStoredProposalReview(AcademicItem item) =>
        ValidScheduleProposals(item.Value) &&
        (item.PreviousValues is null || item.PreviousValues.All(revision => revision?.Value is { } prior && ValidScheduleProposals(prior))) &&
        (item.UserConfirmedScheduleSource is null || HasValidSourceMetadata(item.UserConfirmedScheduleSource)) &&
        (item.ReviewedScheduleProposalIds is not { } ids || !ids.IsDefault &&
            ids.All(id => id is { Length: 64 } && id.All(char.IsAsciiHexDigit)) &&
            ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() == ids.Length);

    private static ImmutableArray<AcademicScheduleProposal>? MergeScheduleProposals(
        ImmutableArray<AcademicScheduleProposal>? previous, ImmutableArray<AcademicScheduleProposal>? incoming,
        ImmutableArray<string>? reviewed = null)
    {
        if (incoming is not { IsDefaultOrEmpty: false } && reviewed is not { IsDefaultOrEmpty: false }) return previous;
        var known = new HashSet<string>(reviewed ?? [], StringComparer.Ordinal);
        var pending = (previous ?? []).Concat(incoming ?? []).Where(proposal => known.Add(proposal.Id)).ToImmutableArray();
        if (pending.IsEmpty) return null;
        return previous is { } original && pending.SequenceEqual(original) ? original : pending;
    }

    private static AcademicCandidate MergeProposalReview(AcademicItem original, AcademicCandidate value,
        AcademicCandidate incoming) => value with
    {
        ScheduleProposals = MergeScheduleProposals(original.Value.ScheduleProposals, incoming.ScheduleProposals,
            original.ReviewedScheduleProposalIds)
    };

    private static AcademicCandidate RetainUserSchedule(AcademicItem original, AcademicCandidate value, AcademicSource message)
    {
        if (original.UserConfirmedScheduleSource is not { } confirmed ||
            !SameSource(confirmed, message) && !original.Sources.Any(known => SameSource(known, message))) return value;
        var saved = original.Value;
        return value with { Title = saved.Title, DisplayTitle = saved.DisplayTitle, SubjectEvidence = saved.SubjectEvidence,
            Date = saved.Date, Time = saved.Time, EndTime = saved.EndTime, Location = saved.Location,
            DateOptions = saved.DateOptions, DateRole = saved.DateRole, UnrepresentableRange = saved.UnrepresentableRange,
            ScheduleWording = saved.ScheduleWording, ScheduleEvidence = saved.ScheduleEvidence, LocationEvidence = saved.LocationEvidence };

        static bool SameSource(AcademicSource left, AcademicSource right) =>
            left.GroupId == right.GroupId && left.MessageId == right.MessageId;
    }

    private static AcademicCandidate IncludeConflictingSchedules(AcademicCandidate original, AcademicCandidate incoming,
        AcademicSource source)
    {
        if (!CompatibleRegistrationSubjects(original.Registration, incoming.Registration))
            return incoming with { ScheduleProposals = null };
        var added = ImmutableArray.CreateBuilder<AcademicScheduleProposal>();
        if (PrimaryScheduleConflicts(original, incoming) && (incoming.Date is not null || incoming.Time is not null ||
                !string.IsNullOrWhiteSpace(incoming.Location)) && !string.IsNullOrWhiteSpace(incoming.Evidence))
        {
            var fields = AcademicScheduleProposalConflict.Compare(original.Date, original.Time, original.EndTime,
                original.Location, incoming.Date, incoming.Time, incoming.EndTime,
                ModelReportsLocationConflict(original.Location, incoming.Location, incoming.ConflictingSavedLocation)
                    ? incoming.Location : null);
            var reason = ConflictReason(fields, original.DateOptions is not null ? "日期选项" :
                original.UnrepresentableRange is not null ? "日期或时段范围" : "日期或时间");
            added.Add(new(false, incoming.DisplayTitle ?? incoming.Title, incoming.Date, incoming.Time, incoming.EndTime,
                incoming.Location, incoming.ScheduleEvidence ?? incoming.LocationEvidence ?? new(source, incoming.Evidence), reason)
                { DateRole = incoming.DateRole, LocationEvidence = incoming.LocationEvidence });
        }
        if (original.Registration is { } prior && incoming.Registration is { } registration)
        {
            var old = prior.GetSessions();
            var next = registration.GetSessions();
            var matches = MatchRegistrationSessions(prior, registration);
            for (var index = 0; index < next.Count; index++)
            {
                var session = next[index];
                if (matches[index] is { } match && SessionSchedulesConflict(old[match], session))
                {
                    var saved = old[match];
                    var fields = AcademicScheduleProposalConflict.Compare(saved.Date, saved.Time, saved.EndTime,
                        saved.Location, session.Date, session.Time, session.EndTime, session.Location);
                    added.Add(new(true, session.Title ?? registration.ActivityTitle, session.Date, session.Time, session.EndTime,
                        session.Location, session.Evidence, ConflictReason(fields, "日期或时间"))
                        { LocationEvidence = session.LocationEvidence });
                }
            }
        }
        return added.Count == 0 ? incoming : incoming with
        { ScheduleProposals = MergeScheduleProposals(incoming.ScheduleProposals, added.ToImmutable()) };

        static string ConflictReason(IReadOnlyList<string> fields, string fallback) =>
            $"与已有安排的{(fields.Count > 0 ? string.Join("、", fields) : fallback)}不同，请对照来源。";
    }

    private static AcademicCandidate ScopeScheduleProposals(AcademicCandidate value, IReadOnlySet<string> groups)
    {
        if (value.ScheduleProposals is not { IsDefaultOrEmpty: false } pending ||
            pending.All(Visible)) return value;
        var visible = pending.Where(Visible).ToImmutableArray();
        return value with { ScheduleProposals = visible.IsEmpty ? null : visible };

        bool Visible(AcademicScheduleProposal proposal) => groups.Contains(proposal.Evidence.Source.GroupId) &&
            (proposal.LocationEvidence is not { } location || groups.Contains(location.Source.GroupId));
    }
}
