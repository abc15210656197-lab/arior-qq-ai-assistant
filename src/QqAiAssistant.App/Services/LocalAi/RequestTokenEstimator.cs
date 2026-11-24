using System.Text;
using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Optional token-window capability for clients that estimate real prompt tokens before sending
/// (such as direct Codex CLI on 1M-window models) rather than capping strictly by 1 UTF-8 byte = 1 token.
/// </summary>
internal interface ILocalAiTokenBudget
{
    /// <summary>Safe planning input token budget (estimated upper bound, excluding base CLI reserve).</summary>
    int GetPlanningInputTokenBudget(string modelId, bool evidenceReview);

    /// <summary>Hard pre-send input token ceiling (estimated upper bound, including base CLI reserve and images).</summary>
    long GetInputTokenLimit(AiRequest request);

    /// <summary>Pre-send estimated upper-bound input tokens for the exact wire prompt plus base reserve and images.</summary>
    long GetInputTokenUpperBound(AiRequest request);

    /// <summary>Hard UTF-8 wire byte safety ceiling so pathological inputs never exhaust memory or stdio pipes.</summary>
    long GetMaxWireUtf8Bytes(string modelId);
}

/// <summary>
/// Fast, offline, conservative upper-bound token estimator aligned with <see cref="SelectionCostEstimator.EstimateText"/>.
/// Used to pack FullRead requests cleanly inside the model's context window (e.g., 1M tokens) without
/// unnecessarily splitting batches due to naive 1-UTF8-byte = 1-token overcounting.
/// </summary>
internal static class RequestTokenEstimator
{
    public const int OneMillionContextWindow = HarnessModelContextPolicy.DefaultContextWindow;
    // Codex CLI prepends its own hidden system instructions (~9.5k tokens empirically measured); reserve 20k safely.
    public const int CodexCliBasePromptTokenReserve = 20_000;
    // Reserve room inside the 1M context window for reasoning + completion output (65,536 answer + reasoning).
    public const int OutputAndReasoningReserve1M = 128_000;
    public const int HardInputTokenLimit1M = OneMillionContextWindow - OutputAndReasoningReserve1M; // 872,000
    // Conservative planning targets (estimated upper bound; real o200k tokens are typically ~15-25% lower):
    // 780k upper (~650k real) leaves >=300k real tokens of headroom inside the 1M context window.
    public const int PlanningInputTokenBudget1M = 780_000;
    // When EvidenceReview is enabled, reserve ~140k extra tokens so the review turn (originals + first draft) fits in 1 batch.
    public const int PlanningInputTokenBudget1MWithReview = 640_000;
    // Hard UTF-8 wire ceiling for 1M models (~2.48 MiB handles ~780k Chinese-heavy estimated tokens safely).
    public const int MaxWireUtf8Bytes1M = 2_600_000;

    // Conservative fallback for non-1M (131,072-token) models.
    public const int HardInputTokenLimitSmall = 114_688;
    public const int PlanningInputTokenBudgetSmall = 85_000;
    public const int PlanningInputTokenBudgetSmallWithReview = 68_000;

    internal static bool IsOneMillionCodexModel(string? modelId) =>
        !string.IsNullOrWhiteSpace(modelId) &&
        HarnessModelContextPolicy.Window("codex", modelId) >= OneMillionContextWindow;

    internal static int PlanningInputTokenBudgetForCodex(string? modelId, bool evidenceReview) =>
        IsOneMillionCodexModel(modelId)
            ? (evidenceReview ? PlanningInputTokenBudget1MWithReview : PlanningInputTokenBudget1M)
            : (evidenceReview ? PlanningInputTokenBudgetSmallWithReview : PlanningInputTokenBudgetSmall);

    internal static long HardInputTokenLimitForCodex(string? modelId) =>
        IsOneMillionCodexModel(modelId) ? HardInputTokenLimit1M : HardInputTokenLimitSmall;

    internal static long MaxWireUtf8BytesForCodex(string? modelId) =>
        IsOneMillionCodexModel(modelId) ? MaxWireUtf8Bytes1M : LocalAiRequestSizer.MaximumInputUtf8Bytes;

    /// <summary>
    /// Computes a conservative upper-bound token count for <paramref name="text"/> using the same rune
    /// categories as <see cref="SelectionCostEstimator.EstimateText"/>.
    /// </summary>
    internal static long EstimateUpperTokens(string? text, CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double upper = 0;
        var asciiRun = 0;
        var steps = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if ((steps++ & 4095) == 0) token.ThrowIfCancellationRequested();
            if (rune.IsAscii && char.IsLetterOrDigit((char)rune.Value)) { asciiRun++; continue; }
            if (asciiRun != 0)
            {
                upper += (asciiRun + 1) / 2;
                asciiRun = 0;
            }
            if (Rune.IsWhiteSpace(rune) || rune.IsAscii) upper += 1;
            else if (IsCjk(rune.Value)) upper += 1.3;
            else if (rune.Value is >= 0x3000 and <= 0x30ff or >= 0xac00 and <= 0xd7af) upper += 2;
            else upper += 3;
        }
        if (asciiRun != 0) upper += (asciiRun + 1) / 2;
        token.ThrowIfCancellationRequested();
        return (long)Math.Ceiling(upper);
    }

    internal static long EstimateUpperTokens(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty) return 0;
        double upper = 0;
        var asciiRun = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.IsAscii && char.IsLetterOrDigit((char)rune.Value)) { asciiRun++; continue; }
            if (asciiRun != 0)
            {
                upper += (asciiRun + 1) / 2;
                asciiRun = 0;
            }
            if (Rune.IsWhiteSpace(rune) || rune.IsAscii) upper += 1;
            else if (IsCjk(rune.Value)) upper += 1.3;
            else if (rune.Value is >= 0x3000 and <= 0x30ff or >= 0xac00 and <= 0xd7af) upper += 2;
            else upper += 3;
        }
        if (asciiRun != 0) upper += (asciiRun + 1) / 2;
        return (long)Math.Ceiling(upper);
    }

    private static bool IsCjk(int value) => value is >= 0x3400 and <= 0x4dbf or >= 0x4e00 and <= 0x9fff
        or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x323af;
}
