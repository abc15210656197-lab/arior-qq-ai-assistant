using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private async Task<AiCompletion> CompleteWithRuleRequestsAsync(AiRequest request,
        IReadOnlyDictionary<string, AcademicNotice> notices, AcademicExtractionResult result, CancellationToken token)
    {
        var promptedForFinalAnswer = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            result.Composition = AcademicRequestComposition.Sum(result.Composition, AcademicRequestComposition.Of(request));
            AiCompletion completion;
            try { completion = await _client.CompleteAsync(request, token).ConfigureAwait(false); }
            catch (Exception error) when (result.TokenUsage is { } spent)
            {
                ReplyUsages.AddOrUpdate(error, spent);
                throw;
            }
            result.TokenUsage = AcademicRunTokenUsage.Sum(result.TokenUsage, AcademicRunTokenUsage.From(completion.Usage));
            token.ThrowIfCancellationRequested();
            if (completion.Status != AiCompletionStatus.Completed || completion.DroppedCitations != 0 ||
                completion.FinishReason == "length")
                return completion;

            var requested = ReadRequestedModules(completion.Answer, notices, request.IsAcademicCommunityExtraction, out var requestOnly);
            if (requested is null) return completion;
            var expanded = AcademicRuleModules.AppendRequested(request.AcademicBatchExtraRules, requested);
            if (expanded is null)
            {
                // A final extraction can still carry a redundant hint. A request-only reply needs one
                // explicit opportunity to finish, even when every ID was unknown or already supplied.
                if (!requestOnly) return completion;
                if (promptedForFinalAnswer)
                {
                    VerifyingReplyUsage.Value = result.TokenUsage;
                    throw Rejected(DiagnosticFailure.ExtractionItemCount, completion.Answer);
                }
                promptedForFinalAnswer = true;
                expanded = string.IsNullOrEmpty(request.AcademicBatchExtraRules) ? AcademicRuleModules.FinishWithoutAdditions :
                    request.AcademicBatchExtraRules + "\n\n" + AcademicRuleModules.FinishWithoutAdditions;
            }
            // Each productive turn adds at least one of seven fixed texts. Only instructions change.
            request = request with { AcademicBatchExtraRules = expanded };
        }
    }

    private static HashSet<string>? ReadRequestedModules(string answer, IReadOnlyDictionary<string, AcademicNotice> notices,
        bool community, out bool requestOnly)
    {
        requestOnly = false;
        // Ordinary final replies take the original typed parser path. JSON may escape letters in property names.
        if (!answer.Contains("request_rule_modules", StringComparison.Ordinal) && !answer.Contains("\\u", StringComparison.Ordinal))
            return null;
        JsonElement rows;
        try { rows = JsonSerializer.Deserialize<JsonElement>(AcademicJsonReply.Payload(answer), JsonOptions); }
        catch (JsonException) { return null; } // Let the existing mode-specific reply validation report the failure.
        if (rows.ValueKind != JsonValueKind.Array) return null;
        if (rows.GetArrayLength() > notices.Count)
        {
            if (!community) return null;
            // An oversized array can carry a valid final reply with duplicate rows. Only negotiate
            // on that path after strict reply and source validation, just as at extraction.
            try
            {
                if (ReadCommunityReply(answer, notices.Count).Any(row => row?.Source is not { } id || !notices.ContainsKey(id)))
                    return null;
            }
            catch (System.IO.InvalidDataException) { return null; }
        }

        HashSet<string>? ids = null;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("source", out var source) ||
                source.ValueKind != JsonValueKind.String || !notices.ContainsKey(source.GetString()!) ||
                !row.TryGetProperty("request_rule_modules", out var modules) || modules.ValueKind != JsonValueKind.Array)
                continue;
            ids ??= new(StringComparer.Ordinal);
            requestOnly |= !row.TryGetProperty("items", out _);
            foreach (var id in modules.EnumerateArray())
                if (id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 and <= 32 } name)
                    ids.Add(name);
        }
        return ids;
    }
}
