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
            // A replay after the academic save succeeded but the chat status save did not must not apply twice.
            var operationId = proposal.Id is { Length: 37 } id && id.StartsWith("prop-", StringComparison.Ordinal) &&
                Guid.TryParseExact(id[5..], "N", out _) ? id[5..] : null;
            var runId = operationId is null ? "run-" + NewId()[..12] : "run-chat-" + operationId;
            if (operationId is not null)
            {
                var resultId = proposal.Action == AcademicChatProposalAction.Update ? proposal.TargetItemId : operationId;
                var priorResult = _state.Items.FirstOrDefault(item => item.Id == resultId);
                if (priorResult is not null && (proposal.Action == AcademicChatProposalAction.Create ||
                    _state.ProcessingLedger?.Any(run => run.Id == runId) == true))
                    return CopyItem(priorResult);
                if (_state.ProcessingLedger?.Any(run => run.Id == runId) == true)
                    throw new InvalidOperationException("这条预览已确认，对应事项已不存在。");
            }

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
                var updatedDetails = string.IsNullOrWhiteSpace(proposal.Details)
                    ? existing.Value.Details
                    : proposal.Details.Trim();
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
                    Details: updatedDetails,
                    EndTime: mergedDate is null || mergedTime is null || mergedTime == AcademicClockTime.EndOfDay
                        ? null
                        : proposal.EndTime ?? (mergedTime == existing.Value.Time && mergedDate == existing.Value.Date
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
                var timeChanged = (existing.Value.Date, existing.Value.Time, existing.Value.EndTime) !=
                    (merged.Date, merged.Time, merged.EndTime);
                if (timeChanged) merged = merged with { ScheduleEvidence = null };
                ValidateCandidate(merged, requireEvidence: false);

                var previousDisposition = existing.GetDisposition();
                var wantsMount = proposal.PlaceOnCalendar || proposal.CalendarDate is not null;
                var effectiveDisposition = wantsMount
                    ? AcademicItemDisposition.Held
                    : proposal.TargetDisposition ?? previousDisposition;
                var readReturnDisposition = effectiveDisposition == AcademicItemDisposition.Read
                    ? (previousDisposition == AcademicItemDisposition.Read ? existing.ReadReturnDisposition : previousDisposition)
                    : null;

                AcademicCalendarPlacement? placement;
                if (effectiveDisposition == AcademicItemDisposition.Held)
                {
                    if (wantsMount && (proposal.CalendarDate ?? merged.Date) is { } mountDate)
                    {
                        var mountTime = proposal.CalendarTime ?? (merged.Time == AcademicClockTime.EndOfDay ? null : merged.Time);
                        var preserveSource = !proposal.UserSpecifiedCalendarTime && merged.Date == mountDate && merged.Time == mountTime;
                        placement = new AcademicCalendarPlacement(mountDate, mountTime) { PreserveSourceTiming = preserveSource };
                    }
                    else if (!timeChanged && existing.CalendarPlacement is not null)
                    {
                        placement = existing.CalendarPlacement;
                    }
                    else if (merged.Date is { } placedDate)
                    {
                        placement = new AcademicCalendarPlacement(placedDate, merged.Time) { PreserveSourceTiming = true };
                    }
                    else
                    {
                        placement = existing.CalendarPlacement;
                    }
                }
                else if (effectiveDisposition == AcademicItemDisposition.Read && readReturnDisposition == AcademicItemDisposition.Held)
                {
                    placement = existing.CalendarPlacement;
                }
                else
                {
                    placement = null;
                }

                var updatedStatus = effectiveDisposition == AcademicItemDisposition.Held || existing.Status == AcademicItemStatus.Cancelled
                    ? AcademicItemStatus.Active
                    : existing.Status;

                saved = UpdateValue(existing, merged, existing.Sources, now) with
                {
                    Disposition = effectiveDisposition,
                    MarkedUnrelated = effectiveDisposition == AcademicItemDisposition.Unrelated,
                    ReadReturnDisposition = readReturnDisposition,
                    CalendarPlacement = placement,
                    UserSetPrimaryTime = proposal.UserSpecifiedTime ? true : timeChanged ? false : existing.UserSetPrimaryTime,
                    UserSetPlacementTime = wantsMount ? proposal.UserSpecifiedCalendarTime : existing.UserSetPlacementTime,
                    IsCompleted = merged.Kind == AcademicItemKind.Task && existing.IsCompleted,
                    Status = updatedStatus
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

                AcademicCalendarPlacement? placement = null;
                if (targetDisposition == AcademicItemDisposition.Held)
                {
                    if ((proposal.PlaceOnCalendar || proposal.CalendarDate is not null) && (proposal.CalendarDate ?? candidate.Date) is { } mountDate)
                    {
                        var mountTime = proposal.CalendarTime ?? (candidate.Time == AcademicClockTime.EndOfDay ? null : candidate.Time);
                        var preserveSource = !proposal.UserSpecifiedCalendarTime && candidate.Date == mountDate && candidate.Time == mountTime;
                        placement = new AcademicCalendarPlacement(mountDate, mountTime) { PreserveSourceTiming = preserveSource };
                    }
                    else if (candidate.Date is { } placedDate)
                    {
                        placement = new AcademicCalendarPlacement(placedDate, candidate.Time) { PreserveSourceTiming = true };
                    }
                }

                saved = new AcademicItem(
                    operationId ?? NewId(),
                    candidate,
                    targetDisposition == AcademicItemDisposition.Held ? AcademicItemStatus.Active : AcademicItemStatus.Review,
                    [],
                    IsManual: true)
                {
                    Disposition = targetDisposition,
                    UserSetPrimaryTime = proposal.UserSpecifiedTime,
                    UserSetPlacementTime = placement is null ? null : proposal.UserSpecifiedCalendarTime,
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
                    ? proposal.ChangeSummary ?? (proposal.PlaceOnCalendar ? "通过对话框确认修改并挂载到周历。" : "通过对话框确认修改已有事项。")
                    : targetDisposition == AcademicItemDisposition.Held ? "通过对话框确认并直接挂起。" : "通过对话框确认存入待确认。",
                [saved.Value.DisplayTitle ?? saved.Value.Title]);
            var ledgerRun = new AcademicProcessingRunRecord(
                runId,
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
}
