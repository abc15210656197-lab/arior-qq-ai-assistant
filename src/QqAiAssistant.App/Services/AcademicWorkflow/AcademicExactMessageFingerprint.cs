using System.Runtime.InteropServices;
using System.Security.Cryptography;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed record AcademicMessageFingerprint(string TextSha256, string ComponentsSha256)
{
    internal static string? NormalizedText(CanonicalMessage message)
    {
        // Replies, mentions, and unsupported rich elements can have a meaning outside their displayed text.
        if (message.Elements.Any(element => element.Kind is not (MessageElementKind.Text or MessageElementKind.Link or
                MessageElementKind.Image or MessageElementKind.File))) return null;
        return string.Concat(message.Elements.Where(element => element.Kind is MessageElementKind.Text or MessageElementKind.Link)
            .Select(SourceTextEncoding.GetOriginalText)).Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
    }

    internal static async Task<AcademicMessageFingerprint?> CreateAsync(CanonicalMessage message, string normalizedText,
        Func<MessageElement, CancellationToken, ValueTask<string?>> readAttachmentSha256, CancellationToken token)
    {
        var components = new List<string>();
        foreach (var element in message.Elements)
        {
            token.ThrowIfCancellationRequested();
            if (element.Kind == MessageElementKind.Text) continue;
            if (element.Kind == MessageElementKind.Link)
            {
                if (!element.Attributes.TryGetValue("url", out var url)) return null;
                components.Add("link:" + url);
                continue;
            }
            if (element.Kind is not (MessageElementKind.Image or MessageElementKind.File) ||
                await readAttachmentSha256(element, token).ConfigureAwait(false) is not { } digest) return null;
            components.Add(element.Kind + ":" + digest);
        }
        if (normalizedText.Length == 0 && components.Count == 0) return null;
        return new(Hash(normalizedText), Hash(string.Join('\0', components)));
    }

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan())));
}
