namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Defaults of the API Key connection (internally still called "qwen"). Any OpenAI-compatible service can be
/// configured; Aliyun Bailian's qwen3.8 models keep their tuned thinking budgets and 1M window.
/// </summary>
public static class QwenAiDefaults
{
    public const string ModelId = "qwen3.8-max";
    public const string FlashModelId = "qwen3.8-flash";
    public const string TokenPlanModelId = "qwen4-max-preview";
    public const string StartupModelId = FlashModelId;
    /// <summary>A model the API connection may be asked for (any well-formed id outside the Codex CLI catalog).</summary>
    public static bool IsWorkspaceModel(string? model) => ApiConnection.IsApiModel(model);
    /// <summary>A Bailian qwen3.8 model, which takes explicit thinking budgets and has a 1M window.</summary>
    public static bool IsApprovedModel(string? model) => ApiConnection.IsQwenTuned(model);
    /// <summary>
    /// The address the key saved by earlier builds was issued for; read once to carry that key over to the
    /// generic connection. Remove before publishing, once no installation still holds such a key.
    /// </summary>
    internal const string LegacyWorkspaceEndpoint = "https://ws-874v4m3775gz0rf2.cn-beijing.maas.aliyuncs.com/compatible-mode/v1";
    public const string TokenPlanBaseEndpoint = "https://token-plan.cn-beijing.maas.aliyuncs.com/compatible-mode/v1";
    /// <summary>The Token Plan preview is no longer offered; a Token Plan address can be set as a generic connection.</summary>
    public static bool IsTokenPlanPreviewActive => false;
    // Whole-request byte budget (material + instructions + dialogue), not a measured tokenizer limit.
    // The gateway counts every request byte as one token against the 1M window minus the answer and
    // thinking allowance (worst case xhigh: 73,728), so 860,000 still leaves room for the engine's own text.
    public const int InputByteBudget = 860_000;
    /// <summary>Byte budget for a model of unknown capacity, inside its conservative 131,072-token window.</summary>
    public const int GenericInputByteBudget = 240_000;
    public static int InputByteBudgetFor(string? model) => IsApprovedModel(model) ? InputByteBudget : GenericInputByteBudget;
    public const bool EnableThinking = false;
    public const int MaximumOutputTokens = AiQuestionBudgetSettings.DefaultMaximumOutputTokens;
}
