using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.Harness;

/// <summary>Per-request model capacity; separate from optional cumulative question usage.</summary>
public static class HarnessModelContextPolicy
{
    public const int DefaultContextWindow = 1_000_000;

    // Qwen3.8-Max/Flash: official 1M. Current GPT-6/6.1: official 1.05M,
    // capped at the requested 1M default. Unknown catalog entries retain a conservative
    // fallback until their actual capacity is established; a model name is not a capability claim.
    public static int Window(string provider, string model) =>
        provider == "qwen" && QwenAiDefaults.IsApprovedModel(model) || provider == "codex" && model is
            "gpt-6.1-sol" or "gpt-6.1-terra" or "gpt-6-astra" or "gpt-6-sol" or "gpt-6-luna"
            ? DefaultContextWindow : 131_072;
}
