using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Search.Catalog;

/// <summary>Limits scope reads at the storage boundary, before decoding message bodies.</summary>
public interface IBoundedMessageQueryStore : IMessageQueryStore
{
    IReadOnlyList<CanonicalMessage> ReadMessages(QueryScope scope, int maximumResults);
}
