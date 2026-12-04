using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public enum ChatHistoryTurnStatus { Pending, Completed, Interrupted }

public sealed record ChatHistoryScope(string AccountId, string[] ConversationIds,
    DateTimeOffset StartUtcInclusive, DateTimeOffset EndUtcExclusive, bool AllowContext)
{
    public QueryScope ToQueryScope() => new(ConversationIds, StartUtcInclusive, EndUtcExclusive, AllowContext);
    public static ChatHistoryScope Capture(string accountId, QueryScope scope) => new(accountId,
        scope.ConversationIds.Order(StringComparer.Ordinal).ToArray(), scope.StartUtcInclusive, scope.EndUtcExclusive, scope.AllowContext);
}

public sealed record ChatHistorySession(string SessionId, string Title, DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc, long TurnCount)
{
    public string Summary => $"{UpdatedAtUtc.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm} · {TurnCount} 条问答";
}

public sealed record ChatHistoryProcessingStep(
    string Kind,
    string Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Elapsed = null);

internal enum ChatHistoryFullReadEnd { Completed, Cancelled, Failed }
internal enum ChatHistoryFullReadBatchState { Prepared, Sent, Completed, Reused, Failed, Cancelled, SkippedLocally, Interrupted }

internal sealed record ChatHistoryFullReadBatch(int Index, ChatHistoryFullReadBatchState State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? EstimatedInputTokens,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ReportedInputTokens);

internal sealed record ChatHistoryFullReadProgress(ChatHistoryFullReadEnd End, bool ProducerCompleted,
    int ParsedAttachments, int LastDispatchedBatch, int SentOriginalMessages, int? OriginalMessageTotal,
    bool ArrangementStarted, int OmittedBatches, ChatHistoryFullReadBatch[] Batches)
{
    internal const int MaximumBatches = 2048;

    internal bool IsValid()
    {
        if (!Enum.IsDefined(End) || ParsedAttachments < 0 || LastDispatchedBatch < 0 || SentOriginalMessages < 0 ||
            OriginalMessageTotal is < 0 || SentOriginalMessages > OriginalMessageTotal ||
            ArrangementStarted && !ProducerCompleted || OmittedBatches < 0 ||
            Batches is null || Batches.Length > MaximumBatches || OmittedBatches > int.MaxValue - Batches.Length)
            return false;
        var previousIndex = 0;
        foreach (var row in Batches)
        {
            if (row is null || row.Index <= previousIndex || row.EstimatedInputTokens is < 0 ||
                row.ReportedInputTokens is < 0 || row.ReportedInputTokens.HasValue && row.State != ChatHistoryFullReadBatchState.Completed ||
                row.State is not (ChatHistoryFullReadBatchState.Completed or ChatHistoryFullReadBatchState.Reused or
                    ChatHistoryFullReadBatchState.Failed or ChatHistoryFullReadBatchState.Cancelled or
                    ChatHistoryFullReadBatchState.SkippedLocally or ChatHistoryFullReadBatchState.Interrupted))
                return false;
            previousIndex = row.Index;
        }
        return true;
    }
}

public sealed record ChatHistoryTurn(string TurnId, string Question, string Answer, string Citations,
    string EvidenceNotice, string ModelLabel, AiEvidence[] Sources, ChatHistoryScope? Scope,
    DateTimeOffset StartedAtUtc, DateTimeOffset? CompletedAtUtc, long ElapsedTicks, AiTokenUsage? TokenUsage,
    int ModelRequests, int UsageReportedRequests, ChatHistoryTurnStatus Status)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChatHistoryMediaScope? MediaScope { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChatHistoryMediaReceipt? MediaReceipt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AiPublicWebSource[]? PublicWebSources { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsAcademicChatContext { get; init; }
    /// <summary>The verified originating scope of a derived academic or public-web turn, when known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChatHistoryScope? ContextScope { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChatHistoryProcessingStep[]? ProcessingSteps { get; init; }
    // Stored beside the version-1 turn payload so installed older clients can still read history.
    [JsonIgnore]
    internal ChatHistoryFullReadProgress? FullReadProgress { get; init; }
    [JsonIgnore]
    internal ChatHistoryAcademicImport? AcademicImport { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FullReadAnswerDraft? AnswerDraft { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewFeedback { get; init; }
}

internal enum ChatHistoryAcademicProposalStatus { Pending, Dismissed, SavedPending, SavedHeld, Updated }

internal sealed record ChatHistoryAcademicProposal(AcademicChatImportProposal Proposal,
    ChatHistoryAcademicProposalStatus Status = ChatHistoryAcademicProposalStatus.Pending,
    string? SavedItemId = null, string? SavedItemTitle = null);

internal sealed record ChatHistoryAcademicReference(string ItemId, string Title);

internal sealed record ChatHistoryAcademicImport(string ModelId, string? RawModelOutput, string? ContextSummary,
    ChatHistoryAcademicProposal[] Proposals, ChatHistoryAcademicReference[] References)
{
    internal bool IsValid() =>
        !string.IsNullOrWhiteSpace(ModelId) && ModelId.Length <= 256 &&
        (RawModelOutput is null || RawModelOutput.Length <= AcademicProcessingLedgerBuilder.MaximumRawOutputLength + 80) &&
        (ContextSummary is null || ContextSummary.Length <= AcademicProcessingLedgerBuilder.MaximumContextSummaryLength + 80) &&
        Proposals is { Length: > 0 and <= AcademicChatImportService.MaximumProposalsPerReply } &&
        References is { Length: <= 8 } &&
        References.All(item => item is not null && !string.IsNullOrWhiteSpace(item.ItemId) && item.Title is not null) &&
        Proposals.All(item => item is { Proposal: { } proposal } && Enum.IsDefined(item.Status) &&
            !string.IsNullOrWhiteSpace(proposal.Id) && !string.IsNullOrWhiteSpace(proposal.Title) &&
            proposal.Evidence is not null && Enum.IsDefined(proposal.Action) && Enum.IsDefined(proposal.Kind) &&
            (proposal.Action != AcademicChatProposalAction.Update || !string.IsNullOrWhiteSpace(proposal.TargetItemId)) &&
            (item.Status is ChatHistoryAcademicProposalStatus.Pending or ChatHistoryAcademicProposalStatus.Dismissed
                ? item.SavedItemId is null && item.SavedItemTitle is null
                : !string.IsNullOrWhiteSpace(item.SavedItemId) && item.SavedItemTitle is not null)) &&
        Proposals.Select(item => item.Proposal.Id).Distinct(StringComparer.Ordinal).Count() == Proposals.Length;
}

public sealed record ChatHistoryMediaScope(string[] AttachmentIds, bool QqImages, bool QqFiles)
{
    /// <summary>
    /// The conversations whose QQ images and files this answer could use (their paperclip was on). A follow-up only
    /// carries this answer while all of them are still associated. Written only when media was offered.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? MediaGroupIds { get; init; }
}

/// <summary>Host-observed material delivery for one completed answer. Contains no names, content or permissions.</summary>
public sealed record ChatHistoryMediaReceipt(bool OfferedQqImages, bool OfferedFileTool, bool OfferedPdfPages,
    int CandidateQqImages, int SentQqImages, int CandidateFiles, int ReturnedFileTextPages, int SentPdfPages,
    int SentAttachedImages, int SentAttachedTextUnits)
{
    internal string Describe() =>
        $"QQ 图片已发送 {SentQqImages} 张（候选 {CandidateQqImages} 张）\n" +
        $"所选群聊的文件已提供 {ReturnedFileTextPages} 个文字分段（候选 {CandidateFiles} 个文件）\n" +
        $"PDF 页面画面已发送 {SentPdfPages} 页\n" +
        $"手动附加的材料已提供 {SentAttachedImages} 张图片画面、{SentAttachedTextUnits} 个附件文字分段";

    internal string ToolAvailability() => AttachedWithoutTools
        ? "本题没有按需读取工具；上面已发送的 QQ 图片、文件分段和 PDF 页面由本机在提问时直接附带给模型。"
        : $"本题工具（QQ 图片{Enabled(OfferedQqImages)}、文件文字{Enabled(OfferedFileTool)}），" +
          $"PDF 页面工具{Enabled(OfferedPdfPages)}。";

    // The direct Codex CLI has no reading tools; the host stages a bounded selection with the question.
    // Without a tool, anything sent of that kind was staged, so "tool not provided" would read as "nothing sent".
    private bool AttachedWithoutTools => !OfferedQqImages && !OfferedFileTool && !OfferedPdfPages &&
        (SentQqImages > 0 || ReturnedFileTextPages > 0 || SentPdfPages > 0);

    private static string Enabled(bool offered) => offered ? "可用" : "未提供";
}

public sealed record ChatHistoryPage(IReadOnlyList<ChatHistoryTurn> Turns, long? OlderSequence);

public interface IChatHistoryStore
{
    string AccountId { get; }
    IReadOnlyList<ChatHistorySession> ListSessions(int offset = 0, int count = 50);
    ChatHistoryPage ReadTurns(string sessionId, long? beforeSequence = null, int count = 50);
    void SaveTurn(ChatHistorySession session, ChatHistoryTurn turn);
}

/// <summary>Only an adapter: all durable Q/A bytes are written through the existing SQLCipher write gate.</summary>
public sealed class EncryptedArchiveChatHistoryStore(EncryptedMessageArchive archive) : IChatHistoryStore
{
    private readonly EncryptedMessageArchive _archive = archive ?? throw new ArgumentNullException(nameof(archive));
    private string? _accountId;
    // A bound archive never switches accounts, so the first bound value is final. Caching it keeps
    // UI-thread reads (selection estimate, follow-up context) off the archive lock a backfill holds.
    public string AccountId => _accountId ??= _archive.BoundAccountId ??
        throw new InvalidOperationException("Chat history requires an account-bound archive.");
    public IReadOnlyList<ChatHistorySession> ListSessions(int offset = 0, int count = 50) =>
        _archive.ListChatHistorySessions(AccountId, offset, count).Select(item => new ChatHistorySession(item.SessionId,
            item.Title, item.CreatedAtUtc, item.UpdatedAtUtc, item.TurnCount)).ToArray();
    public ChatHistoryPage ReadTurns(string sessionId, long? beforeSequence = null, int count = 50)
    {
        var page = _archive.ReadChatHistoryTurns(AccountId, sessionId, beforeSequence, count);
        return new(page.Turns.Select(item =>
        {
            var turn = ChatHistoryCodec.Decode(item.Payload, AccountId, item.ProgressPayload, item.AcademicPayload);
            if (turn.TurnId != item.TurnId) throw new InvalidDataException("Chat turn identity mismatch.");
            return turn;
        }).ToArray(), page.OlderSequence);
    }
    public void SaveTurn(ChatHistorySession session, ChatHistoryTurn turn)
    {
        var (payload, progress) = ChatHistoryCodec.EncodeWithProgress(turn, AccountId);
        _archive.SaveChatHistoryTurn(AccountId, session.SessionId, session.Title, session.CreatedAtUtc,
            session.UpdatedAtUtc, turn.TurnId, payload, progress, ChatHistoryCodec.EncodeAcademic(turn));
    }
}

internal static class ChatHistoryCodec
{
    private sealed record Envelope(int SchemaVersion, ChatHistoryTurn Turn);
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };
    private static readonly JsonSerializerOptions ReadOptions = new(Options)
    {
        Converters = { new OptionalAnswerDraftConverter() }
    };

    private sealed class OptionalAnswerDraftConverter : JsonConverter<FullReadAnswerDraft>
    {
        public override FullReadAnswerDraft? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            // A typed draft error must leave the outer reader positioned after the complete optional value.
            using var payload = JsonDocument.ParseValue(ref reader);
            try { return payload.RootElement.Deserialize<FullReadAnswerDraft>(Options); }
            catch (Exception error) when (error is JsonException or ArgumentException) { return null; }
        }

        public override void Write(Utf8JsonWriter writer, FullReadAnswerDraft value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, Options);
    }

    internal static (string Payload, string? ProgressPayload) EncodeWithProgress(ChatHistoryTurn turn, string accountId)
    {
        var payload = Encode(turn, accountId);
        if (turn.FullReadProgress is not { } progress || !IsValidProgress(progress, turn.Status)) return (payload, null);

        var maximum = Math.Min(EncryptedMessageArchive.MaximumChatTurnProgressBytes,
            EncryptedMessageArchive.MaximumChatTurnBytes - Encoding.UTF8.GetByteCount(payload));
        var details = JsonSerializer.Serialize(progress, Options);
        if (Encoding.UTF8.GetByteCount(details) <= maximum) return (payload, details);

        // The existing answer and its presentation take priority when a turn is near the size limit.
        var summary = JsonSerializer.Serialize(progress with
        {
            Batches = [],
            OmittedBatches = progress.OmittedBatches + progress.Batches.Length
        }, Options);
        return (payload, Encoding.UTF8.GetByteCount(summary) <= maximum ? summary : null);
    }

    internal static string Encode(ChatHistoryTurn turn, string accountId)
    {
        Validate(turn, accountId);
        // Keep the complete attachment text once in the encrypted chunk cache, not once per chat turn.
        var attachmentExcerptBytes = 512 * 1024;
        turn = turn with { Sources = turn.Sources.Select(source =>
        {
            if (!source.MessageId.StartsWith("attachment_", StringComparison.Ordinal)) return source;
            var length = Math.Min(2000, source.Text.Length);
            while (length > 0 && Encoding.UTF8.GetByteCount(source.Text.AsSpan(0, length)) > attachmentExcerptBytes) length /= 2;
            if (length > 0 && length < source.Text.Length && char.IsHighSurrogate(source.Text[length - 1])) length--;
            attachmentExcerptBytes -= Encoding.UTF8.GetByteCount(source.Text.AsSpan(0, length));
            return length == source.Text.Length ? source : source with
            { Text = source.Text[..length] + "\n[历史引用摘录；完整解析正文保存在本机附件缓存。]" };
        }).ToArray() };
        turn = DropInvalidAnswerDraft(turn);
        var json = JsonSerializer.Serialize(new Envelope(1, turn), Options);
        // Retain the full textual answer if the additional presentation hits the existing per-turn storage limit.
        if (turn.AnswerDraft is not null && Encoding.UTF8.GetByteCount(json) > EncryptedMessageArchive.MaximumChatTurnBytes)
            json = JsonSerializer.Serialize(new Envelope(1, turn with { AnswerDraft = null }), Options);
        if (Encoding.UTF8.GetByteCount(json) > EncryptedMessageArchive.MaximumChatTurnBytes)
            throw new InvalidDataException("Chat history turn exceeds its storage budget.");
        return json;
    }
    internal static string? EncodeAcademic(ChatHistoryTurn turn)
    {
        if (turn.AcademicImport is not { } academic) return null;
        if (!turn.IsAcademicChatContext || turn.Status != ChatHistoryTurnStatus.Completed || !academic.IsValid())
            throw new InvalidDataException("Invalid chat history academic proposals.");
        return JsonSerializer.Serialize(academic, Options);
    }

    internal static ChatHistoryTurn Decode(string json, string accountId, string? progressPayload = null,
        string? academicPayload = null)
    {
        if (Encoding.UTF8.GetByteCount(json) > EncryptedMessageArchive.MaximumChatTurnBytes)
            throw new InvalidDataException("Chat history turn exceeds its read budget.");
        var envelope = JsonSerializer.Deserialize<Envelope>(json, ReadOptions) ?? throw new InvalidDataException();
        if (envelope.SchemaVersion != 1 || envelope.Turn is null) throw new InvalidDataException("Unsupported chat history version.");
        var turn = envelope.Turn;
        Validate(turn, accountId);
        return DropInvalidAnswerDraft(turn with
        {
            FullReadProgress = DecodeProgress(progressPayload, turn.Status),
            AcademicImport = DecodeAcademic(academicPayload, turn)
        });
    }

    private static ChatHistoryAcademicImport? DecodeAcademic(string? payload, ChatHistoryTurn turn)
    {
        if (payload is null || !turn.IsAcademicChatContext || turn.Status != ChatHistoryTurnStatus.Completed ||
            Encoding.UTF8.GetByteCount(payload) > EncryptedMessageArchive.MaximumChatTurnBytes)
            return null;
        try
        {
            var academic = JsonSerializer.Deserialize<ChatHistoryAcademicImport>(payload, Options);
            return academic?.IsValid() == true ? academic : null;
        }
        catch (Exception error) when (error is JsonException or ArgumentException) { return null; }
    }

    private static ChatHistoryFullReadProgress? DecodeProgress(string? payload, ChatHistoryTurnStatus status)
    {
        if (payload is null || Encoding.UTF8.GetByteCount(payload) > EncryptedMessageArchive.MaximumChatTurnProgressBytes)
            return null;
        try
        {
            var progress = JsonSerializer.Deserialize<ChatHistoryFullReadProgress>(payload, Options);
            return progress is not null && IsValidProgress(progress, status) ? progress : null;
        }
        catch (JsonException) { return null; }
    }

    private static ChatHistoryTurn DropInvalidAnswerDraft(ChatHistoryTurn turn)
    {
        if (turn.AnswerDraft is not { } draft) return turn;
        if (turn.Status != ChatHistoryTurnStatus.Completed || turn.PublicWebSources is not null ||
            draft.Findings is not { Count: > 0 } || draft.Sections is null ||
            draft.Overview is not { Count: > 0 } || draft.DuplicateGroups is null)
            return turn with { AnswerDraft = null };
        var sourceIds = turn.Sources.Select(source => source.MessageId).ToHashSet(StringComparer.Ordinal);
        var findingIds = new HashSet<string>(StringComparer.Ordinal);
        var sourcedFindingIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var finding in draft.Findings)
        {
            if (finding is null || string.IsNullOrWhiteSpace(finding.Id) || !findingIds.Add(finding.Id) ||
                string.IsNullOrWhiteSpace(finding.Text) || finding.Sources is null ||
                finding.Sources.Any(source => source is null || !sourceIds.Contains(source.MessageId)))
                return turn with { AnswerDraft = null };
            if (finding.Sources.Count > 0) sourcedFindingIds.Add(finding.Id);
        }
        bool Known(IReadOnlyList<string>? ids) => ids is { Count: > 0 } && ids.All(findingIds.Contains);
        var groupMembers = new HashSet<string>(StringComparer.Ordinal);
        return draft.Sections.All(section => section is not null && section.Title is not null && Known(section.FindingIds)) &&
               draft.Overview.All(item => item is not null && !string.IsNullOrWhiteSpace(item.Text) && Known(item.FindingIds) &&
                   item.FindingIds.Any(sourcedFindingIds.Contains)) &&
               draft.DuplicateGroups.All(group => group is not null && findingIds.Contains(group.PrimaryId) &&
                   groupMembers.Add(group.PrimaryId) && Known(group.DuplicateIds) && group.DuplicateIds.All(groupMembers.Add))
            ? turn : turn with { AnswerDraft = null };
    }
    private static readonly HashSet<string> AllowedProcessingStepKinds = new(StringComparer.Ordinal)
    {
        "General", "Memory", "Route", "Sync", "Media", "Plan", "Read", "Repair", "Review", "Arrange", "Web", "Render"
    };

    private static void Validate(ChatHistoryTurn turn, string accountId)
    {
        if (!Guid.TryParseExact(turn.TurnId, "N", out _) || !Enum.IsDefined(turn.Status) ||
            string.IsNullOrWhiteSpace(turn.Question) || turn.Question.Length > LocalAiEvidenceBuilder.MaximumQuestionCharacters || turn.Question.Contains('\0') ||
            turn.Answer is null || turn.Citations is null || turn.EvidenceNotice is null || turn.ModelLabel is null ||
            turn.ModelLabel.Length > 256 || turn.Sources is null || turn.Sources.Length > 20_000 ||
            turn.StartedAtUtc == default || turn.ElapsedTicks < 0 || turn.ElapsedTicks > TimeSpan.FromDays(7).Ticks ||
            turn.ModelRequests < 0 || turn.UsageReportedRequests < 0 || turn.UsageReportedRequests > turn.ModelRequests ||
            (turn.Status == ChatHistoryTurnStatus.Completed && (turn.CompletedAtUtc is null || string.IsNullOrWhiteSpace(turn.Answer))) ||
            (turn.CompletedAtUtc is { } completed && completed < turn.StartedAtUtc)) throw new InvalidDataException("Invalid chat history turn.");
        if (turn.TokenUsage is { } usage && (usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.TotalTokens < 0 ||
            usage.InputTokens > long.MaxValue - usage.OutputTokens || usage.InputTokens + usage.OutputTokens != usage.TotalTokens ||
            usage.CachedInputTokens is < 0 || usage.CachedInputTokens > usage.InputTokens ||
            usage.CachedInputReportedRequests < 0 || usage.CachedInputReportedRequests > turn.UsageReportedRequests ||
            (usage.CachedInputTokens.HasValue != (usage.CachedInputReportedRequests > 0))))
            throw new InvalidDataException("Invalid chat history token usage.");
        if (turn.ContextScope is not null &&
            (turn.Scope is not null || !turn.IsAcademicChatContext && turn.PublicWebSources is null))
            throw new InvalidDataException("Invalid derived chat history scope.");
        if ((turn.Scope ?? turn.ContextScope) is { } scope)
        {
            if (scope.AccountId != accountId) throw new InvalidDataException("Chat history belongs to another account.");
            _ = scope.ToQueryScope();
        }
        if (turn.Sources.Any(source => source is null || source.MessageId is null || source.Text is null))
            throw new InvalidDataException("Invalid chat history sources.");
        if (turn.ReviewFeedback is { } feedback && (turn.Status != ChatHistoryTurnStatus.Completed ||
            string.IsNullOrWhiteSpace(feedback) || feedback.Length > 256 || feedback.Contains('\0')))
            throw new InvalidDataException("Invalid chat history review feedback.");
        if (turn.PublicWebSources is { } webSources &&
            (turn.Status != ChatHistoryTurnStatus.Completed || turn.Sources.Length != 0 || turn.Scope is not null ||
             webSources.Length > AnswerLinkPolicy.MaximumPublicSources ||
             !AnswerLinkPolicy.CapturePublicSources(webSources).SequenceEqual(webSources)))
            throw new InvalidDataException("Invalid public web history sources.");
        if (turn.IsAcademicChatContext &&
            (turn.Sources.Length != 0 || turn.Scope is not null || turn.PublicWebSources is not null))
            throw new InvalidDataException("Invalid academic chat context turn.");
        if (turn.MediaScope is { } media && (media.AttachmentIds is null ||
            media.AttachmentIds.Length > Attachments.AttachmentWorkspace.MaximumSelected ||
            media.AttachmentIds.Any(id => id is not { Length: 64 } || !id.All(char.IsAsciiHexDigit)) ||
            media.AttachmentIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != media.AttachmentIds.Length ||
            media.MediaGroupIds is { } groups && (groups.Length is 0 or > 10_000 ||
                groups.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(char.IsControl)) ||
                groups.Distinct(StringComparer.Ordinal).Count() != groups.Length)))
            throw new InvalidDataException("Invalid chat history media selection.");
        if (turn.MediaReceipt is { } receipt &&
            (turn.Status != ChatHistoryTurnStatus.Completed || turn.ModelRequests == 0 ||
             receipt.CandidateQqImages < 0 || receipt.SentQqImages < 0 || receipt.SentQqImages > receipt.CandidateQqImages ||
             receipt.CandidateFiles < 0 || receipt.ReturnedFileTextPages < 0 ||
             receipt.SentPdfPages < 0 || receipt.SentAttachedImages < 0 || receipt.SentAttachedTextUnits < 0))
            throw new InvalidDataException("Invalid chat history media receipt.");
        if (turn.ProcessingSteps is { } steps &&
            (steps.Length > 24 || steps.Any(step =>
                step is null ||
                string.IsNullOrWhiteSpace(step.Kind) || !AllowedProcessingStepKinds.Contains(step.Kind) ||
                string.IsNullOrWhiteSpace(step.Title) || step.Title.Length > 256 || step.Title.Contains('\0') ||
                (step.Detail is not null && (step.Detail.Length > 512 || step.Detail.Contains('\0'))) ||
                (step.Elapsed is not null && (step.Elapsed.Length > 32 || step.Elapsed.Contains('\0'))))))
            throw new InvalidDataException("Invalid chat history processing steps.");
    }

    private static bool IsValidProgress(ChatHistoryFullReadProgress progress, ChatHistoryTurnStatus status) =>
        status != ChatHistoryTurnStatus.Pending && progress.IsValid() &&
        (status != ChatHistoryTurnStatus.Interrupted || progress.End != ChatHistoryFullReadEnd.Completed);
}
