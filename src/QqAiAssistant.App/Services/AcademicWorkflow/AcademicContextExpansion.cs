namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>One optional evidence pass. A failed lookup or supplement never discards a valid first result.</summary>
internal static class AcademicContextExpansion
{
    internal static async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> RunAsync(
        List<AcademicNotice> notices,
        Func<IReadOnlyList<AcademicNotice>, Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>> extract,
        Func<AcademicNotice, AcademicContextExpansionRequest, CancellationToken, Task<AcademicNotice?>> expand,
        CancellationToken token, bool modelChoosesLookup = false)
    {
        var first = await extract(notices).ConfigureAwait(false);
        var supplemental = new List<AcademicNotice>();
        foreach (var notice in notices)
        {
            token.ThrowIfCancellationRequested();
            // Long originals already use chunked extraction; do not replay those chunks as
            // an ostensibly single supplemental call.
            if (notice.Text.Length > AcademicNoticeExtractor.MaximumBatchCharacters / 2) continue;
            var chosen = AcademicExtractionResult.RequestedLookup(first, notice.Source.MessageId);
            var request = modelChoosesLookup ? new(AcademicInformationGap.Reference, chosen) :
                AcademicContextExpansionPolicy.Analyze(notice, first.GetValueOrDefault(notice.Source.MessageId) ?? []);
            string[] questionTerms = modelChoosesLookup ? [] : AcademicExtractionResult.Questions(first)
                .Where(question => question.Source.MessageId == notice.Source.MessageId &&
                    question.Topic is "member_role" or "participation")
                .Select(question => question.SubjectLabel.Trim())
                .Where(label => label.Length is >= 2 and <= AcademicContextExpansionPolicy.MaximumQueryTermLength &&
                    label is not "本人" and not "自己" and not "用户")
                .ToArray();
            if (questionTerms.Length > 0)
                request = new(request.MissingFields | AcademicInformationGap.Subject,
                    request.QueryTerms.Concat(questionTerms).Distinct(StringComparer.Ordinal)
                        .Take(AcademicContextExpansionPolicy.MaximumQueryTerms).ToArray());
            if (!request.ShouldExpand || request.QueryTerms.Count == 0) continue;
            try
            {
                if (await expand(notice, request, token).ConfigureAwait(false) is { } expanded && HasNewEvidence(notice, expanded))
                    supplemental.Add(expanded);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { /* Keep this notice's first validated result when local retrieval is unavailable. */ }
        }
        if (supplemental.Count == 0) return first;
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> second;
        try { second = await extract(supplemental).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return first; }
        token.ThrowIfCancellationRequested();
        var results = AcademicExtractionResult.Merge(first, second);
        foreach (var expanded in supplemental)
        {
            var id = expanded.Source.MessageId;
            if (!second.TryGetValue(id, out var proposed)) continue;
            var accepted = PreserveKnownValues(first.GetValueOrDefault(id) ?? [], proposed);
            results[id] = accepted;
            var index = notices.FindIndex(notice => notice.Source.MessageId == id);
            if (index >= 0) notices[index] = expanded;
        }
        return results;
    }

    private static bool HasNewEvidence(AcademicNotice before, AcademicNotice after)
    {
        var known = (before.Context ?? []).Concat(before.RelatedContext ?? [])
            .Select(item => (item.Source.GroupId, item.Source.MessageId, item.Text)).ToHashSet();
        return (after.Context ?? []).Concat(after.RelatedContext ?? [])
            .Any(item => !known.Contains((item.Source.GroupId, item.Source.MessageId, item.Text)));
    }

    private static IReadOnlyList<AcademicCandidate> PreserveKnownValues(IReadOnlyList<AcademicCandidate> before,
        IReadOnlyList<AcademicCandidate> after)
    {
        if (before.Count == 0) return after;
        if (before.Count != after.Count) return before;
        var selected = new List<AcademicCandidate>();
        var used = new HashSet<int>();
        foreach (var original in before)
        {
            var matches = after.Select((item, index) => (Item: item, Index: index))
                .Where(entry => !used.Contains(entry.Index) && entry.Item.Kind == original.Kind && entry.Item.Change == original.Change &&
                    (entry.Item.Title == original.Title || entry.Item.Evidence == original.Evidence ||
                        original.Evidence.Length >= 8 && entry.Item.Evidence.Contains(original.Evidence, StringComparison.Ordinal) ||
                        entry.Item.Evidence.Length >= 8 && original.Evidence.Contains(entry.Item.Evidence, StringComparison.Ordinal)))
                .Select(entry => (entry.Item, entry.Index, Score:
                    (entry.Item.Title == original.Title ? 4 : 0) +
                    (original.Location is not null && entry.Item.Location == original.Location ? 8 : 0) +
                    (original.Date is not null && entry.Item.Date == original.Date ? 4 : 0)))
                .OrderByDescending(entry => entry.Score).ToArray();
            if (matches.Length == 0 || matches.Length > 1 && matches[0].Score == matches[1].Score) return before;
            var candidate = matches[0].Item;
            used.Add(matches[0].Index);
            var conflicts = original.Date is { } date && candidate.Date is { } otherDate && date != otherDate ||
                original.Time is { } time && candidate.Time is { } otherTime && time != otherTime ||
                original.EndTime is { } end && candidate.EndTime is { } otherEnd && end != otherEnd ||
                original.Location is { } location && candidate.Location is { } otherLocation && location != otherLocation;
            if (conflicts)
                selected.Add(original.RequireReview("补查材料与已核实的安排存在冲突，原安排已保留，请核对来源。"));
            else if (original.Date is not null && candidate.Date is null || original.Time is not null && candidate.Time is null ||
                original.EndTime is not null && candidate.EndTime is null || original.Location is not null && candidate.Location is null)
                selected.Add(original);
            else selected.Add(candidate);
        }
        return selected;
    }
}
