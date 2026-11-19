using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Search.Catalog;

/// <summary>Reads a proven kernel reference only for an exact source inside the supplied query scope.</summary>
public interface IScopedNativeMessageReferenceStore
{
    string? ReadScopedNativeMessageReference(QueryScope scope, string messageId, bool snowLuma = false);
}
