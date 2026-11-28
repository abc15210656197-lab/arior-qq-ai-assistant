namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed record AcademicItemRecheckBatch(AcademicSource Source, IReadOnlyList<AcademicResummaryTarget> Targets,
    long AuthorizationVersion, long CommunityAuthorizationVersion);

internal sealed record AcademicItemRecheckResult(int Updated, int Unmatched, int Conflicted, int Skipped, int Dismissed = 0);

public sealed partial class AcademicWorkflowStore
{
    internal AcademicItemRecheckBatch? GetItemRecheckBatch(string itemId, IReadOnlySet<string> availableGroups, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient || _state.EnabledAtUtc is not { } enabled ||
                _state.Items.FirstOrDefault(item => item.Id == itemId) is not { } selected || !CanRecheckItem(selected)) return null;
            var source = selected.ContentSources().Where(source => source.SentAtUtc >= enabled.AddDays(-7) && source.SentAtUtc < now &&
                    availableGroups.Contains(source.GroupId) && IsRecheckSourceAuthorized(source))
                .OrderBy(source => source.IsCommunity).ThenByDescending(source => source.SentAtUtc).FirstOrDefault();
            if (source is null) return null;
            var sameSource = _state.Items.Where(item => item.ContentSources().Contains(source)).ToArray();
            var targets = sameSource.Where(CanRecheckItem)
                .Select(item => new AcademicResummaryTarget(item, source, sameSource.Length == 1)).ToArray();
            return new(source, targets, _state.AuthorizationVersion, _state.CommunityAuthorizationVersion);
        }
    }

    internal AcademicItemRecheckResult? ApplyItemRecheckBatch(AcademicItemRecheckBatch batch,
        IReadOnlyList<(AcademicResummaryTarget Target, AcademicCandidate? Candidate)> results,
        IReadOnlySet<string> availableGroups, DateTimeOffset now,
        IReadOnlyList<AcademicNotice>? learningNotices = null,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>? learningResults = null, bool allowDismiss = true)
    {
        lock (_sync)
        {
            if (!CanResummarize(batch.AuthorizationVersion) || batch.CommunityAuthorizationVersion != _state.CommunityAuthorizationVersion ||
                !availableGroups.Contains(batch.Source.GroupId) || !IsRecheckSourceAuthorized(batch.Source)) return null;
            if (results.Count != batch.Targets.Count || results.Select(result => result.Target.Original.Id).Distinct().Count() != results.Count ||
                results.Any(result => !batch.Targets.Contains(result.Target) || result.Target.Source != batch.Source))
                throw new ArgumentException("The recheck must contain exactly its original source cohort.", nameof(results));
            var items = _state.Items.ToArray();
            var updated = 0;
            var unmatched = 0;
            var conflicted = 0;
            var skipped = 0;
            var dismissed = 0;
            foreach (var (target, candidate) in results)
            {
                var index = Array.FindIndex(items, item => item.Id == target.Original.Id);
                if (index < 0 || items[index] != target.Original || !CanRecheckItem(items[index]) || !items[index].Sources.Contains(batch.Source))
                { skipped++; continue; }
                // A notice can contain registration and a separate preparation task with the same quoted message.
                // Neither a missing registration nor its sibling is a revision to the saved registration.
                if (target.Original.Value.Registration is { } registration && !MatchesSavedRegistration(registration, candidate?.Registration))
                {
                    unmatched++;
                    continue;
                }
                if (candidate is null)
                {
                    // A recheck started because the user chose to take part only fills in details; it never hides that item.
                    if (allowDismiss && CanDismissBackgroundItem(target, learningResults, explicitlyRechecked: true))
                    {
                        items[index] = items[index] with { Status = AcademicItemStatus.Dismissed };
                        dismissed++;
                    }
                    else unmatched++;
                    continue;
                }
                if (candidate.Kind != target.Original.Value.Kind || candidate.Change != AcademicChange.Create)
                    throw new ArgumentException("A recheck cannot change an item's kind or apply a schedule change.", nameof(results));
                if (CandidateScheduleEvidence(candidate).Any(schedule => schedule.Source.GroupId != batch.Source.GroupId))
                    throw new ArgumentException("A recheck cannot borrow schedule evidence from another group.", nameof(results));
                ValidateCandidate(candidate, requireEvidence: true);
                var original = target.Original;
                var saved = original.Value;
                // An earlier summary may have placed the confirmed occurrence on the primary task.
                // A recheck that identifies the same occurrence as a signup session can restore that distinction.
                if (original.UserConfirmedScheduleSource is null &&
                    saved is { Kind: AcademicItemKind.Task, Registration: null, DateRole: AcademicDateRole.Start, Date: { } day } &&
                    candidate is { DateRole: AcademicDateRole.Deadline, Registration: { } restored } &&
                    restored.GetSessions().Any(session => session.Date == day &&
                        (saved.Time is null || saved.Time == session.Time) &&
                        (saved.EndTime is null || saved.EndTime == session.EndTime)))
                    saved = saved with { Date = null, Time = null, EndTime = null, ScheduleWording = null, ScheduleEvidence = null };
                var conflict = RecheckConflicts(saved, candidate);
                var proposed = conflict ? IncludeConflictingSchedules(target.Original.Value, candidate, batch.Source) : candidate;
                var alreadyReviewed = conflict && !ReferenceEquals(candidate, proposed) &&
                    proposed.ScheduleProposals is { IsDefaultOrEmpty: false } suggestions &&
                    target.Original.ReviewedScheduleProposalIds is { IsDefaultOrEmpty: false } reviewed &&
                    suggestions.All(suggestion => reviewed.Contains(suggestion.Id));
                var value = alreadyReviewed ? target.Original.Value : conflict
                    ? target.Original.Value.RequireReview("新核对结果与已保存的日期、时刻或地点不一致；已保留原安排，请核对后编辑。")
                    : SupplementRecheckedItem(original with { Value = saved }, candidate);
                value = MergeProposalReview(target.Original, RetainUserSchedule(target.Original, value, batch.Source), proposed);
                value = PreserveHistoricalUserTiming(target.Original, value);
                ValidateCandidate(value, requireEvidence: true);
                var status = conflict && !alreadyReviewed || value.NeedsReview
                    ? AcademicItemStatus.Review
                    : !conflict && CompletesMissingRegistrationDeadline(target.Original, candidate)
                        ? AcademicItemStatus.Active : target.Original.Status;
                if (conflict && !alreadyReviewed) conflicted++;
                if (value == items[index].Value && status == items[index].Status) continue;
                items[index] = items[index] with
                {
                    Value = value, Status = status,
                    PreviousValues = (value with { LearnedRelevance = items[index].Value.LearnedRelevance }) == items[index].Value
                        ? items[index].PreviousValues
                        : RetainAcademicRevisions((items[index].PreviousValues ?? []).Prepend(new(items[index].Value, batch.Source, now)))
                };
                updated++;
            }
            // The normal resummary cursor is independent. This explicit action never queues or changes other notices.
            var next = updated + dismissed > 0 ? _state with { Items = items } : _state;
            if (learningNotices is not null && learningResults is not null &&
                learningResults.TryGetValue(batch.Source.MessageId, out var candidates) && skipped < results.Count)
            {
                if (candidates.Count > MaximumResultsPerMessage)
                    throw new ArgumentException("Too many recheck learning candidates.", nameof(learningResults));
                foreach (var candidate in candidates) ValidateCandidate(candidate, requireEvidence: true);
                var notices = learningNotices.Where(notice => notice.Source == batch.Source).ToArray();
                next = WithLearningSummaries(next, notices,
                    new Dictionary<string, IReadOnlyList<AcademicCandidate>>(StringComparer.Ordinal)
                        { [batch.Source.MessageId] = candidates }, now);
            }
            if (next != _state) Persist(next);
            return new(updated, unmatched, conflicted, skipped, dismissed);
        }
    }

    internal bool IsEvidenceSourceAuthorized(AcademicSource source)
    {
        lock (_sync) return IsRecheckSourceAuthorized(source);
    }

    private bool IsRecheckSourceAuthorized(AcademicSource source) =>
        _replaySourceRoles?.Contains((source.GroupId, source.IsCommunity)) ?? (source.IsCommunity
            ? _state.CommunityGroupIds.Contains(source.GroupId, StringComparer.Ordinal) : IsAuthorized(source.GroupId));

    private static bool CanRecheckItem(AcademicItem item) => IsResummaryItem(item) &&
        item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review && item.Timetable is null;

    internal static bool MatchesSavedRegistration(AcademicRegistration original, AcademicRegistration? candidate) =>
        candidate is not null && CompatibleRegistrationSubjects(original, candidate);

    internal static bool RecheckLocationsCompatible(string? first, string? second) =>
        string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second) ||
        Normalize(first) == Normalize(second) ||
        first.Contains(second, StringComparison.Ordinal) || second.Contains(first, StringComparison.Ordinal);

    // A conflict refers to the saved value the model actually compared. A later user edit invalidates that verdict.
    private static bool ModelReportsLocationConflict(string? saved, string? incoming, string? comparedSaved) =>
        !string.IsNullOrWhiteSpace(saved) && !string.IsNullOrWhiteSpace(incoming) &&
        string.Equals(saved, comparedSaved, StringComparison.Ordinal) && !string.Equals(saved, incoming, StringComparison.Ordinal);

    private static bool RecheckConflicts(AcademicCandidate original, AcademicCandidate candidate) =>
        !CompatibleRegistrationSubjects(original.Registration, candidate.Registration) ||
        RegistrationSchedulesConflict(original.Registration, candidate.Registration) || PrimaryScheduleConflicts(original, candidate);

    private static bool PrimaryScheduleConflicts(AcademicCandidate original, AcademicCandidate candidate) =>
        original.Date is { } date && candidate.Date is { } nextDate && date != nextDate ||
        original.Time is { } time && candidate.Time is { } nextTime && time != nextTime ||
        original.EndTime is { } end && candidate.EndTime is { } nextEnd && end != nextEnd ||
        ModelReportsLocationConflict(original.Location, candidate.Location, candidate.ConflictingSavedLocation) ||
        original.DateOptions is { } options && candidate.Date is { } proposedDate && !options.Contains(proposedDate) ||
        original.Date is { } storedDate && candidate.DateOptions is { } proposedOptions && !proposedOptions.Contains(storedDate) ||
        original.DateOptions is { } oldOptions && candidate.DateOptions is { } newOptions && !oldOptions.SequenceEqual(newOptions) ||
        original.UnrepresentableRange is not null && (candidate.Date is not null || candidate.Time is not null) ||
        candidate.UnrepresentableRange is not null && (original.Date is not null || original.Time is not null);

    private static AcademicCandidate SupplementRecheckedItem(AcademicItem item, AcademicCandidate candidate)
    {
        var original = item.Value;
        // A recheck can complete a short venue from an older card without a separate venue citation.
        var location = candidate.Location is { } namedVenue && !string.IsNullOrWhiteSpace(namedVenue) &&
            (string.IsNullOrWhiteSpace(original.Location) ||
                original.LocationEvidence is null && namedVenue.StartsWith(original.Location, StringComparison.Ordinal))
            ? namedVenue : original.Location;
        var date = original.Date ?? candidate.Date;
        var options = date is null ? original.DateOptions ?? candidate.DateOptions : null;
        var range = original.UnrepresentableRange ?? candidate.UnrepresentableRange;
        var time = options is null && range is null ? original.Time ?? candidate.Time : null;
        var wording = time is null && options is null && range is null ? candidate.ScheduleWording ?? original.ScheduleWording : null;
        var scheduleEvidence = candidate.ScheduleEvidence ?? original.ScheduleEvidence;
        var evidence = candidate.Evidence;
        if (wording is not null && !AcademicNoticeExtractor.IsGroundedScheduleWording(wording, evidence) &&
            (scheduleEvidence is null || !AcademicNoticeExtractor.IsGroundedScheduleWording(wording, scheduleEvidence.Quote)))
            evidence = original.Evidence;
        var title = candidate.DisplayTitle ?? (candidate.Title.Length <= 80 ? candidate.Title : original.DisplayTitle);
        if (original.Registration is not null && candidate.Registration is { } matched && candidate.DisplayTitle is null &&
            !Normalize(candidate.Title).Contains(Normalize(matched.ActivityTitle), StringComparison.Ordinal))
        {
            // Model replies may use a bare action caption. The saved activity identifies this item even if an older recheck mislabeled it.
            var named = candidate.Kind == AcademicItemKind.Task ? $"{matched.ActivityTitle}报名" : matched.ActivityTitle;
            title = named.Length <= 80 ? named : null;
        }
        var merged = original with
        {
            DisplayTitle = title,
            SubjectEvidence = candidate.SubjectEvidence ?? (title == (original.DisplayTitle ?? original.Title) ? original.SubjectEvidence : null),
            Evidence = evidence,
            Course = original.Course ?? candidate.Course,
            GroupCourse = candidate.GroupCourse ?? original.GroupCourse,
            // This action extracts the complete notice again. An omitted model summary must not
            // keep an old guess; retain only an old detail that is still directly supported by a quote.
            Details = candidate.Details ?? GroundedRecheckDetails(original, candidate),
            LayeredText = candidate.HasLayeredModelOutput ? candidate.LayeredText : original.LayeredText,
            OriginalDetails = candidate.HasLayeredModelOutput ? candidate.OriginalDetails : original.OriginalDetails,
            LayeredTextEvidence = candidate.HasLayeredModelOutput ? candidate.LayeredTextEvidence : original.LayeredTextEvidence,
            Date = date,
            DateOptions = options,
            Time = time,
            EndTime = time is null ? null : original.EndTime ?? candidate.EndTime,
            Location = location,
            LocationEvidence = location == original.Location
                ? original.LocationEvidence ?? (location == candidate.Location ? candidate.LocationEvidence : null)
                : candidate.LocationEvidence,
            Audience = original.Audience ?? candidate.Audience,
            DateRole = range is null ? candidate.DateRole ?? original.DateRole : null,
            ScheduleWording = wording,
            UnrepresentableRange = range,
            ScheduleEvidence = scheduleEvidence,
            Registration = MergeRegistration(original.Registration, candidate.Registration),
            NeedsReview = candidate.NeedsReview || item.Status == AcademicItemStatus.Review &&
                !CompletesMissingRegistrationDeadline(item, candidate),
            ReviewReason = candidate.ReviewReason,
            ReviewReasonOrigin = candidate.ReviewReasonOrigin,
            PendingModelReason = candidate.PendingModelReason,
            MemoryRelevance = null
        };
        return merged with
        {
            MemoryRelevance = candidate.MemoryRelevance is { } hint &&
                AcademicNoticeRelevance.IsValidMemoryHint(merged, hint) ? hint : null,
            LearnedRelevance = AcademicNoticeRelevance.CarryLearnedHint(merged, original.LearnedRelevance)
        };
    }

    private static bool CompletesMissingRegistrationDeadline(AcademicItem item, AcademicCandidate candidate) =>
        item.Value is { Registration: not null, Date: null, ReviewReasonOrigin: AcademicReviewReasonOrigin.Rule,
            ReviewReason: AcademicNoticeExtractor.UngroundedDateReviewReason } &&
        item.PendingScheduleProposals.Count == 0 &&
        candidate is { Registration: not null, Date: not null, Time: not null, DateRole: AcademicDateRole.Deadline };

    private static string? GroundedRecheckDetails(AcademicCandidate original, AcademicCandidate candidate)
    {
        if (string.IsNullOrWhiteSpace(original.Details)) return null;
        var details = original.Details;
        var currentlyGrounded = candidate.Evidence.Contains(details, StringComparison.Ordinal) ||
            candidate.ScheduleEvidence?.Quote.Contains(details, StringComparison.Ordinal) == true;
        // A previous registration recheck may have quoted another action from the same notice.
        var previouslyGrounded = original.Registration is null && (original.Evidence.Contains(details, StringComparison.Ordinal) ||
            original.ScheduleEvidence?.Quote.Contains(details, StringComparison.Ordinal) == true);
        return currentlyGrounded || previouslyGrounded ? details : null;
    }
}
