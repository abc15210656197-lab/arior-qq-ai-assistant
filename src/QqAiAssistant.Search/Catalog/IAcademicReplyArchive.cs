using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Search.Catalog;

/// <summary>Resolves an archived group's outgoing QQ reply references inside the supplied authorization.</summary>
public interface IAcademicReplyArchive
{
    IReadOnlyList<CanonicalMessage> ReadAcademicReplyTargets(QueryScope scope, CanonicalMessage anchor);
}
