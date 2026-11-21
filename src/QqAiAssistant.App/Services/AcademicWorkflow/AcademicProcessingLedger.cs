using System.Globalization;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public enum AcademicProcessingRunMode { Official, Community, Recheck, ChatImport }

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
    Failed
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

public sealed record AcademicProcessingLiveState(
    bool IsActive,
    string? ActiveGroupName,
    string? ActiveStage,
    DateTimeOffset? ActiveStartedAtUtc,
    int PendingCount,
    IReadOnlyList<AcademicQuietWaitingGroup> QuietWaitingGroups);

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
}

internal static class AcademicProcessingLedgerBuilder
{
    internal const int MaximumRuns = 120;
    internal const int MaximumEntriesPerRun = 60;
    internal const int MaximumPreviewLength = 500;
    internal const int MaximumErrorLength = 240;
    internal const int MaximumRawOutputLength = 4_000;
    internal const int MaximumContextSummaryLength = 2_000;

    internal static AcademicProcessingRunRecord BuildSucceeded(
        AcademicProcessingRunMode mode,
        DateTimeOffset startedAtUtc,
        DateTimeOffset finishedAtUtc,
        string groupId,
        string groupName,
        string? modelId,
        IReadOnlyList<AcademicNotice> notices,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> extracted,
        IReadOnlyDictionary<string, string>? manualRejectRuleTexts = null)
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
                // Held back: its answer failed verification even after the repair re-read, so it was requeued.
                outcome = AcademicProcessingEntryOutcome.Failed;
                reason = $"这条未通过本地核验（{DescribeNoticeFailure(failure)}），修复后仍不合规，已放回待处理队列重试。";
                titles = [];
            }
            else if (candidates.Count == 0)
            {
                skipped++;
                if (rejectedRuleId is not null)
                {
                    outcome = AcademicProcessingEntryOutcome.RejectedByRule;
                    if (manualRejectRuleTexts?.TryGetValue(rejectedRuleId, out var ruleText) == true)
                    {
                        var prefix = $"命中手动拒收规则「{Truncate(ruleText, 60)}」";
                        reason = string.IsNullOrWhiteSpace(reason) ? prefix : $"{prefix}：{reason}";
                    }
                }
                else
                {
                    outcome = AcademicProcessingEntryOutcome.Background;
                    reason ??= "评估后未产生变更（零变更合法，模型未填写具体原因）。";
                }
            }
            else if (candidates.All(c => c.LearnedRelevance is not null))
            {
                outcome = AcademicProcessingEntryOutcome.Unrelated;
                skipped++;
                reason ??= candidates[0].LearnedRelevance!.Reason;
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
            RepairRequested = Math.Min(AcademicExtractionResult.Repairs(extracted).Requested, MaximumEntriesPerRun * 4),
            RepairFixed = Math.Min(AcademicExtractionResult.Repairs(extracted).Fixed, MaximumEntriesPerRun * 4)
        };
    }

    /// <summary>A short name for the rule a single notice's answer broke; never the reply itself.</summary>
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
        Exception error)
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
            TokenUsage = AcademicNoticeExtractor.ReplyUsage(error)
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
                "rate_limited" or "provider_rate_limited" => "模型请求频率或额度受限，稍后自动重试。",
                "timeout" or "provider_timeout" => "模型响应超时，本批已保留待重试。",
                "authentication_failed" or "credential_unavailable" => "模型登录凭据无效或已过期。",
                "output_limit" => "模型输出超长被截断，将自动拆分重试。",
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
