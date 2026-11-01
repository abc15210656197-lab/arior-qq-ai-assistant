using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Search.Query;

/// <summary>
/// Searches a caller-provided local scope without reading or mutating the
/// active authorization managed by <see cref="ActiveQueryScopeManager"/>.
/// </summary>
public sealed class LocalMessageQueryService(IMessageQueryStore messageStore)
{
    private readonly IMessageQueryStore _messageStore = messageStore ??
        throw new ArgumentNullException(nameof(messageStore));

    public IReadOnlyList<MessageSearchHit> Search(
        QueryScope scope,
        string query,
        int maximumResults = 20) =>
        MessageQueryEngine.Search(
            _messageStore is IOptimizedMessageQueryStore optimized
                ? optimized.SearchCandidates(scope, query, maximumResults)
                : _messageStore.SnapshotMessages(scope),
            scope,
            query,
            maximumResults);
}
