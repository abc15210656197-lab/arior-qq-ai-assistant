using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

internal readonly record struct DynamicMemoryByteBreakdown(
    long ManualRejectBytes,
    long ReadingRulesBytes,
    long ClarificationsBytes,
    long GroupBackgroundBytes,
    long ScheduleBytes,
    long RelevanceRulesBytes,
    long OtherBytes);

internal sealed record TokenAuditMeasurement(
    TokenAuditCallKind CallKind,
    long WireInputBytes,
    long SystemInstructionBytes,
    long SystemInstructionChars,
    long QuestionBytes,
    long QuestionChars,
    long WorkspaceMemoryBytes,
    long WorkspaceMemoryChars,
    long WorkspaceFeedbackBytes,
    long DynamicMemoryBytes,
    long DynamicMemoryChars,
    DynamicMemoryByteBreakdown DynamicBreakdown,
    long ComparisonBytes,
    int ComparisonCount,
    long OpenFragmentsBytes,
    int OpenFragmentsCount,
    long EvidenceBytes,
    long EvidenceChars,
    int EvidenceAnchorCount,
    int EvidenceContextCount,
    int EvidenceTranscriptCount,
    int EvidenceLinkedMaterialCount,
    int ConversationTurnsCount,
    long ConversationTurnsBytes,
    int ImagesCount,
    long ImagesEncodedBytes,
    long ImagesTokenUpperBound,
    bool HasMaterialTools,
    bool Streaming);

/// <summary>Best-effort bridge from AI clients to <see cref="LocalTokenAuditLog"/>.</summary>
public static class TokenAuditEvents
{
    private static readonly JsonSerializerOptions MeasureJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static LocalTokenAuditLog? Current { get; set; }

    /// <summary>Persistent SQLite model usage ledger (always active regardless of the diagnostics log toggle).</summary>
    public static LocalModelUsageLedger? Ledger { get; set; }

    internal static bool ShouldMeasure(AiRequest request) => Current is { Enabled: true } ||
        Ledger is not null && IsCardMigration(request);

    private static bool IsCardMigration(AiRequest request) => request.IsKnowledgeReading &&
        request.Question.StartsWith(AcademicCardMigration.Instruction, StringComparison.Ordinal);

    internal static TokenAuditMeasurement Measure(
        AiRequest request,
        long wireInputBytes,
        long systemInstructionBytes = 0,
        long systemInstructionChars = 0,
        IReadOnlyList<HarnessImageAsset>? images = null,
        bool hasMaterialTools = false,
        bool streaming = false,
        string? directCodexModel = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var kind = Classify(request);
        var question = request.Question ?? string.Empty;
        var extraRules = request.AcademicBatchExtraRules ?? string.Empty;
        var questionBytes = Encoding.UTF8.GetByteCount(question) + (extraRules.Length == 0 ? 0 : Encoding.UTF8.GetByteCount(extraRules));
        var questionChars = (long)question.Length + extraRules.Length;
        var workspace = request.WorkspaceMemory ?? string.Empty;
        var workspaceBytes = string.IsNullOrWhiteSpace(workspace) ? 0 : Encoding.UTF8.GetByteCount(workspace);
        var workspaceChars = string.IsNullOrWhiteSpace(workspace) ? 0 : workspace.Length;
        var feedbackBytes = string.IsNullOrWhiteSpace(request.WorkspaceFeedback)
            ? 0 : Encoding.UTF8.GetByteCount(request.WorkspaceFeedback);
        var dynamicText = string.IsNullOrWhiteSpace(request.DynamicContextMemory) ? string.Empty : request.DynamicContextMemory;
        var dynamicBytes = dynamicText.Length == 0 ? 0 : Encoding.UTF8.GetByteCount(dynamicText);
        var dynamicBreakdown = SplitDynamicMemoryBytes(dynamicText);

        var comparisons = request.AcademicSavedItemComparisons;
        var expanded = request.AcademicExpandedSavedItems;
        var existing = request.AcademicExistingItems;
        var comparisonCount = comparisons.Count + expanded.Count + existing.Count;
        var comparisonBytes = AcademicExtractionWire.MeasureComparisonWireBytes(request, MeasureJsonOptions);

        var fragments = request.AcademicOpenFragments;
        var fragmentCount = fragments.Count;
        var fragmentBytes = MeasureJsonBytes(fragments);

        long evidenceBytes = 0;
        long evidenceChars = 0;
        int anchorCount = 0, contextCount = 0, transcriptCount = 0, linkedMaterialCount = 0;
        if (request.Evidence is { Count: > 0 } evidenceList)
        {
            foreach (var item in evidenceList)
            {
                if (item is null) continue;
                var text = item.Text ?? string.Empty;
                evidenceChars += text.Length;
                evidenceBytes += Encoding.UTF8.GetByteCount(text);
                if (!string.IsNullOrEmpty(item.SourceLabel))
                {
                    evidenceChars += item.SourceLabel.Length;
                    evidenceBytes += Encoding.UTF8.GetByteCount(item.SourceLabel);
                }
                if (!string.IsNullOrEmpty(item.AcademicLearningContext))
                {
                    evidenceChars += item.AcademicLearningContext.Length;
                    evidenceBytes += Encoding.UTF8.GetByteCount(item.AcademicLearningContext);
                }
                if (item.AcademicLinkedMaterial is not null) linkedMaterialCount++;
                else if (item.AcademicContextFor is not null) contextCount++;
                else if (item.AcademicTranscriptOnly) transcriptCount++;
                else anchorCount++;
            }
        }

        int turnsCount = 0;
        long turnsBytes = 0;
        if (!request.IsQuoteRepair && request.ConversationTurns is { Count: > 0 } turns)
        {
            turnsCount = turns.Count;
            foreach (var turn in turns)
            {
                if (turn is null) continue;
                if (!string.IsNullOrEmpty(turn.Question)) turnsBytes += Encoding.UTF8.GetByteCount(turn.Question);
                if (!string.IsNullOrEmpty(turn.Answer)) turnsBytes += Encoding.UTF8.GetByteCount(turn.Answer);
            }
        }

        var effectiveImages = images ?? request.AcademicImages;
        int imagesCount = 0;
        long imagesEncodedBytes = 0;
        long imagesTokenUpperBound = 0;
        if (effectiveImages is { Count: > 0 })
        {
            foreach (var image in effectiveImages)
            {
                if (image is null) continue;
                imagesCount++;
                imagesEncodedBytes += image.EncodedByteCount;
                imagesTokenUpperBound += VisualInputTokenEstimator.ForCodex(image, directCodexModel);
            }
        }

        return new TokenAuditMeasurement(
            CallKind: kind,
            WireInputBytes: Math.Max(0, wireInputBytes),
            SystemInstructionBytes: Math.Max(0, systemInstructionBytes),
            SystemInstructionChars: Math.Max(0, systemInstructionChars),
            QuestionBytes: questionBytes,
            QuestionChars: questionChars,
            WorkspaceMemoryBytes: workspaceBytes,
            WorkspaceMemoryChars: workspaceChars,
            WorkspaceFeedbackBytes: feedbackBytes,
            DynamicMemoryBytes: dynamicBytes,
            DynamicMemoryChars: dynamicText.Length,
            DynamicBreakdown: dynamicBreakdown,
            ComparisonBytes: comparisonBytes,
            ComparisonCount: comparisonCount,
            OpenFragmentsBytes: fragmentBytes,
            OpenFragmentsCount: fragmentCount,
            EvidenceBytes: evidenceBytes,
            EvidenceChars: evidenceChars,
            EvidenceAnchorCount: anchorCount,
            EvidenceContextCount: contextCount,
            EvidenceTranscriptCount: transcriptCount,
            EvidenceLinkedMaterialCount: linkedMaterialCount,
            ConversationTurnsCount: turnsCount,
            ConversationTurnsBytes: turnsBytes,
            ImagesCount: imagesCount,
            ImagesEncodedBytes: imagesEncodedBytes,
            ImagesTokenUpperBound: imagesTokenUpperBound,
            HasMaterialTools: hasMaterialTools,
            Streaming: streaming);
    }

    internal static void Record(
        TokenAuditProvider provider,
        TokenAuditMeasurement measurement,
        string? modelId,
        string? reasoningEffort,
        DiagnosticOutcome outcome,
        DiagnosticFailure failure,
        long elapsedMilliseconds,
        AiTokenUsage? usage)
    {
        var log = Current;
        var ledger = Ledger;
        var writeLog = log is not null && log.Enabled;
        if (!writeLog && ledger is null) return;
        try
        {
            var entry = BuildEvent(provider, measurement, modelId, reasoningEffort, outcome, failure,
                elapsedMilliseconds, usage, DiagnosticEvents.CurrentOperationId);
            ledger?.TryRecord(entry);
            if (writeLog) log!.TryRecord(entry);
        }
        catch { /* Best-effort telemetry must never interrupt AI requests. */ }
    }

    internal static LocalTokenAuditEvent BuildEvent(
        TokenAuditProvider provider,
        TokenAuditMeasurement measurement,
        string? modelId,
        string? reasoningEffort,
        DiagnosticOutcome outcome,
        DiagnosticFailure failure,
        long elapsedMilliseconds,
        AiTokenUsage? usage,
        Guid operationId = default)
    {
        var safeModel = LocalTokenAuditLog.IsValidModelId(modelId) ? modelId! : "";
        var safeEffort = LocalTokenAuditLog.IsValidEffort(reasoningEffort) ? reasoningEffort! : "";
        long? input = usage?.InputTokens;
        long? cached = usage?.CachedInputTokens;
        long? uncached = input is { } i && cached is { } c && c <= i ? i - c : null;
        return new LocalTokenAuditEvent(
            provider,
            measurement.CallKind,
            outcome,
            failure,
            safeModel,
            safeEffort,
            Math.Max(0, elapsedMilliseconds))
        {
            OperationId = operationId,
            Streaming = measurement.Streaming,
            HasMaterialTools = measurement.HasMaterialTools,
            InputTokens = input,
            CachedInputTokens = cached,
            UncachedInputTokens = uncached,
            OutputTokens = usage?.OutputTokens,
            TotalTokens = usage?.TotalTokens,
            WireInputBytes = measurement.WireInputBytes,
            SystemInstructionBytes = measurement.SystemInstructionBytes,
            SystemInstructionChars = measurement.SystemInstructionChars,
            QuestionBytes = measurement.QuestionBytes,
            QuestionChars = measurement.QuestionChars,
            WorkspaceMemoryBytes = measurement.WorkspaceMemoryBytes,
            WorkspaceMemoryChars = measurement.WorkspaceMemoryChars,
            WorkspaceFeedbackBytes = measurement.WorkspaceFeedbackBytes,
            DynamicMemoryBytes = measurement.DynamicMemoryBytes,
            DynamicMemoryChars = measurement.DynamicMemoryChars,
            DynamicManualRejectBytes = measurement.DynamicBreakdown.ManualRejectBytes,
            DynamicReadingRulesBytes = measurement.DynamicBreakdown.ReadingRulesBytes,
            DynamicClarificationsBytes = measurement.DynamicBreakdown.ClarificationsBytes,
            DynamicGroupBackgroundBytes = measurement.DynamicBreakdown.GroupBackgroundBytes,
            DynamicScheduleBytes = measurement.DynamicBreakdown.ScheduleBytes,
            DynamicRelevanceRulesBytes = measurement.DynamicBreakdown.RelevanceRulesBytes,
            DynamicOtherBytes = measurement.DynamicBreakdown.OtherBytes,
            ComparisonBytes = measurement.ComparisonBytes,
            ComparisonCount = measurement.ComparisonCount,
            OpenFragmentsBytes = measurement.OpenFragmentsBytes,
            OpenFragmentsCount = measurement.OpenFragmentsCount,
            EvidenceBytes = measurement.EvidenceBytes,
            EvidenceChars = measurement.EvidenceChars,
            EvidenceAnchorCount = measurement.EvidenceAnchorCount,
            EvidenceContextCount = measurement.EvidenceContextCount,
            EvidenceTranscriptCount = measurement.EvidenceTranscriptCount,
            EvidenceLinkedMaterialCount = measurement.EvidenceLinkedMaterialCount,
            ConversationTurnsCount = measurement.ConversationTurnsCount,
            ConversationTurnsBytes = measurement.ConversationTurnsBytes,
            ImagesCount = measurement.ImagesCount,
            ImagesEncodedBytes = measurement.ImagesEncodedBytes,
            ImagesTokenUpperBound = measurement.ImagesTokenUpperBound
        };
    }

    internal static TokenAuditCallKind Classify(AiRequest request)
    {
        if (request.EnablePublicWeb) return TokenAuditCallKind.ChatPublicWeb;
        if (request.IsChatRouting) return TokenAuditCallKind.ChatRouting;
        if (request.IsMemoryEditing) return TokenAuditCallKind.MemoryEdit;
        if (request.IsQuoteRepair) return TokenAuditCallKind.ChatFullReadQuoteRepair;
        if (request.IsKnowledgeReading)
        {
            if (IsCardMigration(request)) return TokenAuditCallKind.AcademicCardMigration;
            return request.Question.StartsWith(AcademicKnowledgeReview.Instruction, StringComparison.Ordinal)
                ? TokenAuditCallKind.AcademicKnowledgeReview
                : TokenAuditCallKind.AcademicKnowledgeMigration;
        }
        if (request.IsAcademicMemoryLearning)
        {
            return request.IsAcademicGroupBackground
                ? TokenAuditCallKind.AcademicGroupBackground
                : TokenAuditCallKind.AcademicMemoryLearning;
        }
        if (request.IsAcademicExtraction)
        {
            if (request.IsAcademicScheduleReview)
                return TokenAuditCallKind.AcademicScheduleReview;
            var hasRepair = request.Evidence.Any(e => e?.AcademicRepairFeedback is not null);
            var hasLookup = request.Evidence.Any(e => e?.AcademicLookupStatus is not null) ||
                request.AcademicExpandedSavedItems.Count > 0;
            var hasRecheck = request.Evidence.Any(e => e?.AcademicRecheckTarget is not null) ||
                request.AcademicBatchExtraRules?.Contains("原卡重新核对", StringComparison.Ordinal) == true;
            if (request.IsAcademicChronologicalRead)
                return hasRepair ? TokenAuditCallKind.AcademicCommunityRepair
                    : hasLookup ? TokenAuditCallKind.AcademicCommunityLookup
                    : TokenAuditCallKind.AcademicCommunityChronological;
            if (request.IsAcademicCommunityExtraction)
                return hasRepair ? TokenAuditCallKind.AcademicCommunityRepair
                    : hasLookup ? TokenAuditCallKind.AcademicCommunityLookup
                    : TokenAuditCallKind.AcademicCommunity;
            if (hasRepair) return TokenAuditCallKind.AcademicOfficialRepair;
            if (hasLookup) return TokenAuditCallKind.AcademicOfficialLookup;
            if (hasRecheck) return TokenAuditCallKind.AcademicOfficialRecheck;
            return TokenAuditCallKind.AcademicOfficial;
        }
        return request.FullReadResponse switch
        {
            FullReadResponseKind.Findings => TokenAuditCallKind.ChatFullReadExtraction,
            FullReadResponseKind.EvidenceReview => TokenAuditCallKind.ChatFullReadReview,
            FullReadResponseKind.Arrangement or FullReadResponseKind.NoFindingsAnswer => TokenAuditCallKind.ChatFullReadArrangement,
            _ => request.Question.Contains("整理为结构化的学业事项预览卡片", StringComparison.Ordinal)
                ? TokenAuditCallKind.ChatAcademicImport
                : TokenAuditCallKind.ChatDirect
        };
    }

    internal static DynamicMemoryByteBreakdown SplitDynamicMemoryBytes(string? dynamicMemory)
    {
        if (string.IsNullOrEmpty(dynamicMemory))
            return default;

        long manualReject = 0, readingRules = 0, clarifications = 0, groupBg = 0, schedule = 0, relevance = 0, other = 0;
        var current = DynamicBucket.Other;
        var span = dynamicMemory.AsSpan();
        var position = 0;
        while (position < span.Length)
        {
            var nextLf = span[position..].IndexOf('\n');
            var segmentLength = nextLf < 0 ? span.Length - position : nextLf + 1;
            var segment = span.Slice(position, segmentLength);
            position += segmentLength;

            var trimmed = segment.TrimEnd("\r\n");
            var detected = DetectBucket(trimmed);
            if (detected is { } bucket) current = bucket;
            else if (trimmed.IsEmpty && current == DynamicBucket.Other) { /* keep Other */ }

            var lineBytes = Encoding.UTF8.GetByteCount(segment);
            switch (current)
            {
                case DynamicBucket.ManualReject: manualReject += lineBytes; break;
                case DynamicBucket.ReadingRules: readingRules += lineBytes; break;
                case DynamicBucket.Clarifications: clarifications += lineBytes; break;
                case DynamicBucket.GroupBackground: groupBg += lineBytes; break;
                case DynamicBucket.Schedule: schedule += lineBytes; break;
                case DynamicBucket.RelevanceRules: relevance += lineBytes; break;
                default: other += lineBytes; break;
            }
        }
        return new DynamicMemoryByteBreakdown(manualReject, readingRules, clarifications, groupBg, schedule, relevance, other);
    }

    private enum DynamicBucket { Other, ManualReject, ReadingRules, Clarifications, GroupBackground, Schedule, RelevanceRules }

    private static DynamicBucket? DetectBucket(ReadOnlySpan<char> line)
    {
        if (line.IsEmpty) return null;
        if (line.StartsWith("【用户手动拒收规则", StringComparison.Ordinal) ||
            line.Contains("\"kind\":\"manual_reject_rule\"", StringComparison.Ordinal))
            return DynamicBucket.ManualReject;
        if (line.StartsWith("{\"user_academic_reading_rule\":", StringComparison.Ordinal))
            return DynamicBucket.ReadingRules;
        if (line.StartsWith("以下 user_confirmed_clarifications", StringComparison.Ordinal) ||
            line.StartsWith("answered_in_memory ", StringComparison.Ordinal) ||
            line.StartsWith("另有已保存的问题或已确认答案", StringComparison.Ordinal) ||
            line.StartsWith("{\"question_registry\":", StringComparison.Ordinal) ||
            line.Contains("\"user_confirmed_answer\":", StringComparison.Ordinal))
            return DynamicBucket.Clarifications;
        if (line.StartsWith("群聊背景用于理解当前消息", StringComparison.Ordinal) ||
            line.StartsWith("另有相关群背景未放入本轮材料", StringComparison.Ordinal) ||
            line.StartsWith("{\"knowledge_card\":", StringComparison.Ordinal) ||
            line.Contains("\"derived_group_background\":", StringComparison.Ordinal) ||
            line.Contains("\"user_group_memory_revision\":", StringComparison.Ordinal) ||
            line.Contains("\"user_group_note\":", StringComparison.Ordinal))
            return DynamicBucket.GroupBackground;
        if (line.StartsWith("user_academic_schedule 是本机学业日程", StringComparison.Ordinal) ||
            line.StartsWith("today_beijing=", StringComparison.Ordinal) ||
            line.Contains("\"kind\":\"timetable_course\"", StringComparison.Ordinal))
            return DynamicBucket.Schedule;
        if (line.StartsWith("relevance_rule 是根据用户明确处理过的反馈", StringComparison.Ordinal) ||
            line.Contains("\"kind\":\"relevance_rule\"", StringComparison.Ordinal))
            return DynamicBucket.RelevanceRules;
        if (line.StartsWith("用户本轮用 @ 明确提及的已有学业事项", StringComparison.Ordinal))
            return DynamicBucket.Schedule;
        return null;
    }

    internal static TokenAuditMeasurement ForContinuation(TokenAuditMeasurement full, long actualPromptBytes, int actualPromptChars) =>
        full with
        {
            WireInputBytes = Math.Max(0, actualPromptBytes),
            SystemInstructionBytes = 0,
            SystemInstructionChars = 0,
            QuestionBytes = Math.Max(0, actualPromptBytes),
            QuestionChars = Math.Max(0, actualPromptChars),
            WorkspaceMemoryBytes = 0,
            WorkspaceMemoryChars = 0,
            WorkspaceFeedbackBytes = 0,
            DynamicMemoryBytes = 0,
            DynamicMemoryChars = 0,
            DynamicBreakdown = default,
            ComparisonBytes = 0,
            ComparisonCount = 0,
            OpenFragmentsBytes = 0,
            OpenFragmentsCount = 0,
            EvidenceBytes = 0,
            EvidenceChars = 0,
            EvidenceAnchorCount = 0,
            EvidenceContextCount = 0,
            EvidenceTranscriptCount = 0,
            EvidenceLinkedMaterialCount = 0,
            ConversationTurnsCount = 0,
            ConversationTurnsBytes = 0
        };

    private static long MeasureJsonBytes<T>(IReadOnlyList<T> items)
    {
        if (items.Count == 0) return 0;
        try { return Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(items, MeasureJsonOptions)); }
        catch { return items.Count * 200L; }
    }
}
