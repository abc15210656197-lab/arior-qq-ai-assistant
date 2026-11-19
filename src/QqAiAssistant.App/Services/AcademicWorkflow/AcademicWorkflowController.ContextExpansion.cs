using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private const string LookupProgressWithRelated = "信息还不完整，正在补查同群历史及已授权相关群…";
    private const string LookupProgressSameGroup = "正在补查这个群的更早消息…";

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractWithContextExpansionAsync(
        string account, AcademicWorkflowStore store, List<AcademicNotice> notices,
        Func<IReadOnlyList<AcademicNotice>, Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>> extract,
        CancellationToken token, bool modelChoosesLookup = false)
    {
        token.ThrowIfCancellationRequested();
        HashSet<string> authorized;
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(store, _store) || account != _account)
                throw new OperationCanceledException("The academic extraction account changed.", token);
            authorized = LearningGroups(store);
        }
        store.AttachSavedItemComparisons(notices, authorized);
        token.ThrowIfCancellationRequested();
        try
        {
            return await AcademicContextExpansion.RunAsync(notices, extract,
                (notice, request, cancellation) => ExpandContextAsync(account, store, notice, request, cancellation,
                    includeRelatedGroups: !modelChoosesLookup), token, modelChoosesLookup).ConfigureAwait(false);
        }
        finally
        {
            // The lookup progress is the main status while it runs; once the extraction ends it must not linger.
            lock (_gate) if (_notice is LookupProgressWithRelated or LookupProgressSameGroup) _notice = null;
        }
    }

    private async Task<AcademicNotice?> ExpandContextAsync(string expectedAccount, AcademicWorkflowStore expectedStore,
        AcademicNotice notice, AcademicContextExpansionRequest request, CancellationToken token, bool includeRelatedGroups)
    {
        AcademicWorkflowStore store;
        string account;
        AcademicDrawerGroup[] groups;
        HashSet<string> allowed;
        HashSet<string> community;
        DateTimeOffset start;
        long officialVersion, communityVersion;
        lock (_gate)
        {
            if (_disposed || _store is not { } current || _account is not { } currentAccount ||
                !ReferenceEquals(current, expectedStore) || currentAccount != expectedAccount) return null;
            var snapshot = current.Snapshot(false);
            allowed = LearningGroups(current);
            if (!snapshot.Enabled || snapshot.RequiresProviderAuthorization || snapshot.EnabledAtUtc is not { } enabled ||
                !allowed.Contains(notice.Source.GroupId)) return null;
            store = current;
            account = currentAccount;
            groups = _groups.Concat(_communityGroups).Where(group => allowed.Contains(group.Id))
                .DistinctBy(group => group.Id, StringComparer.Ordinal).ToArray();
            community = snapshot.CommunityGroupIds.ToHashSet(StringComparer.Ordinal);
            start = enabled.AddDays(-7);
            officialVersion = snapshot.AuthorizationVersion;
            communityVersion = snapshot.CommunityAuthorizationVersion;
        }
        if (notice.Source.SentAtUtc < start) return null;
        SetNotice(includeRelatedGroups ? LookupProgressWithRelated : LookupProgressSameGroup, true);
        var found = await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var anchor = _session.ReadAcademicSource(account, notice.Source);
            return anchor is null ? null : _session.SearchAcademicContext(account, anchor, groups, community,
                request.QueryTerms, start, DateTimeOffset.UtcNow, includeRelatedGroups, token);
        }, token).ConfigureAwait(false);
        if (found is null) return null;
        if (found.Truncated)
            SetNotice("补查已达到本轮检索上限，未找到的信息仍保留待核对；这不表示历史中没有相关通知。", true);
        if (found.Hits.Count == 0) return null;
        lock (_gate)
        {
            var current = store.Snapshot(false);
            if (!ReferenceEquals(store, _store) || account != _account || !allowed.SetEquals(LearningGroups(store)) ||
                current.AuthorizationVersion != officialVersion || current.CommunityAuthorizationVersion != communityVersion)
                throw new OperationCanceledException("The academic search authorization changed.", token);
        }
        var existing = (notice.Context ?? []).Concat(notice.RelatedContext ?? [])
            .Select(item => item.Source.MessageId).ToHashSet(StringComparer.Ordinal);
        var additions = found.Hits.Where(hit => !existing.Contains(hit.Source.MessageId))
            .Select(hit => new AcademicNotice(hit.Source, AcademicNoticeContextSelector.PlainText(hit.Message),
                hit.Message.SenderDisplayName, IsHistoricalReferenceContext:
                    hit.Source.GroupId == notice.Source.GroupId && AcademicHistoricalReference.NeedsLookup(notice.Text),
                IsExpandedContext: hit.Source.GroupId == notice.Source.GroupId))
            .Where(item => !string.IsNullOrWhiteSpace(item.Text)).ToArray();
        if (additions.Length == 0) return null;
        var context = (notice.Context ?? []).Where(item => !item.IsBackgroundOnlyContext)
            .Concat(additions.Where(item => item.Source.GroupId == notice.Source.GroupId))
            .Concat(notice.Context ?? []).DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal)
            .Take(AcademicNoticeExtractor.MaximumContextNotices).ToArray();
        var related = (notice.RelatedContext ?? [])
            .Concat(additions.Where(item => item.Source.GroupId != notice.Source.GroupId).Select(item => item with
                { IsBackgroundOnlyContext = true, IsHistoricalReferenceContext = false, IsExpandedContext = false }))
            .DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal).Take(8).ToArray();
        return notice with { Context = context, RelatedContext = related };
    }
}
