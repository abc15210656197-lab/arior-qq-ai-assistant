using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>
/// The AI review of knowledge cards the program's check could not settle. It sees each card with the original text it
/// rests on and says whether that text supports it as stable knowledge. A reply that does not complete or cannot be
/// read approves nothing.
/// </summary>
internal static class AcademicKnowledgeReview
{
    internal const int MaximumClaimsPerCall = 40;
    private const int MaximumOriginalLength = 1600;
    // Chinese stays readable on the wire rather than as \u escapes.
    private static readonly JsonSerializerOptions WireOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal const string Instruction = """
        以下知识卡片没有通过本机核对（引文在原文里找不到、关键词不在引文里，或内容像是含具体日期）。请逐条对照所附原文判断：原文是否支持这条知识，并且它是长期稳定的知识，而不是某次具体安排或日期。
        只输出 JSON 数组：[{"id":"k1","consistent":true}]，不要输出其他内容。
        """;

    internal sealed record Claim(string Text, string? Key, string Original);

    /// <summary>The indices of the claims the review approved, and the tokens its replies used.</summary>
    internal static async Task<(IReadOnlySet<int> Approved, AcademicRunTokenUsage? Usage)> ReviewAsync(ILocalAiClient client,
        string modelId, string? reasoningEffort, IReadOnlyList<Claim> claims, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(claims);
        var approved = new HashSet<int>();
        AcademicRunTokenUsage? usage = null;
        try
        {
            for (var start = 0; start < claims.Count; start += MaximumClaimsPerCall)
            {
                var chunk = claims.Skip(start).Take(MaximumClaimsPerCall).ToArray();
                var lines = chunk.Select((claim, index) => JsonSerializer.Serialize(new
                {
                    id = "k" + (index + 1), text = claim.Text, key = claim.Key,
                    original = claim.Original.Length > MaximumOriginalLength ? claim.Original[..MaximumOriginalLength] : claim.Original
                }, WireOptions));
                var completion = await client.CompleteAsync(new AiRequest(modelId, Instruction + "\n" + string.Join("\n", lines), [])
                    { IsKnowledgeReading = true, ReasoningEffort = reasoningEffort, MaximumOutputTokens = AiQuestionBudgetSettings.DefaultMaximumOutputTokens }, token).ConfigureAwait(false);
                usage = AcademicRunTokenUsage.Sum(usage, AcademicRunTokenUsage.From(completion.Usage));
                if (completion.Status != AiCompletionStatus.Completed || completion.FinishReason == "length")
                    throw new InvalidDataException("模型没有完成知识复核。");
                foreach (var index in ReadVerdicts(completion.Answer, chunk.Length)) approved.Add(start + index);
            }
        }
        catch (Exception error) when (error is LocalAiException or InvalidDataException)
        {
            AcademicNoticeExtractor.IncludeEarlierReplyUsage(error, usage);
            throw;
        }
        return (approved, usage);
    }

    private static HashSet<int> ReadVerdicts(string answer, int count)
    {
        var approved = new HashSet<int>();
        JsonDocument document;
        try { document = JsonDocument.Parse(JsonArrayText(answer), new JsonDocumentOptions { MaxDepth = 6 }); }
        catch (JsonException error) { throw new InvalidDataException("知识复核结果无法读取。", error); }
        using (document)
        {
            var entriesById = new Dictionary<int, JsonElement>();
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("知识复核未逐项完成。");
            foreach (var verdict in document.RootElement.EnumerateArray())
            {
                if (verdict.ValueKind != JsonValueKind.Object || !verdict.TryGetProperty("id", out var id) ||
                    id.ValueKind != JsonValueKind.String || id.GetString() is not { } text || !text.StartsWith('k') ||
                    !int.TryParse(text.AsSpan(1), out var number) || number < 1 || number > count ||
                    verdict.EnumerateObject().Count(property => property.NameEquals("id")) != 1 ||
                    !verdict.TryGetProperty("consistent", out var consistent) ||
                    verdict.EnumerateObject().Count(property => property.NameEquals("consistent")) != 1 ||
                    consistent.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException("知识复核未逐项完成。");
                if (!entriesById.TryAdd(number, verdict))
                {
                    if (!JsonElement.DeepEquals(entriesById[number], verdict))
                        throw new InvalidDataException("知识复核未逐项完成。");
                    continue;
                }
                if (consistent.GetBoolean()) approved.Add(number - 1);
            }
            if (entriesById.Count != count) throw new InvalidDataException("知识复核未逐项完成。");
        }
        return approved;
    }

    // Models sometimes wrap the array in a code fence or a sentence; only the outermost array is read.
    internal static string JsonArrayText(string answer)
    {
        var start = answer.IndexOf('[');
        var end = answer.LastIndexOf(']');
        if (start < 0 || end < start) throw new InvalidDataException("知识卡片输出没有 JSON 数组。");
        return answer[start..(end + 1)];
    }
}
