using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ArchiveScopedFileMessages(IReadOnlyList<CanonicalMessage> Messages, bool ListingIsComplete);

public sealed partial class EncryptedMessageArchive
{
    /// <summary>Bounded newest file-message metadata inside the explicit scope. No attachment is downloaded or opened.</summary>
    public ArchiveScopedFileMessages ReadScopedFileMessages(QueryScope scope, int maximum = MaximumFullReadMessages, CancellationToken token = default)
    {
        var (messages, complete) = ReadScopedMediaMessages(scope, maximum, "[文件 ", MessageElementKind.File, token);
        return new(messages, complete);
    }
}
