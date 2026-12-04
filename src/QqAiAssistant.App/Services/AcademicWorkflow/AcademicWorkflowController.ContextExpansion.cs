using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private const string LookupProgressWithRelated = "信息还不完整，正在补查同群历史及已授权相关群…";
    private const string LookupProgressSameGroup = "正在补查这个群的更早消息…";
    private const string LookupProgressLater = "正在查看这条通知之后的补充或更正…";
    private const string LookupProgressSavedItems = "正在按需展开已存日程的详细内容…";

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractWithContextExpansionAsync(
        string account, AcademicWorkflowStore store, List<AcademicNotice> notices,
        Func<IReadOnlyList<AcademicNotice>, Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>> extract,
        CancellationToken token, bool includeRelatedGroups = true, int maximumConcurrentTurns = 1)
    {
        token.ThrowIfCancellationRequested();
        HashSet<string> authorized;
        string readingContext;
        DateTimeOffset? mentionHistoryFrom;
        IReadOnlySet<string>? autoUnrelatedIds = null;
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(store, _store) || account != _account)
                throw new OperationCanceledException("The academic extraction account changed.", token);
            authorized = LearningGroups(store);
            var snapshot = store.Snapshot(includeTimetableItems: false, availableGroupIds: authorized);
            readingContext = _readingRulesContext;
            mentionHistoryFrom = snapshot.Enabled && !snapshot.RequiresProviderAuthorization
                ? snapshot.EnabledAtUtc?.AddDays(-7) : null;
            if (snapshot.Items.Any(item => item.Value.Registration is not null && item.Disposition is null))
            {
                try
                {
                    var profile = PersonalMemoryPolicy.ForRelevance(_workspaceMemory.Text);
                    autoUnrelatedIds = ClassifyVisibleItems(store, snapshot, profile, authorized).Keys.ToHashSet(StringComparer.Ordinal);
                }
                catch (System.IO.InvalidDataException) { /* The drawer also uses the saved disposition when the profile is unavailable. */ }
            }
        }
        if (mentionHistoryFrom is { } from)
        {
            await _session.ResolveAcademicMentionNamesAsync(account, notices, from, IsMentionGroupAuthorized, token)
                .ConfigureAwait(false);
        }
        store.AttachSavedItemComparisons(notices, authorized, autoUnrelatedIds: autoUnrelatedIds);

        bool IsMentionGroupAuthorized(string groupId)
        {
            lock (_gate)
                return !_disposed && ReferenceEquals(store, _store) && account == _account &&
                    readingContext == _readingRulesContext && authorized.Contains(groupId);
        }
        var savedQuestions = store.ReadClarifications(authorized)
            .Where(question => question.Status is AcademicClarificationStatus.Answered or AcademicClarificationStatus.Dismissed).ToArray();
        string? ActivityContext(AcademicNotice notice, IReadOnlyList<AcademicCandidate>? candidates)
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_disposed || !ReferenceEquals(store, _store) || account != _account) throw new OperationCanceledException(token);
                var current = LearningGroups(store);
                current.IntersectWith(authorized);
                return store.BuildActivityClarificationContext(notice, current, candidates, savedQuestions: savedQuestions);
            }
        }
        if (savedQuestions.Length > 0)
            AcademicActivityClarificationRead.Attach(notices, (notice, _) =>
                store.BuildActivityClarificationContext(notice, authorized, savedQuestions: savedQuestions));
        token.ThrowIfCancellationRequested();
        var counters = new AcademicLookupCounters();
        try
        {
            var initial = await AcademicContextExpansion.RunAsync(notices, extract,
                (notice, request, cancellation) => ExpandContextAsync(account, store, notice, request, cancellation,
                    includeRelatedGroups, autoUnrelatedIds), token,
                limits: notice => AcademicLookupLimits.From(ReadingOptionsFor(notice.Source)), counters: counters).ConfigureAwait(false);
            return savedQuestions.Length == 0 ? initial :
                await AcademicActivityClarificationRead.CompleteAsync(notices, initial, extract, ActivityContext, token,
                    maximumConcurrentTurns).ConfigureAwait(false);
        }
        finally
        {
            // The lookup progress is the main status while it runs; once the extraction ends it must not linger.
            lock (_gate) if (_notice is LookupProgressWithRelated or LookupProgressSameGroup or LookupProgressLater or LookupProgressSavedItems) _notice = null;
            // Closed counts only: messages added (count) over lookup rounds (pages).
            if (counters.Rounds > 0)
                DiagnosticEvents.Record(DiagnosticOperation.AcademicExtraction, DiagnosticOutcome.FinishedAttempt,
                    count: counters.MessagesAdded, pages: counters.Rounds);
        }
    }

    private async Task<AcademicNotice?> ExpandContextAsync(string expectedAccount, AcademicWorkflowStore expectedStore,
        AcademicNotice notice, AcademicContextExpansionRequest request, CancellationToken token, bool includeRelatedGroups,
        IReadOnlySet<string>? autoUnrelatedIds)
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

        var updatedNotice = notice;
        string? itemCoverage = null;
        if (request.RequestedExpandItemIds.Count > 0)
        {
            ReportLookupProgress(LookupProgressSavedItems);
            var existingIds = notice.ExpandedSavedItems.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
            var resolved = store.ResolveSavedItemDetails(notice, request.RequestedExpandItemIds, allowed, out var rejectedCount, autoUnrelatedIds);
            var mergedDetails = notice.ExpandedSavedItems.Concat(resolved)
                .DistinctBy(item => item.ItemId, StringComparer.Ordinal)
                .Take(AcademicExtractionWire.MaximumExpandedSavedItemsPerNotice)
                .ToArray();
            var newlyExpanded = mergedDetails.Count(item => !existingIds.Contains(item.ItemId));
            itemCoverage = newlyExpanded > 0
                ? $"本轮已展开 {newlyExpanded} 项已存事项的完整详情（见 expanded_saved_items）。"
                : resolved.Length > 0
                    ? "所请求的已存事项详情此前已展开（见 expanded_saved_items）。"
                    : "未找到可展开的已存事项详情。";
            if (rejectedCount > 0)
                itemCoverage += $"另有 {rejectedCount} 个请求的事项编号未在当前授权目录中找到。";
            updatedNotice = notice with { ExpandedSavedItems = mergedDetails };
        }

        if (request.Direction == AcademicLookupDirection.SavedItems)
        {
            ReportLookupProgress(LookupProgressSavedItems);
            updatedNotice = store.SearchAdditionalSavedItems(updatedNotice, request.QueryTerms, allowed, out var searchStatus, autoUnrelatedIds);
            return updatedNotice with { LookupStatus = itemCoverage + searchStatus };
        }
        if (!request.HasMessageLookup)
            return updatedNotice with { LookupStatus = itemCoverage };

        var options = ReadingOptionsFor(updatedNotice.Source);
        var allowance = request.RemainingMessages;
        if (allowance <= 0) return itemCoverage is null ? null : updatedNotice with { LookupStatus = itemCoverage };
        // The authorized start is a floor no rule group setting can lower.
        var earliest = options.EarliestLookup(updatedNotice.Source.SentAtUtc, start);
        var now = DateTimeOffset.UtcNow;
        var sent = updatedNotice.Source.SentAtUtc;
        var bounds = request.Direction switch
        {
            AcademicLookupDirection.Later => AcademicLookupWindow.Later(options, sent, request.Round, now, request.WindowMinutes),
            AcademicLookupDirection.Search => AcademicLookupWindow.Earlier(options, sent, request.Round, earliest,
                request.WindowMinutes ?? options.MaxMinutesBefore),
            _ => AcademicLookupWindow.Earlier(options, sent, request.Round, earliest, request.WindowMinutes)
        };
        var localOffset = TimeSpan.FromHours(8);
        var coverage = (itemCoverage ?? string.Empty) + (bounds is { } scope
            ? $"本轮允许查询 {scope.Start.ToOffset(localOffset):yyyy-MM-dd HH:mm zzz} 至 {scope.End.ToOffset(localOffset):yyyy-MM-dd HH:mm zzz}，最多返回 {allowance} 条新消息。"
            : "所请求方向在授权时间内没有可查询的区间。");
        var existing = (updatedNotice.Context ?? []).Concat(updatedNotice.RelatedContext ?? [])
            .Select(item => item.Source.MessageId).ToHashSet(StringComparer.Ordinal);
        ReportLookupProgress(request.Direction == AcademicLookupDirection.Later ? LookupProgressLater :
            includeRelatedGroups && request.Direction == AcademicLookupDirection.Search ? LookupProgressWithRelated : LookupProgressSameGroup);
        var additions = await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (bounds is not { } interval) return null;
            var anchor = _session.ReadAcademicSource(account, updatedNotice.Source);
            if (anchor is null)
            {
                coverage = (itemCoverage ?? string.Empty) + "本机未找到这条通知的原始归档，未取到所请求的材料。";
                return null;
            }
            if (request.Direction != AcademicLookupDirection.Search)
            {
                var window = WindowAdditions(account, anchor, updatedNotice, request, interval, allowance, existing, token);
                if (window.Length == allowance) coverage += "已取到本轮允许的条数，所选时段可能还有新消息。";
                return window;
            }
            var matches = SearchAdditions(account, anchor, updatedNotice, request, groups, community, interval.Start, now,
                includeRelatedGroups, allowance, existing, token, out var truncated);
            if (truncated) coverage += "受本轮条数或材料大小限制，可能还有未取回的匹配记录。";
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
        if (additions is not { Length: > 0 }) return updatedNotice with { LookupStatus = coverage };
        var fresh = additions.Where(item => !existing.Contains(item.Source.MessageId) && !string.IsNullOrWhiteSpace(item.Text))
            .DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal).Take(allowance).ToArray();
        if (fresh.Length == 0) return updatedNotice with { LookupStatus = coverage };
        var context = (updatedNotice.Context ?? []).Where(item => !item.IsBackgroundOnlyContext)
            .Concat(fresh.Where(item => item.Source.GroupId == updatedNotice.Source.GroupId))
            .Concat(updatedNotice.Context ?? []).DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal)
            .Take(AcademicReadingOptions.UnlimitedContextCap).ToArray();
        var related = (updatedNotice.RelatedContext ?? [])
            .Concat(fresh.Where(item => item.Source.GroupId != updatedNotice.Source.GroupId).Select(item => item with
                { IsBackgroundOnlyContext = true, IsHistoricalReferenceContext = false, IsExpandedContext = false }))
            .DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal).ToArray();
        return updatedNotice with { Context = context, RelatedContext = related, LookupStatus = coverage };
    }

    // A keyword search of the authorized history before the notice, no earlier than the rule group's lookup limit.
    private AcademicNotice[]? SearchAdditions(string account, CanonicalMessage anchor, AcademicNotice notice,
        AcademicContextExpansionRequest request, AcademicDrawerGroup[] groups, HashSet<string> community,
        DateTimeOffset earliest, DateTimeOffset now, bool includeRelatedGroups, int allowance, IReadOnlySet<string> existing, CancellationToken token,
        out bool truncated)
    {
        truncated = false;
        if (request.QueryTerms.Count == 0 || earliest >= now) return null;
        var found = _session.SearchAcademicContext(account, anchor, groups, community, request.QueryTerms, earliest, now,
            includeRelatedGroups, token, existing, maximumHits: allowance);
        truncated = found.Truncated;
        if (found.Truncated)
            SetNotice("补查已达到本轮检索上限，未找到的信息仍保留待核对；这不表示历史中没有相关通知。", true);
        return found.Hits.Select(hit => new AcademicNotice(hit.Source, AcademicNoticeContextSelector.PlainText(hit.Message),
                hit.Message.SenderDisplayName, IsHistoricalReferenceContext:
                    hit.Source.GroupId == notice.Source.GroupId && AcademicHistoricalReference.NeedsLookup(notice.Text),
                IsExpandedContext: hit.Source.GroupId == notice.Source.GroupId)
            {
                LookupRole = AcademicLookupRole.Search,
                ArchiveReplyIds = LiveDesktopSession.AcademicReplyIds(hit.Message).ToArray()
            }).ToArray();
    }

    // Read the next messages in the chosen direction. A different sender or vocabulary does not make a reply irrelevant.
    private AcademicNotice[] WindowAdditions(string account, CanonicalMessage anchor, AcademicNotice notice,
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
        return rows.Select(message => (Message: message, Text: AcademicNoticeContextSelector.PlainText(message)))
            .Select(row =>
            {
                var source = LiveDesktopSession.ToAcademicSource(new(row.Message.MessageId, row.Message.GroupId,
                    row.Message.ServerTimestampUtc, row.Message.SenderId), notice.Source.GroupName) with { IsCommunity = notice.Source.IsCommunity };
                return new AcademicNotice(source, row.Text, row.Message.SenderDisplayName,
                    IsHistoricalReferenceContext: !later && AcademicHistoricalReference.NeedsLookup(notice.Text),
                    IsExpandedContext: !later)
                {
                    LookupRole = role,
                    ArchiveReplyIds = LiveDesktopSession.AcademicReplyIds(row.Message).ToArray()
                };
            }).ToArray();
    }

    private void ReportLookupProgress(string progress)
    {
        lock (_gate)
        {
            _notice = progress;
            if (_busy) _activeRunStage = progress;
            else if (_communityRun is not null) _communityActiveStage = progress;
            else if (_itemRecheckRun is not null) _recheckActiveStage = progress;
        }
        Changed?.Invoke();
    }

}
