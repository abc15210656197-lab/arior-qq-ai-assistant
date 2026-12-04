using System.IO;

namespace QqAiAssistant.App.Services.Attachments;

internal interface IDeferredVisualAttachmentParser
{
    bool CanDeferVisualOcr(string displayName);
    Task<AttachmentParseResult> ParseWithoutOcrAsync(Stream content, string displayName, CancellationToken cancellationToken);
}
