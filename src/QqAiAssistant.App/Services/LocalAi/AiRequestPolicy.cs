namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>Pure, provider-neutral closed request validation. No credentials or I/O.</summary>
internal static class AiRequestPolicy
{
    internal static AiRequest ValidateAndCapture(AiRequest request, Func<string, bool> modelAllowed,
        Func<string, LocalAiException> error)
    {
        if (request is null || !IsModelId(request.ModelId)) throw error("invalid_input");
        if (!modelAllowed(request.ModelId)) throw error("model_not_listed");
        RequireText(request.Question, LocalAiClient.MaximumQuestionCharacters, error);
        if (!Enum.IsDefined(request.EvidenceKind)) throw error("invalid_input");
        if (request.MaximumOutputTokens is < 1 or > 8192) throw error("invalid_input");
        if (!ReasoningEffortPolicy.IsCapturedValue(request.ReasoningEffort)) throw error("invalid_input");
        if (request.EvidenceKind == AiEvidenceKind.Original && request.SourceMessageIds is not null)
            throw error("invalid_input");
        if (request.SourceMessageIds is { Count: > LocalAiClient.MaximumEvidenceCount }) throw error("input_too_large");
        if (request.EvidenceKind == AiEvidenceKind.DerivedSummary && request.SourceMessageIds is null)
            throw error("invalid_input");
        var sourceIds = request.SourceMessageIds?.ToArray();
        if (sourceIds is not null && (sourceIds.Any(id => !IsSourceId(id)) ||
            sourceIds.Distinct(StringComparer.Ordinal).Count() != sourceIds.Length)) throw error("invalid_input");
        if (request.Evidence is null || request.Evidence.Count > LocalAiClient.MaximumEvidenceCount)
            throw error("input_too_large");
        var evidence = request.Evidence.ToArray();
        if (evidence.Length > LocalAiClient.MaximumEvidenceCount) throw error("input_too_large");
        var total = 0;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in evidence)
        {
            if (item is null || !IsSourceId(item.MessageId) || !ids.Add(item.MessageId)) throw error("invalid_input");
            if (string.IsNullOrEmpty(item.Text) || item.Text.IndexOf('\0') >= 0) throw error("invalid_input");
            if (item.Text.Length > LocalAiClient.MaximumEvidenceCharacters) throw error("input_too_large");
            if (item.SourceLabel is not null) RequireText(item.SourceLabel, 1024, error);
            total = checked(total + item.Text.Length + (item.SourceLabel?.Length ?? 0));
            if (total > LocalAiClient.MaximumEvidenceCharacters) throw error("input_too_large");
        }
        IReadOnlyList<AiConversationTurn> conversationTurns;
        try { conversationTurns = LocalAiRequestSizer.CaptureConversationTurns(request.ConversationTurns); }
        catch (ArgumentException) { throw error("invalid_input"); }
        return new AiRequest(request.ModelId, request.Question, Array.AsReadOnly(evidence), request.EvidenceKind,
            sourceIds is null ? null : Array.AsReadOnly(sourceIds))
        { ConversationTurns = conversationTurns, MaximumOutputTokens = request.MaximumOutputTokens, ReasoningEffort = request.ReasoningEffort };
    }

    internal static bool IsModelId(string? id) => !string.IsNullOrEmpty(id) && id.Length <= 128 &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':' or '/');

    private static bool IsSourceId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 160 &&
        id.All(character => character >= '!' && character <= '~' && character is not '[' and not ']');

    private static void RequireText(string? text, int maximumLength, Func<string, LocalAiException> error)
    {
        if (string.IsNullOrWhiteSpace(text) || text.IndexOf('\0') >= 0) throw error("invalid_input");
        if (text.Length > maximumLength) throw error("input_too_large");
    }
}
