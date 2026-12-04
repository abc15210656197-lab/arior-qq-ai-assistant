namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    internal void RecordProcessingRun(AcademicProcessingRunRecord run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (!ValidProcessingRun(run))
            throw new ArgumentException("Invalid academic processing ledger record.", nameof(run));
        lock (_sync)
        {
            var next = BuildProcessingLedger(_state, run);
            var candidateState = _state with { ProcessingLedger = next };
            // Ledger history is diagnostic; trim oldest runs if needed so it never crowds out academic items.
            var limit = QqAiAssistant.Platform.Windows.Storage.EncryptedMessageArchive.MaximumAcademicWorkflowBytes - 16 * 1024;
            while (next.Length > 1 && System.Text.Encoding.UTF8.GetByteCount(
                System.Text.Json.JsonSerializer.Serialize(candidateState, JsonOptions)) > limit)
            {
                next = next[..^1];
                candidateState = _state with { ProcessingLedger = next };
            }
            Persist(candidateState);
        }
    }

    private static AcademicProcessingRunRecord[] BuildProcessingLedger(AcademicWorkflowState state, AcademicProcessingRunRecord run)
    {
        var existing = state.ProcessingLedger ?? [];
        AcademicProcessingRunRecord[] next;
        if (existing.Length > 0 && CanMergeConsecutiveRateLimit(existing[0], run))
        {
            var prior = existing[0];
            var mergedCount = Math.Min(10_000, Math.Max(1, prior.ConsecutiveRepeatCount) + Math.Max(1, run.ConsecutiveRepeatCount));
            var merged = CopyProcessingRun(run) with
            {
                StartedAtUtc = prior.StartedAtUtc <= run.StartedAtUtc ? prior.StartedAtUtc : run.StartedAtUtc,
                ConsecutiveRepeatCount = mergedCount
            };
            next = new[] { merged }
                .Concat(existing.Skip(1).Where(entry => entry.Id != run.Id))
                .Take(AcademicProcessingLedgerBuilder.MaximumRuns)
                .ToArray();
        }
        else
        {
            next = new[] { CopyProcessingRun(run) }
                .Concat(existing.Where(entry => entry.Id != run.Id))
                .Take(AcademicProcessingLedgerBuilder.MaximumRuns)
                .ToArray();
        }
        return next;
    }

    internal IReadOnlyList<AcademicProcessingRunRecord> ReadProcessingLedger(IReadOnlySet<string>? availableGroupIds = null)
    {
        lock (_sync)
        {
            var runs = _state.ProcessingLedger ?? [];
            return runs.Where(run => run.Mode is AcademicProcessingRunMode.ChatImport or AcademicProcessingRunMode.ChatSummary or AcademicProcessingRunMode.GroupMemory ||
                    availableGroupIds is null || availableGroupIds.Contains(run.GroupId))
                .Select(CopyProcessingRun)
                .ToArray();
        }
    }

    /// <summary>Resolve the retry button against the current ledger, including successes recorded since the drawer opened.</summary>
    internal AcademicProcessingRunRecord? FindProcessingRun(string runId)
    {
        if (!ValidIdentifier(runId)) return null;
        lock (_sync)
        {
            var found = AcademicLedgerRetryHistory.FindForRetry(_state.ProcessingLedger ?? [], runId);
            return found is null ? null : CopyProcessingRun(found);
        }
    }

    internal void ClearProcessingLedger()
    {
        lock (_sync)
        {
            if (_state.ProcessingLedger is not { Length: > 0 }) return;
            Persist(_state with { ProcessingLedger = null });
        }
    }

    /// <summary>
    /// Re-enqueues specific messages from an authorized official group so the user can re-run a batch directly from the ledger.
    /// With <paramref name="replaceEarlierResults"/>, each message's earlier untouched results are replaced when it is applied.
    /// </summary>
    internal int ReenqueueOfficialMessagesForRetry(string groupId, string groupName,
        IReadOnlyList<(string MessageId, DateTimeOffset SentAtUtc)> messages, DateTimeOffset now, bool replaceEarlierResults = false, bool failedRun = false)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (!ValidGroupId(groupId) || string.IsNullOrWhiteSpace(groupName) || now == default)
            throw new ArgumentException("Invalid official retry target.");
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient || !IsAuthorized(groupId))
                throw new InvalidOperationException("该群当前未在已授权的立即读取范围内，无法直接重跑。");
            var jobs = new List<AcademicJob>();
            var historical = failedRun ? HistoricalOfficialFailures(_state.ProcessingLedger ?? []) : null;
            foreach (var (messageId, sentAtUtc) in messages.DistinctBy(m => m.MessageId, StringComparer.Ordinal))
            {
                if (!ValidIdentifier(messageId) || sentAtUtc == default) continue;
                var source = new AcademicSource(messageId, groupId, groupName, sentAtUtc.ToUniversalTime());
                if (_pending.TryGetValue(messageId, out var pending))
                {
                    if (pending.Source.GroupId != groupId || pending.Source.SentAtUtc != sentAtUtc ||
                        pending.ManualRetryGranted || pending.AttemptInProgress && pending.AutomaticClosed) continue;
                    jobs.Add(GrantManualAttempt(pending, now) with { ReplacesEarlierResults = pending.AttemptInProgress ? pending.ReplacesEarlierResults : replaceEarlierResults });
                }
                else
                {
                    var attempts = historical?.GetValueOrDefault((groupId, messageId, sentAtUtc)) ?? 0;
                    jobs.Add(RestoreSourceBudget(new AcademicJob(source, IsPreview: false, attempts, now.ToUniversalTime(), AuthorizationVersion: 0)
                        { TracksAttempts = true, AutomaticClosed = true, ManualRetryGranted = true, ReplacesEarlierResults = replaceEarlierResults }, manual: true)!);
                }
            }
            if (jobs.Count == 0) return 0;
            var newlyPending = jobs.Count(job => !_pending.ContainsKey(job.Source.MessageId));
            RequirePendingCapacity(newlyPending);
            Persist(_state, jobs, NoHandledJobs, []);
            return jobs.Count;
        }
    }

    /// <summary>
    /// Before a batch is read again, removes what its previous reading produced and the user has not acted on, so the
    /// new reading replaces it instead of adding a second copy. An item that also came from a message outside the
    /// batch, or that another item points to, stays.
    /// </summary>
    private static void RemoveUntouchedResults(List<AcademicItem> items, Func<AcademicSource, bool> inBatch)
    {
        var targeted = items.Select(item => item.TargetItemId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        items.RemoveAll(item => item.Sources.Count != 0 && item.Sources.All(inBatch) && IsUntouchedByUser(item) &&
            !targeted.Contains(item.Id));
    }

    /// <summary>Whether the user has not acted on the item in any way the workflow records.</summary>
    private static bool IsUntouchedByUser(AcademicItem item) =>
        item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review &&
        !item.IsManual && !item.IsCompleted && !item.IsAdopted && item.Timetable is null &&
        !item.MarkedUnrelated && !item.RemovedFromUnrelated && item.Disposition is null && item.ReadReturnDisposition is null &&
        item.CalendarPlacement is null && item.Participation is null && item.StandaloneReview is null &&
        item.ConfirmedRegistrationSessionIds is not { IsDefaultOrEmpty: false } &&
        item.ReviewedScheduleProposalIds is not { IsDefaultOrEmpty: false } && item.UserConfirmedScheduleSource is null;

    private static AcademicProcessingRunRecord CopyProcessingRun(AcademicProcessingRunRecord run) => run with
    {
        Entries = run.Entries.Select(entry => entry with { ItemTitles = entry.ItemTitles.ToArray() }).ToArray()
    };

    internal static bool IsRateLimitSummary(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) return false;
        return summary.Contains("频率或额度受限", StringComparison.Ordinal) ||
            summary.Contains("额度受限", StringComparison.Ordinal) ||
            summary.Contains("频率受限", StringComparison.Ordinal) ||
            summary.Contains("额度暂不可用", StringComparison.Ordinal) ||
            summary.Contains("限流", StringComparison.Ordinal) ||
            summary.Contains("rate_limited", StringComparison.OrdinalIgnoreCase) ||
            summary.Contains("429", StringComparison.Ordinal);
    }

    private static bool CanMergeConsecutiveRateLimit(AcademicProcessingRunRecord previous, AcademicProcessingRunRecord incoming)
    {
        if (previous.Status != AcademicProcessingRunStatus.Failed || incoming.Status != AcademicProcessingRunStatus.Failed)
            return false;
        if (!IsRateLimitSummary(previous.ErrorSummary) || !IsRateLimitSummary(incoming.ErrorSummary))
            return false;
        if (incoming.TokenUsage is not null)
            return false;
        if (previous.Mode != incoming.Mode ||
            !string.Equals(previous.GroupId, incoming.GroupId, StringComparison.Ordinal) ||
            !string.Equals(previous.ModelId, incoming.ModelId, StringComparison.Ordinal))
            return false;
        if (previous.Entries.Length != incoming.Entries.Length)
            return false;
        for (var i = 0; i < previous.Entries.Length; i++)
        {
            if (!string.Equals(previous.Entries[i].MessageId, incoming.Entries[i].MessageId, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool ValidProcessingLedger(AcademicProcessingRunRecord[]? runs) => runs is null ||
        runs.Length <= AcademicProcessingLedgerBuilder.MaximumRuns &&
        runs.All(ValidProcessingRun) &&
        runs.Select(run => run.Id).Distinct(StringComparer.Ordinal).Count() == runs.Length;

    private static bool ValidProcessingRun(AcademicProcessingRunRecord? run) => run is not null &&
        ValidIdentifier(run.Id) &&
        run.StartedAtUtc != default && run.FinishedAtUtc != default &&
        Enum.IsDefined(run.Mode) && Enum.IsDefined(run.Status) &&
        !string.IsNullOrWhiteSpace(run.GroupId) && run.GroupId.Length <= 160 && !run.GroupId.Any(char.IsControl) &&
        !string.IsNullOrWhiteSpace(run.GroupName) && run.GroupName.Length <= 256 && !run.GroupName.Any(char.IsControl) &&
        (run.ModelId is null || run.ModelId.Length <= 128 && !run.ModelId.Any(char.IsControl)) &&
        (run.TriggerReason is null || run.TriggerReason.Length <= 120 && !run.TriggerReason.Any(char.IsControl)) &&
        (run.ReasoningEffort is null || run.ReasoningEffort.Length <= 32 && !run.ReasoningEffort.Any(char.IsControl)) &&
        run.MessageCount is >= 0 and <= AcademicProcessingLedgerBuilder.MaximumMessageCount &&
        run.BatchCount is >= 0 and <= 10_000 &&
        run.PlannedBatchCount is >= 0 and <= 10_000 &&
        run.ReviewRequestCount is >= 0 and <= 1_000 &&
        (run.StageTimingSummary is null || run.StageTimingSummary.Length <= 320 && !run.StageTimingSummary.Any(char.IsControl)) &&
        run.CreatedCount >= 0 && run.UpdatedCount >= 0 && run.NoticeCount >= 0 && run.SkippedCount >= 0 &&
        (run.ErrorSummary is null || run.ErrorSummary.Length <= 400 && !run.ErrorSummary.Contains('\0')) &&
        (run.RawModelOutput is null || run.RawModelOutput.Length <= AcademicProcessingLedgerBuilder.MaximumRawOutputLength + 80 && !run.RawModelOutput.Contains('\0')) &&
        (run.ContextSummary is null || run.ContextSummary.Length <= AcademicProcessingLedgerBuilder.MaximumContextSummaryLength + 80 && !run.ContextSummary.Contains('\0')) &&
        run.LookupRounds is >= 0 and <= 32 &&
        (run.TokenUsage is null || run.TokenUsage.IsValid) &&
        (run.InputComposition is null || run.InputComposition.IsValid) &&
        run.ConsecutiveRepeatCount is >= 0 and <= 10_000 &&
        run.RepairRequested is >= 0 and <= AcademicProcessingLedgerBuilder.MaximumEntriesPerRun * 4 &&
        run.RepairFixed >= 0 && run.RepairFixed <= run.RepairRequested &&
        run.Entries is { Length: <= AcademicProcessingLedgerBuilder.MaximumEntriesPerRun } &&
        run.Entries.All(entry => entry is not null &&
            !string.IsNullOrWhiteSpace(entry.MessageId) && entry.MessageId.Length <= 160 && !entry.MessageId.Any(char.IsControl) &&
            Enum.IsDefined(entry.Outcome) &&
            entry.TextPreview is not null && entry.TextPreview.Length <= AcademicProcessingLedgerBuilder.MaximumPreviewLength + 80 && !entry.TextPreview.Contains('\0') &&
            (entry.SenderName is null || entry.SenderName.Length <= 128 && !entry.SenderName.Contains('\0')) &&
            (entry.DecisionReason is null || entry.DecisionReason.Length <= 320 && !entry.DecisionReason.Contains('\0')) &&
            (entry.RejectedRuleId is null || entry.RejectedRuleId.Length <= 160 && !entry.RejectedRuleId.Any(char.IsControl)) &&
            entry.ItemTitles is { Length: <= 12 } && entry.ItemTitles.All(t => t is not null && t.Length <= 200));
}
