using System.Globalization;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public enum AcademicProcessingRunMode { Official, Community, Recheck, ChatImport, ChatSummary, GroupMemory }

public enum AcademicProcessingRunStatus { Succeeded, Failed, Rejected }

public enum AcademicProcessingEntryOutcome
{
    Created,
    Updated,
    Cancelled,
    Notice,
    Unrelated,
    RejectedByRule,
    Background,
    Failed,
    Duplicate
}

public sealed record AcademicProcessingRunEntry(
    string MessageId,
    DateTimeOffset SentAtUtc,
    string? SenderName,
    string TextPreview,
    AcademicProcessingEntryOutcome Outcome,
    string? DecisionReason,
    string[] ItemTitles,
    int ContextCount = 0,
    int MediaCount = 0,
    string? RejectedRuleId = null);

public sealed record AcademicQuietWaitingGroup(
    string GroupId,
    string GroupName,
    int MessageCount,
    DateTimeOffset ReadyAtUtc);

public sealed record AcademicSealedWaitingGroup(string GroupId, string GroupName, int MessageCount);

public enum AcademicOfficialSealReason { Unknown, QuietSettled, MaxSpanReached, ManualFlush, BypassRefresh }

public sealed record AcademicOfficialSealedState(
    int MessageCount,
    int GroupCount,
    DateTimeOffset? SealedAtUtc,
    AcademicOfficialSealReason Reason,
    int QuietSettleSeconds);

public sealed record AcademicOfficialBufferState(
    int MessageCount,
    int GroupCount,
    DateTimeOffset FirstMessageAtUtc,
    DateTimeOffset LastMessageAtUtc,
    DateTimeOffset EarliestPackAtUtc,
    DateTimeOffset LatestPackAtUtc,
    DateTimeOffset ExpectedPackAtUtc,
    int QuietSettleSeconds,
    bool IsDeferred = false);

public sealed record AcademicProcessingLiveMessage(
    string MessageId,
    string GroupId,
    string GroupName,
    DateTimeOffset SentAtUtc,
    string? SenderName,
    string TextPreview,
    int MediaCount = 0,
    bool IsCommunity = false);

public sealed record AcademicProcessingLiveState(
    bool IsActive,
    string? ActiveGroupName,
    string? ActiveStage,
    DateTimeOffset? ActiveStartedAtUtc,
    int PendingCount,
    IReadOnlyList<AcademicQuietWaitingGroup> QuietWaitingGroups)
{
    public string? ArchiveStatus { get; init; }
    public string? ActiveTriggerReason { get; init; }
    public IReadOnlyList<AcademicProcessingLiveMessage> ActiveMessages { get; init; } = [];
    public int ActiveMessageTotalCount { get; init; }
    public IReadOnlyList<AcademicProcessingLiveMessage> QuietWaitingMessages { get; init; } = [];
    public IReadOnlyList<AcademicSealedWaitingGroup> SealedWaitingGroups { get; init; } = [];
    public AcademicOfficialBufferState? OfficialBuffer { get; init; }
    public AcademicOfficialSealedState? OfficialSealed { get; init; }
    public int RetryWaitingCount { get; init; }
    public DateTimeOffset? NextRetryUtc { get; init; }
    public IReadOnlyList<string> QueuedMessageIds { get; init; } = [];
}

public sealed record AcademicProcessingRunRecord(
    string Id,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc,
    AcademicProcessingRunMode Mode,
    string GroupId,
    string GroupName,
    string? ModelId,
    AcademicProcessingRunStatus Status,
    int MessageCount,
    int CreatedCount,
    int UpdatedCount,
    int NoticeCount,
    int SkippedCount,
    string? ErrorSummary,
    AcademicProcessingRunEntry[] Entries)
{
    /// <summary>Earlier attempts for the same unresolved notices, attached only to the drawer projection.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyList<AcademicProcessingRunRecord> PreviousFailedAttempts { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RawModelOutput { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ContextSummary { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int LookupRounds { get; init; }
    /// <summary>Provider-reported tokens of every model reply in the run, rejected ones included; null when none reported.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicRunTokenUsage? TokenUsage { get; init; }
    /// <summary>Notices sent back once because their answers failed local verification, and how many that fixed.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int RepairRequested { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int RepairFixed { get; init; }
    /// <summary>Human-readable cause or entry point that triggered this summary run.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TriggerReason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasoningEffort { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int BatchCount { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int PlannedBatchCount { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int ReviewRequestCount { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? StageTimingSummary { get; init; }
    /// <summary>What the batch's organizing requests sent, measured locally; null for runs recorded before this.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicRequestComposition? InputComposition { get; init; }
    /// <summary>Total merged attempts when consecutive identical rate-limit failures were collapsed into one ledger row.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int ConsecutiveRepeatCount { get; init; }
}

internal static class AcademicProcessingLedgerBuilder
{
    internal const int MaximumRuns = 120;
    internal const int MaximumEntriesPerRun = 60;
    internal const int MaximumLivePreviewMessages = 30;
    internal const int MaximumLivePreviewLength = 240;
    internal const int MaximumMessageCount = 1_000_000;
    internal const int MaximumPreviewLength = 1_500;
    internal const int MaximumErrorLength = 1_000;
    internal const int MaximumRawOutputLength = 16_000;
    internal const int MaximumContextSummaryLength = 6_000;

    internal static AcademicProcessingRunRecord BuildExactDuplicates(AcademicProcessingRunMode mode,
        DateTimeOffset started, DateTimeOffset finished, IReadOnlyList<AcademicExactDuplicateMatch> matches)
    {
        var first = matches[0].Notice.Source;
        var entries = matches.Select(match => new AcademicProcessingRunEntry(match.Notice.Source.MessageId,
            match.Notice.Source.SentAtUtc, CleanSingleLine(match.Notice.SenderName, 64),
            Truncate(match.SourceQuote.Replace("\0", "", StringComparison.Ordinal), MaximumPreviewLength),
            AcademicProcessingEntryOutcome.Duplicate, "与本机归档中的较早来源文字及附件完全相同，已记录为重复通知。", [],
            MediaCount: match.Notice.MediaReferences.Count)).ToArray();
        return new(Guid.NewGuid().ToString("N"), started, finished, mode, first.GroupId, first.GroupName, null,
            AcademicProcessingRunStatus.Succeeded, entries.Length, 0, 0, 0, entries.Length, null, entries)
        {
            TriggerReason = "本机核对重复通知"
        };
    }

    internal static AcademicProcessingRunRecord WithCommittedReposts(AcademicProcessingRunRecord run,
        IReadOnlyDictionary<string, (int Count, int Total, bool UnverifiedFace)> reposts)
    {
        if (reposts.Count == 0) return run;
        var repeatedItems = 0;
        var fullyRepeatedNotices = 0;
        var entries = run.Entries.Select(entry =>
        {
            if (entry.Outcome != AcademicProcessingEntryOutcome.Created || !reposts.TryGetValue(entry.MessageId, out var repeat))
                return entry;
            repeatedItems += repeat.Count;
            if (repeat.Count != repeat.Total) return entry;
            fullyRepeatedNotices++;
            return entry with
            {
                Outcome = AcademicProcessingEntryOutcome.Duplicate,
                DecisionReason = repeat.UnverifiedFace ? "与本机归档中的较早通知正文一致，保留两次发布，末尾表情未核实。"
                    : "与本机归档中的较早通知正文一致，保留两次发布。"
            };
        }).ToArray();
        return repeatedItems == 0 ? run : run with
        {
            CreatedCount = Math.Max(0, run.CreatedCount - repeatedItems),
            SkippedCount = run.SkippedCount + fullyRepeatedNotices,
            Entries = entries
        };
    }

    internal static AcademicProcessingLiveMessage[] BuildLiveMessages(
        IReadOnlyList<AcademicNotice> notices, int maximum = MaximumLivePreviewMessages)
    {
        if (notices is null || notices.Count == 0 || maximum <= 0) return [];
        var list = new List<AcademicProcessingLiveMessage>(Math.Min(notices.Count, maximum));
        foreach (var notice in notices.Take(maximum))
        {
            var mediaCount = (notice.VisualImages?.Count ?? 0) + (notice.AttachedMaterials?.Count ?? 0) +
                (notice.MediaReferences?.Count ?? 0);
            list.Add(new AcademicProcessingLiveMessage(
                notice.Source.MessageId,
                notice.Source.GroupId,
                CleanSingleLine(notice.Source.GroupName, 128) ?? notice.Source.GroupId,
                notice.Source.SentAtUtc,
                CleanSingleLine(notice.SenderName, 64),
                Truncate(notice.Text, MaximumLivePreviewLength),
                mediaCount,
                notice.Source.IsCommunity));
        }
        return list.ToArray();
    }

    internal static AcademicProcessingRunRecord BuildSucceeded(
        AcademicProcessingRunMode mode,
        DateTimeOffset startedAtUtc,
        DateTimeOffset finishedAtUtc,
        string groupId,
        string groupName,
        string? modelId,
        IReadOnlyList<AcademicNotice> notices,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> extracted,
        IReadOnlyDictionary<string, string>? manualRejectRuleTexts = null,
        string? triggerReason = null,
        string? reasoningEffort = null)
    {
        var entries = new List<AcademicProcessingRunEntry>(Math.Min(notices.Count, MaximumEntriesPerRun));
        int created = 0, updated = 0, noticeCount = 0, skipped = 0;

        foreach (var notice in notices.Take(MaximumEntriesPerRun))
        {
            var id = notice.Source.MessageId;
            var candidates = extracted.GetValueOrDefault(id) ?? [];
            var reason = AcademicExtractionResult.DecisionReason(extracted, id);
            var rejectedRuleId = AcademicExtractionResult.RejectedRuleId(extracted, id);
            var titles = candidates.Select(c => c.DisplayTitle ?? c.Title).Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.Ordinal).Take(6).ToArray();
            var contextCount = (notice.Context?.Count ?? 0) + (notice.RelatedContext?.Count ?? 0);
            var mediaCount = (notice.VisualImages?.Count ?? 0) + (notice.AttachedMaterials?.Count ?? 0);

            AcademicProcessingEntryOutcome outcome;
            if (AcademicExtractionResult.FailedNotices(extracted).TryGetValue(id, out var failure))
            {
                outcome = AcademicProcessingEntryOutcome.Failed;
                reason = $"这条通知仍待处理。原因是{DescribeNoticeFailure(failure)}。";
                titles = [];
            }
            else if (candidates.Count == 0 && rejectedRuleId is null)
            {
                skipped++;
                outcome = AcademicProcessingEntryOutcome.Background;
                reason ??= "评估后未产生变更（零变更合法，模型未填写具体原因）。";
            }
            // A manual reject rule hit: older answers return no card, current ones a card kept in 与我无关.
            else if (rejectedRuleId is not null && (candidates.Count == 0 ||
                candidates.All(c => c.ModelUnrelated?.RejectRuleId == rejectedRuleId)))
            {
                skipped++;
                outcome = AcademicProcessingEntryOutcome.RejectedByRule;
                if (manualRejectRuleTexts?.TryGetValue(rejectedRuleId, out var ruleText) == true)
                {
                    var prefix = $"命中手动拒收规则「{Truncate(ruleText, 60)}」";
                    reason = string.IsNullOrWhiteSpace(reason) ? prefix : $"{prefix}：{reason}";
                }
            }
            else if (candidates.All(c => c.LearnedRelevance is not null || c.ModelUnrelated is not null))
            {
                outcome = AcademicProcessingEntryOutcome.Unrelated;
                skipped++;
                reason ??= candidates[0].ModelUnrelated?.Reason ?? candidates[0].LearnedRelevance?.Reason;
            }
            else if (candidates.Any(c => c.Change == AcademicChange.Cancel))
            {
                outcome = AcademicProcessingEntryOutcome.Cancelled;
                updated++;
            }
            else if (candidates.Any(c => c.Change == AcademicChange.Update))
            {
                outcome = AcademicProcessingEntryOutcome.Updated;
                updated++;
            }
            else if (candidates.All(c => c.Kind == AcademicItemKind.Notice))
            {
                outcome = AcademicProcessingEntryOutcome.Notice;
                noticeCount += candidates.Count;
            }
            else
            {
                outcome = AcademicProcessingEntryOutcome.Created;
                created += candidates.Count(c => c.Kind != AcademicItemKind.Notice);
                noticeCount += candidates.Count(c => c.Kind == AcademicItemKind.Notice);
            }
            if (candidates.Count > 0 && AcademicExtractionResult.CardTextNote(extracted, id) is { } cardTextNote)
                reason = string.IsNullOrWhiteSpace(reason) ? cardTextNote : $"{reason} {cardTextNote}";
            if (notice.OmittedCatalogItems > 0)
            {
                var catalogNote = CatalogLimitNote(notice.OmittedCatalogItems);
                reason = string.IsNullOrWhiteSpace(reason) ? catalogNote : $"{catalogNote} {reason}";
            }

            entries.Add(new AcademicProcessingRunEntry(
                id,
                notice.Source.SentAtUtc,
                CleanSingleLine(notice.SenderName, 64),
                TruncatePreserveLines(notice.Text, MaximumPreviewLength),
                outcome,
                CleanSingleLine(reason, 220),
                titles,
                contextCount,
                mediaCount,
                CleanSingleLine(rejectedRuleId, 80)));
        }

        return new AcademicProcessingRunRecord(
            "run-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..12],
            startedAtUtc.ToUniversalTime(),
            finishedAtUtc.ToUniversalTime(),
            mode,
            groupId,
            CleanSingleLine(groupName, 128) ?? groupId,
            CleanSingleLine(modelId, 80),
            AcademicProcessingRunStatus.Succeeded,
            notices.Count,
            created,
            updated,
            noticeCount,
            skipped,
            null,
            entries.ToArray())
        {
            RawModelOutput = TruncateRawOutput(AcademicExtractionResult.RawOutput(extracted)),
            LookupRounds = AcademicExtractionResult.TotalLookupRounds(extracted),
            TokenUsage = AcademicExtractionResult.Usage(extracted),
            InputComposition = AcademicExtractionResult.InputComposition(extracted) is { IsValid: true } composition ? composition : null,
            RepairRequested = Math.Min(AcademicExtractionResult.Repairs(extracted).Requested, MaximumEntriesPerRun * 4),
            RepairFixed = Math.Min(AcademicExtractionResult.Repairs(extracted).Fixed, MaximumEntriesPerRun * 4),
            ReviewRequestCount = Math.Min(AcademicExtractionResult.TotalReviewRequests(extracted), 1_000),
            TriggerReason = CleanSingleLine(triggerReason, 120),
            ReasoningEffort = CleanSingleLine(reasoningEffort, 32)
        };
    }

    /// <summary>A short name for the rule a single notice's answer broke; never the reply itself.</summary>
    internal static string CatalogLimitNote(int omitted) =>
        $"已存事项超过 {AcademicExtractionWire.MaximumSavedItemComparisons} 项，日期最早的 {omitted} 项这次未交给模型比对。";

    internal static string DescribeNoticeFailure(DiagnosticFailure rule) => rule switch
    {
        DiagnosticFailure.ExtractionQuoteNotFound => "引文对不上原文",
        DiagnosticFailure.ExtractionRowCount => "模型漏答了这条",
        DiagnosticFailure.ExtractionUnknownSource => "回答编号不符或重复",
        DiagnosticFailure.ExtractionItemText => "事项文字不合规",
        DiagnosticFailure.ExtractionFieldValue => "字段取值不合规",
        DiagnosticFailure.ExtractionTargetItem => "引用的已保存事项不存在",
        DiagnosticFailure.ExtractionItemCount => "事项数缺失或超限",
        DiagnosticFailure.ExtractionDisposition => "分类与事项不一致",
        DiagnosticFailure.ScheduleReviewUnavailable => "独立复核未取得可用结论",
        _ => rule.ToString()
    };

    internal static AcademicProcessingRunRecord BuildFailed(
        AcademicProcessingRunMode mode,
        DateTimeOffset startedAtUtc,
        DateTimeOffset finishedAtUtc,
        string groupId,
        string groupName,
        string? modelId,
        IReadOnlyList<AcademicNotice> notices,
        Exception error,
        string? triggerReason = null,
        string? reasoningEffort = null)
    {
        var rejected = AcademicNoticeExtractor.RejectionReason(error);
        var rawOutput = AcademicNoticeExtractor.RawRejectedOutput(error);
        var status = rejected is not null ? AcademicProcessingRunStatus.Rejected : AcademicProcessingRunStatus.Failed;
        var summary = DescribeError(error, rejected);
        var entries = notices.Take(MaximumEntriesPerRun).Select(notice => new AcademicProcessingRunEntry(
            notice.Source.MessageId,
            notice.Source.SentAtUtc,
            CleanSingleLine(notice.SenderName, 64),
            TruncatePreserveLines(notice.Text, MaximumPreviewLength),
            AcademicProcessingEntryOutcome.Failed,
            summary,
            [],
            (notice.Context?.Count ?? 0) + (notice.RelatedContext?.Count ?? 0),
            (notice.VisualImages?.Count ?? 0) + (notice.AttachedMaterials?.Count ?? 0))).ToArray();

        return new AcademicProcessingRunRecord(
            "run-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..12],
            startedAtUtc.ToUniversalTime(),
            finishedAtUtc.ToUniversalTime(),
            mode,
            groupId,
            CleanSingleLine(groupName, 128) ?? groupId,
            CleanSingleLine(modelId, 80),
            status,
            notices.Count,
            0,
            0,
            0,
            0,
            summary,
            entries)
        {
            RawModelOutput = TruncateRawOutput(rawOutput),
            TokenUsage = AcademicNoticeExtractor.ReplyUsage(error),
            TriggerReason = CleanSingleLine(triggerReason, 120),
            ReasoningEffort = CleanSingleLine(reasoningEffort, 32)
        };
    }

    internal static AcademicProcessingRunRecord BuildChatSummary(
        DateTimeOffset startedAtUtc,
        DateTimeOffset finishedAtUtc,
        string scopeTitle,
        string? modelId,
        string? reasoningEffort,
        string triggerReason,
        string question,
        int messageCount,
        int batchCount,
        int findingCount,
        int requestCount,
        int reviewRequestCount,
        Services.LocalAi.AiTokenUsage? tokenUsage,
        int usageReportedRequests,
        AcademicProcessingRunStatus status,
        string? errorSummary = null,
        string? answerPreview = null,
        string? scopeSummary = null,
        int plannedBatchCount = 0,
        string? stageTimingSummary = null)
    {
        var start = startedAtUtc.ToUniversalTime();
        var end = finishedAtUtc >= startedAtUtc ? finishedAtUtc.ToUniversalTime() : start;
        var cleanError = CleanSingleLine(errorSummary, MaximumErrorLength);
        var entry = new AcademicProcessingRunEntry(
            "chat-summary-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..10],
            start,
            "对话提问",
            TruncatePreserveLines(question, MaximumPreviewLength),
            status == AcademicProcessingRunStatus.Succeeded
                ? AcademicProcessingEntryOutcome.Created : AcademicProcessingEntryOutcome.Failed,
            status == AcademicProcessingRunStatus.Succeeded
                ? CleanSingleLine(answerPreview, 220) ?? $"已完成全量总结，提取 {Math.Max(0, findingCount)} 项发现。"
                : cleanError ?? "本次全量总结未完成。",
            []);
        return new AcademicProcessingRunRecord(
            "run-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..12],
            start,
            end,
            AcademicProcessingRunMode.ChatSummary,
            "chat-summary",
            CleanSingleLine(scopeTitle, 128) ?? "对话全量总结",
            CleanSingleLine(modelId, 80),
            status,
            Math.Clamp(messageCount, 0, MaximumMessageCount),
            Math.Max(0, findingCount),
            0,
            0,
            0,
            cleanError,
            [entry])
        {
            ContextSummary = TruncateRawOutput(scopeSummary, MaximumContextSummaryLength),
            TokenUsage = AcademicRunTokenUsage.FromAggregate(tokenUsage,
                usageReportedRequests > 0 ? usageReportedRequests : requestCount),
            TriggerReason = CleanSingleLine(triggerReason, 120) ?? "对话全量总结",
            ReasoningEffort = CleanSingleLine(reasoningEffort, 32),
            BatchCount = Math.Clamp(batchCount, 0, 10_000),
            PlannedBatchCount = Math.Clamp(plannedBatchCount, 0, 10_000),
            ReviewRequestCount = Math.Clamp(reviewRequestCount, 0, 1_000),
            StageTimingSummary = CleanSingleLine(stageTimingSummary, 320)
        };
    }

    internal static AcademicProcessingRunRecord BuildGroupMemory(
        DateTimeOffset startedAtUtc,
        DateTimeOffset finishedAtUtc,
        string? singleGroupId,
        string scopeTitle,
        string? modelId,
        string? reasoningEffort,
        string triggerReason,
        int totalGroups,
        int updatedGroups,
        int unchangedGroups,
        long totalReadMessages,
        int usageReportedRequests,
        Services.LocalAi.AiTokenUsage? tokenUsage,
        AcademicProcessingRunStatus status,
        string? errorSummary = null,
        IReadOnlyList<(string GroupId, string GroupName, string Detail, bool Failed, bool Unchanged)>? groupDetails = null)
    {
        var start = startedAtUtc.ToUniversalTime();
        var end = finishedAtUtc >= startedAtUtc ? finishedAtUtc.ToUniversalTime() : start;
        var cleanError = CleanSingleLine(errorSummary, MaximumErrorLength);
        var entries = (groupDetails ?? []).Take(MaximumEntriesPerRun).Select((item, idx) =>
            new AcademicProcessingRunEntry(
                $"group-memory-{idx + 1}-{Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..8]}",
                start,
                CleanSingleLine(item.GroupName, 64),
                TruncatePreserveLines(item.Detail, MaximumPreviewLength),
                item.Failed ? AcademicProcessingEntryOutcome.Failed
                    : item.Unchanged ? AcademicProcessingEntryOutcome.Background
                    : AcademicProcessingEntryOutcome.Updated,
                item.Failed ? CleanSingleLine(item.Detail, 220) : null,
                [])).ToArray();
        return new AcademicProcessingRunRecord(
            "run-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..12],
            start,
            end,
            AcademicProcessingRunMode.GroupMemory,
            CleanSingleLine(singleGroupId, 120) ?? "group-memory",
            CleanSingleLine(scopeTitle, 128) ?? "群聊记忆",
            CleanSingleLine(modelId, 80),
            status,
            (int)Math.Clamp(totalReadMessages, 0, MaximumMessageCount),
            Math.Max(0, updatedGroups),
            0,
            0,
            Math.Max(0, unchangedGroups),
            cleanError,
            entries)
        {
            TokenUsage = AcademicRunTokenUsage.FromAggregate(tokenUsage, usageReportedRequests),
            TriggerReason = CleanSingleLine(triggerReason, 120) ?? "群聊记忆更新",
            ReasoningEffort = CleanSingleLine(reasoningEffort, 32),
            BatchCount = Math.Clamp(totalGroups, 0, 10_000)
        };
    }

    internal static string DescribeError(Exception error, DiagnosticFailure? rejected)
    {
        if (rejected is { } rule)
        {
            return rule switch
            {
                DiagnosticFailure.ExtractionInvalidJson => "模型返回的 JSON 格式无效，本批未入账。",
                DiagnosticFailure.ExtractionRowCount => "模型返回条数与本批消息数不一致，本批未入账。",
                DiagnosticFailure.ExtractionUnknownSource => "模型引用了未知的消息编号，本批未入账。",
                DiagnosticFailure.ExtractionQuoteNotFound => "模型引用的原话无法在原消息中核对，本批未入账。",
                DiagnosticFailure.ExtractionDisposition => "模型输出的分类字段（actionable/background）不符合约定。",
                DiagnosticFailure.ExtractionFieldValue => "模型输出的事项字段值不合法，本批未入账。",
                DiagnosticFailure.ModelIncomplete => "模型回复未完整结束（可能达到输出长度上限）。",
                _ => $"模型输出未通过本地核验（{rule}），本批未入账。"
            };
        }
        if (error is Services.LocalAi.LocalAiException local)
        {
            return local.Code switch
            {
                "rate_limited" or "provider_rate_limited" => "模型请求频率或额度受限，本批未入账。",
                "timeout" or "provider_timeout" => "模型响应超时，本批已保留待重试。",
                "authentication_failed" or "credential_unavailable" => "模型登录凭据无效或已过期。",
                "output_limit" => "模型输出超长被截断，本批未入账（多条批次将尝试拆分，单条批次无法继续拆分）。",
                _ => Truncate(local.Message, MaximumErrorLength)
            };
        }
        return Truncate(error.Message, MaximumErrorLength);
    }

    internal static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var flattened = string.Join(' ', text.Replace('\r', ' ').Replace('\n', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return flattened.Length <= maxLength ? flattened : flattened[..(maxLength - 1)] + "…";
    }

    internal static string TruncatePreserveLines(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var clean = text.Replace("\0", "").Trim();
        if (clean.Length <= maxLength) return clean;
        var suffix = $"\n…（原文共 {clean.Length} 字）";
        var room = Math.Max(16, maxLength - suffix.Length);
        return clean[..room] + suffix;
    }

    internal static string? TruncateRawOutput(string? text, int maxChars = MaximumRawOutputLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var clean = text.Replace("\0", "").Trim();
        if (clean.Length == 0) return null;
        if (clean.Length <= maxChars) return clean;
        return $"{clean[..maxChars]}\n…（原文共 {clean.Length} 字，此处截断）";
    }

    internal static string? CleanSingleLine(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var cleaned = Truncate(text, maxLength);
        return cleaned.Length == 0 ? null : cleaned;
    }
}
