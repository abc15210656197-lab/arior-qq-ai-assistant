namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// A client whose provider request carries more than the generic sizer counts (text escaped once more,
/// an engine's own prompt, room for tool rounds that later steps re-send). It states the most one
/// request may hold, in the units of its <see cref="ILocalAiRequestInputSizer"/>, so batches are packed
/// to fit and checked before sending, instead of being rejected after earlier requests were paid for.
/// </summary>
public interface ILocalAiRequestInputLimit
{
    /// <summary>The most input bytes one request may carry, comparable with its own upper bound.</summary>
    long GetInputUtf8ByteLimit(AiRequest request);

    /// <summary>The generic whole-request budget batches should be packed to so they normally fit; never above the request.</summary>
    int GetPlanningInputByteBudget(int requestedBudget);
}
