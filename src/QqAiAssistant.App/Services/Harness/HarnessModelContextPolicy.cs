using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.Harness;

/// <summary>Per-request model capacity; separate from optional cumulative question usage.</summary>
public static class HarnessModelContextPolicy
{
    public const int DefaultContextWindow = 1_000_000;

    // Qwen3.8-Max/Flash: official 1M. Current GPT-6/6.1: official 1.05M,
    // capped at the requested 1M default. Unknown catalog entries retain a conservative
    // fallback until their actual capacity is established; a model name is not a capability claim.
    public static int Window(string provider, string model)
    {
        if (provider == "qwen" && QwenAiDefaults.IsApprovedModel(model))
            return DefaultContextWindow;
        if (provider == "codex")
        {
            if (CodexCliModelCatalog.TryGetContextWindow(model) is { } catalogWindow)
                return catalogWindow;
            if (model is "gpt-6.2-sol" or "gpt-6.2-astra" or "gpt-6.1-sol" or "gpt-6.1-terra" or
                "gpt-6-astra" or "gpt-6-sol" or "gpt-6-luna")
                return DefaultContextWindow;
        }
        return 131_072;
    }

    /// <summary>
    /// Output tokens a request sets aside from the window. A model outside the 1M list keeps the former 8,192, or the
    /// larger answer allowance would leave its conservative 131,072 window almost no room for input.
    /// </summary>
    public static int CompletionReserve(string provider, string model, int requested) =>
        Window(provider, model) < DefaultContextWindow ? Math.Min(requested, 8192) : requested;
}
