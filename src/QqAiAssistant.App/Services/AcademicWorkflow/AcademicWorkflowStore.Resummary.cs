namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed record AcademicResummaryTarget(AcademicItem Original, AcademicSource Source, bool IsOnlyItemForSource);

internal sealed record AcademicResummaryBatch(IReadOnlyList<AcademicResummaryTarget> Targets, int Pending, int Updated, int Skipped,
    int Rejected = 0);

public sealed partial class AcademicWorkflowStore
{
    // Raise this when extraction returns something existing items lack. 3: the group's course (group_course),
    // which replaced the built-in course list the interface used to read subjects from group names.
    private const int CurrentResummaryVersion = 3;

    internal void StartResummary(long authorizationVersion, bool force = false)
    {
        lock (_sync)
        {
            if (!force && _state.Resummary is { Version: >= CurrentResummaryVersion } || !CanResummarize(authorizationVersion)) return;
            var authorized = _state.GroupIds.ToHashSet(StringComparer.Ordinal);
            var community = _state.CommunityGroupIds.ToHashSet(StringComparer.Ordinal);
            var start = _state.EnabledAtUtc!.Value.AddDays(-7);
            var pending = _state.Items.Where(item => IsResummaryItem(item) &&
                    item.ContentSources().Any(source => source.SentAtUtc >= start &&
                        (source.IsCommunity ? community.Contains(source.GroupId) : authorized.Contains(source.GroupId))))
                .Select(item => item.Id).ToArray();
            // Fix the cohort before new extraction. A later restart cannot replay a committed item.
            Persist(_state with { Resummary = new AcademicResummaryState { Version = CurrentResummaryVersion,
                Remaining = pending, CommunityAuthorizationVersion = _state.CommunityAuthorizationVersion } });
        }
    }

    internal AcademicResummaryBatch GetResummaryBatch(IReadOnlySet<string> allowed, long authorizationVersion, int maximumSources)
    {
        lock (_sync)
        {
            if (!CanResummarize(authorizationVersion) || _state.Resummary is not { } state)
                return new([], 0, 0, 0);
            var remaining = state.Remaining.ToHashSet(StringComparer.Ordinal);
            var start = _state.EnabledAtUtc!.Value.AddDays(-7);
            var available = _state.Items.Where(item => remaining.Contains(item.Id) && IsResummaryItem(item))
                .Select(item => (Item: item, Source: item.ContentSources().OrderBy(source => source.IsCommunity).FirstOrDefault(source =>
                    source.SentAtUtc >= start && allowed.Contains(source.GroupId) &&
                    !(source.IsCommunity ? IsCommunityAttemptPending(source) : _pending.ContainsKey(source.MessageId)) &&
                    IsAuthorizedResummarySource(source, state))))
                .Where(entry => entry.Source is not null).ToArray();
            if (available.Length == 0) return new([], 0, state.Updated, state.Skipped, state.Rejected);

            // The extractor accepts one group per call. Keep every target for a chosen notice in the same batch.
            var group = available[0].Source!.GroupId;
            var selectedIds = available.Where(entry => entry.Source!.GroupId == group)
                .Select(entry => entry.Source!.MessageId).Distinct(StringComparer.Ordinal)
                .Take(maximumSources).ToHashSet(StringComparer.Ordinal);
            var sourceCounts = _state.Items.SelectMany(item => item.Sources.Select(source => (item.Id, source.MessageId)))
                .Where(entry => selectedIds.Contains(entry.MessageId)).Distinct().ToLookup(entry => entry.MessageId, StringComparer.Ordinal);
            var targets = available.Where(entry => entry.Source is { } source && source.GroupId == group && selectedIds.Contains(source.MessageId))
                .Select(entry => new AcademicResummaryTarget(entry.Item, entry.Source!, sourceCounts[entry.Source!.MessageId].Take(2).Count() == 1))
                .ToArray();
            return new(targets, available.Length, state.Updated, state.Skipped, state.Rejected);
        }
    }

    internal IReadOnlyList<AcademicSource> ApplyResummaryBatch(IReadOnlyList<(AcademicResummaryTarget Target, AcademicCandidate? Candidate)> results,
        long authorizationVersion, IReadOnlySet<string>? rejectedSources = null, IReadOnlyList<AcademicNotice>? learningNotices = null,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>? extracted = null)
    {
        lock (_sync)
        {
            if (!CanResummarize(authorizationVersion) || _state.Resummary is not { } state) return [];
            var remaining = state.Remaining.ToHashSet(StringComparer.Ordinal);
            var items = _state.Items.ToArray();
            var indexes = items.Select((item, index) => (item.Id, index)).ToDictionary(entry => entry.Id, entry => entry.index);
            var updated = 0;
            var skipped = 0;
            var rejected = 0;
            var learned = new Dictionary<string, IReadOnlyList<AcademicCandidate>>(StringComparer.Ordinal);
            var acceptedSources = new HashSet<AcademicSource>();
            foreach (var (target, candidate) in results)
            {
                if (!IsAuthorizedResummarySource(target.Source, state) || !remaining.Remove(target.Original.Id)) continue;
                if (rejectedSources?.Contains(target.Source.MessageId) == true)
                {
                    rejected++;
                    skipped++;
                    continue;
                }
                learned.TryAdd(target.Source.MessageId, []);
                if (candidate is not null)
                    learned[target.Source.MessageId] = [.. learned[target.Source.MessageId], candidate];
                if (indexes.TryGetValue(target.Original.Id, out var index) &&
                    items[index] == target.Original && IsResummaryItem(items[index]) && items[index].Sources.Contains(target.Source))
                {
                    acceptedSources.Add(target.Source);
                    if (candidate is null)
                    {
                        if (CanDismissBackgroundItem(target, extracted))
                        {
                            items[index] = items[index] with { Status = AcademicItemStatus.Dismissed };
                            updated++;
                            continue;
                        }
                    }
                    else
                    {
                        if (CandidateScheduleEvidence(candidate).Any(schedule => schedule.Source.GroupId != target.Source.GroupId))
                            throw new ArgumentException("A refreshed schedule cannot use evidence from another group.", nameof(results));
                        var value = MergeResummary(items[index], candidate);
                        var proposed = IncludeConflictingSchedules(items[index].Value, candidate, target.Source);
                        value = MergeProposalReview(items[index], RetainUserSchedule(items[index], value, target.Source), proposed);
                        value = PreserveHistoricalUserTiming(items[index], value);
                        ValidateCandidate(value, requireEvidence: true);
                        if (value != items[index].Value)
                        {
                            items[index] = items[index] with { Value = value };
                            updated++;
                            continue;
                        }
                    }
                }
                skipped++;
            }
            if (updated + skipped == 0) return [];
            Persist(WithLearningSummaries(_state with
            {
                Items = items,
                Resummary = state with { Remaining = state.Remaining.Where(remaining.Contains).ToArray(),
                    Updated = state.Updated + updated, Skipped = state.Skipped + skipped,
                    Rejected = state.Rejected + rejected }
            }, learningNotices, learned, DateTimeOffset.UtcNow));
            return acceptedSources.ToArray();
        }
    }

    private bool CanResummarize(long version) => CanSendToCurrentRecipient && _state.AuthorizationVersion == version;

    private bool IsAuthorizedResummarySource(AcademicSource source, AcademicResummaryState state) => source.IsCommunity
        ? state.CommunityAuthorizationVersion == _state.CommunityAuthorizationVersion &&
            _state.CommunityGroupIds.Contains(source.GroupId, StringComparer.Ordinal)
        : IsAuthorized(source.GroupId);

    private static bool IsResummaryItem(AcademicItem item) => !item.IsManual && !item.IsCompleted &&
        item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review or AcademicItemStatus.Preview &&
        item.Value.Change == AcademicChange.Create && item.Sources.Count != 0;

    private bool CanDismissBackgroundItem(AcademicResummaryTarget target,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>? extracted, bool explicitlyRechecked = false)
    {
        if (extracted is null || !target.IsOnlyItemForSource || target.Original.Sources.Count != 1 || target.Original.Disposition is not null ||
            // Older explicitly accepted official items share the Active status of automatic items.
            !explicitlyRechecked && !target.Source.IsCommunity && target.Original.Status == AcademicItemStatus.Active ||
            target.Original.IsAdopted || target.Original.Timetable is not null || target.Original.TargetItemId is not null ||
            target.Original.PreviousValues is { Count: > 0 } || target.Original.ReviewedScheduleProposalIds is { IsDefaultOrEmpty: false } ||
            target.Original.Value.ScheduleProposals is { IsDefaultOrEmpty: false } ||
            target.Original.Value.SubjectEvidence is not null ||
            target.Original.Value.ScheduleEvidence is { } schedule &&
                (schedule.Source.GroupId != target.Source.GroupId || schedule.Source.MessageId != target.Source.MessageId) ||
            !extracted.TryGetValue(target.Source.MessageId, out var candidates) || candidates.Count != 0 ||
            AcademicExtractionResult.BackgroundEvidence(extracted, target.Source.MessageId) is not { } proof ||
            string.IsNullOrWhiteSpace(proof) || string.IsNullOrWhiteSpace(target.Original.Value.Evidence)) return false;

        var originalQuote = target.Original.Value.Evidence;
        return (originalQuote.Contains(proof, StringComparison.Ordinal) || proof.Contains(originalQuote, StringComparison.Ordinal)) &&
            !_state.Items.Any(item => item.Id != target.Original.Id && item.Sources.Any(source =>
                source.GroupId == target.Source.GroupId && source.MessageId == target.Source.MessageId)) &&
            !ReadProfileKeptItemIds().Contains(target.Original.Id) &&
            !(_state.Feedback ?? []).Any(entry => entry.ItemId == target.Original.Id &&
                entry.Action is AcademicFeedbackAction.Accepted or AcademicFeedbackAction.Edited);
    }

    private static AcademicCandidate MergeResummary(AcademicItem item, AcademicCandidate candidate)
    {
        var original = item.Value;
        // Multiple days can supplement an unset date if the evidence is the same excerpt or a verified widening.
        var widen = candidate.Evidence.Contains(original.Evidence, StringComparison.Ordinal);
        var compatible = original.UnrepresentableRange is null && candidate.DateOptions is { Length: > 1 } proposed && (original.Date is null ||
            item.Status is AcademicItemStatus.Review or AcademicItemStatus.Preview && original.Time is null &&
            proposed.Contains(original.Date.Value));
        var addedOptions = original.DateOptions is null && compatible &&
            (widen || original.Evidence.Contains(candidate.Evidence, StringComparison.Ordinal));
        var dates = addedOptions ? candidate.DateOptions : original.DateOptions;
        var dateRole = (addedOptions ? candidate.DateRole : original.DateRole) ??
            (original.Date is not null && original.Date == candidate.Date || dates is not null
            ? candidate.DateRole : null);
        var title = candidate.DisplayTitle ?? (candidate.SubjectEvidence is not null ? candidate.Title : original.DisplayTitle);
        var merged = original with
        {
            DisplayTitle = title,
            SubjectEvidence = candidate.SubjectEvidence ?? (title == original.DisplayTitle ? original.SubjectEvidence : null),
            GroupCourse = candidate.GroupCourse ?? original.GroupCourse,
            Details = candidate.Details ?? original.Details,
            LayeredText = candidate.HasLayeredModelOutput ? candidate.LayeredText : original.LayeredText,
            OriginalDetails = candidate.HasLayeredModelOutput ? candidate.OriginalDetails : original.OriginalDetails,
            LayeredTextEvidence = candidate.HasLayeredModelOutput ? candidate.LayeredTextEvidence : original.LayeredTextEvidence,
            Date = addedOptions ? null : original.Date,
            DateOptions = dates,
            ScheduleWording = addedOptions ? null : original.ScheduleWording,
            DateRole = dateRole,
            Registration = MergeRegistration(original.Registration, candidate.Registration),
            Evidence = addedOptions && widen ? candidate.Evidence : original.Evidence
        };
        return merged with
        {
            MemoryRelevance = candidate.MemoryRelevance is { } hint &&
                AcademicNoticeRelevance.IsValidMemoryHint(merged, hint) ? hint : null,
            LearnedRelevance = AcademicNoticeRelevance.CarryLearnedHint(merged, original.LearnedRelevance)
        };
    }

    private static bool ValidResummary(AcademicResummaryState? state) => state is null ||
        state.Version >= 0 && state.CommunityAuthorizationVersion >= 0 && state.Remaining is not null && state.Updated >= 0 && state.Skipped >= 0 &&
        state.Rejected >= 0 && state.Rejected <= state.Skipped &&
        (long)state.Remaining.Length + state.Updated + state.Skipped <= MaximumItems &&
        state.Remaining.All(ValidIdentifier) && state.Remaining.Distinct(StringComparer.Ordinal).Count() == state.Remaining.Length;

    private sealed record AcademicResummaryState
    {
        public AcademicResummaryState() { }
        public int Version { get; init; }
        public long CommunityAuthorizationVersion { get; init; }
        public string[] Remaining { get; init; } = [];
        public int Updated { get; init; }
        public int Skipped { get; init; }
        public int Rejected { get; init; }
    }
}
