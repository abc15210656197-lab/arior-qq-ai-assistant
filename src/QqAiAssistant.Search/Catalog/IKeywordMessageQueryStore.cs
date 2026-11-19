using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Search.Catalog;

/// <summary>
/// Every message of the scope whose visible text contains any term (all of the scope when there are none).
/// <see cref="ExceedsBudget"/> means the matches could not be sent whole within the requested size, and no
/// message was decoded; the caller then reads the full range instead of sending a partial selection.
/// </summary>
public sealed record KeywordMessageMatches(IReadOnlyList<CanonicalMessage> Messages, int ScopedCount, int MatchedCount,
    bool ExceedsBudget);

/// <summary>Keyword selection over the whole authorized scope, evaluated at the storage boundary.</summary>
public interface IKeywordMessageQueryStore : IMessageQueryStore
{
    KeywordMessageMatches ReadMessagesMatchingAny(QueryScope scope, IReadOnlyList<string> terms, long maximumTextBytes,
        CancellationToken cancellationToken = default);
}
