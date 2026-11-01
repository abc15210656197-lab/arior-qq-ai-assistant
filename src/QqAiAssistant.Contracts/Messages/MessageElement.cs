using System.Collections.ObjectModel;

namespace QqAiAssistant.Contracts.Messages;

public enum MessageElementKind
{
    Text,
    Link,
    Mention,
    File,
    Image,
    ReplyReference,
    Unknown
}

public sealed record MessageElement
{
    public MessageElement(
        int position,
        MessageElementKind kind,
        string text,
        IReadOnlyDictionary<string, string>? attributes = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            throw new ArgumentException("Element text cannot be empty.", nameof(text));
        }
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        if (text.Length > 64 * 1024 ||
            text.Any(character =>
                char.IsControl(character) && character is not '\r' and not '\n' and not '\t'))
        {
            throw new ArgumentException(
                "Element text is too long or contains unsupported control characters.",
                nameof(text));
        }

        Position = position;
        Kind = kind;
        Text = text;
        var copiedAttributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in attributes ??
                 new Dictionary<string, string>())
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (key.Length > 64 || key.Any(char.IsControl) ||
                value.Length > 2048 || value.Any(char.IsControl))
            {
                throw new ArgumentException(
                    "Element attributes must contain bounded non-control text.",
                    nameof(attributes));
            }

            copiedAttributes.Add(key, value);
        }

        SourceTextEncoding.Validate(kind, text, copiedAttributes);
        Attributes = new ReadOnlyDictionary<string, string>(copiedAttributes);
    }

    public int Position { get; }

    public MessageElementKind Kind { get; }

    public string Text { get; }

    public IReadOnlyDictionary<string, string> Attributes { get; }
}
