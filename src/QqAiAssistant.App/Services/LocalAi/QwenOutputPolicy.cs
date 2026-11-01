namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// An answer allowance is distinct from the reasoning allowance. The Qwen Chat API
/// counts both under max_completion_tokens; never let thinking consume the entire answer room.
/// This is not a cumulative question limit or a context-window size.
/// </summary>
internal static class QwenOutputPolicy
{
    // Official Qwen Chat parameter mapping, verified 2026-10-29:
    // https://www.alibabacloud.com/help/en/model-studio/qwen-api-via-openai-chat-completions
    // Explicit budgets retain the selected effort range without pairing the mutually exclusive fields.
    // xhigh remains above 16,384, but is bounded below the model's 131,072 total-output ceiling.
    internal static int ThinkingTokens(string model, string? effort) => !QwenAiDefaults.IsApprovedModel(model) ? 0 :
        ReasoningEffortPolicy.Resolve(true, model, effort) switch
        {
            "none" => 0,
            "low" => 4096,
            "medium" => 16384,
            "xhigh" => 65536,
            _ => throw new ArgumentException("Unsupported Qwen thinking effort.", nameof(effort))
        };

    internal static int MaximumCompletionTokens(string model, string? effort, int answerTokens)
    {
        if (answerTokens is < 1 or > AiQuestionBudgetSettings.DefaultMaximumOutputTokens)
            throw new ArgumentOutOfRangeException(nameof(answerTokens));
        return checked(answerTokens + ThinkingTokens(model, effort));
    }
}
