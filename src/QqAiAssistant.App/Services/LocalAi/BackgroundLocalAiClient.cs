namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>Ordinary background requests wait for chat. Queued academic work can explicitly run alongside it.</summary>
internal sealed class BackgroundLocalAiClient(ILocalAiClient client, Func<CancellationToken, Task> waitForChat)
    : ILocalAiClient, ILocalAiRequestInputSizer, ILocalAiRequestInputLimit, IConcurrentLocalAiClient
{
    private sealed class ChatOverlap(BackgroundLocalAiClient owner, Action? beforeFirstDispatch)
    {
        // Parallel calls share the result of the first claim, including a rejection.
        private readonly Lazy<bool>? _claim = beforeFirstDispatch is { } claim ? new(() =>
        {
            claim();
            return true;
        }) : null;

        internal BackgroundLocalAiClient Owner { get; } = owner;

        internal void BeforeCall() => _ = _claim?.Value;
    }

    private static readonly AsyncLocal<ChatOverlap?> Overlap = new();

    // Keep the overlap permission for every call in the operation, even after the first dispatch is recorded.
    internal static async Task<T> RunAlongsideChatAsync<T>(ILocalAiClient client, Func<Task<T>> operation,
        Action? beforeFirstDispatch = null)
    {
        if (client is not BackgroundLocalAiClient background)
        {
            beforeFirstDispatch?.Invoke();
            return await operation().ConfigureAwait(false);
        }
        var previous = Overlap.Value;
        Overlap.Value = new(background, beforeFirstDispatch);
        try { return await operation().ConfigureAwait(false); }
        finally { Overlap.Value = previous; }
    }

    public int MaxConcurrentTurns => client is IConcurrentLocalAiClient concurrent ? concurrent.MaxConcurrentTurns : 1;

    public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
        client.GetModelsAsync(cancellationToken);

    public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        var overlap = Overlap.Value;
        if (!ReferenceEquals(overlap?.Owner, this))
        {
            overlap = null;
            await waitForChat(cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        overlap?.BeforeCall();
        cancellationToken.ThrowIfCancellationRequested();
        return await client.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public long GetInputUtf8ByteUpperBound(AiRequest request) => client is ILocalAiRequestInputSizer sizer
        ? sizer.GetInputUtf8ByteUpperBound(request) : LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request);

    public long GetInputUtf8ByteLimit(AiRequest request) => client is ILocalAiRequestInputLimit limit
        ? limit.GetInputUtf8ByteLimit(request) : LocalAiRequestSizer.MaximumInputUtf8Bytes;

    public int GetPlanningInputByteBudget(int requestedBudget) => client is ILocalAiRequestInputLimit limit
        ? limit.GetPlanningInputByteBudget(requestedBudget) : requestedBudget;
}
