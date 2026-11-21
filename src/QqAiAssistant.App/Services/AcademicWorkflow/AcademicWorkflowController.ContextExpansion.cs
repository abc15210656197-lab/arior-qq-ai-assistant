using QqAiAssistant.App.Presentation;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private const string LookupProgressWithRelated = "信息还不完整，正在补查同群历史及已授权相关群…";
    private const string LookupProgressSameGroup = "正在补查这个群的更早消息…";
    private const string LookupProgressLater = "正在查看这条通知之后的补充或更正…";
    // Maximum new archive messages delivered for one notice in a round.
    private const int LookupWindowRows = 128;

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractWithContextExpansionAsync(
        string account, AcademicWorkflowStore store, List<AcademicNotice> notices,
        Func<IReadOnlyList<AcademicNotice>, Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>> extract,
        CancellationToken token, bool includeRelatedGroups = true)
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
        var counters = new AcademicLookupCounters();
        try
        {
            return await AcademicContextExpansion.RunAsync(notices, extract,
                (notice, request, cancellation) => ExpandContextAsync(account, store, notice, request, cancellation,
                    includeRelatedGroups), token,
                limits: notice => AcademicLookupLimits.From(ReadingOptionsFor(notice.Source)), counters: counters).ConfigureAwait(false);
        }
        finally
        {
            // The lookup progress is the main status while it runs; once the extraction ends it must not linger.
            lock (_gate) if (_notice is LookupProgressWithRelated or LookupProgressSameGroup or LookupProgressLater) _notice = null;
            // Closed counts only: messages added (count) over lookup rounds (pages).
            if (counters.Rounds > 0)
                DiagnosticEvents.Record(DiagnosticOperation.AcademicExtraction, DiagnosticOutcome.FinishedAttempt,
                    count: counters.MessagesAdded, pages: counters.Rounds);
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
                !ReferenceEquals(current, expectedStore) || currentAccount != expectedAccount)
                throw new OperationCanceledException("The academic extraction account changed.", token);
            var snapshot = current.Snapshot(false);
            allowed = LearningGroups(current);
            if (!snapshot.Enabled || snapshot.RequiresProviderAuthorization || snapshot.EnabledAtUtc is not { } enabled ||
                !allowed.Contains(notice.Source.GroupId))
                throw new OperationCanceledException("This group's academic reading authorization changed.", token);
            store = current;
            account = currentAccount;
            groups = _groups.Concat(_communityGroups).Where(group => allowed.Contains(group.Id))
                .DistinctBy(group => group.Id, StringComparer.Ordinal).ToArray();
            community = snapshot.CommunityGroupIds.ToHashSet(StringComparer.Ordinal);
            start = enabled.AddDays(-7);
            officialVersion = snapshot.AuthorizationVersion;
            communityVersion = snapshot.CommunityAuthorizationVersion;
        }
        if (notice.Source.SentAtUtc < start)
            throw new OperationCanceledException("The academic notice is outside the current authorization.", token);
        var options = ReadingOptionsFor(notice.Source);
        var allowance = Math.Min(request.RemainingMessages, LookupWindowRows);
        if (allowance <= 0) return null;
        // The authorized start is a floor no rule group setting can lower.
        var earliest = options.EarliestLookup(notice.Source.SentAtUtc, start);
        var now = DateTimeOffset.UtcNow;
        var sent = notice.Source.SentAtUtc;
        var bounds = request.Direction switch
        {
            AcademicLookupDirection.Later => AcademicLookupWindow.Later(options, sent, request.Round, now, request.WindowMinutes),
            AcademicLookupDirection.Search => AcademicLookupWindow.Earlier(options, sent, request.Round, earliest,
                request.WindowMinutes ?? options.MaxMinutesBefore),
            _ => AcademicLookupWindow.Earlier(options, sent, request.Round, earliest, request.WindowMinutes)
        };
        var localOffset = TimeSpan.FromHours(8);
        var coverage = bounds is { } scope
            ? $"本轮允许查询 {scope.Start.ToOffset(localOffset):yyyy-MM-dd HH:mm zzz} 至 {scope.End.ToOffset(localOffset):yyyy-MM-dd HH:mm zzz}，最多返回 {allowance} 条新消息。"
            : "所请求方向在授权时间内没有可查询的区间。";
        var existing = (notice.Context ?? []).Concat(notice.RelatedContext ?? [])
            .Select(item => item.Source.MessageId).ToHashSet(StringComparer.Ordinal);
        SetNotice(request.Direction == AcademicLookupDirection.Later ? LookupProgressLater :
            includeRelatedGroups && request.Direction == AcademicLookupDirection.Search ? LookupProgressWithRelated : LookupProgressSameGroup, true);
        var additions = await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (bounds is not { } interval) return null;
            var anchor = _session.ReadAcademicSource(account, notice.Source);
            if (anchor is null)
            {
                coverage = "本机未找到这条通知的原始归档，未取到所请求的材料。";
                return null;
            }
            if (request.Direction != AcademicLookupDirection.Search)
                return WindowAdditions(account, anchor, notice, request, interval, allowance, existing, token);
            var matches = SearchAdditions(account, anchor, notice, request, groups, community, interval.Start, now,
                includeRelatedGroups, existing, token, out var truncated);
            if (truncated) coverage += "检索结果已截断，尚未覆盖所有匹配记录。";
            return matches;
        }, token).ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(store, _store) || account != _account)
                throw new OperationCanceledException("The academic extraction account changed.", token);
            var current = store.Snapshot(false);
            if (!current.Enabled || current.RequiresProviderAuthorization || !allowed.SetEquals(LearningGroups(store)) ||
                current.AuthorizationVersion != officialVersion || current.CommunityAuthorizationVersion != communityVersion)
                throw new OperationCanceledException("The academic search authorization changed.", token);
        }
        if (additions is not { Length: > 0 }) return notice with { LookupStatus = coverage };
        var fresh = additions.Where(item => !existing.Contains(item.Source.MessageId) && !string.IsNullOrWhiteSpace(item.Text))
            .DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal).Take(allowance).ToArray();
        if (fresh.Length == 0) return notice with { LookupStatus = coverage };
        var context = (notice.Context ?? []).Where(item => !item.IsBackgroundOnlyContext)
            .Concat(fresh.Where(item => item.Source.GroupId == notice.Source.GroupId))
            .Concat(notice.Context ?? []).DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal)
            .Take(AcademicReadingOptions.UnlimitedContextCap).ToArray();
        var related = (notice.RelatedContext ?? [])
            .Concat(fresh.Where(item => item.Source.GroupId != notice.Source.GroupId).Select(item => item with
                { IsBackgroundOnlyContext = true, IsHistoricalReferenceContext = false, IsExpandedContext = false }))
            .DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal).Take(8).ToArray();
        return notice with { Context = context, RelatedContext = related, LookupStatus = coverage };
    }

    // A keyword search of the authorized history before the notice, no earlier than the rule group's lookup limit.
    private AcademicNotice[]? SearchAdditions(string account, CanonicalMessage anchor, AcademicNotice notice,
        AcademicContextExpansionRequest request, AcademicDrawerGroup[] groups, HashSet<string> community,
        DateTimeOffset earliest, DateTimeOffset now, bool includeRelatedGroups, IReadOnlySet<string> existing, CancellationToken token,
        out bool truncated)
    {
        truncated = false;
        if (request.QueryTerms.Count == 0 || earliest >= now) return null;
        var found = _session.SearchAcademicContext(account, anchor, groups, community, request.QueryTerms, earliest, now,
            includeRelatedGroups, token, existing);
        truncated = found.Truncated;
        if (found.Truncated)
            SetNotice("补查已达到本轮检索上限，未找到的信息仍保留待核对；这不表示历史中没有相关通知。", true);
        var topics = LookupTopics(notice, request);
        return found.Hits.Select(hit => new AcademicNotice(hit.Source,
                AcademicNoticeContextSelector.Excerpt(AcademicNoticeContextSelector.PlainText(hit.Message), 2_000, topics) ?? "",
                hit.Message.SenderDisplayName, IsHistoricalReferenceContext:
                    hit.Source.GroupId == notice.Source.GroupId && AcademicHistoricalReference.NeedsLookup(notice.Text),
                IsExpandedContext: hit.Source.GroupId == notice.Source.GroupId)
            {
                LookupRole = AcademicLookupRole.Search,
                IsExcerpt = AcademicNoticeContextSelector.PlainText(hit.Message).Length > 2_000
            }).ToArray();
    }

    // Read the next messages in the chosen direction. A different sender or vocabulary does not make a reply irrelevant.
    private AcademicNotice[]? WindowAdditions(string account, CanonicalMessage anchor, AcademicNotice notice,
        AcademicContextExpansionRequest request, (DateTimeOffset Start, DateTimeOffset End) bounds,
        int allowance, IReadOnlySet<string> existing, CancellationToken token)
    {
        var later = request.Direction == AcademicLookupDirection.Later;
        var role = later ? AcademicLookupRole.Later : AcademicLookupRole.Earlier;
        // Explicit reply references and keyword matches can be arbitrarily far away. Only a row actually
        // consumed in this directional walk can be used as its cursor.
        var previous = notice.Context?.LastOrDefault(item => item.LookupRole == role);
        var cursor = previous is null ? null : _session.ReadAcademicSource(account, previous.Source);
        var rows = _session.ReadAcademicLookupWindow(account, anchor, bounds.Start, bounds.End, later, allowance, token,
            cursor, existing);
        var topics = LookupTopics(notice, request);
        return rows.Select(message => (Message: message, Text: AcademicNoticeContextSelector.PlainText(message)))
            .Select(row =>
            {
                var source = LiveDesktopSession.ToAcademicSource(new(row.Message.MessageId, row.Message.GroupId,
                    row.Message.ServerTimestampUtc, row.Message.SenderId), notice.Source.GroupName) with { IsCommunity = notice.Source.IsCommunity };
                var text = AcademicNoticeContextSelector.Excerpt(row.Text, 2_000, topics) ?? "";
                return new AcademicNotice(source, text, row.Message.SenderDisplayName,
                    IsHistoricalReferenceContext: !later && AcademicHistoricalReference.NeedsLookup(notice.Text),
                    IsExpandedContext: !later)
                {
                    LookupRole = role,
                    IsExcerpt = text.Length != row.Text.Length,
                    ArchiveReplyIds = LiveDesktopSession.AcademicReplyIds(row.Message).ToArray()
                };
            }).ToArray();
    }

    private static HashSet<string> LookupTopics(AcademicNotice notice, AcademicContextExpansionRequest request) =>
        AcademicNoticeContextSelector.Topics(notice.Text).Concat(request.QueryTerms)
            .Where(term => term.Length >= 2).ToHashSet(StringComparer.OrdinalIgnoreCase);
}
