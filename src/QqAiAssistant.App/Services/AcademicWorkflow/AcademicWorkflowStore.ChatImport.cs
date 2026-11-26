namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    internal AcademicItem ApplyChatImportProposal(AcademicChatImportProposal proposal,
        AcademicItemDisposition targetDisposition, DateTimeOffset now, string? modelId = null,
        string? rawModelOutput = null, string? contextSummary = null)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (targetDisposition is not (AcademicItemDisposition.Pending or AcademicItemDisposition.Held))
            throw new ArgumentOutOfRangeException(nameof(targetDisposition));
        if (now == default) throw new ArgumentOutOfRangeException(nameof(now));

        lock (_sync)
        {
            AcademicItem saved;
            AcademicItem[] nextItems;
            AcademicProcessingEntryOutcome ledgerOutcome;

            if (proposal.Action == AcademicChatProposalAction.Update && !string.IsNullOrWhiteSpace(proposal.TargetItemId))
            {
                var items = _state.Items.ToArray();
                var index = Array.FindIndex(items, candidate => candidate.Id == proposal.TargetItemId &&
                    !candidate.RemovedFromUnrelated && candidate.Timetable is null);
                if (index < 0)
                    throw new InvalidOperationException("原事项已不存在或无法修改，请刷新后重试。");

                var existing = items[index];
                var mergedDate = proposal.Date ?? existing.Value.Date;
                var mergedTime = proposal.Time ?? (proposal.Date is null || proposal.Date == existing.Value.Date ? existing.Value.Time : null)
                    ?? existing.Value.UndatedTime;
                if (proposal.Kind != AcademicItemKind.Task && mergedTime == AcademicClockTime.EndOfDay)
                    mergedTime = null;
                var mergedDateRole = proposal.Kind == AcademicItemKind.Notice
                    ? AcademicDateRole.Unspecified
                    : existing.Value.DateRole;
                var merged = new AcademicCandidate(
                    string.IsNullOrWhiteSpace(proposal.Title) ? existing.Value.Title : proposal.Title.Trim(),
                    proposal.Kind,
                    existing.Value.Evidence.Length > 0 ? existing.Value.Evidence : proposal.Evidence,
                    proposal.Course ?? existing.Value.Course,
                    mergedDate,
                    mergedDate is null ? null : mergedTime,
                    proposal.Location ?? existing.Value.Location,
                    NeedsReview: false,
                    Change: AcademicChange.Create,
                    Details: MergeDetails(existing.Value.Details, proposal.Details),
                    EndTime: mergedDate is null || mergedTime is null || mergedTime == AcademicClockTime.EndOfDay
                        ? null
                        : proposal.EndTime ?? (proposal.Time is null && (proposal.Date is null || proposal.Date == existing.Value.Date)
                            ? existing.Value.EndTime : null),
                    Audience: existing.Value.Audience,
                    ScheduleEvidence: existing.Value.ScheduleEvidence,
                    DisplayTitle: string.IsNullOrWhiteSpace(proposal.Title) ? existing.Value.DisplayTitle : proposal.Title.Trim(),
                    DateRole: mergedDateRole,
                    DateOptions: proposal.Date is not null ? null : existing.Value.DateOptions)
                {
                    GroupCourse = existing.Value.GroupCourse,
                    UndatedTime = mergedDate is null ? mergedTime : null,
                    Registration = existing.Value.Registration
                };
                ValidateCandidate(merged, requireEvidence: false);

                var placement = existing.GetDisposition() == AcademicItemDisposition.Held && merged.Date is { } placedDate
                    ? new AcademicCalendarPlacement(placedDate, merged.Time) { PreserveSourceTiming = true }
                    : existing.CalendarPlacement;

                saved = UpdateValue(existing, merged, existing.Sources, now) with
                {
                    CalendarPlacement = placement,
                    IsCompleted = merged.Kind == AcademicItemKind.Task && existing.IsCompleted,
                    Status = existing.Status == AcademicItemStatus.Cancelled ? AcademicItemStatus.Active : existing.Status
                };
                items[index] = saved;
                nextItems = items;
                ledgerOutcome = AcademicProcessingEntryOutcome.Updated;
            }
            else
            {
                var safeTime = proposal.Kind != AcademicItemKind.Task && proposal.Time == AcademicClockTime.EndOfDay
                    ? null : proposal.Time;
                var safeEndTime = safeTime is null || safeTime == AcademicClockTime.EndOfDay ? null : proposal.EndTime;
                var dateRole = proposal.Kind switch
                {
                    AcademicItemKind.Task when proposal.Date is not null => AcademicDateRole.Deadline,
                    AcademicItemKind.Event when proposal.Date is not null => AcademicDateRole.Start,
                    _ => AcademicDateRole.Unspecified
                };
                var candidate = new AcademicCandidate(
                    proposal.Title.Trim(),
                    proposal.Kind,
                    proposal.Evidence,
                    proposal.Course,
                    proposal.Date,
                    proposal.Date is null ? null : safeTime,
                    proposal.Location,
                    NeedsReview: false,
                    Change: AcademicChange.Create,
                    Details: proposal.Details,
                    EndTime: proposal.Date is null ? null : safeEndTime,
                    DateRole: dateRole) { UndatedTime = proposal.Date is null ? safeTime : null };
                ValidateCandidate(candidate, requireEvidence: false);

                var placement = targetDisposition == AcademicItemDisposition.Held && candidate.Date is { } placedDate
                    ? new AcademicCalendarPlacement(placedDate, candidate.Time) { PreserveSourceTiming = true }
                    : null;

                saved = new AcademicItem(
                    NewId(),
                    candidate,
                    targetDisposition == AcademicItemDisposition.Held ? AcademicItemStatus.Active : AcademicItemStatus.Review,
                    [],
                    IsManual: true)
                {
                    Disposition = targetDisposition,
                    CalendarPlacement = placement
                };
                nextItems = [.. _state.Items, saved];
                ledgerOutcome = proposal.Kind == AcademicItemKind.Notice
                    ? AcademicProcessingEntryOutcome.Notice
                    : AcademicProcessingEntryOutcome.Created;
            }

            var ledgerEntry = new AcademicProcessingRunEntry(
                "chat-" + saved.Id[..Math.Min(12, saved.Id.Length)],
                now.ToUniversalTime(),
                "本人随手录入",
                AcademicProcessingLedgerBuilder.TruncatePreserveLines(proposal.Evidence, AcademicProcessingLedgerBuilder.MaximumPreviewLength),
                ledgerOutcome,
                proposal.Action == AcademicChatProposalAction.Update
                    ? proposal.ChangeSummary ?? "通过对话框确认修改已有事项。"
                    : targetDisposition == AcademicItemDisposition.Held ? "通过对话框确认并直接挂起。" : "通过对话框确认存入待确认。",
                [saved.Value.DisplayTitle ?? saved.Value.Title]);
            var ledgerRun = new AcademicProcessingRunRecord(
                "run-" + NewId()[..12],
                now.ToUniversalTime(),
                now.ToUniversalTime(),
                AcademicProcessingRunMode.ChatImport,
                "chat-import",
                "对话框随手录入",
                AcademicProcessingLedgerBuilder.CleanSingleLine(modelId, 80),
                AcademicProcessingRunStatus.Succeeded,
                MessageCount: 1,
                CreatedCount: ledgerOutcome == AcademicProcessingEntryOutcome.Created ? 1 : 0,
                UpdatedCount: ledgerOutcome == AcademicProcessingEntryOutcome.Updated ? 1 : 0,
                NoticeCount: ledgerOutcome == AcademicProcessingEntryOutcome.Notice ? 1 : 0,
                SkippedCount: 0,
                ErrorSummary: null,
                Entries: [ledgerEntry])
            {
                RawModelOutput = AcademicProcessingLedgerBuilder.TruncateRawOutput(rawModelOutput),
                ContextSummary = AcademicProcessingLedgerBuilder.TruncateRawOutput(contextSummary, AcademicProcessingLedgerBuilder.MaximumContextSummaryLength),
                TriggerReason = "对话框录入事项"
            };
            var nextLedger = new[] { ledgerRun }
                .Concat(_state.ProcessingLedger ?? [])
                .Take(AcademicProcessingLedgerBuilder.MaximumRuns)
                .ToArray();

            Persist(_state with { Items = nextItems, ProcessingLedger = nextLedger });
            return CopyItem(saved);
        }
    }

    private static string? MergeDetails(string? existing, string? incoming)
    {
        if (string.IsNullOrWhiteSpace(incoming)) return existing;
        if (string.IsNullOrWhiteSpace(existing)) return incoming.Trim();
        var cleanIncoming = incoming.Trim();
        if (existing.Contains(cleanIncoming, StringComparison.Ordinal)) return existing;
        var combined = existing.TrimEnd() + "\n" + cleanIncoming;
        return combined.Length <= 1500 ? combined : combined[..1500];
    }
}
