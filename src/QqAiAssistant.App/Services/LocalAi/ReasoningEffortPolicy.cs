using System.Collections.ObjectModel;

namespace QqAiAssistant.App.Services.LocalAi;

public sealed record AiReasoningOption(string Value, string Label);

/// <summary>Verified request options only; a model's presence in a catalog is not evidence of every reasoning capability.</summary>
public static class ReasoningEffortPolicy
{
    private static readonly ReadOnlyCollection<AiReasoningOption> CodexKnown = Array.AsReadOnly(new[]
    {
        new AiReasoningOption("low", "低"), new("medium", "中"), new("high", "高"),
        new("xhigh", "超高"), new("max", "最高")
    });
    private static readonly ReadOnlyCollection<AiReasoningOption> CodexDefault = Array.AsReadOnly(new[]
    {
        new AiReasoningOption("low", "低")
    });
    private static readonly ReadOnlyCollection<AiReasoningOption> CodexWithNone = Array.AsReadOnly(
        new[] { new AiReasoningOption("none", "关闭思考") }.Concat(CodexKnown).ToArray());
    private static readonly ReadOnlyCollection<AiReasoningOption> QwenKnown = Array.AsReadOnly(new[]
    {
        new AiReasoningOption("none", "关闭思考"), new("low", "低"), new("medium", "中"), new("xhigh", "超高")
    });
    // A model of another API service: its reasoning settings are unknown, so no reasoning field is sent.
    private static readonly ReadOnlyCollection<AiReasoningOption> ApiDefault = Array.AsReadOnly(new[] { new AiReasoningOption("none", "默认") });

    // Official model pages, verified 2026-10-26:
    // https://developers.openai.com/api/docs/models/gpt-6.1-sol
    // https://developers.openai.com/api/docs/models/gpt-6-astra
    // https://help.aliyun.com/en/model-studio/qwen-api-via-openai-chat-completions
    public static IReadOnlyList<AiReasoningOption> GetOptions(bool isQwen, string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return [];
        if (isQwen) return QwenAiDefaults.IsApprovedModel(model) ? QwenKnown : QwenAiDefaults.IsWorkspaceModel(model) ? ApiDefault : [];
        if (IsVerifiedCodexModel(model, LocalAiDefaults.PreferredModelId) ||
            IsVerifiedCodexModel(model, "gpt-6-sol") || IsVerifiedCodexModel(model, "gpt-6-luna") ||
            IsVerifiedCodexModel(model, "gpt-5.6-sol") || model == "gpt-5.6") return CodexWithNone;
        if (IsVerifiedCodexModel(model, "gpt-6.2-sol") || IsVerifiedCodexModel(model, "gpt-6.2-astra") ||
            IsVerifiedCodexModel(model, "gpt-6.1-sol") || IsVerifiedCodexModel(model, "gpt-6-astra") ||
            IsVerifiedCodexModel(model, "gpt-5.6-terra") || IsVerifiedCodexModel(model, "gpt-5.6-luna"))
            return CodexKnown;
        if (CodexCliModelCatalog.TryGetModel(model) is { SupportedReasoningEfforts.Count: > 0 } catalogModel)
        {
            var mapped = catalogModel.SupportedReasoningEfforts
                .Where(IsCapturedValue)
                .Distinct(StringComparer.Ordinal)
                .Select(MapCodexOption)
                .ToArray();
            if (mapped.Length > 0) return Array.AsReadOnly(mapped);
        }
        return CodexDefault;
    }

    private static AiReasoningOption MapCodexOption(string effort) => effort switch
    {
        "none" => new("none", "关闭思考"),
        "low" => new("low", "低"),
        "medium" => new("medium", "中"),
        "high" => new("high", "高"),
        "xhigh" => new("xhigh", "超高"),
        "max" => new("max", "最高"),
        _ => new(effort, effort)
    };

    public static string Resolve(bool isQwen, string model, string? effort)
    {
        var selected = effort ?? DefaultEffort(isQwen, model);
        if (!GetOptions(isQwen, model).Any(option => option.Value == selected))
            throw new ArgumentException("This reasoning option is not supported for the selected model.", nameof(effort));
        return selected;
    }

    public static string DefaultEffort(bool isQwen, string? model) =>
        isQwen && !(QwenAiDefaults.IsApprovedModel(model) && model is QwenAiDefaults.FlashModelId) ? "none" :
        model == LocalAiDefaults.PreferredModelId ? LocalAiDefaults.ReasoningEffort : "low";

    /// <summary>
    /// Fast reasoning tier for lightweight chat-routing classification decisions: clamps medium/high/xhigh/max
    /// down to "low" when supported by the model, while keeping "none" if the user explicitly disabled thinking.
    /// </summary>
    internal static string ChatRoutingEffort(bool isQwen, string model, string? requestedEffort)
    {
        var resolved = Resolve(isQwen, model, requestedEffort);
        if (resolved is "none" or "low") return resolved;
        return GetOptions(isQwen, model).Any(option => option.Value == "low") ? "low" : resolved;
    }

    internal static string? FullReadAuxiliaryEffort(bool isQwen, string model, string? requestedEffort, bool preferNone)
    {
        var options = GetOptions(isQwen, model);
        var supportsNone = options.Any(option => option.Value == "none");
        if (supportsNone && (preferNone || requestedEffort == "none")) return "none";
        if (options.Any(option => option.Value == "low")) return "low";
        return supportsNone ? "none" : requestedEffort;
    }

    internal static bool IsCapturedValue(string? value) => value is null or "none" or "low" or "medium" or "high" or "xhigh" or "max";

    private static bool IsVerifiedCodexModel(string model, string family)
    {
        if (model == family) return true;
        if (!model.StartsWith(family + "-", StringComparison.Ordinal)) return false;
        return DateOnly.TryParseExact(model[(family.Length + 1)..], "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);
    }
}
