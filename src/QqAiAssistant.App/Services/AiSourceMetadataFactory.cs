using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services;

/// <summary>Copies archived resource descriptors for local display; never resolves or downloads them.</summary>
public static class AiSourceMetadataFactory
{
    public static AiSourceMetadata Create(CanonicalMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var resources = new List<AiSourceResource>();
        for (var index = 0; index < message.Elements.Count; index++)
        {
            var element = message.Elements[index];
            if (element.Kind is not (MessageElementKind.File or MessageElementKind.Link or MessageElementKind.Image)) continue;
            var visible = SourceTextEncoding.GetVisibleText(element);
            // CanonicalMessage already validates the full, contiguous encoding
            // group. Reassemble one source resource rather than emitting its
            // encoded storage fragments as separate attachments.
            if (element.Attributes.TryGetValue(SourceTextEncoding.PartsKey, out var partsText))
            {
                var parts = int.Parse(partsText, System.Globalization.CultureInfo.InvariantCulture);
                visible = string.Concat(message.Elements.Skip(index).Take(parts).Select(SourceTextEncoding.GetVisibleText));
                index += parts - 1;
            }
            element.Attributes.TryGetValue("url", out var url);
            var kind = element.Kind switch
            {
                MessageElementKind.File => "群文件",
                MessageElementKind.Image => "图片",
                _ => "网页"
            };
            // The canonical file placeholder retains its original filename even when no download URL was archived.
            var title = element.Kind == MessageElementKind.File && visible.StartsWith("[文件 ", StringComparison.Ordinal)
                && visible.EndsWith(']') ? visible[4..^1] : visible;
            resources.Add(new AiSourceResource(title, url, kind,
                element.Kind is MessageElementKind.File or MessageElementKind.Image ? element.Position : null));
        }
        return new AiSourceMetadata(message.GroupDisplayName, message.SenderDisplayName,
            message.ServerTimestampUtc, resources.AsReadOnly()) { GroupId = message.GroupId };
    }
}
