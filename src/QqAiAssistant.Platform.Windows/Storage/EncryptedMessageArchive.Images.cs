using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ArchiveScopedImageMessages(IReadOnlyList<CanonicalMessage> Messages, bool ListingIsComplete);

public sealed partial class EncryptedMessageArchive
{
    /// <summary>Newest bounded metadata candidates in the explicit scope, never an entire-archive snapshot.</summary>
    public ArchiveScopedImageMessages ReadScopedImageMessages(QueryScope scope, int maximum = MaximumFullReadMessages, CancellationToken token = default)
    {
        var (messages, complete) = ReadScopedMediaMessages(scope, maximum, "[图片]", MessageElementKind.Image, token);
        return new(messages, complete);
    }
}
