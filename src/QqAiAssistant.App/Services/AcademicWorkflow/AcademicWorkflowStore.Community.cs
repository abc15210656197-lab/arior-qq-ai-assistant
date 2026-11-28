using System.Collections.Immutable;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private const int CurrentCommunityCoverageVersion = 1;
    internal const string CommunityChangeReviewReason = "其他群提到这项安排有变更或取消；原事项未改动，请核对后决定。";

    internal void SetCommunityScope(IReadOnlyCollection<string> groupIds, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        var groups = groupIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (groups.Length > MaximumAuthorizedGroups || groups.Any(group => !ValidCommunityGroupId(group)) || now == default)
            throw new ArgumentException("Invalid community group scope.", nameof(groupIds));
        lock (_sync)
        {
            if (groups.Any(IsAuthorized) || groups.Length > 0 && !CanSendToCurrentRecipient)
                throw new InvalidOperationException("Community groups must be authorized separately from the live academic groups.");
            if (_state.CommunityGroupIds.SequenceEqual(groups, StringComparer.Ordinal)) return;
            var expands = groups.Any(group => !_state.CommunityGroupIds.Contains(group, StringComparer.Ordinal));
            var firstAuthorization = _state.CommunityAuthorizationVersion == 0;
            var firstThrough = firstAuthorization ? now.ToUniversalTime().AddDays(-7) : now.ToUniversalTime();
            Persist(_state with
            {
                CommunityGroupIds = groups,
                CommunityThroughUtc = groups.Length == 0 ? null : expands ? firstThrough : _state.CommunityThroughUtc,
                CommunityAuthorizationVersion = _state.CommunityAuthorizationVersion + 1,
                CommunityCoverageVersion = firstAuthorization ? CurrentCommunityCoverageVersion : _state.CommunityCoverageVersion
            });
        }
    }

    internal (DateTimeOffset? Cursor, DateTimeOffset? LastStarted, int IntervalMinutes) ReadCommunitySchedule(DateTimeOffset now)
    {
        lock (_sync)
        {
            var cursor = PrepareCommunityCursor(now);
            var lastStarted = _state.CommunityLastStartedAuthorization == _state.CommunityAuthorizationVersion
                ? _state.CommunityLastStartedUtc : null;
            return (cursor, lastStarted, (_state.Learning?.Settings ?? new()).CommunitySummaryIntervalMinutes);
        }
    }

    internal bool TryMarkCommunityStarted(long authorization, DateTimeOffset cursor, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient || _state.CommunityAuthorizationVersion != authorization ||
                _state.CommunityThroughUtc != cursor || now <= cursor) return false;
            Persist(_state with { CommunityLastStartedUtc = now.ToUniversalTime(), CommunityLastStartedAuthorization = authorization });
            return true;
        }
    }

    internal DateTimeOffset? PrepareCommunityCursor(DateTimeOffset now)
    {
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient || _state.CommunityThroughUtc is not { } cursor) return null;
            if (_state.CommunityCoverageVersion == CurrentCommunityCoverageVersion) return cursor;

            // Older releases advanced a shared cursor after reading only the last three hours.
            var lookback = now.ToUniversalTime().AddDays(-7);
            if (lookback < cursor) cursor = lookback;
            Persist(_state with
            {
                CommunityThroughUtc = cursor,
                CommunityAuthorizationVersion = _state.CommunityAuthorizationVersion + 1,
                CommunityCoverageVersion = CurrentCommunityCoverageVersion
            });
            return cursor;
        }
    }

    internal bool TryApplyCommunityBatch(long expectedAuthorizationVersion, DateTimeOffset expectedThroughUtc,
        DateTimeOffset throughUtc, IReadOnlyList<(AcademicSource Source, IReadOnlyList<AcademicCandidate> Candidates)> results,
        IReadOnlyList<AcademicNotice>? learningNotices = null, bool advanceCursor = true)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (expectedThroughUtc == default || throughUtc <= expectedThroughUtc)
            throw new ArgumentOutOfRangeException(nameof(throughUtc));
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient || _state.CommunityGroupIds.Length == 0 ||
                _state.CommunityAuthorizationVersion != expectedAuthorizationVersion ||
                _state.CommunityThroughUtc != expectedThroughUtc)
                return false;

            var allowed = _state.CommunityGroupIds.ToHashSet(StringComparer.Ordinal);
            var items = _state.Items.ToList();
            var recorded = items.SelectMany(item => item.Sources).Where(source => source.IsCommunity)
                .Select(source => (source.GroupId, source.MessageId)).ToHashSet();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (source, candidates) in results.OrderBy(result => result.Source.SentAtUtc)
                         .ThenBy(result => result.Source.MessageId, StringComparer.Ordinal))
            {
                ValidateSource(source);
                if (!allowed.Contains(source.GroupId) || IsAuthorized(source.GroupId) ||
                    source.SentAtUtc < expectedThroughUtc || source.SentAtUtc >= throughUtc ||
                    !seen.Add(source.MessageId) || candidates.Count > MaximumResultsPerMessage)
                    throw new ArgumentException("A community source is outside the authorized batch.", nameof(results));
                if (recorded.Contains((source.GroupId, source.MessageId))) continue;
                foreach (var candidate in candidates)
                {
                    ValidateCandidate(candidate, requireEvidence: true);
                    if (CandidateScheduleEvidence(candidate).Any(schedule => !IsBoundCommunityScheduleEvidence(source, schedule,
                            learningNotices, throughUtc, allowOwnQuote: candidate.Registration?.GetSessions().Any(leg => leg.Evidence == schedule) == true ||
                                candidate.ScheduleProposals?.Any(proposal => proposal.Evidence == schedule) == true ||
                                candidate.ScheduleEvidence == schedule || candidate.LocationEvidence == schedule ||
                                candidate.Registration?.GetSessions().Any(leg => leg.LocationEvidence == schedule) == true ||
                                CardTextEvidence(candidate).Contains(schedule))))
                        throw new ArgumentException("Community schedule evidence must be bound to this notice within its authorized group and time.", nameof(results));
                    // Leads from other groups are shown as leads (marked as other-group sources), not as confirmations
                    // to perform; only a real doubt the model or a local rule raised puts one in review. A claim that
                    // some arrangement changed or was cancelled never edits that arrangement, so it is a real doubt.
                    var pending = MarkCommunityCardText(candidate) with
                    {
                        TargetItemId = null,
                        SubjectEvidence = candidate.SubjectEvidence is { } subject
                            ? subject with { Source = subject.Source with { IsCommunity = true } } : null,
                        ScheduleEvidence = candidate.ScheduleEvidence is { } evidence
                            ? evidence with { Source = evidence.Source with { IsCommunity = true } } : null,
                        LocationEvidence = candidate.LocationEvidence is { } venue
                            ? venue with { Source = venue.Source with { IsCommunity = true } } : null,
                        Registration = MarkCommunityRegistration(candidate.Registration),
                        ScheduleProposals = candidate.ScheduleProposals?.Select(proposal => proposal with
                        {
                            Evidence = proposal.Evidence with { Source = proposal.Evidence.Source with { IsCommunity = true } },
                            LocationEvidence = proposal.LocationEvidence is { } place
                                ? place with { Source = place.Source with { IsCommunity = true } } : null
                        }).ToImmutableArray()
                    };
                    if (pending.Change != AcademicChange.Create && !pending.NeedsReview)
                        pending = pending.RequireReview(CommunityChangeReviewReason);
                    IntegrateCommunity(items, new(NewId(), pending, pending.NeedsReview ? AcademicItemStatus.Review : AcademicItemStatus.Active,
                        [source with { IsCommunity = true }]));
                }
            }
            var successfulNotices = learningNotices?.Where(notice => allowed.Contains(notice.Source.GroupId) &&
                !IsAuthorized(notice.Source.GroupId) && notice.Source.SentAtUtc >= expectedThroughUtc &&
                notice.Source.SentAtUtc < throughUtc).Select(notice => notice with
                { Source = notice.Source with { IsCommunity = true } }).ToArray();
            var learnedResults = results.ToDictionary(result => result.Source.MessageId, result => result.Candidates, StringComparer.Ordinal);
            // A successful extraction may correctly produce no item while still supplying useful background.
            foreach (var notice in successfulNotices ?? []) learnedResults.TryAdd(notice.Source.MessageId, []);
            Persist(WithLearningSummaries(WithSuccessfulCommunityAttempts(_state with { Items = items.ToArray(),
                CommunityThroughUtc = advanceCursor ? throughUtc.ToUniversalTime() : _state.CommunityThroughUtc }, results.Select(result => result.Source)),
                successfulNotices, learnedResults, DateTimeOffset.UtcNow));
            return true;
        }
    }

    /// <summary>
    /// Applies an explicitly re-run community ledger batch without moving <see cref="AcademicWorkflowState.CommunityThroughUtc"/>,
    /// allowing previously digested historical messages of that authorized community group to be re-extracted cleanly.
    /// </summary>
    internal bool TryApplyCommunityRetryBatch(long expectedAuthorizationVersion, string groupId, DateTimeOffset throughUtc,
        IReadOnlyList<(AcademicSource Source, IReadOnlyList<AcademicCandidate> Candidates)> results,
        IReadOnlyList<AcademicNotice>? learningNotices = null, bool replaceEarlierResults = false)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (!ValidCommunityGroupId(groupId) || throughUtc == default)
            throw new ArgumentException("Invalid community retry batch.", nameof(groupId));
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient || _state.EnabledAtUtc is not { } enabled ||
                _state.CommunityAuthorizationVersion != expectedAuthorizationVersion ||
                !_state.CommunityGroupIds.Contains(groupId, StringComparer.Ordinal) || IsAuthorized(groupId))
                return false;

            var authorizedFrom = enabled.AddDays(-7);
            var items = _state.Items.ToList();
            if (replaceEarlierResults)
            {
                var batch = results.Select(result => result.Source.MessageId).ToHashSet(StringComparer.Ordinal);
                RemoveUntouchedResults(items, saved => saved.IsCommunity && saved.GroupId == groupId && batch.Contains(saved.MessageId));
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (source, candidates) in results.OrderBy(result => result.Source.SentAtUtc)
                         .ThenBy(result => result.Source.MessageId, StringComparer.Ordinal))
            {
                ValidateSource(source);
                if (source.GroupId != groupId || source.SentAtUtc < authorizedFrom || source.SentAtUtc >= throughUtc ||
                    !seen.Add(source.MessageId) || candidates.Count > MaximumResultsPerMessage)
                    throw new ArgumentException("A community retry source is outside the authorized batch.", nameof(results));
                foreach (var candidate in candidates)
                {
                    ValidateCandidate(candidate, requireEvidence: true);
                    if (CandidateScheduleEvidence(candidate).Any(schedule => !IsBoundCommunityScheduleEvidence(source, schedule,
                            learningNotices, throughUtc, allowOwnQuote: candidate.Registration?.GetSessions().Any(leg => leg.Evidence == schedule) == true ||
                                candidate.ScheduleProposals?.Any(proposal => proposal.Evidence == schedule) == true ||
                                candidate.ScheduleEvidence == schedule || candidate.LocationEvidence == schedule ||
                                candidate.Registration?.GetSessions().Any(leg => leg.LocationEvidence == schedule) == true ||
                                CardTextEvidence(candidate).Contains(schedule))))
                        throw new ArgumentException("Community schedule evidence must be bound to this notice within its authorized group and time.", nameof(results));
                    var pending = MarkCommunityCardText(candidate) with
                    {
                        TargetItemId = null,
                        SubjectEvidence = candidate.SubjectEvidence is { } subject
                            ? subject with { Source = subject.Source with { IsCommunity = true } } : null,
                        ScheduleEvidence = candidate.ScheduleEvidence is { } evidence
                            ? evidence with { Source = evidence.Source with { IsCommunity = true } } : null,
                        LocationEvidence = candidate.LocationEvidence is { } venue
                            ? venue with { Source = venue.Source with { IsCommunity = true } } : null,
                        Registration = MarkCommunityRegistration(candidate.Registration),
                        ScheduleProposals = candidate.ScheduleProposals?.Select(proposal => proposal with
                        {
                            Evidence = proposal.Evidence with { Source = proposal.Evidence.Source with { IsCommunity = true } },
                            LocationEvidence = proposal.LocationEvidence is { } place
                                ? place with { Source = place.Source with { IsCommunity = true } } : null
                        }).ToImmutableArray()
                    };
                    if (pending.Change != AcademicChange.Create && !pending.NeedsReview)
                        pending = pending.RequireReview(CommunityChangeReviewReason);
                    IntegrateCommunity(items, new(NewId(), pending, pending.NeedsReview ? AcademicItemStatus.Review : AcademicItemStatus.Active,
                        [source with { IsCommunity = true }]));
                }
            }
            var successfulNotices = learningNotices?.Where(notice => notice.Source.GroupId == groupId &&
                notice.Source.SentAtUtc >= authorizedFrom && notice.Source.SentAtUtc < throughUtc).Select(notice => notice with
                { Source = notice.Source with { IsCommunity = true } }).ToArray();
            var learnedResults = results.ToDictionary(result => result.Source.MessageId, result => result.Candidates, StringComparer.Ordinal);
            foreach (var notice in successfulNotices ?? []) learnedResults.TryAdd(notice.Source.MessageId, []);
            Persist(WithLearningSummaries(WithSuccessfulCommunityAttempts(_state with { Items = items.ToArray() }, results.Select(result => result.Source)),
                successfulNotices, learnedResults, DateTimeOffset.UtcNow));
            return true;
        }
    }

    private bool IsBoundCommunityScheduleEvidence(AcademicSource source, AcademicScheduleEvidence evidence,
        IReadOnlyList<AcademicNotice>? notices, DateTimeOffset throughUtc, bool allowOwnQuote)
    {
        if (_state.EnabledAtUtc is not { } enabled || evidence.Source.GroupId != source.GroupId ||
            evidence.Source.SentAtUtc < enabled.AddDays(-7) || evidence.Source.SentAtUtc >= throughUtc ||
            evidence.LinkedMaterial is null && evidence.Source.SentAtUtc > source.SentAtUtc) return false;
        var notice = notices?.FirstOrDefault(item => item.Source.MessageId == source.MessageId && item.Source.GroupId == source.GroupId &&
            item.Source.SentAtUtc == source.SentAtUtc);
        if (notice is null) return false;
        if (evidence.Source.MessageId == notice.Source.MessageId && evidence.Source.SentAtUtc == notice.Source.SentAtUtc &&
            evidence.LinkedMaterial is null)
            return allowOwnQuote && notice.Text.Contains(evidence.Quote, StringComparison.Ordinal);
        return (evidence.LinkedMaterial is not null || evidence.Source.SentAtUtc < source.SentAtUtc) &&
            notice.Context?.Any(item => item.Source.MessageId == evidence.Source.MessageId &&
                item.Source.GroupId == evidence.Source.GroupId && item.Source.SentAtUtc == evidence.Source.SentAtUtc &&
                item.LinkedMaterial == evidence.LinkedMaterial && !item.IsBackgroundOnlyContext &&
                (evidence.LinkedMaterial is null || item.Source == notice.Source ||
                    item.LinkedMaterialAnchorId == notice.Source.MessageId) &&
                item.Text.Contains(evidence.Quote, StringComparison.Ordinal)) == true;
    }

    private static bool IsCommunityOnly(AcademicItem item) =>
        item.Sources.Count != 0 && item.Sources.All(source => source.IsCommunity);

    private static bool IsOpenForCommunityCorroboration(AcademicItem item) => !item.IsManual && !item.IsCompleted &&
        item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review && item.Value.Change == AcademicChange.Create;

    private void IntegrateCommunity(List<AcademicItem> items, AcademicItem incoming)
    {
        if (WasRemovedFromUnrelated(items, incoming)) return;
        if (TryMergeModelMatchedSource(items, incoming, incoming.Sources[0].SentAtUtc)) return;
        if (incoming.Value.SourceOnly) return;
        incoming = incoming with { Value = incoming.Value with { SameSavedItemId = null } };
        if (items.Any(item => !item.RemovedFromUnrelated && item.Status == AcademicItemStatus.Dismissed &&
            SameCommunityOccurrence(item, incoming))) return;
        var official = items.Where(item => !IsCommunityOnly(item) && item.Sources.Any(source => !source.IsCommunity) &&
            IsOpenForCommunityCorroboration(item) && SameCommunityOccurrence(item, incoming)).Take(2).ToArray();
        if (official is [var match])
        {
            items[items.IndexOf(match)] = match with { Sources = AddCommunityCitations(match.Sources, incoming.Sources),
                Value = MergeProposalReview(match, match.Value, incoming.Value) };
            return;
        }

        var adopted = items.Where(item => item.Status == AcademicItemStatus.Active && IsCommunityOnly(item) &&
            SameCommunityOccurrence(item, incoming)).Take(2).ToArray();
        if (adopted is [var existing])
        {
            items[items.IndexOf(existing)] = MergeCommunityRegistration(existing, incoming);
            return;
        }

        // A completed official item is excluded from live corroboration. A strictly
        // matching community repost still cannot create a second, uncompleted item.
        if (items.Any(item => item.IsCompleted && SameCommunityOccurrence(item, incoming))) return;

        var community = items.Where(item => item.Status == AcademicItemStatus.Review && IsCommunityOnly(item) &&
            (SameCommunityOccurrence(item, incoming) ||
                item.Value.Change == incoming.Value.Change && item.Sources.Any(source => source.GroupId == incoming.Sources[0].GroupId) &&
                SameOccurrence(item, incoming))).Take(2).ToArray();
        if (community is [var duplicate])
            items[items.IndexOf(duplicate)] = MergeCommunityRegistration(duplicate, incoming);
        else items.Add(incoming);
    }

    private static AcademicItem PromoteCommunityCorroboration(List<AcademicItem> items, AcademicItem incoming)
    {
        if (incoming.Value.Change != AcademicChange.Create || !incoming.Sources.Any(source => !source.IsCommunity))
            return incoming;
        // An official notice confirming an open lead takes the lead's place, whether or not it was in review.
        var previous = items.Where(item => IsCommunityOnly(item) &&
            IsOpenForCommunityCorroboration(item) && SameCommunityOccurrence(item, incoming)).Take(2).ToArray();
        if (previous is not [var match] || items.Any(item => !IsCommunityOnly(item) &&
                (SameOccurrence(item, incoming) || IsOpenForCommunityCorroboration(item) && SameCommunityOccurrence(item, incoming))))
            return incoming;
        items.Remove(match);
        return incoming with
        {
            Id = match.Id,
            MarkedUnrelated = match.MarkedUnrelated,
            Disposition = match.Disposition,
            CalendarPlacement = match.CalendarPlacement,
            ReadReturnDisposition = match.ReadReturnDisposition,
            ReadScheduleUpdate = match.ReadScheduleUpdate,
            CalendarCancellations = match.CalendarCancellations,
            PreviousValues = match.PreviousValues,
            Participation = match.Participation,
            ConfirmedRegistrationSessionIds = match.ConfirmedRegistrationSessionIds,
            ReviewedScheduleProposalIds = match.ReviewedScheduleProposalIds,
            UserConfirmedScheduleSource = match.UserConfirmedScheduleSource,
            UserSetPrimaryTime = match.UserSetPrimaryTime,
            UserScheduleUpdates = match.UserScheduleUpdates,
            UserSetPlacementTime = match.UserSetPlacementTime,
            UserTimedSessionIds = match.UserTimedSessionIds,
            StandaloneReview = match.StandaloneReview,
            IsAdopted = match.IsAdopted,
            Value = MergeProposalReview(match, incoming.Value with { LearnedRelevance = null,
                Registration = MergeRegistration(match.Value.Registration, incoming.Value.Registration) }, incoming.Value),
            Sources = AddCommunityCitations(incoming.Sources, match.Sources)
        };
    }

    private static IReadOnlyList<AcademicSource> AddCommunityCitations(IReadOnlyList<AcademicSource> official,
        IReadOnlyList<AcademicSource> community) =>
        official.Concat(community).DistinctBy(source => (source.GroupId, source.MessageId))
            .Take(MaximumSourcesPerItem).ToArray();

    private static AcademicItem MergeCommunityRegistration(AcademicItem stored, AcademicItem incoming) => stored with
    {
        Sources = AddCommunityCitations(stored.Sources, incoming.Sources),
        Value = MergeProposalReview(stored, stored.Value with
            { Registration = MergeRegistration(stored.Value.Registration, incoming.Value.Registration) }, incoming.Value)
    };

    private static bool SameCommunityOccurrence(AcademicItem left, AcademicItem right)
    {
        var prior = left.Value;
        var next = right.Value;
        if (prior.Change != AcademicChange.Create || next.Change != AcademicChange.Create || prior.Kind != next.Kind ||
            !CompatibleRegistrationSubjects(prior.Registration, next.Registration) ||
            RegistrationSchedulesConflict(prior.Registration, next.Registration) ||
            prior.Date != next.Date || prior.Time != next.Time || prior.EndTime != next.EndTime ||
            !prior.DateOptions.GetValueOrDefault().AsSpan().SequenceEqual(next.DateOptions.GetValueOrDefault().AsSpan()) ||
            Normalize(prior.Location) != Normalize(next.Location) || Normalize(prior.Audience) != Normalize(next.Audience))
            return false;
        var quote = Normalize(prior.Evidence);
        var course = Normalize(prior.Course);
        var otherCourse = Normalize(next.Course);
        var otherQuote = Normalize(next.Evidence);
        var title = Normalize(prior.Title);
        var sameCourse = course == otherCourse || course.Length == 0 || otherCourse.Length == 0;
        if (quote.Length >= 16 && quote == otherQuote && sameCourse)
            return true;
        // The same post forwarded to several groups: one reading may quote the whole post and
        // another only the line with the cutoff. A shared title plus a contained quote is one post.
        if (sameCourse && title.Length >= 6 && title == Normalize(next.Title) &&
            Math.Min(quote.Length, otherQuote.Length) >= 16 &&
            (quote.Contains(otherQuote, StringComparison.Ordinal) || otherQuote.Contains(quote, StringComparison.Ordinal)))
            return true;
        return prior.Date is not null && prior.Time is not null && course.Length != 0 && course == otherCourse &&
            title.Length >= 6 && title == Normalize(next.Title);
    }

    private static bool ValidCommunityScope(AcademicWorkflowState state) =>
        state.CommunityGroupIds is not null && state.CommunityGroupIds.Length <= MaximumAuthorizedGroups &&
        state.CommunityGroupIds.All(ValidCommunityGroupId) &&
        state.CommunityGroupIds.Distinct(StringComparer.Ordinal).Count() == state.CommunityGroupIds.Length &&
        !state.CommunityGroupIds.Intersect(state.GroupIds, StringComparer.Ordinal).Any() &&
        state.CommunityAuthorizationVersion >= 0 &&
        state.CommunityCoverageVersion is >= 0 and <= CurrentCommunityCoverageVersion &&
        (state.CommunityGroupIds.Length == 0
            ? state.CommunityThroughUtc is null
            : state.CommunityThroughUtc is { } through && through != default && state.CommunityAuthorizationVersion > 0);

    private static bool ValidCommunityGroupId(string group) =>
        ValidGroupId(group) && !group.StartsWith("qqdm:", StringComparison.OrdinalIgnoreCase);
}
