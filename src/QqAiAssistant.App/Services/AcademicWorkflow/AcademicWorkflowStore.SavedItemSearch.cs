using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    internal AcademicNotice SearchAdditionalSavedItems(AcademicNotice notice, IReadOnlyList<string> terms,
        IReadOnlySet<string> visibleAuthorizedGroups, out string status, IReadOnlySet<string>? autoUnrelatedIds = null)
    {
        lock (_sync)
        {
            var authorized = LearningGroups(_state);
            authorized.IntersectWith(visibleAuthorizedGroups);
            if (!CanSendToCurrentRecipient || !authorized.Contains(notice.Source.GroupId))
            {
                status = "当前授权无法查询已存事项。";
                return notice;
            }

            var shown = notice.SavedItemsForComparison.Select(row => row.ItemId).ToHashSet(StringComparer.Ordinal);
            var available = Math.Min(AcademicLookupReply.MaximumExpandItems,
                AcademicExtractionWire.MaximumExpandedSavedItemsPerNotice - notice.ExpandedSavedItems.Count);
            if (available <= 0)
            {
                status = "本条通知可附带的旧卡详情已满，未继续检索。";
                return notice;
            }
            var hits = AuthorizedItemViews(authorized)
                .Where(item => !shown.Contains(item.Id) && IsSavedComparisonItem(item, authorized))
                .Select(item => (Item: item, Score: SavedItemSearchScore(item.Value, terms)))
                .Where(hit => hit.Score > 0)
                .OrderByDescending(hit => hit.Score)
                .ThenByDescending(hit => LatestRelevantDate(hit.Item))
                .ThenBy(hit => hit.Item.Id, StringComparer.Ordinal)
                .Take(available + 1)
                .ToArray();
            var comparisons = notice.SavedItemsForComparison.ToList();
            var snapshots = notice.CatalogSavedItems.ToList();
            var details = notice.ExpandedSavedItems.ToList();
            foreach (var (item, _) in hits.Take(available))
            {
                // Use the full ID to avoid collisions with the current compact catalog's short aliases.
                if (CompactComparisonValue(item, null, authorized, autoUnrelatedIds) is not { } comparison ||
                    BuildSavedItemDetail(item, notice, authorized, autoUnrelatedIds, _state.EnabledAtUtc) is not { } detail)
                    continue;
                comparisons.Add(comparison with { FromHistorySearch = true });
                snapshots.Add(CopyItem(item));
                details.Add(detail);
            }
            var count = details.Count - notice.ExpandedSavedItems.Count;
            status = count == 0 ? "这些检索词未找到其他已授权旧卡，可换词再查。" :
                $"在首轮目录以外检索到 {count} 张已授权旧卡，见 expanded_saved_items。";
            if (hits.Length > available) status += "还有其他匹配项，可缩小检索词。";
            return notice with { SavedItemsForComparison = comparisons, CatalogSavedItems = snapshots, ExpandedSavedItems = details };
        }
    }

    private static int SavedItemSearchScore(AcademicCandidate item, IReadOnlyList<string> terms)
    {
        var score = 0;
        var sessions = item.Registration?.GetSessions();
        foreach (var term in terms)
        {
            if (string.IsNullOrWhiteSpace(term)) continue;
            bool Matches(string? text) => text?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
            if (Matches(item.Title) || Matches(item.DisplayTitle) || Matches(item.Registration?.ActivityTitle) ||
                sessions?.Any(session => Matches(session.Title)) == true)
                score += 2;
            else if (Matches(item.Course) || Matches(item.GroupCourse) || Matches(item.Location) ||
                Matches(item.Evidence) || Matches(item.Details) || sessions?.Any(session => Matches(session.Location)) == true)
                score++;
        }
        return score;
    }
}
