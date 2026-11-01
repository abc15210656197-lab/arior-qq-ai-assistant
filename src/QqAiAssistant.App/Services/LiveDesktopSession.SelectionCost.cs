namespace QqAiAssistant.App.Services;

/// <summary>Purely local preview. It neither grants AI scope nor starts QQ or model requests.</summary>
public interface ILocalSelectionEstimateSource
{
    Task<SelectionCostEstimate> ReadSelectionCostEstimateAsync(
        SelectionCostEstimateRequest request, CancellationToken cancellationToken);
}

public sealed partial class LiveDesktopSession : ILocalSelectionEstimateSource
{
    private readonly SemaphoreSlim _selectionEstimateGate = new(1, 1);
    private long _selectionEstimateRevision;
    private bool _selectionEstimateSubscribed;
    private SelectionMaterialMemo? _selectionMaterialMemo;

    private sealed record SelectionMaterialMemo(SelectionCostEstimateRequest Identity, long Revision, SelectionCostEstimate Material);

    public async Task<SelectionCostEstimate> ReadSelectionCostEstimateAsync(
        SelectionCostEstimateRequest request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        EnsureTimelineNotifications();
        lock (_timelineState)
        {
            if (!_selectionEstimateSubscribed)
            {
                _selectionEstimateSubscribed = true;
                CoverageTimelineChanged += () => Interlocked.Increment(ref _selectionEstimateRevision);
            }
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = linked.Token;
        await _selectionEstimateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var revision = Interlocked.Read(ref _selectionEstimateRevision);
            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var memo = _selectionMaterialMemo;
                if (request.AttachmentEvidence is not { Count: > 0 } && memo is not null && memo.Revision == revision && memo.Material.CanRecalculateDialogue &&
                    SameSelectionMaterial(memo.Identity, request))
                    return SelectionCostEstimator.RecalculateDialogue(memo.Material, request, token);
                var result = SelectionCostEstimator.Estimate(_archive, request, token);
                token.ThrowIfCancellationRequested();
                // Keep aggregate numbers only. Never retain questions, dialogue or archived text.
                if (request.AttachmentEvidence is not { Count: > 0 } && revision == Interlocked.Read(ref _selectionEstimateRevision))
                    _selectionMaterialMemo = new(request with { Question = string.Empty, ConversationTurns = null }, revision, result);
                return result;
            }, token).ConfigureAwait(false);
        }
        finally { _selectionEstimateGate.Release(); }
    }

    private static bool SameSelectionMaterial(SelectionCostEstimateRequest left, SelectionCostEstimateRequest right) =>
        left.Provider == right.Provider && left.ModelId == right.ModelId &&
        left.Scope.StartUtcInclusive == right.Scope.StartUtcInclusive && left.Scope.EndUtcExclusive == right.Scope.EndUtcExclusive &&
        left.Scope.GroupIds.Count == right.Scope.GroupIds.Count && left.Scope.GroupIds.All(right.Scope.GroupIds.Contains);
}
