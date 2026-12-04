namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private AcademicItem[]? _exactDuplicateItems;
    private AcademicItem[] _exactDuplicateSaved = [], _exactDuplicatePreview = [];
    private long _exactDuplicateItemRevision;
    private readonly AcademicExactDuplicateIndex _exactDuplicateSavedIndex = new();
    private readonly AcademicExactDuplicateIndex _exactDuplicatePreviewIndex = new();

    internal AcademicExactDuplicateCatalog? CaptureExactDuplicateCatalog(IReadOnlySet<string> availableOfficial,
        IReadOnlySet<string> availableCommunity, bool preview)
    {
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient || _state.EnabledAtUtc is not { } enabled) return null;
            if (!ReferenceEquals(_exactDuplicateItems, _state.Items))
            {
                _exactDuplicateItems = _state.Items;
                _exactDuplicateItemRevision = _state.Revision;
                var eligible = _state.Items.Where(item => item.Timetable is null && item.Sources.Count > 0 &&
                    !item.RemovedFromUnrelated).ToLookup(item => item.Status == AcademicItemStatus.Preview);
                _exactDuplicateSaved = eligible[false].ToArray();
                _exactDuplicatePreview = eligible[true].ToArray();
            }
            return new(_state.Items, preview ? _exactDuplicatePreview : _exactDuplicateSaved,
                _state.GroupIds.Where(availableOfficial.Contains).ToHashSet(StringComparer.Ordinal),
                _state.CommunityGroupIds.Where(availableCommunity.Contains).ToHashSet(StringComparer.Ordinal),
                enabled.AddDays(-7), _state.AuthorizationVersion, _state.CommunityAuthorizationVersion,
                _exactDuplicateItemRevision, _archive.MessageRemovalRevision,
                preview ? _exactDuplicatePreviewIndex : _exactDuplicateSavedIndex);
        }
    }

    internal static IEnumerable<AcademicSource> ExactDuplicateSources(AcademicItem item) => item.Sources
        .Concat((item.PreviousValues ?? []).Select(revision => revision.FollowUp?.Current.Source ?? revision.Source)
            .OfType<AcademicSource>())
        .DistinctBy(SourceIdentity);

    internal static bool MayRecordExactDuplicate(AcademicExactDuplicateCatalog catalog, AcademicItem item,
        AcademicSource incoming, AcademicSource earlier) =>
        catalog.Allows(incoming) && catalog.Allows(earlier) && earlier.SentAtUtc < incoming.SentAtUtc &&
        // An official repost can still upgrade a community lead; the official reader must make that decision.
        (incoming.IsCommunity || item.ContentSources().Any(source => !source.IsCommunity && catalog.Allows(source)));

    internal IReadOnlyList<AcademicExactDuplicateMatch> ApplyOfficialExactDuplicates(AcademicExactDuplicateCatalog catalog,
        IReadOnlyList<AcademicExactDuplicateMatch> matches, IReadOnlyList<AcademicJob> batch, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (matches.Count == 0 || !IsCurrentExactDuplicateCatalog(catalog)) return [];
            var jobs = batch.Where(job => !job.ReplacesEarlierResults && IsCurrentJob(job))
                .ToDictionary(job => SourceIdentity(job.Source));
            var items = _state.Items.ToList();
            var accepted = matches.Where(match => jobs.ContainsKey(SourceIdentity(match.Notice.Source)) &&
                TryRecordExactDuplicate(items, catalog, match, now)).ToArray();
            if (accepted.Length == 0) return [];

            var handled = accepted.ToDictionary(match => match.Notice.Source.MessageId, match => match.Notice.Source.SentAtUtc,
                StringComparer.Ordinal);
            var overflow = Math.Max(0, _processed.Count + handled.Count - MaximumProcessedJobs);
            var removed = _processed.OrderBy(pair => pair.Value).Take(overflow).Select(pair => pair.Key).ToArray();
            Persist(_state with { Items = items.ToArray() }, [], handled, removed, refreshItemDerivedState: false);
            return accepted;
        }
    }

    internal IReadOnlyList<AcademicExactDuplicateMatch> ApplyCommunityExactDuplicates(AcademicExactDuplicateCatalog catalog,
        IReadOnlyList<AcademicExactDuplicateMatch> matches, long authorization, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (matches.Count == 0 || _state.CommunityAuthorizationVersion != authorization ||
                !IsCurrentExactDuplicateCatalog(catalog)) return [];

            var pending = CommunityAttempts().Where(row => !row.InFlight && !row.ManualQueued && !row.ReplacesEarlierResults &&
                !row.Succeeded && !row.AutomaticClosed && !(row.RetryAtUtc > now) && !(row.NotBeforeUtc > now) &&
                AuthorizedCommunityAttempt(row.Source)).Select(row => SourceIdentity(row.Source)).ToHashSet();
            var items = _state.Items.ToList();
            var accepted = matches.Where(match => pending.Contains(SourceIdentity(match.Notice.Source)) &&
                TryRecordExactDuplicate(items, catalog, match, now)).ToArray();
            if (accepted.Length == 0) return [];

            Persist(WithSuccessfulCommunityAttempts(_state with { Items = items.ToArray() },
                accepted.Select(match => match.Notice.Source)), [], NoHandledJobs, [], refreshItemDerivedState: false);
            return accepted;
        }
    }

    private bool IsCurrentExactDuplicateCatalog(AcademicExactDuplicateCatalog catalog) =>
        CanSendToCurrentRecipient && ReferenceEquals(catalog.CapturedItems, _state.Items) &&
        catalog.ArchiveRemovalRevision == _archive.MessageRemovalRevision &&
        catalog.OfficialAuthorization == _state.AuthorizationVersion &&
        catalog.CommunityAuthorization == _state.CommunityAuthorizationVersion;

    private static bool TryRecordExactDuplicate(List<AcademicItem> items, AcademicExactDuplicateCatalog catalog,
        AcademicExactDuplicateMatch match, DateTimeOffset now)
    {
        var index = items.FindIndex(item => item.Id == match.ItemId);
        if (index < 0) return false;
        var item = items[index];
        var source = match.Notice.Source;
        if (!MayRecordExactDuplicate(catalog, item, source, match.EarlierSource) ||
            !ExactDuplicateSources(item).Any(prior => SourceIdentity(prior) == SourceIdentity(match.EarlierSource)) ||
            items.Any(other => other.Id != item.Id && other.Sources.Any(prior => SourceIdentity(prior) == SourceIdentity(source))))
            return false;

        var previous = item.PreviousValues ?? [];
        if (item.Sources.Any(prior => SourceIdentity(prior) == SourceIdentity(source)))
            return previous.Any(revision => revision.IsExactDuplicate && revision.FollowUp is { } repeat &&
                SourceIdentity(repeat.Current.Source) == SourceIdentity(source));

        var revision = new AcademicRevision(item.Value, source, now)
        {
            ExactDuplicateOf = match.EarlierSource,
            FollowUp = new(null, new(source, match.SourceQuote), null, null)
        };
        var sources = item.Sources.Append(match.EarlierSource).Append(source).DistinctBy(SourceIdentity).ToArray();
        items[index] = item with { Sources = sources, PreviousValues = [revision, .. previous] };
        return true;
    }

    private static (string GroupId, string MessageId, DateTimeOffset SentAtUtc, bool IsCommunity) SourceIdentity(AcademicSource source) =>
        (source.GroupId, source.MessageId, source.SentAtUtc, source.IsCommunity);

    private static AcademicRevision[] RetainAcademicRevisions(IEnumerable<AcademicRevision> revisions)
    {
        var ordinaryCount = 0;
        return revisions.Where(revision => revision.IsExactDuplicate || ordinaryCount++ < MaximumRevisionsPerItem).ToArray();
    }

    private AcademicWorkflowState PreserveExactDuplicateSources(AcademicWorkflowState next)
    {
        if (ReferenceEquals(next.Items, _state.Items)) return next;
        AcademicItem[]? changed = null;
        for (var index = 0; index < next.Items.Length; index++)
        {
            var item = next.Items[index];
            if (index < _state.Items.Length && ReferenceEquals(_state.Items[index], item) ||
                item.PreviousValues is not { Count: > 0 } revisions) continue;
            var citations = revisions.Where(revision => revision.ExactDuplicateOf is not null && revision.FollowUp is not null)
                .SelectMany(revision => new[] { revision.ExactDuplicateOf!, revision.FollowUp!.Current.Source });
            var sources = item.Sources.Concat(citations).DistinctBy(SourceIdentity).ToArray();
            if (sources.Length == item.Sources.Count) continue;
            changed ??= next.Items.ToArray();
            changed[index] = item with { Sources = sources };
        }
        return changed is null ? next : next with { Items = changed };
    }
}
