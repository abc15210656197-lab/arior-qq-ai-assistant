using System.Globalization;
using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    /// <summary>
    /// The open fragments shown with this batch, newest first, under request-local aliases f1, f2… Fragments left on a
    /// message that is itself in the batch are not shown: that message is being read again.
    /// </summary>
    private static IReadOnlyDictionary<string, AcademicOpenFragment> OpenFragmentAliases(IEnumerable<AcademicNotice> notices)
    {
        var batch = notices.ToArray();
        var inBatch = batch.Select(notice => notice.Source.MessageId).ToHashSet(StringComparer.Ordinal);
        return batch.SelectMany(notice => notice.OpenFragments.Where(fragment => fragment.Source.GroupId == notice.Source.GroupId))
            .Where(fragment => !inBatch.Contains(fragment.Source.MessageId))
            .DistinctBy(fragment => fragment.Id, StringComparer.Ordinal)
            .OrderByDescending(fragment => fragment.Source.SentAtUtc)
            .Take(AiRequestPolicy.MaximumAcademicOpenFragments)
            .Select((fragment, index) => (Alias: "f" + (index + 1).ToString(CultureInfo.InvariantCulture), fragment))
            .ToDictionary(pair => pair.Alias, pair => pair.fragment, StringComparer.Ordinal);
    }

    private static string SentAtLabel(AcademicSource source)
    {
        var local = source.SentAtUtc.ToOffset(BeijingOffset);
        var weekday = "日一二三四五六"[(int)local.DayOfWeek];
        return FormattableString.Invariant($"{local:yyyy-MM-dd} 周{weekday} {local:HH:mm}");
    }

    /// <summary>
    /// Reads the optional fragment and resolves_fragments of a row. Both are hints: one that does not hold up (a quote
    /// not verbatim in the message, a fragment on a row with items, an unknown alias, a resolve without an item) is
    /// dropped without affecting the row's verified answer.
    /// </summary>
    private static void ReadFragments(AcademicExtractionResult result, Reply row, AcademicNotice notice,
        IReadOnlyList<AcademicCandidate> candidates, IReadOnlyDictionary<string, AcademicOpenFragment> fragments)
    {
        var id = notice.Source.MessageId;
        if (row.Fragment is { } fragment && candidates.Count == 0 && row.Items.Length == 0 &&
            IsText(fragment.Quote, AcademicWorkflowStore.MaximumFragmentQuoteLength, multiline: true) &&
            IsText(fragment.Missing, AcademicWorkflowStore.MaximumFragmentMissingLength))
        {
            var matched = AcademicQuoteGrounding.Find(notice.Text, fragment.Quote!, AcademicWorkflowStore.MaximumFragmentQuoteLength) ??
                (notice.IsImageText
                    ? AcademicQuoteGrounding.FindInRecognizedText(notice.Text, fragment.Quote!, AcademicWorkflowStore.MaximumFragmentQuoteLength)
                    : null);
            if (IsText(matched, AcademicWorkflowStore.MaximumFragmentQuoteLength, multiline: true))
                result.NewFragments[id] = (matched, fragment.Missing!.Trim());
        }
        if (row.ResolvesFragments is { Length: > 0 } aliases && candidates.Count > 0)
        {
            var resolved = aliases.Where(alias => alias is not null && fragments.TryGetValue(alias, out var open) &&
                    open.Source.GroupId == notice.Source.GroupId)
                .Select(alias => fragments[alias!].Id).Distinct(StringComparer.Ordinal).ToArray();
            if (resolved.Length > 0) result.ResolvedFragments[id] = resolved;
        }
    }

    /// <summary>A lookup is an optional retrieval hint; an invalid hint cannot discard the extracted notice.</summary>
    private static void ReadLookup(AcademicExtractionResult result, Reply row, AcademicNotice notice)
    {
        var id = notice.Source.MessageId;
        if (row.Lookup is { ValueKind: not JsonValueKind.Null } value)
        {
            try
            {
                var lookup = value.Deserialize<LookupReply>(JsonOptions);
                if (lookup is not null && AcademicLookupReply.Read(lookup.Complete, lookup.Missing, lookup.Direction, lookup.Terms,
                    () => Rejected(DiagnosticFailure.ExtractionFieldValue), lookup.WindowMinutes, lookup.MaxMessages,
                    lookup.ExpandItems) is { } request)
                {
                    if (request.ExpandItems is { Count: > 0 } rawIds)
                    {
                        var normalized = rawIds.Select(raw => ResolveCatalogItemId(notice, raw) ?? raw)
                            .Distinct(StringComparer.Ordinal).ToArray();
                        request = request with { ExpandItems = normalized };
                    }
                    result.Lookups[id] = request;
                }
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                result.Lookups[id] = new(false, AcademicInformationGap.Reference, null, []);
            }
            return;
        }
        if (row.LookupTerms is not { Length: > 0 } terms) return;
        var legacy = terms.Where(term => IsText(term, AcademicLookupReply.MaximumTermLength))
            .Select(term => term.Trim()).Distinct(StringComparer.Ordinal).Take(AcademicLookupReply.MaximumTerms).ToArray();
        if (legacy.Length > 0)
            result.Lookups[id] = new(false, AcademicInformationGap.Reference, AcademicLookupDirection.Search, legacy);
    }

    private static string AnchorRole(AcademicNotice notice, string role)
    {
        if (notice.IsFileText) return role + (notice.VisualImages.Count == 0
            ? "（这条消息只有群文件，以下为本机读取的文件正文）"
            : "（这条消息只有群文件，以下为读取的文件正文或状态。若本轮另附页面图像，可据页面核对）");
        if (!notice.IsImageText) return role;
        return role + (notice.VisualImages.Count == 0
            ? "（这条消息只有图片，以下仅为本机识别文字，可能有错字或缺漏）"
            : "（这条消息只有图片，以下为识别文字或读取状态。若本轮另附对应原图，可据原图核对）");
    }

    private static string ContextRole(AcademicNotice item)
    {
        var role = item.IsBackgroundOnlyContext ? "同群背景（仅供理解）" :
            item.IsExplicitReplyContext ? "引用回复" :
            item.LookupRole == AcademicLookupRole.Later ? "后续消息（发在本通知之后，须核对是否针对同一事项）" :
            item.IsHistoricalReferenceContext ? "历史安排（须核对本次沿用关系）" :
            item.IsExpandedContext ? "补查的同群历史（须核对事项和本次日期）" : "附近消息";
        role += item.LookupRole switch
        {
            AcademicLookupRole.Earlier => " · 往前补查",
            AcademicLookupRole.Search => " · 检索命中",
            _ => ""
        };
        return item.IsExcerpt ? role + " · 原文过长，已节选" : role;
    }

    private static Dictionary<string, ExistingTarget> AddExistingTargets(string noticeId, AcademicNotice notice,
        Dictionary<string, AcademicNotice> context, List<AiAcademicExistingItem> evidence)
    {
        var targets = new Dictionary<string, ExistingTarget>(StringComparer.Ordinal);
        var legacyCount = 0;
        foreach (var item in (notice.ExistingItems ?? []).DistinctBy(item => item.Id))
        {
            if (legacyCount == AcademicExtractionWire.MaximumExistingItemsPerNotice) break;
            if (item.IsManual && !AcademicWorkflowStore.CanReceiveSourceSchedule(item) || item.IsCompleted || item.Status == AcademicItemStatus.Cancelled ||
                item.Status == AcademicItemStatus.Dismissed && !AcademicWorkflowStore.IsLegacyReadEvent(item) ||
                !IsText(item.Value.Title, 200) || item.Value.Course is { } course && !IsText(course, 150)) continue;
            var source = context.Where(pair => pair.Value.Source.SentAtUtc <= notice.Source.SentAtUtc &&
                    item.Sources.Any(saved => saved.MessageId == pair.Value.Source.MessageId && saved.GroupId == notice.Source.GroupId &&
                        saved.SentAtUtc == pair.Value.Source.SentAtUtc))
                .OrderBy(pair => pair.Value.IsBackgroundOnlyContext).ThenByDescending(pair => pair.Value.IsExplicitReplyContext)
                .FirstOrDefault();
            if (source.Value is null) continue;
            var alias = AcademicExtractionWire.TargetId(++legacyCount);
            targets.Add(alias, new(item, source.Value));
            evidence.Add(new(noticeId, alias, source.Key, item.Value.Title,
                item.Value.Kind switch
                {
                    AcademicItemKind.Task => "task",
                    AcademicItemKind.Notice => "notice",
                    _ => "event"
                }, item.Value.Course, item.Value.Date, item.Value.Time));
        }

        // Unified catalog targeting: any authorized earlier same-group official item shown in saved_items_for_comparison
        // can be targeted directly by its catalog item_id (or short WireId) without pre-loading its old message in Round 1.
        if (!notice.Source.IsCommunity && notice.SavedItemsForComparison.Count > 0)
        {
            var wireByItemId = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var entry in notice.SavedItemsForComparison)
                if (entry.ItemId is { Length: > 0 } entryId)
                    wireByItemId.TryAdd(entryId, entry.WireId);

            foreach (var item in notice.CatalogSavedItems.Concat(notice.ExistingItems ?? []).DistinctBy(item => item.Id, StringComparer.Ordinal))
            {
                if (!wireByItemId.TryGetValue(item.Id, out var wireId)) continue;
                if (item.IsManual && !AcademicWorkflowStore.CanReceiveSourceSchedule(item) || item.IsCompleted ||
                    item.Status is not (AcademicItemStatus.Active or AcademicItemStatus.Review) && !AcademicWorkflowStore.IsLegacyReadEvent(item) ||
                    item.Value.Change != AcademicChange.Create ||
                    !IsText(item.Value.DisplayTitle ?? item.Value.Title, 200))
                    continue;
                var hasEarlierSameGroupOfficialSource = item.Sources.Any(saved =>
                    !saved.IsCommunity && saved.GroupId == notice.Source.GroupId &&
                    (saved.SentAtUtc < notice.Source.SentAtUtc ||
                        saved.SentAtUtc == notice.Source.SentAtUtc &&
                        StringComparer.Ordinal.Compare(saved.MessageId, notice.Source.MessageId) < 0));
                if (!hasEarlierSameGroupOfficialSource) continue;
                var matchedContext = context.Where(pair => pair.Value.Source.SentAtUtc <= notice.Source.SentAtUtc &&
                        item.Sources.Any(saved => saved.MessageId == pair.Value.Source.MessageId &&
                            saved.GroupId == notice.Source.GroupId && saved.SentAtUtc == pair.Value.Source.SentAtUtc))
                    .OrderBy(pair => pair.Value.IsBackgroundOnlyContext)
                    .ThenByDescending(pair => pair.Value.IsExplicitReplyContext)
                    .Select(pair => pair.Value)
                    .FirstOrDefault();
                var target = new ExistingTarget(item, matchedContext);
                targets.TryAdd(item.Id, target);
                if (!string.IsNullOrEmpty(wireId)) targets.TryAdd(wireId, target);
            }
        }
        return targets;
    }

    private sealed record ExistingTarget(AcademicItem Item, AcademicNotice? Source);

    private static bool MatchesTargetTitle(AcademicItem targetItem, string candidateTitle, string groupId) =>
        string.Equals(targetItem.Value.Title, candidateTitle, StringComparison.Ordinal) ||
        AcademicExtractionWire.CleanName(targetItem.Value.Title, 200) is { } cleanedTitle &&
            string.Equals(cleanedTitle, candidateTitle, StringComparison.Ordinal) ||
        AcademicExtractionWire.CleanName(targetItem.Value.DisplayTitle, 180) is { } cleanedDisplay &&
            string.Equals(cleanedDisplay, candidateTitle, StringComparison.Ordinal) ||
        targetItem.IsManual && AcademicWorkflowStore.CanReceiveSourceSchedule(targetItem) &&
            targetItem.PreviousValues?.Any(revision => revision.Source?.GroupId == groupId &&
                (candidateTitle == revision.Value.Title || candidateTitle == revision.Value.DisplayTitle) &&
                AcademicQuoteGrounding.Find(revision.Value.Evidence, candidateTitle, 200) is not null) == true;

    private static string? ResolveCatalogItemId(AcademicNotice notice, string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId)) return null;
        var id = rawId.Trim();
        foreach (var saved in notice.SavedItemsForComparison)
        {
            if (saved.ItemId is null) continue;
            if (string.Equals(saved.WireId, id, StringComparison.Ordinal) ||
                string.Equals(saved.ItemId, id, StringComparison.Ordinal))
                return saved.ItemId;
        }
        return null;
    }

    private static AiEvidence BuildEvidence(string alias, AcademicNotice notice, string role)
    {
        var local = notice.Source.SentAtUtc.ToOffset(BeijingOffset);
        // The weekday is stated so the model need not compute it to resolve "周五" or "下周三".
        var weekday = "日一二三四五六"[(int)local.DayOfWeek];
        var sentAtLabel = FormattableString.Invariant($"发信时间（北京时间） {local:yyyy-MM-dd} 周{weekday} {local:HH:mm}");
        return new(alias, notice.Text, role + " · " + sentAtLabel)
        {
            QqMessageSources = [new(notice.Source.GroupId, notice.Source.GroupName, notice.Source.MessageId)],
            // Who said it: without this the model cannot tell a teacher's instruction from a classmate's remark.
            AcademicSender = AcademicExtractionWire.CleanName(notice.SenderName, AcademicExtractionWire.MaximumSenderLength),
            AcademicQqMentions = notice.QqMentions,
            AcademicLookupStatus = notice.LookupStatus,
            AcademicActivityClarificationContext = notice.ActivityClarificationContext,
            AcademicRepairFeedback = notice.RepairFeedback,
            AcademicRecheckTarget = notice.RecheckTarget,
            AcademicBackgroundGroupId = AcademicExtractionWire.BackgroundGroupId(notice.Source.GroupId),
            AcademicPriorScheduleEvidence = AcademicWorkflowStore.CatalogScheduleEvidence(notice),
            AcademicMessageOrigin = new(notice.Source.MessageId, role, sentAtLabel)
        };
    }
}
