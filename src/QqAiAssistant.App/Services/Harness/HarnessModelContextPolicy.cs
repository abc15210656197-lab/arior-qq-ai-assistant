using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.Harness;

/// <summary>Per-request model capacity; separate from optional cumulative question usage.</summary>
public static class HarnessModelContextPolicy
{
    public const int DefaultContextWindow = 1_000_000;

    // Qwen3.8 Max and Flash expose 1M. Use the actual effective Codex default for
    // the selected model, with the existing conservative fallback for unlisted models.
    public static int Window(string provider, string model)
    {
        if (provider == "qwen" && QwenAiDefaults.IsApprovedModel(model))
            return DefaultContextWindow;
        return (provider == "codex" ? CodexCliModelCatalog.TryGetContextWindow(model) : null)
            ?? CodexCliModelCatalog.FallbackContextWindow;
    }

    /// <summary>
    /// Output tokens a request sets aside from the window. Unlisted small models keep
    /// the former 8,192 cap. The known Codex models retain their requested allowance.
    /// </summary>
    public static int CompletionReserve(string provider, string model, int requested) =>
        (provider == "codex" && CodexCliModelCatalog.HasBaseline(model)) || Window(provider, model) >= DefaultContextWindow
            ? requested : Math.Min(requested, 8192);
}
