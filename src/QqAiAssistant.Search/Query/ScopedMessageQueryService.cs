using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Search.Query;

public sealed class ScopedMessageQueryService(
    ActiveQueryScopeManager scopeManager,
    IMessageQueryStore messageStore)
{
    private readonly ActiveQueryScopeManager _scopeManager = scopeManager ??
        throw new ArgumentNullException(nameof(scopeManager));
    private readonly IMessageQueryStore _messageStore = messageStore ??
        throw new ArgumentNullException(nameof(messageStore));

    public IReadOnlyList<MessageSearchHit> Search(
        Guid scopeGeneration,
        string query,
        int maximumResults = 20)
    {
        var active = _scopeManager.GetActive(scopeGeneration);
        var hits = MessageQueryEngine.Search(
            _messageStore is IOptimizedMessageQueryStore optimized
                ? optimized.SearchCandidates(active.Scope, query, maximumResults)
                : _messageStore.SnapshotMessages(active.Scope),
            active.Scope,
            query,
            maximumResults);

        // A revocation or scope change during the query invalidates the whole
        // result instead of returning data from an obsolete authorization.
        _scopeManager.GetActive(scopeGeneration);
        return hits;
    }
}
