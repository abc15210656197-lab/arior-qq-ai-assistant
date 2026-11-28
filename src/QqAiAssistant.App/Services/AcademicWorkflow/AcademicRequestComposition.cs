using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>
/// What the organizing requests of one batch sent, measured in characters on this computer: the fixed organizing
/// instructions, the background (memory, knowledge cards, answers, learned rules), the saved items to compare with,
/// the messages with their context and materials, and how many images. The provider reports tokens; this shows where
/// they went. Every request counts in full, so a lookup round or a repair re-read adds its instructions again.
/// </summary>
public sealed record AcademicRequestComposition(int Calls, long InstructionCharacters, long BackgroundCharacters,
    long ComparisonCharacters, long MessageCharacters, int Images)
{
    private const long MaximumCharacters = 1L << 40;
    private static readonly JsonSerializerOptions MeasureOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal bool IsValid =>
        Calls is >= 0 and <= 10_000 && Images is >= 0 and <= 1_000_000 &&
        InstructionCharacters is >= 0 and <= MaximumCharacters && BackgroundCharacters is >= 0 and <= MaximumCharacters &&
        ComparisonCharacters is >= 0 and <= MaximumCharacters && MessageCharacters is >= 0 and <= MaximumCharacters;

    internal long TotalCharacters => InstructionCharacters + BackgroundCharacters + ComparisonCharacters + MessageCharacters;

    internal static AcademicRequestComposition Of(AiRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var background = (long)(request.WorkspaceMemory?.Length ?? 0) + (request.WorkspaceFeedback?.Length ?? 0) +
            (request.DynamicContextMemory?.Length ?? 0) +
            request.Evidence.Sum(row => row.AcademicContextFor is null && !row.AcademicTranscriptOnly
                ? (long)(row.AcademicActivityClarificationContext?.Length ?? 0) : 0) +
            request.AcademicOpenFragments.Sum(fragment => (long)fragment.Quote.Length + fragment.Missing.Length);
        var comparison = MeasureComparison(request);
        var messages = request.Evidence.Sum(evidence => (long)evidence.Text.Length + (evidence.SourceLabel?.Length ?? 0) +
            (evidence.AcademicLearningContext?.Length ?? 0));
        var instructions = (long)request.Question.Length + (request.AcademicBatchExtraRules?.Length ?? 0) +
            (request.IsAcademicExtraction ? AcademicExtractionWire.InstructionsFor(request).Length : 0);
        return new(1, instructions, background, comparison, messages, request.AcademicImages.Count);
    }

    // Measuring must never stop a batch: a list that cannot be written out counts as a rough size per entry.
    private static long MeasureComparison(AiRequest request)
    {
        var count = request.AcademicSavedItemComparisons.Count + request.AcademicExpandedSavedItems.Count +
            request.AcademicExistingItems.Count;
        if (count == 0) return 0;
        try { return AcademicExtractionWire.MeasureComparisonWireChars(request, MeasureOptions); }
        catch (Exception error) when (error is NotSupportedException or InvalidOperationException or JsonException)
        {
            return count * 120L;
        }
    }

    internal static AcademicRequestComposition? Sum(AcademicRequestComposition? first, AcademicRequestComposition? second) =>
        first is null ? second : second is null ? first : new(first.Calls + second.Calls,
            first.InstructionCharacters + second.InstructionCharacters, first.BackgroundCharacters + second.BackgroundCharacters,
            first.ComparisonCharacters + second.ComparisonCharacters, first.MessageCharacters + second.MessageCharacters,
            first.Images + second.Images);

    /// <summary>One batch, for its ledger row.</summary>
    internal string Describe() =>
        $"发送内容（按字数估算）：整理说明 {Words(InstructionCharacters)} · 背景资料 {Words(BackgroundCharacters)} · " +
        $"查重清单 {Words(ComparisonCharacters)} · 消息与资料 {Words(MessageCharacters)}" +
        (Images > 0 ? $" · 图片 {Images:N0} 张" : "") + $" · 整理调用 {Calls:N0} 次";

    /// <summary>Several batches together, as shares of what was sent.</summary>
    internal string DescribeShares()
    {
        var total = TotalCharacters;
        if (total <= 0) return "";
        string Share(long part) => $"{(double)part / total:P0}";
        return $"发送内容占比（按字数）：整理说明 {Share(InstructionCharacters)} · 背景资料 {Share(BackgroundCharacters)} · " +
            $"查重清单 {Share(ComparisonCharacters)} · 消息与资料 {Share(MessageCharacters)}" +
            (Images > 0 ? $" · 另有图片 {Images:N0} 张" : "") + $" · 整理调用 {Calls:N0} 次";
    }

    private static string Words(long characters) => characters < 10_000
        ? $"{characters:N0} 字"
        : $"{characters / 10_000d:0.#} 万字";
}
