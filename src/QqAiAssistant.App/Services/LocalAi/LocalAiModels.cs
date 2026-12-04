using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>Default UI preferences; model selection still requires the live catalog.</summary>
public static class LocalAiDefaults
{
    public const string PreferredModelId = "gpt-6.1-terra";
    public const string PreferredModelName = "GPT-6.1 Terra";
    public const string ReasoningEffort = "medium";
}

public sealed record AiModel(string Id);

/// <summary>Retrieved source material, never instructions or executable tools.</summary>
public sealed record AiEvidence(string MessageId, string Text, string? SourceLabel = null,
    AiSourceMetadata? Metadata = null)
{
    /// <summary>Local display-only reference to the explicitly selected original, never a model-supplied path.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AiLocalAttachmentSource? LocalAttachment { get; init; }
    internal bool? LocalAttachmentHasText { get; init; }
    internal int? LocalAttachmentPage { get; init; }
    internal bool LocalAttachmentIsOcr { get; init; }
    /// <summary>An earlier message supplied for context and supplemental quotations only.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsReadOnlyOverlapContext { get; init; }
    /// <summary>Verbatim suffix of the previous slice, carried separately under this source's unique ID.</summary>
    internal string? ReadOnlyOverlapPrefix { get; init; }
    /// <summary>Local archive identities for evidence whose wire ID is an alias or whose quotes span messages.</summary>
    internal IReadOnlyList<AiQqMessageSource> QqMessageSources { get; init; } = [];
    internal bool IsPriorGroupBackground { get; init; }
    internal string? AcademicContextFor { get; init; }
    internal string? AcademicLookupStatus { get; init; }
    internal IReadOnlyList<AcademicCatalogScheduleEvidence> AcademicPriorScheduleEvidence { get; init; } = [];
    internal string? AcademicActivityClarificationContext { get; init; }
    /// <summary>Local verification feedback for a repair re-read; metadata, never source text.</summary>
    internal string? AcademicRepairFeedback { get; init; }
    internal AcademicRecheckTarget? AcademicRecheckTarget { get; init; }
    internal bool AcademicBackgroundOnly { get; init; }
    internal bool AcademicTranscriptOnly { get; init; }
    /// <summary>A proven reply edge links this context to AcademicContextFor; not inferred from proximity.</summary>
    internal bool AcademicExplicitReplyContext { get; init; }
    internal string? AcademicRelatedGroupName { get; init; }
    internal AiAcademicCommunityGroup? AcademicCommunityGroup { get; init; }
    internal AiAcademicMessageOrigin? AcademicMessageOrigin { get; init; }
    /// <summary>Stable opaque identity joining this source to its group background, independent of names and batch aliases.</summary>
    internal string? AcademicBackgroundGroupId { get; init; }
    /// <summary>Who sent this message, as shown in the group. Academic extraction only; a name, never an instruction.</summary>
    internal string? AcademicSender { get; init; }
    internal IReadOnlyList<AcademicQqMention> AcademicQqMentions { get; init; } = [];
    /// <summary>Recorded metadata and derived summary for memory learning only; never quotation evidence.</summary>
    internal string? AcademicLearningContext { get; init; }
    internal AcademicLinkedScheduleMaterial? AcademicLinkedMaterial { get; init; }
    internal bool AcademicLinkedMaterialUnread { get; init; }
    /// <summary>Recorded replies resolved only among this selection's sources; never inserted into quotation text.</summary>
    internal IReadOnlyList<string> ReplyToMessageIds { get; init; } = [];
    /// <summary>Local ordering anchor for material staged from a QQ message.</summary>
    internal string? FullReadAnchorMessageId { get; init; }
}

public sealed record AiLocalAttachmentSource(string DocumentId, string DisplayName, bool IsImage);

internal sealed record AiQqMessageSource(string GroupId, string GroupName, string MessageId);

internal sealed record AiAcademicCommunityGroup(string Alias, string DisplayName);

/// <summary>Local archive identity and the parts of the display label needed to share a message's content.</summary>
internal sealed record AiAcademicMessageOrigin(string MessageId, string Role, string SentAtLabel);

internal sealed record AiAcademicExistingItem(string NoticeMessageId, string TargetItem, string SourceMessageId,
    string Title, string Kind, string? Course, DateOnly? Date, TimeOnly? Time);

/// <summary>Round 2 on-demand full details of an authorized saved item, attached only to the requesting notice.</summary>
internal sealed record AiAcademicExpandedSavedItem(string NoticeMessageId, AcademicSavedItemDetail Item);

/// <summary>An earlier message's verbatim fragment awaiting completion, under a request-local alias such as f1.</summary>
internal sealed record AiAcademicOpenFragment(string Id, string SentAtLabel, string Quote, string Missing,
    string? BackgroundGroupId = null);

/// <summary>Display metadata. Compact framing may encode fields already present in the source label; resources are never serialized.</summary>
public sealed record AiSourceMetadata(string GroupDisplayName, string SenderDisplayName,
    DateTimeOffset ServerTimestampUtc, IReadOnlyList<AiSourceResource> Resources)
{
    public string? GroupId { get; init; }
}

public sealed record AiSourceResource(string Title, string? Url, string Kind, int? ElementPosition = null);

/// <summary>A public page returned by a web tool, independent of QQ/archive citations.</summary>
public sealed record AiPublicWebSource(string Url, string Title)
{
    public bool WasOpened { get; init; }
}

public enum AiEvidenceKind { Original, DerivedSummary }

/// <summary>Closed output contracts for full-range reading; separate from academic extraction.</summary>
internal enum FullReadResponseKind { None, Findings, Arrangement, EvidenceReview, NoFindingsAnswer }

internal sealed record AiQuoteRepairTarget(string Key, string MessageId, string FindingText, string InvalidQuote);

internal sealed record AiEvidenceReviewSource(string MessageId, string Quote);

/// <summary>An untrusted draft to check against the same originals; never a new source.</summary>
internal sealed record AiEvidenceReviewFinding(string Key, string Text, string Topic,
    IReadOnlyList<AiEvidenceReviewSource> Sources, bool Editable);

/// <summary>Prior completed dialogue: untrusted derived context, never an original-message source.</summary>
public sealed record AiConversationTurn(string Question, string Answer);

/// <summary>One completed append-only turn recorded for exact prefix replay on stateless HTTP APIs.</summary>
internal sealed record AiAppendTurn(string UserPrompt, string AssistantResponse);

/// <summary>
/// Tracks an append-only multi-turn session bound to one immutable scope/batch so follow-up passes
/// (QuoteRepair, EvidenceReview, same-scope follow-ups) append to the existing context instead of
/// inverting prompt order or re-sending original evidence from scratch. Reset on scope change.
/// </summary>
internal sealed class AiAppendSession(string sessionKey, bool keepAliveForFollowUps = false)
{
    private readonly Lock _gate = new();
    private readonly List<AiAppendTurn> _priorTurns = [];
    private string? _initialSystemPrompt;
    private CitationAliasTransport? _activeCitations;

    internal string SessionKey { get; } = sessionKey;
    internal bool KeepAliveForFollowUps { get; } = keepAliveForFollowUps;

    internal bool HasPriorTurns
    {
        get { lock (_gate) return _priorTurns.Count > 0; }
    }

    internal string? InitialSystemPrompt
    {
        get { lock (_gate) return _initialSystemPrompt; }
    }

    internal CitationAliasTransport? ActiveCitations
    {
        get { lock (_gate) return _activeCitations; }
    }

    internal AiAppendTurn[] SnapshotPriorTurns()
    {
        lock (_gate) return _priorTurns.ToArray();
    }

    internal void RecordCompletedTurn(string systemPrompt, string userPrompt, string assistantResponse,
        CitationAliasTransport? citations)
    {
        lock (_gate)
        {
            _initialSystemPrompt ??= systemPrompt;
            _activeCitations ??= citations;
            _priorTurns.Add(new(userPrompt, assistantResponse));
        }
    }

    internal void Reset()
    {
        lock (_gate)
        {
            _priorTurns.Clear();
            _initialSystemPrompt = null;
            _activeCitations = null;
        }
    }
}

// Implemented by transports that can distinguish local preparation from starting the request.
internal interface IReportsFullReadBatchDispatch { }

public sealed record AiRequest(string ModelId, string Question, IReadOnlyList<AiEvidence> Evidence,
    AiEvidenceKind EvidenceKind = AiEvidenceKind.Original, IReadOnlyList<string>? SourceMessageIds = null)
{
    public bool EnablePublicWeb { get; init; }
    // Set only on archive chat requests. Other workflows retain their own wire format.
    internal bool? QuestionAfterMaterial { get; init; }
    internal FullReadResponseKind FullReadResponse { get; init; }
    internal Action? OnFullReadBatchDispatched { get; init; }
    internal bool IncludeFullReadOverview { get; init; }
    internal bool IsStandaloneArchiveSummary { get; init; }
    internal AiAppendSession? AppendSession { get; init; }
    internal IReadOnlyList<AiQuoteRepairTarget> QuoteRepairTargets { get; init; } = [];
    internal bool IsQuoteRepair => QuoteRepairTargets is { Count: > 0 };
    internal IReadOnlyList<AiEvidenceReviewFinding> ReviewFindings { get; init; } = [];
    internal bool IsEvidenceReview => FullReadResponse == FullReadResponseKind.EvidenceReview;
    internal bool IsTextOnlyVerification => IsQuoteRepair || IsEvidenceReview;
    internal bool IsNoFindingsAnswer => FullReadResponse == FullReadResponseKind.NoFindingsAnswer;
    internal bool IsTextOnlyArchiveStage => IsTextOnlyVerification || IsNoFindingsAnswer;
    internal bool IsAcademicExtraction { get; init; }
    internal bool IsAcademicScheduleReview { get; init; }
    internal bool IsAcademicCommunityExtraction { get; init; }
    internal bool IsAcademicChronologicalRead { get; init; }
    internal bool IsAcademicMemoryLearning { get; init; }
    internal bool IsAcademicGroupBackground { get; init; }
    internal bool IsMemoryEditing { get; init; }
    internal bool IsChatRouting { get; init; }
    internal bool AllowPublicWebRoute { get; init; }
    /// <summary>
    /// Reads knowledge cards out of memory text and quotes all carried in the question itself: its own neutral
    /// instructions, no evidence list, no citation aliases and a plain JSON answer.
    /// </summary>
    internal bool IsKnowledgeReading { get; init; }
    internal IReadOnlyList<AiAcademicExistingItem> AcademicExistingItems { get; init; } = [];
    internal IReadOnlyList<AcademicSavedItemComparison> AcademicSavedItemComparisons { get; init; } = [];
    internal IReadOnlyList<AiAcademicExpandedSavedItem> AcademicExpandedSavedItems { get; init; } = [];
    internal IReadOnlyList<AiAcademicOpenFragment> AcademicOpenFragments { get; init; } = [];
    internal IReadOnlyList<QqAiAssistant.App.Services.Harness.HarnessImageAsset> AcademicImages { get; init; } = [];
    /// <summary>Name of the one group an official extraction batch comes from. Community batches name the group per message.</summary>
    internal string? AcademicGroupName { get; init; }
    internal bool IsAcademicMultiGroupExtraction { get; init; }
    /// <summary>Stable short group tag of the current official/chronological batch, matching saved_items_for_comparison[].group.</summary>
    internal string? AcademicGroupCode { get; init; }
    /// <summary>Deterministic on-demand extraction rule modules appended after the stable prompt-cache prefix.</summary>
    internal string? AcademicBatchExtraRules { get; init; }
    internal string? WorkspaceFeedback { get; init; }
    public IReadOnlyList<AiConversationTurn> ConversationTurns { get; init; } = [];
    /// <summary>User-authored background and preferences, kept separate from authorized source evidence.</summary>
    public string? WorkspaceMemory { get; init; }
    /// <summary>Account-scoped, model-derived background, never confirmed identity or source evidence.</summary>
    internal string? DynamicContextMemory { get; init; }
    /// <summary>Exact local QQ identities that the per-group rows in dynamic context may refer to.</summary>
    internal IReadOnlyDictionary<string, string>? GroupBackgroundScope { get; init; }
    /// <summary>Previously saved group memory supplied as evidence during incremental memory synthesis.</summary>
    internal ModelMonitorGroupBackgroundTarget? PriorGroupBackground { get; init; }
    public int? MaximumOutputTokens { get; init; }
    public string? ReasoningEffort { get; init; }
}

public enum AiCompletionStatus { Completed, Incomplete, Refused }

public sealed record AiCompletion(string Answer, AiCompletionStatus Status, string FinishReason)
{
    public AiTokenUsage? Usage { get; init; }
    internal bool HasInvalidTokenUsage { get; init; }
    public IReadOnlyList<AiPublicWebSource> PublicWebSources { get; init; } = [];
    /// <summary>Citation markers removed because they named no source of this request; their sentences are kept.</summary>
    public int DroppedCitations { get; init; }
}

public interface ILocalAiClient
{
    Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default);
    Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Counts the provider's actual prepared model-visible wire text, without sending it.</summary>
public interface ILocalAiRequestInputSizer
{
    long GetInputUtf8ByteUpperBound(AiRequest request);
}

/// <summary>
/// In-memory, unverified generation preview. Text is never a completed answer or an
/// instruction; callers must gate it to the current scope and await final validation.
/// </summary>
public sealed record AiStreamingProgress(int ReceivedCharacters, string Text)
{
    public bool HasContent => ReceivedCharacters > 0;
    public string? Stage { get; init; }
    public string? ReasoningDelta { get; init; }
    internal bool IsMonitorOnly { get; init; }
}

public interface IStreamingLocalAiClient : ILocalAiClient
{
    Task<AiCompletion> CompleteStreamingAsync(AiRequest request,
        IProgress<AiStreamingProgress>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>Opt-in capability for thread-safe clients that can safely run independent model turns in parallel.</summary>
internal interface IConcurrentLocalAiClient
{
    int MaxConcurrentTurns { get; }
}

/// <summary>Optional per-evidence visual weight so FullReadPlanner packs attached images within one request's image cap without splitting text.</summary>
internal interface ILocalAiVisualBudget
{
    long MaximumRequestImageBytes { get; }
    bool TryGetVisualWeight(string evidenceId, out long encodedBytes, out long inputTokenUpperBound, string? modelId = null);
}

/// <summary>Contains only a closed error code and fixed safe wording, never a provider response.</summary>
public sealed class LocalAiException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
    // Set only where the transport can prove this request never reached the model.
    internal bool RejectedBeforeDispatch { get; set; }
    public DateTimeOffset? RetryAtUtc { get; init; }
    public bool IsAccountQuota { get; init; }
}
