using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Search.Catalog;

/// <summary>Optional point-lookup capability so scoped tools can read a single authorized message without loading the full scope.</summary>
public interface IScopedMessageLookupStore
{
    CanonicalMessage? ReadScopedMessage(QueryScope scope, string messageId);
}
