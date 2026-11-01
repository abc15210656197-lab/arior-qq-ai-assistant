namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>The explicitly approved workspace and model, not a configurable relay.</summary>
public static class QwenAiDefaults
{
    public const string ModelId = "qwen3.8-max";
    public const string FlashModelId = "qwen3.8-flash";
    public static IReadOnlyList<string> ApprovedModelIds { get; } = Array.AsReadOnly(new[] { ModelId, FlashModelId });
    public static bool IsApprovedModel(string? model) => model is ModelId or FlashModelId;
    public const string BaseEndpoint = "https://ws-874v4m3775gz0rf2.cn-beijing.maas.aliyuncs.com/compatible-mode/v1";
    // Conservative byte packing, not a measured tokenizer limit or a context-window promise.
    public const int InputByteBudget = 512_000;
    public const bool EnableThinking = false;
    public const int MaximumOutputTokens = 8192;
}
