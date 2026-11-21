namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>Retains optional personal-context questions without changing the existing extraction API.</summary>
internal sealed class AcademicExtractionResult : Dictionary<string, IReadOnlyList<AcademicCandidate>>
{
    internal AcademicExtractionResult() : base(StringComparer.Ordinal) { }

    internal List<AcademicClarificationProposal> Clarifications { get; } = [];
    internal List<AcademicClarificationResolution> ClarificationResolutions { get; } = [];
    /// <summary>The model's per-notice lookup request (the lookup object, or the older lookup_terms as a search).</summary>
    internal Dictionary<string, AcademicLookupRequest> Lookups { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> BackgroundQuotes { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> DecisionReasons { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> RejectedRuleIds { get; } = new(StringComparer.Ordinal);
    internal string? RawModelOutput { get; set; }
    internal int LookupRounds { get; set; }

    internal static AcademicLookupRequest? RequestedLookup(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result, string id) =>
        result is AcademicExtractionResult extraction ? extraction.Lookups.GetValueOrDefault(id) : null;

    internal static string? BackgroundEvidence(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result, string id) =>
        result is AcademicExtractionResult extraction && result.GetValueOrDefault(id) is { Count: 0 }
            ? extraction.BackgroundQuotes.GetValueOrDefault(id) : null;

    internal static string? DecisionReason(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result, string id) =>
        result is AcademicExtractionResult extraction ? extraction.DecisionReasons.GetValueOrDefault(id) : null;

    internal static string? RejectedRuleId(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result, string id) =>
        result is AcademicExtractionResult extraction ? extraction.RejectedRuleIds.GetValueOrDefault(id) : null;

    internal static string? RawOutput(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.RawModelOutput : null;

    internal static int TotalLookupRounds(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.LookupRounds : 0;

    internal static IReadOnlyList<AcademicClarificationProposal> Questions(
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.Clarifications : [];

    internal static IReadOnlyList<AcademicClarificationResolution> Resolutions(
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.ClarificationResolutions : [];

    /// <summary>A re-read replaces the candidates, questions and lookup request for each returned message.</summary>
    internal static AcademicExtractionResult Merge(
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> first,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> second)
    {
        var merged = new AcademicExtractionResult
        {
            RawModelOutput = RawOutput(second) ?? RawOutput(first),
            LookupRounds = TotalLookupRounds(first) + Math.Max(1, TotalLookupRounds(second))
        };
        Copy(first);
        Copy(second);
        merged.Clarifications.AddRange(Questions(first).Where(question =>
            first.ContainsKey(question.Source.MessageId) && !second.ContainsKey(question.Source.MessageId)));
        merged.Clarifications.AddRange(Questions(second).Where(question => second.ContainsKey(question.Source.MessageId)));
        merged.ClarificationResolutions.AddRange(Resolutions(first).Where(resolution =>
            first.ContainsKey(resolution.Source.MessageId) && !second.ContainsKey(resolution.Source.MessageId)));
        merged.ClarificationResolutions.AddRange(Resolutions(second).Where(resolution => second.ContainsKey(resolution.Source.MessageId)));
        return merged;

        void Copy(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> source)
        {
            foreach (var (messageId, candidates) in source)
            {
                merged[messageId] = candidates;
                if (BackgroundEvidence(source, messageId) is { } quote) merged.BackgroundQuotes[messageId] = quote;
                else merged.BackgroundQuotes.Remove(messageId);
                if (RequestedLookup(source, messageId) is { } lookup) merged.Lookups[messageId] = lookup;
                else merged.Lookups.Remove(messageId);
                if (DecisionReason(source, messageId) is { } reason) merged.DecisionReasons[messageId] = reason;
                else merged.DecisionReasons.Remove(messageId);
                if (RejectedRuleId(source, messageId) is { } ruleId) merged.RejectedRuleIds[messageId] = ruleId;
                else merged.RejectedRuleIds.Remove(messageId);
            }
        }
    }
}
