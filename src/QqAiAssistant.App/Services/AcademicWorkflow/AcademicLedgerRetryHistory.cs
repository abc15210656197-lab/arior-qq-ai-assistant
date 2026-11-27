namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal static class AcademicLedgerRetryHistory
{
    private readonly record struct Source(AcademicProcessingRunMode Mode, string GroupId, string MessageId, DateTimeOffset SentAtUtc);

    /// <summary>Project one account's retained ledger; original attempts remain available for usage accounting.</summary>
    internal static IReadOnlyList<AcademicProcessingRunRecord> VisibleRuns(IReadOnlyList<AcademicProcessingRunRecord> runs)
    {
        if (!runs.Any(HasNoticeFailure)) return runs;
        var succeeded = new Dictionary<Source, DateTimeOffset>();
        foreach (var run in runs)
        {
            if (!IsNoticeRun(run) || run.Status != AcademicProcessingRunStatus.Succeeded) continue;
            foreach (var entry in run.Entries)
            {
                if (entry.Outcome == AcademicProcessingEntryOutcome.Failed) continue;
                var source = new Source(run.Mode, run.GroupId, entry.MessageId, entry.SentAtUtc);
                if (run.FinishedAtUtc > succeeded.GetValueOrDefault(source)) succeeded[source] = run.FinishedAtUtc;
            }
        }
        var latestFailure = new Dictionary<Source, string>();
        var previous = new Dictionary<string, List<AcademicProcessingRunRecord>>(StringComparer.Ordinal);
        var visible = new Dictionary<string, AcademicProcessingRunRecord>(StringComparer.Ordinal);
        foreach (var run in runs.OrderByDescending(run => run.FinishedAtUtc))
        {
            if (!HasNoticeFailure(run))
            {
                visible[run.Id] = run;
                continue;
            }

            var remaining = new List<AcademicProcessingRunEntry>();
            var repeats = new Dictionary<string, List<AcademicProcessingRunEntry>>(StringComparer.Ordinal);
            foreach (var entry in run.Entries)
            {
                var key = new Source(run.Mode, run.GroupId, entry.MessageId, entry.SentAtUtc);
                if (run.Status == AcademicProcessingRunStatus.Succeeded && entry.Outcome != AcademicProcessingEntryOutcome.Failed)
                    remaining.Add(entry);
                else if (succeeded.TryGetValue(key, out var finished) && finished > run.FinishedAtUtc)
                    continue;
                else if (latestFailure.TryGetValue(key, out var owner) && owner != run.Id)
                {
                    if (!repeats.TryGetValue(owner, out var entries)) repeats[owner] = entries = [];
                    entries.Add(entry);
                }
                else
                {
                    latestFailure[key] = run.Id;
                    remaining.Add(entry);
                }
            }
            foreach (var (owner, entries) in repeats)
            {
                if (!previous.TryGetValue(owner, out var history)) previous[owner] = history = [];
                history.Add(run with { Entries = entries.ToArray(), MessageCount = entries.Count });
            }
            if (remaining.Count == run.Entries.Length)
            {
                visible[run.Id] = run;
                continue;
            }
            // Older ledger records can retain fewer previews than the original batch size.
            // A missing source is never evidence of a successful retry.
            var count = run.MessageCount - (run.Entries.Length - remaining.Count);
            if (count > 0 || remaining.Count > 0)
                visible[run.Id] = run with { MessageCount = Math.Max(count, remaining.Count), Entries = remaining.ToArray() };
        }
        return runs.Where(run => visible.ContainsKey(run.Id)).Select(run =>
            previous.TryGetValue(run.Id, out var history)
                ? visible[run.Id] with { PreviousFailedAttempts = history }
                : visible[run.Id]).ToArray();
    }

    internal static AcademicProcessingRunRecord? FindForRetry(IReadOnlyList<AcademicProcessingRunRecord> runs, string runId)
    {
        var run = VisibleRuns(runs).FirstOrDefault(run => run.Id == runId);
        if (run is not { Status: AcademicProcessingRunStatus.Succeeded } || !IsNoticeRun(run)) return run;
        var failed = run.Entries.Where(entry => entry.Outcome == AcademicProcessingEntryOutcome.Failed).ToArray();
        return failed.Length == 0 ? run : run with { Entries = failed, MessageCount = failed.Length };
    }

    private static bool IsNoticeRun(AcademicProcessingRunRecord run) =>
        run.Mode is AcademicProcessingRunMode.Official or AcademicProcessingRunMode.Community;

    private static bool HasNoticeFailure(AcademicProcessingRunRecord run) =>
        IsNoticeRun(run) && (run.Status != AcademicProcessingRunStatus.Succeeded ||
            run.Entries.Any(entry => entry.Outcome == AcademicProcessingEntryOutcome.Failed));
}
