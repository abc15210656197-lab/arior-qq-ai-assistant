using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Services;

/// <summary>Purely local preview. It neither grants AI scope nor starts QQ or model requests.</summary>
public interface ILocalSelectionEstimateSource
{
    Task<SelectionCostEstimate> ReadSelectionCostEstimateAsync(
        SelectionCostEstimateRequest request, CancellationToken cancellationToken);
}

internal interface ISelectionMaterialRevisionSource
{
    long ReadKnownSelectionMaterialRevision(QueryScope scope);
}

public sealed partial class LiveDesktopSession : ILocalSelectionEstimateSource, ISelectionMaterialRevisionSource
{
    private readonly SemaphoreSlim _selectionEstimateGate = new(1, 1);
    private readonly SelectionCostMaterialCache _selectionEstimateCache = new();
    private bool _selectionEstimateSubscribed;

    public async Task<SelectionCostEstimate> ReadSelectionCostEstimateAsync(
        SelectionCostEstimateRequest request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        lock (_timelineState)
        {
            if (!_selectionEstimateSubscribed)
            {
                _selectionEstimateSubscribed = true;
                _archive.SelectionMaterialChanged += OnSelectionMaterialChanged;
                _lifetime.Token.Register(() => _archive.SelectionMaterialChanged -= OnSelectionMaterialChanged);
            }
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = linked.Token;
        await _selectionEstimateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => _selectionEstimateCache.Estimate(_archive, request,
                () => _archive.ReadSelectionMaterialRevision(request.Scope, verifyExternalWrites: true), token), token).ConfigureAwait(false);
        }
        finally { _selectionEstimateGate.Release(); }
    }

    long ISelectionMaterialRevisionSource.ReadKnownSelectionMaterialRevision(QueryScope scope) =>
        _archive.ReadSelectionMaterialRevision(scope);

    private void OnSelectionMaterialChanged() => NotifyTimelineChanged(progress: true);
}

/// <summary>Single-entry, session-local cache. Calls are serialized by the estimate reader.</summary>
internal sealed class SelectionCostMaterialCache
{
    private sealed record Memo(long Revision, SelectionCostEstimate Aggregate);
    private Memo? _memo;

    internal SelectionCostEstimate Estimate(IMessageQueryStore store, SelectionCostEstimateRequest request,
        Func<long> readRevision, CancellationToken token = default)
    {
        var material = SelectionCostEstimator.CaptureMaterialInputs(request, token);
        var revision = readRevision();
        if (_memo is { } memo && memo.Revision == revision && memo.Aggregate.MaterialIdentity == material.Identity)
        {
            var cachedEstimate = SelectionCostEstimator.RecalculateDialogue(memo.Aggregate, request, material.Identity, token);
            var currentRevision = readRevision();
            if (currentRevision == revision) return cachedEstimate;
            revision = currentRevision;
        }
        var estimate = SelectionCostEstimator.Estimate(store, request, material, token);
        token.ThrowIfCancellationRequested();
        // Keep counts, estimates and hashes only. A revision observed mid-read cannot
        // make this snapshot the cached material for a later request.
        if (readRevision() == revision) _memo = new(revision, estimate);
        return estimate;
    }
}
