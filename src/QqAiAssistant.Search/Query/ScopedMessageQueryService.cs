using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Search.Query;

public sealed class ScopedMessageQueryService(
    ActiveQueryScopeManager scopeManager,
    IMessageQueryStore messageStore)
{
    private readonly ActiveQueryScopeManager _scopeManager = scopeManager ??
        throw new ArgumentNullException(nameof(scopeManager));
    private readonly LocalMessageQueryService _queryService = new(messageStore);

    public IReadOnlyList<MessageSearchHit> Search(
        Guid scopeGeneration,
        string query,
        int maximumResults = 20)
    {
        var active = _scopeManager.GetActive(scopeGeneration);
        var hits = _queryService.Search(active.Scope, query, maximumResults);

        // A revocation or scope change during the query invalidates the whole
        // result instead of returning data from an obsolete authorization.
        _scopeManager.GetActive(scopeGeneration);
        return hits;
    }
}
