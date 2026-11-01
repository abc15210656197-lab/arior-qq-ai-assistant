using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Search.Catalog;

/// <summary>Local scoped quality metadata. An unavailable later observation never revalidates an earlier original.</summary>
public interface IMessageContentAvailabilityStore
{
    IReadOnlySet<string> GetMessagesWithUnavailableSourceContent(QueryScope scope,
        CancellationToken token = default);
}
