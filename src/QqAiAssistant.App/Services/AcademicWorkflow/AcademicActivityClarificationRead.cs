using System.Text;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal static class AcademicActivityClarificationRead
{
    private const int MaximumContextBytes = 48 * 1024;
    private static readonly AsyncLocal<bool> ParallelReread = new();
    internal static bool IsRunningParallelReread => ParallelReread.Value;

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
        Func<AcademicNotice, IReadOnlyList<AcademicCandidate>?, string?> readContext, CancellationToken token,
        int maximumConcurrentTurns = 1)
    {
        token.ThrowIfCancellationRequested();
        var input = notices.ToArray();
        var rereads = new (AcademicNotice? AppliedNotice, AcademicExtractionResult Result)?[input.Length];
        var concurrency = Math.Clamp(maximumConcurrentTurns, 1, 3);
        var previous = ParallelReread.Value;
        ParallelReread.Value = previous || concurrency > 1;
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, input.Length), new ParallelOptions
            {
                MaxDegreeOfParallelism = concurrency,
                CancellationToken = token
            }, async (index, ct) =>
            {
                rereads[index] = await RereadAsync(input[index], ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        finally { ParallelReread.Value = previous; }

        token.ThrowIfCancellationRequested();
        var result = initial;
        for (var index = 0; index < rereads.Length; index++)
        {
            if (rereads[index] is not { } reread) continue;
            if (reread.AppliedNotice is { } applied) notices[index] = applied;
            var merged = AcademicExtractionResult.Merge(result, reread.Result);
            // This reread uses a confirmed personal answer. It consumes no archive lookup round.
            merged.LookupRounds = AcademicExtractionResult.TotalLookupRounds(initial);
            result = merged;
        }
        return result;

        async Task<(AcademicNotice?, AcademicExtractionResult)?> RereadAsync(AcademicNotice notice, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var id = notice.Source.MessageId;
            if (AcademicExtractionResult.FailedNotices(initial).ContainsKey(id) ||
                !initial.TryGetValue(id, out var first) || MatchedActivity(first) is not { } activity) return null;
            var context = readContext(notice, first);
            if (context is null || context == notice.ActivityClarificationContext ||
                Encoding.UTF8.GetByteCount(context) > MaximumContextBytes) return null;

            var scoped = notice with { ActivityClarificationContext = context };
            AcademicExtractionResult reread;
            try
            {
                ct.ThrowIfCancellationRequested();
                var returned = await extract([scoped]).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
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
                return (null, reread);
            }
            return (scoped, reread);
        }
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
