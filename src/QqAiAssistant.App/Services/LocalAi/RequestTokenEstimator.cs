using System.Text;
using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Optional token-window capability for clients that estimate real prompt tokens before sending
/// (such as direct Codex CLI on 1M-window models) rather than capping strictly by 1 UTF-8 byte = 1 token.
/// </summary>
internal interface ILocalAiTokenBudget
{
    /// <summary>Planning input token budget, excluding base CLI reserve.</summary>
    int GetPlanningInputTokenBudget(string modelId);

    /// <summary>Whether the planner may use the compact full-read text estimate for this model.</summary>
    bool UsesCalibratedFullReadEstimate(string modelId) => false;

    /// <summary>Hard pre-send input token ceiling (estimated upper bound, including base CLI reserve and images).</summary>
    long GetInputTokenLimit(AiRequest request);

    /// <summary>Pre-send estimated upper-bound input tokens for the exact wire prompt plus base reserve and images.</summary>
    long GetInputTokenUpperBound(AiRequest request);

    /// <summary>Actual prompt payload size for the separate wire check.</summary>
    long GetWireInputUtf8Bytes(AiRequest request);

    /// <summary>Hard UTF-8 wire byte safety ceiling so pathological inputs never exhaust memory or stdio pipes.</summary>
    long GetMaxWireUtf8Bytes(string modelId);

    long GetMaxWireUtf8Bytes(AiRequest request) => GetMaxWireUtf8Bytes(request.ModelId);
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
    private const int MaximumCompactWireUtf8Bytes = 2_600_000;
    private const int MaximumWideFullReadWireUtf8Bytes = 5_000_000;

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
            !SupportsCalibratedFullRead(defaultWindow))
        {
            // Codex clamps the explicit per-thread/per-process setting to the model catalog's raw maximum.
            // Plan with the corresponding usable window only when there is room for the target and the reserves.
            var usable = CodexCliModelCatalog.EffectiveWindow(maximum, model.EffectiveContextWindowPercent);
            if (SupportsCalibratedFullRead(usable) ||
                PlanningInputTokenBudgetForWindow(defaultWindow) < LargeWindowPlanningTarget &&
                PlanningInputTokenBudgetForWindow(usable) == LargeWindowPlanningTarget)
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

    internal static bool SupportsCalibratedFullRead(int effectiveWindow) =>
        HardInputTokenLimitForWindow(effectiveWindow) >=
            CodexCliBasePromptTokenReserve + FullReadSendMargin(LargeWindowPlanningTarget);

    internal static long MaxWireUtf8BytesForCodex(string? modelId, bool fullRead, int effectiveWindow)
    {
        if (fullRead && SupportsCalibratedFullRead(effectiveWindow)) return MaximumWideFullReadWireUtf8Bytes;
        return CodexCliModelCatalog.HasBaseline(modelId) ||
            HarnessModelContextPolicy.Window("codex", modelId ?? string.Empty) >= 800_000
            ? MaximumCompactWireUtf8Bytes : LocalAiRequestSizer.MaximumInputUtf8Bytes;
    }

    internal static long EstimateFullReadTokens(string? text, bool calibrated, CancellationToken token = default) =>
        calibrated ? EstimateCompactTextTokens(text.AsSpan(), token) : EstimateUpperTokens(text, token);

    internal static long EstimateFullReadSendTextTokens(string? text, bool calibrated, CancellationToken token = default)
    {
        var estimate = EstimateFullReadTokens(text, calibrated, token);
        return calibrated ? FullReadSendMargin(estimate) : estimate;
    }

    // Independently check the actual serialized prompt with 10% tolerance for estimator error.
    // The model window reserves space for output/reasoning and Codex's hidden prompt separately.
    internal static long FullReadSendMargin(long promptTokens) => (11 * promptTokens + 9) / 10;

    private enum AsciiRun { None, Letters, Digits, Whitespace, Punctuation }

    private static long EstimateCompactTextTokens(ReadOnlySpan<char> text, CancellationToken token)
    {
        double estimate = 0;
        var previousAscii = AsciiRun.None;
        var asciiLength = 0;
        var steps = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if ((steps++ & 4095) == 0) token.ThrowIfCancellationRequested();
            var ascii = AsciiClass(rune);
            if (ascii != previousAscii)
            {
                estimate += EstimateAsciiRun(previousAscii, asciiLength);
                previousAscii = ascii;
                asciiLength = 0;
            }
            if (ascii != AsciiRun.None)
            {
                asciiLength++;
                continue;
            }

            estimate += rune.Value switch
            {
                >= FullReadHanTokenWeights.FirstScalar and <= FullReadHanTokenWeights.LastScalar =>
                    FullReadHanTokenWeights.Estimate(rune.Value),
                '、' or '。' or '，' or '！' or '？' or '；' or '：' or '‘' or '’' or '“' or '”' or '（' or '）' or
                    '【' or '】' or '《' or '》' or '·' or '…' or '—' or '－' or '～' or '「' or '」' or '『' or '』' => 0.90,
                _ when Rune.IsWhiteSpace(rune) => 1,
                _ => Math.Max(3, rune.Utf8SequenceLength)
            };
        }
        token.ThrowIfCancellationRequested();
        return (long)Math.Ceiling(estimate + EstimateAsciiRun(previousAscii, asciiLength));
    }

    private static AsciiRun AsciiClass(Rune rune) => rune.Value switch
    {
        >= 'a' and <= 'z' or >= 'A' and <= 'Z' => AsciiRun.Letters,
        >= '0' and <= '9' => AsciiRun.Digits,
        ' ' or '\t' or '\n' or '\r' => AsciiRun.Whitespace,
        <= 0x7f => AsciiRun.Punctuation,
        _ => AsciiRun.None
    };

    private static double EstimateAsciiRun(AsciiRun kind, int length) => kind switch
    {
        AsciiRun.Letters => Math.Max(1, 0.30 * length + 0.3) + 0.35 * Math.Max(0, length - 16),
        AsciiRun.Digits => (length + 2L) / 3,
        AsciiRun.Whitespace => 0.35 * length,
        AsciiRun.Punctuation => Math.Max(1, 0.50 * length) + 0.40 * Math.Max(0, length - 16),
        _ => 0
    };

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
