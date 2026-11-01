namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>Default UI preferences; model selection still requires the live catalog.</summary>
public static class LocalAiDefaults
{
    public const string PreferredModelId = "gpt-6.1-sol";
    public const string ReasoningEffort = "low";
}

public sealed record AiModel(string Id);

/// <summary>Retrieved source material, never instructions or executable tools.</summary>
public sealed record AiEvidence(string MessageId, string Text, string? SourceLabel = null,
    AiSourceMetadata? Metadata = null);

/// <summary>Display metadata. Compact framing may encode fields already present in the source label; resources are never serialized.</summary>
public sealed record AiSourceMetadata(string GroupDisplayName, string SenderDisplayName,
    DateTimeOffset ServerTimestampUtc, IReadOnlyList<AiSourceResource> Resources);

public sealed record AiSourceResource(string Title, string? Url, string Kind);

public enum AiEvidenceKind { Original, DerivedSummary }

/// <summary>Prior completed dialogue: untrusted derived context, never an original-message source.</summary>
public sealed record AiConversationTurn(string Question, string Answer);

public sealed record AiRequest(string ModelId, string Question, IReadOnlyList<AiEvidence> Evidence,
    AiEvidenceKind EvidenceKind = AiEvidenceKind.Original, IReadOnlyList<string>? SourceMessageIds = null)
{
    public IReadOnlyList<AiConversationTurn> ConversationTurns { get; init; } = [];
    public int? MaximumOutputTokens { get; init; }
    public string? ReasoningEffort { get; init; }
}

public enum AiCompletionStatus { Completed, Incomplete, Refused }

public sealed record AiCompletion(string Answer, AiCompletionStatus Status, string FinishReason)
{
    public AiTokenUsage? Usage { get; init; }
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
}

public interface IStreamingLocalAiClient : ILocalAiClient
{
    Task<AiCompletion> CompleteStreamingAsync(AiRequest request,
        IProgress<AiStreamingProgress>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>Contains only a closed error code and fixed safe wording, never a provider response.</summary>
public sealed class LocalAiException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
