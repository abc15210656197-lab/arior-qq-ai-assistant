namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>Let an accepted chat turn finish before starting another background model request.</summary>
internal sealed class BackgroundLocalAiClient(ILocalAiClient client, Func<CancellationToken, Task> waitForChat)
    : ILocalAiClient, ILocalAiRequestInputSizer, ILocalAiRequestInputLimit, IConcurrentLocalAiClient
{
    public int MaxConcurrentTurns => client is IConcurrentLocalAiClient concurrent ? concurrent.MaxConcurrentTurns : 1;

    public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
        client.GetModelsAsync(cancellationToken);

    public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        await waitForChat(cancellationToken).ConfigureAwait(false);
        return await client.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public long GetInputUtf8ByteUpperBound(AiRequest request) => client is ILocalAiRequestInputSizer sizer
        ? sizer.GetInputUtf8ByteUpperBound(request) : LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request);

    public long GetInputUtf8ByteLimit(AiRequest request) => client is ILocalAiRequestInputLimit limit
        ? limit.GetInputUtf8ByteLimit(request) : LocalAiRequestSizer.MaximumInputUtf8Bytes;

    public int GetPlanningInputByteBudget(int requestedBudget) => client is ILocalAiRequestInputLimit limit
        ? limit.GetPlanningInputByteBudget(requestedBudget) : requestedBudget;
}
