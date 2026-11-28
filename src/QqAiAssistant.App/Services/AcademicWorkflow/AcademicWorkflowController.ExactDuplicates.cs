using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private AcademicExactDuplicateCatalog? CaptureExactDuplicateCatalog(AcademicWorkflowStore store, bool preview,
        CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(store, _store)) return null;
            var official = _groups.Select(group => group.Id).Where(id => !_ignoredReadingGroups.Contains(id))
                .ToHashSet(StringComparer.Ordinal);
            var community = _communityGroups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
            return store.CaptureExactDuplicateCatalog(official, community, preview);
        }
    }

    private Task<IReadOnlyList<AcademicExactDuplicateMatch>> FindExactDuplicatesAsync(string account,
        AcademicExactDuplicateCatalog catalog, IReadOnlyList<AcademicNotice> batch, CancellationToken token) =>
        FindExactDuplicatesAsync(catalog, batch, source => _session.ReadAcademicExactSource(account, source),
            _session.FingerprintAcademicExactSourceAsync, token);

    internal static async Task<IReadOnlyList<AcademicExactDuplicateMatch>> FindExactDuplicatesAsync(
        AcademicExactDuplicateCatalog catalog, IReadOnlyList<AcademicNotice> batch, Func<AcademicSource, CanonicalMessage?> read,
        Func<CanonicalMessage, string, CancellationToken, Task<AcademicMessageFingerprint?>> fingerprint, CancellationToken token)
    {
        var incoming = new Dictionary<string, List<(AcademicNotice Notice, AcademicMessageFingerprint Fingerprint, string Quote)>>(StringComparer.Ordinal);
        foreach (var notice in batch)
        {
            token.ThrowIfCancellationRequested();
            if (!catalog.Allows(notice.Source) || read(notice.Source) is not { } archived ||
                AcademicMessageFingerprint.NormalizedText(archived) is not { } text ||
                await fingerprint(archived, text, token).ConfigureAwait(false) is not { } identity) continue;
            if (!incoming.TryGetValue(text, out var group)) incoming.Add(text, group = []);
            var quote = archived.VisibleText.Trim();
            if (quote.Length > 4_000) quote = quote[..(char.IsHighSurrogate(quote[3_999]) ? 3_999 : 4_000)];
            group.Add((notice, identity, quote));
        }
        if (incoming.Count == 0) return [];

        var matches = new Dictionary<AcademicSource, (AcademicItem Item, AcademicExactDuplicateMatch Match)>();
        var ambiguous = new HashSet<AcademicSource>();
        var earlierSources = catalog.EligibleItems.SelectMany(item => AcademicWorkflowStore.ExactDuplicateSources(item)
            .Where(catalog.Allows).Select(source => (Item: item, Source: source)))
            .GroupBy(entry => (entry.Source.GroupId, entry.Source.MessageId, entry.Source.SentAtUtc, entry.Source.IsCommunity));
        var newest = batch.Max(notice => notice.Source.SentAtUtc);
        foreach (var group in earlierSources)
        {
            token.ThrowIfCancellationRequested();
            var source = group.First().Source;
            if (source.SentAtUtc >= newest || read(source) is not { } archived ||
                AcademicMessageFingerprint.NormalizedText(archived) is not { } text ||
                !incoming.TryGetValue(text, out var possible)) continue;
            var eligible = possible.Where(entry => !ambiguous.Contains(entry.Notice.Source) &&
                source.SentAtUtc < entry.Notice.Source.SentAtUtc).ToArray();
            if (eligible.Length == 0 || await fingerprint(archived, text, token).ConfigureAwait(false) is not { } identity) continue;
            foreach (var (notice, candidateFingerprint, quote) in eligible)
            {
                if (candidateFingerprint != identity) continue;
                foreach (var (item, earlier) in group)
                {
                    if (matches.TryGetValue(notice.Source, out var current) && current.Item.Id != item.Id)
                    {
                        ambiguous.Add(notice.Source);
                        break;
                    }
                    if (current.Match is null || IsEarlier(earlier, current.Match.EarlierSource))
                        matches[notice.Source] = (item, new(notice, item.Id, earlier, quote));
                }
            }
        }
        return matches.Values.Where(entry => !ambiguous.Contains(entry.Match.Notice.Source) &&
                AcademicWorkflowStore.MayRecordExactDuplicate(catalog, entry.Item, entry.Match.Notice.Source, entry.Match.EarlierSource))
            .Select(entry => entry.Match).ToArray();

        static bool IsEarlier(AcademicSource left, AcademicSource right) => left.SentAtUtc < right.SentAtUtc ||
            left.SentAtUtc == right.SentAtUtc && (StringComparer.Ordinal.Compare(left.GroupId, right.GroupId) < 0 ||
                left.GroupId == right.GroupId && StringComparer.Ordinal.Compare(left.MessageId, right.MessageId) < 0);
    }

    private async Task<IReadOnlySet<string>> SettleCommunityExactDuplicatesAsync(AcademicWorkflowStore store, string account,
        long authorization, IReadOnlyList<AcademicNotice> batch, CancellationToken token)
    {
        if (batch.Count == 0 || CaptureExactDuplicateCatalog(store, preview: false, token) is not { } catalog)
            return new HashSet<string>(StringComparer.Ordinal);
        var started = DateTimeOffset.UtcNow;
        var matches = await FindExactDuplicatesAsync(account, catalog, batch, token).ConfigureAwait(false);
        if (matches.Count == 0) return new HashSet<string>(StringComparer.Ordinal);
        IReadOnlyList<AcademicExactDuplicateMatch> accepted;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(store, _store)) return new HashSet<string>(StringComparer.Ordinal);
            accepted = store.ApplyCommunityExactDuplicates(catalog, matches, authorization, DateTimeOffset.UtcNow);
            RecordExactDuplicateRuns(store, AcademicProcessingRunMode.Community, accepted, started);
        }
        if (accepted.Count > 0) Changed?.Invoke();
        return accepted.Select(match => match.Notice.Source.MessageId).ToHashSet(StringComparer.Ordinal);
    }

    private static void RecordExactDuplicateRuns(AcademicWorkflowStore store, AcademicProcessingRunMode mode,
        IReadOnlyList<AcademicExactDuplicateMatch> accepted, DateTimeOffset started)
    {
        foreach (var group in accepted.GroupBy(match => match.Notice.Source.GroupId))
            foreach (var chunk in group.Chunk(AcademicProcessingLedgerBuilder.MaximumEntriesPerRun))
            {
                var run = AcademicProcessingLedgerBuilder.BuildExactDuplicates(mode, started, DateTimeOffset.UtcNow, chunk);
                try { store.RecordProcessingRun(run); } catch { /* The ledger is diagnostic and cannot undo processing. */ }
            }
    }
}
