namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>Let an accepted chat turn finish before starting another background model request.</summary>
internal sealed class BackgroundLocalAiClient(ILocalAiClient client, Func<CancellationToken, Task> waitForChat)
    : ILocalAiClient, ILocalAiRequestInputSizer, ILocalAiRequestInputLimit, IConcurrentLocalAiClient
{
    private sealed class PendingDispatch(BackgroundLocalAiClient owner, Action claim, Action? onWaitingForChat)
    {
        private Action? _claim = claim;
        internal void WaitingForChat(BackgroundLocalAiClient actual)
        {
            if (ReferenceEquals(actual, owner) && Volatile.Read(ref _claim) is not null) onWaitingForChat?.Invoke();
        }

        internal void BeforeCall(BackgroundLocalAiClient actual)
        {
            if (ReferenceEquals(actual, owner)) Interlocked.Exchange(ref _claim, null)?.Invoke();
        }
    }

    private static readonly AsyncLocal<PendingDispatch?> Pending = new();

    // A background extraction can wait for foreground chat or finish locally without making a request.
    internal static async Task<T> OnDispatchAsync<T>(ILocalAiClient client, Action beforeDispatch, Func<Task<T>> operation,
        Action? onWaitingForChat = null)
    {
        if (client is not BackgroundLocalAiClient background)
        {
            beforeDispatch();
            return await operation().ConfigureAwait(false);
        }
        var previous = Pending.Value;
        Pending.Value = new(background, beforeDispatch, onWaitingForChat);
        try { return await operation().ConfigureAwait(false); }
        finally { Pending.Value = previous; }
    }

    public int MaxConcurrentTurns => client is IConcurrentLocalAiClient concurrent ? concurrent.MaxConcurrentTurns : 1;

    public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
        client.GetModelsAsync(cancellationToken);

    public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        var wait = waitForChat(cancellationToken);
        if (!wait.IsCompleted) Pending.Value?.WaitingForChat(this);
        await wait.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Pending.Value?.BeforeCall(this);
        return await client.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public long GetInputUtf8ByteUpperBound(AiRequest request) => client is ILocalAiRequestInputSizer sizer
        ? sizer.GetInputUtf8ByteUpperBound(request) : LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request);

    public long GetInputUtf8ByteLimit(AiRequest request) => client is ILocalAiRequestInputLimit limit
        ? limit.GetInputUtf8ByteLimit(request) : LocalAiRequestSizer.MaximumInputUtf8Bytes;

    public int GetPlanningInputByteBudget(int requestedBudget) => client is ILocalAiRequestInputLimit limit
        ? limit.GetPlanningInputByteBudget(requestedBudget) : requestedBudget;
}
