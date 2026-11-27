using System.Text;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal static class AcademicActivityClarificationRead
{
    private const int MaximumContextBytes = 48 * 1024;

    internal static void Attach(List<AcademicNotice> notices,
        Func<AcademicNotice, IReadOnlyList<AcademicCandidate>?, string?> readContext)
    {
        var remaining = MaximumContextBytes;
        for (var index = 0; index < notices.Count; index++)
        {
            var notice = notices[index];
            var context = string.IsNullOrWhiteSpace(notice.Text) ? null : readContext(notice, null);
            var size = Encoding.UTF8.GetByteCount(context ?? "");
            if (size > remaining) context = null;
            else remaining -= size;
            if (context != notice.ActivityClarificationContext)
                notices[index] = notice with { ActivityClarificationContext = context };
        }
    }

    // The first verified read establishes the activity. Only that notice may be reread
    // with the answer. An unrelated candidate or an uncertain identity keeps the first read.
    internal static async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> CompleteAsync(
        List<AcademicNotice> notices, IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> initial,
        Func<IReadOnlyList<AcademicNotice>, Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>> extract,
        Func<AcademicNotice, IReadOnlyList<AcademicCandidate>?, string?> readContext, CancellationToken token)
    {
        var result = initial;
        for (var index = 0; index < notices.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var notice = notices[index];
            var id = notice.Source.MessageId;
            if (AcademicExtractionResult.FailedNotices(initial).ContainsKey(id) ||
                !initial.TryGetValue(id, out var first) || MatchedActivity(first) is not { } activity) continue;
            var context = readContext(notice, first);
            if (context is null || context == notice.ActivityClarificationContext ||
                Encoding.UTF8.GetByteCount(context) > MaximumContextBytes) continue;

            var scoped = notice with { ActivityClarificationContext = context };
            AcademicExtractionResult reread;
            try
            {
                token.ThrowIfCancellationRequested();
                var returned = await extract([scoped]).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                reread = AcademicExtractionResult.Merge(returned, new AcademicExtractionResult());
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                reread = new AcademicExtractionResult { TokenUsage = AcademicNoticeExtractor.ReplyUsage(error) };
            }
            foreach (var other in reread.Keys.Where(key => key != id).ToArray()) reread.Withdraw(other);
            if (reread.Failures.ContainsKey(id) || !reread.TryGetValue(id, out var revised) ||
                (revised.Count > 0 ? MatchedActivity(revised) != activity : AcademicExtractionResult.BackgroundEvidence(reread, id) is null))
            {
                reread.Withdraw(id);
                reread.RawModelOutput = null;
            }
            else notices[index] = scoped;
            var merged = AcademicExtractionResult.Merge(result, reread);
            // This reread uses a confirmed personal answer. It consumes no archive lookup round.
            merged.LookupRounds = AcademicExtractionResult.TotalLookupRounds(initial);
            result = merged;
        }
        return result;
    }

    internal static string? MatchedActivity(IReadOnlyList<AcademicCandidate> candidates)
    {
        if (candidates.Count == 0) return null;
        var first = Target(candidates[0]);
        return first is not null && candidates.All(candidate => !candidate.EvidenceUnverified && Target(candidate) == first)
            ? first : null;

        static string? Target(AcademicCandidate candidate) =>
            candidate.Change == AcademicChange.Create ? candidate.SameSavedItemId : candidate.TargetItemId;
    }
}
