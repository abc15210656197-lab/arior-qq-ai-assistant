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
    int GetPlanningInputTokenBudget(string modelId);

    /// <summary>Hard pre-send input token ceiling (estimated upper bound, including base CLI reserve and images).</summary>
    long GetInputTokenLimit(AiRequest request);

    /// <summary>Pre-send estimated upper-bound input tokens for the exact wire prompt plus base reserve and images.</summary>
    long GetInputTokenUpperBound(AiRequest request);

    /// <summary>Actual prompt payload size for the separate wire check.</summary>
    long GetWireInputUtf8Bytes(AiRequest request);

    /// <summary>Hard UTF-8 wire byte safety ceiling so pathological inputs never exhaust memory or stdio pipes.</summary>
    long GetMaxWireUtf8Bytes(string modelId);
}

internal readonly record struct CodexRequestContext(int EffectiveWindow, int? ConfiguredWindow = null);

/// <summary>
/// Fast, offline, conservative upper-bound token estimator aligned with <see cref="SelectionCostEstimator.EstimateText"/>.
/// Used to pack FullRead requests cleanly inside the model's context window (e.g., 1M tokens) without
/// unnecessarily splitting batches due to naive 1-UTF8-byte = 1-token overcounting.
/// </summary>
internal static class RequestTokenEstimator
{
    // Codex CLI prepends its own hidden system instructions (~9.5k tokens empirically measured); reserve 20k safely.
    public const int CodexCliBasePromptTokenReserve = 20_000;
    internal const int MaximumOutputAndReasoningReserve = 128_000;
    internal const int LargeWindowPlanningTarget = 600_000;
    public const int PlanningInputTokenBudgetSmall = 85_000;
    // The text wire limit is independent of the model's default context window.
    private const int MaximumCompactWireUtf8Bytes = 2_600_000;

    internal static int PlanningInputTokenBudgetForCodex(string? modelId) =>
        PlanningInputTokenBudgetForWindow(ContextForCodex(modelId, fullRead: true).EffectiveWindow);

    internal static int PlanningInputTokenBudgetForWindow(int window) =>
        Math.Clamp(HardInputTokenLimitForWindow(window) - CodexCliBasePromptTokenReserve, 1,
            window <= CodexCliModelCatalog.FallbackContextWindow ? PlanningInputTokenBudgetSmall : LargeWindowPlanningTarget);

    internal static CodexRequestContext ContextForCodex(string? modelId, bool fullRead) =>
        ContextForModel(CodexCliModelCatalog.TryGetModel(modelId), fullRead);

    internal static CodexRequestContext ContextForModel(CodexCatalogModelInfo? model, bool fullRead)
    {
        var defaultWindow = model?.ContextWindow ?? CodexCliModelCatalog.FallbackContextWindow;
        if (fullRead && model is { HasReportedContextWindow: true, MaximumContextWindow: { } maximum } &&
            PlanningInputTokenBudgetForWindow(defaultWindow) < LargeWindowPlanningTarget)
        {
            // Codex clamps the explicit per-thread/per-process setting to the model catalog's raw maximum.
            // Plan with the corresponding usable window only when there is room for the target and the reserves.
            var usable = CodexCliModelCatalog.EffectiveWindow(maximum, model.EffectiveContextWindowPercent);
            if (PlanningInputTokenBudgetForWindow(usable) == LargeWindowPlanningTarget)
                return new(usable, maximum);
        }
        return new(defaultWindow);
    }

    internal static int HardInputTokenLimitForWindow(int window)
    {
        // Keep at least the established small-window margin, then grow the reserve
        // until it covers up to 65,536 output tokens plus room for reasoning.
        var reserve = window <= CodexCliModelCatalog.FallbackContextWindow
            ? window / 8
            : Math.Min(MaximumOutputAndReasoningReserve, 16_384 + (window - CodexCliModelCatalog.FallbackContextWindow) / 2);
        return window - reserve;
    }

    internal static long MaxWireUtf8BytesForCodex(string? modelId) =>
        CodexCliModelCatalog.HasBaseline(modelId) ||
        HarnessModelContextPolicy.Window("codex", modelId ?? string.Empty) >= 800_000
            ? MaximumCompactWireUtf8Bytes : LocalAiRequestSizer.MaximumInputUtf8Bytes;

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
