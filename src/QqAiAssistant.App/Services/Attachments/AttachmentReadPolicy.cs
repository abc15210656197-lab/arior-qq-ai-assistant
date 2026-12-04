using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.Attachments;

/// <summary>A single file's estimated input allowance, shared by its text and page images.</summary>
internal sealed class AttachmentReadBudget(int tokenLimit)
{
    public long Remaining { get; private set; } = tokenLimit == 0 ? long.MaxValue : tokenLimit;
    public bool WasLimited { get; private set; }

    public string TakeText(string text, CancellationToken token = default)
    {
        if (text.Length == 0 || Remaining == long.MaxValue) return text;
        var estimate = EstimateText(text, token);
        if (TrySpend(estimate)) return text;
        if (Remaining == 0) return string.Empty;

        var low = 0;
        var high = text.Length - 1;
        while (low < high)
        {
            var length = low + (high - low + 1) / 2;
            if (EstimateText(text[..length], token) <= Remaining) low = length;
            else high = length - 1;
        }
        if (low > 0 && char.IsHighSurrogate(text[low - 1])) low--;
        // A clipped material is the last material from this file.
        Remaining = 0;
        return text[..low];
    }

    public bool TryTakeImage(long estimatedTokens) => TrySpend(estimatedTokens);

    internal static long EstimateText(string text, CancellationToken token = default) =>
        RequestTokenEstimator.EstimateFullReadTokens(text, calibrated: true, token);

    internal static long EstimateImage(HarnessImageAsset image) =>
        EstimateImage(image, null);

    internal static long EstimateImage(HarnessImageAsset image, string? modelId) =>
        VisualInputTokenEstimator.ForCodex(image, modelId);

    internal static bool IsGif(string? nameOrFormat) =>
        nameOrFormat is not null && (nameOrFormat.Equals("gif", StringComparison.OrdinalIgnoreCase) ||
            nameOrFormat.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ||
            nameOrFormat.Equals("image/gif", StringComparison.OrdinalIgnoreCase));

    internal static string LimitNotice(int maximum) =>
        $"已达到单个文件约 {maximum:N0} token 的读取上限，其余内容未读取。";

    private bool TrySpend(long tokens)
    {
        if (tokens > Remaining)
        {
            WasLimited = true;
            return false;
        }
        if (Remaining != long.MaxValue) Remaining -= tokens;
        return true;
    }
}
