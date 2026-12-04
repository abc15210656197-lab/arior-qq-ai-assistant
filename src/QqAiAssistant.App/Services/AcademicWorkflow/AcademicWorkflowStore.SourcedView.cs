namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    // A merged summary can draw on all its groups. For a partial view, use only separately
    // attributed evidence. Keep raw sources and revisions intact in the stored record.
    private static AcademicItem? ProjectAuthorizedItem(AcademicItem item, IReadOnlySet<string> groups)
    {
        bool Allowed(AcademicSource source) => groups.Contains(source.GroupId);
        bool CandidateAllowed(AcademicCandidate value) => CandidateScheduleEvidence(value).All(evidence => Allowed(evidence.Source));
        var sources = item.Sources.Where(Allowed).ToArray();
        if (sources.Length == 0 && !item.IsManual) return null;
        var history = item.PreviousValues ?? [];
        var scoped = ScopeRegistrationEvidence(item, groups);
        if (sources.Length == item.Sources.Count && !history.Any(r => r.Source is { } old && !Allowed(old) ||
                r.ExactDuplicateOf is { } match && !Allowed(match) ||
                r.FollowUp is { } update && (!Allowed(update.Current.Source) ||
                    update.Previous is { } prior && !Allowed(prior.Source)) ||
                !r.ValueGroupIds.IsDefaultOrEmpty && !r.ValueGroupIds.All(groups.Contains) || !CandidateAllowed(r.Value) ||
                r.ResultValue is { } result && !CandidateAllowed(result)) &&
            CandidateAllowed(item.Value))
            return scoped;

        var original = history.FirstOrDefault(r => !r.IsExactDuplicate && r.ValueGroupIds is { IsDefault: false } inputs &&
            inputs.All(groups.Contains) && (inputs.Length != 0 || item.IsManual) && CandidateAllowed(r.Value));
        var value = scoped.Value;
        var evidence = new List<AcademicScheduleEvidence>();
        if (value.SubjectEvidence is { } named && Allowed(named.Source)) evidence.Add(named);
        foreach (var entry in history)
        {
            if (entry.IsExactDuplicate || entry.FollowUp is not { } update) continue;
            if (update.Previous is { } prior && Allowed(prior.Source)) evidence.Add(prior);
            if (Allowed(update.Current.Source)) evidence.Add(update.Current);
        }
        evidence.AddRange(CandidateScheduleEvidence(value).Where(e => Allowed(e.Source)));
        var citation = evidence.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.Quote));
        var quote = citation?.Quote ?? "";
        var title = evidence.Any(e => e.Quote.Contains(value.Title, StringComparison.Ordinal)) ? value.Title :
            AcademicProcessingLedgerBuilder.CleanSingleLine(quote, 150);
        if (string.IsNullOrWhiteSpace(title)) title = "群消息补充资料";
        var time = value.ScheduleEvidence;
        var venue = value.LocationEvidence;
        var safe = new AcademicCandidate(title, value.Kind, quote,
            Date: time is null ? null : value.Date, Time: time is null ? null : value.Time,
            EndTime: time is null ? null : value.EndTime, DateRole: time is null ? null : value.DateRole,
            Location: venue is null ? null : value.Location, ScheduleEvidence: time)
        {
            SubjectEvidence = citation, LocationEvidence = venue, ScheduleWording = time is null ? null : value.ScheduleWording
        };
        if (original is not null) safe = original.Value;
        // Suggestions are individually attributed, even when the combined summary cannot be shown.
        safe = safe with { ScheduleProposals = value.ScheduleProposals };
        // A user placement can be shown independently of message provenance. A source-derived
        // placement still needs the same time in the authorized projection.
        var keptPlacement = scoped.CalendarPlacement is { } placement && (scoped.UserSetPlacementTime == true ||
            placement.PreserveSourceTiming && placement.Date == safe.Date && placement.Time == safe.Time) ? placement : null;
        var visibleUpdates = history.Where(r => r.FollowUp is { } update && Allowed(update.Current.Source))
            .Select(r => new AcademicRevision(safe, r.FollowUp!.Current.Source, r.ChangedAtUtc)
            {
                FollowUp = new(r.FollowUp.Previous is { } previous && Allowed(previous.Source) ? previous : null,
                    r.FollowUp.Current, null, null),
                ExactDuplicateOf = r.ExactDuplicateOf is { } match && Allowed(match) ? match : null,
                RepostProof = r.ExactDuplicateOf is { } originalSource && Allowed(originalSource) ? r.RepostProof : AcademicRepostProof.None,
                IsDuplicateMatchRestricted = r.IsExactDuplicate && (r.ExactDuplicateOf is null || !Allowed(r.ExactDuplicateOf))
            }).ToArray();
        return new(item.Id, safe, item.Status, sources, item.IsCompleted, item.IsManual,
            PreviousValues: visibleUpdates, IsAdopted: item.IsAdopted)
        {
            IsUpdateHistoryRestricted = true,
            Disposition = item.Disposition, Participation = item.Participation, MarkedUnrelated = item.MarkedUnrelated,
            ConfirmedRegistrationSessionIds = original is null ? null : item.ConfirmedRegistrationSessionIds,
            RemovedFromUnrelated = item.RemovedFromUnrelated, ReadReturnDisposition = item.ReadReturnDisposition,
            ReviewedScheduleProposalIds = scoped.ReviewedScheduleProposalIds,
            CalendarPlacement = keptPlacement,
            UserSetPlacementTime = keptPlacement is null ? null : scoped.UserSetPlacementTime,
            CalendarCancellations = scoped.CalendarCancellations,
            ScopedPrimaryCalendarRemoved = item.PrimaryCalendarCancellationRemoved(),
            RelatedDeclinedRegistrationId = item.RelatedDeclinedRegistrationId
        };
    }

    private IEnumerable<AcademicItem> AuthorizedItemViews(IReadOnlySet<string> groups) =>
        _state.Items.Select(item => ProjectAuthorizedItem(item, groups)).OfType<AcademicItem>();
}
