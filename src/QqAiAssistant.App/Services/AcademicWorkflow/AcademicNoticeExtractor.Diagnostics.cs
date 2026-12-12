using System.IO;
using System.Runtime.CompilerServices;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    // One diagnostic event per extraction: accepted, or the local rule that rejected it, with the number of
    // notices sent. A notice whose answer still fails after the repair re-read counts once under its rule, so
    // these counts show which rule costs most. Blank notices are never sent; a batch of only those makes no call.
    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> RecordOutcomeAsync(
        DiagnosticOperation operation, IReadOnlyList<AcademicNotice>? notices,
        Func<Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>> extract)
    {
        var sent = notices?.Count(notice => !string.IsNullOrWhiteSpace(notice?.Text)) ?? 0;
        try
        {
            var result = await extract().ConfigureAwait(false);
            var failures = AcademicExtractionResult.FailedNotices(result);
            if (sent > failures.Count) DiagnosticEvents.Record(operation, DiagnosticOutcome.Succeeded, count: sent - failures.Count);
            foreach (var rule in failures.Values.GroupBy(rule => rule))
                DiagnosticEvents.Record(operation, DiagnosticOutcome.Failed, rule.Key, count: rule.Count());
            return result;
        }
        catch (InvalidDataException rejected) when (RejectionReason(rejected) is { } reason)
        {
            DiagnosticEvents.Record(operation, DiagnosticOutcome.Failed, reason, count: sent);
            throw;
        }
    }

    /// <summary>
    /// The local rule that rejected a model reply, or null when the error is not such a rejection.
    /// The rule only: neither the reply nor the notice text is attached to the exception.
    /// </summary>
    public static DiagnosticFailure? RejectionReason(Exception error) =>
        error is InvalidDataException && error.Data[RejectionKey] is DiagnosticFailure reason ? reason : null;

    internal static string? RawRejectedOutput(Exception error) =>
        error is not null && RejectedRawOutputs.TryGetValue(error, out var raw) ? raw : null;

    /// <summary>
    /// Provider-reported tokens of the model reply an extraction failure came from, so a rejected or truncated reply
    /// still counts what it cost. Null when the failure happened before any reply or the provider reported no usage.
    /// </summary>
    internal static AcademicRunTokenUsage? ReplyUsage(Exception error) =>
        error is not null && ReplyUsages.TryGetValue(error, out var usage) ? usage : null;

    internal static void IncludeEarlierReplyUsage(Exception error, AcademicRunTokenUsage? earlier)
    {
        if (AcademicRunTokenUsage.Sum(earlier, ReplyUsage(error)) is { } total) ReplyUsages.AddOrUpdate(error, total);
    }

    private const string RejectionKey = "AcademicExtractionRejection";
    private static readonly ConditionalWeakTable<Exception, string> RejectedRawOutputs = new();
    private static readonly ConditionalWeakTable<Exception, AcademicRunTokenUsage> ReplyUsages = new();
    // The usage of the reply this async flow is verifying. It is set right after each completion so that a rule
    // rejecting the reply, however deep in validation, can record the cost. An async method's change to an
    // AsyncLocal is undone when it returns, so the value never leaks into the caller or a later batch.
    private static readonly AsyncLocal<AcademicRunTokenUsage?> VerifyingReplyUsage = new();

    private static TException WithReplyUsage<TException>(TException error) where TException : Exception
    {
        if (VerifyingReplyUsage.Value is { } usage) ReplyUsages.AddOrUpdate(error, usage);
        return error;
    }

    /// <summary>The reason given to the model with a repair re-read. Names the rule only, never quotes its reply.</summary>
    internal static string RepairFeedbackFor(DiagnosticFailure rule) => rule switch
    {
        DiagnosticFailure.ExtractionQuoteNotFound => "引文无法在原文中逐字找到。evidence、unrelated.quote 和各引文字段必须逐字复制原文片段，不得改写或拼接。",
        DiagnosticFailure.ExtractionItemText => "事项标题或文字字段为空、过长，或不是从原文得来的说法。",
        DiagnosticFailure.ExtractionFieldValue => "有字段的取值不在允许范围内，例如 kind、change、date_role，日期、时刻的格式，或 rejected_rule_id 不是本轮给出的拒收规则。",
        DiagnosticFailure.ExtractionTargetItem => "target_item 指向的已保存事项不存在，或不属于本群更早的未完成同源事项；跨群同一事项请用 change=create 并填写 same_saved_item。",
        DiagnosticFailure.ExtractionItemCount => "items 缺失，或事项数超过上限。",
        DiagnosticFailure.ExtractionDisposition => "disposition 与 items 不一致，或 decision_reason 过长。",
        DiagnosticFailure.ExtractionUnknownSource => "上次没有收到这条消息可用的回答：回答使用了不存在的消息编号，或同一条消息回答了两次。source 必须使用这里给出的编号，每条一行。",
        DiagnosticFailure.ExtractionRowCount => "上次的回答漏掉了这条消息。每条待提取消息都要恰好一行回答。",
        _ => $"回答未通过本地核验（{rule}）。"
    };

    // InvalidDataException is sealed, and callers already retry on it, so the rule travels in Data
    // instead of in a new exception type. Any bounded raw output stays in a side table so Exception.Data
    // carries only the diagnostic failure code.
    private static InvalidDataException Rejected(DiagnosticFailure reason, string? rawOutput = null)
    {
        var error = new InvalidDataException("Academic notice extraction response could not be verified.") { Data = { [RejectionKey] = reason } };
        if (AcademicProcessingLedgerBuilder.TruncateRawOutput(rawOutput) is { } bounded)
            RejectedRawOutputs.Add(error, bounded);
        return WithReplyUsage(error);
    }

    private static LocalAiException InvalidMemory() => new("workspace_memory_unreadable", "无法读取学业整理的记忆文档。");
}
