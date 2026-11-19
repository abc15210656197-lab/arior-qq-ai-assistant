using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>A provider, model and reasoning choice captured together before a background run starts.</summary>
internal sealed record AcademicGroupBackgroundModelSelection
{
    private AcademicGroupBackgroundModelSelection(ILocalAiClient client, string modelId, string reasoningEffort)
    {
        Client = client;
        ModelId = modelId;
        ReasoningEffort = reasoningEffort;
    }

    internal ILocalAiClient Client { get; }
    internal string ModelId { get; }
    internal string ReasoningEffort { get; }
    internal string Provider => QwenAiDefaults.IsWorkspaceModel(ModelId) ? "qwen" : "codex-cli";

    internal static AcademicGroupBackgroundModelSelection InitialMemory(ILocalAiClient codexClient) =>
        Capture(false, "gpt-6-astra", "xhigh", codexClient, codexClient);

    internal static AcademicGroupBackgroundModelSelection Capture(bool isQwen, string? modelId, string? effort,
        ILocalAiClient codexClient, ILocalAiClient qwenClient)
    {
        ArgumentNullException.ThrowIfNull(codexClient);
        ArgumentNullException.ThrowIfNull(qwenClient);
        if (isQwen && modelId == QwenAiDefaults.TokenPlanModelId)
            throw new InvalidOperationException("Qwen 4 Max 预览仅用于对话。请为记忆整理选择其他模型。");
        if (string.IsNullOrWhiteSpace(modelId) || (isQwen
                ? !QwenAiDefaults.IsWorkspaceModel(modelId)
                : !CodexCliAiClient.SupportedModelIds.Contains(modelId, StringComparer.Ordinal)))
            throw new InvalidOperationException("请先为当前模型来源选择可用模型，再整理群背景。");
        string reasoning;
        try { reasoning = ReasoningEffortPolicy.Resolve(isQwen, modelId, effort); }
        catch (ArgumentException)
        { throw new InvalidOperationException("当前思考强度不适用于所选模型，请重新选择后整理群背景。"); }
        return new(isQwen ? qwenClient : codexClient, modelId, reasoning);
    }
}
