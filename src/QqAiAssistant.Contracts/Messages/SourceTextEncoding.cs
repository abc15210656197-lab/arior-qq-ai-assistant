using System.Globalization;
using System.Text;

namespace QqAiAssistant.Contracts.Messages;

/// <summary>
/// Reversible storage of source control characters without admitting controls
/// into canonical element text. Ordinary source elements keep their old shape.
/// </summary>
public static class SourceTextEncoding
{
    public const string EncodingKey = "qqai_text_encoding";
    public const string SourceKey = "qqai_text_source";
    public const string PartKey = "qqai_text_part";
    public const string PartsKey = "qqai_text_parts";
    public const string Version = "controls-v1";
    public const int MaximumSourceTextLength = 64 * 1024;
    public const int MaximumParts = 7;
    private const string ReservedPrefix = "qqai_text_";

    public static IReadOnlyList<MessageElement> CreateElements(int firstPosition,
        MessageElementKind kind, string text, IReadOnlyDictionary<string, string>? attributes = null,
        int sourceSegmentIndex = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstPosition);
        ArgumentNullException.ThrowIfNull(text);
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (sourceSegmentIndex is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(sourceSegmentIndex));
        if (text.Length is 0 or > MaximumSourceTextLength)
            throw new ArgumentException("Source element text must be nonempty and bounded.", nameof(text));
        if (attributes?.Keys.Any(IsReserved) == true)
            throw new ArgumentException("Source element attributes contain reserved encoding metadata.", nameof(attributes));
        if (!text.Any(IsUnsupportedControl))
            return Array.AsReadOnly(new[] { new MessageElement(firstPosition, kind, text, attributes) });

        var chunks = EncodeChunks(text);
        var result = new MessageElement[chunks.Count];
        for (var index = 0; index < chunks.Count; index++)
        {
            var copied = attributes is null ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(attributes, StringComparer.Ordinal);
            copied.Add(EncodingKey, Version);
            copied.Add(SourceKey, sourceSegmentIndex.ToString(CultureInfo.InvariantCulture));
            copied.Add(PartKey, index.ToString(CultureInfo.InvariantCulture));
            copied.Add(PartsKey, chunks.Count.ToString(CultureInfo.InvariantCulture));
            result[index] = new MessageElement(checked(firstPosition + index), kind, chunks[index], copied);
        }
        return Array.AsReadOnly(result);
    }

    public static string GetOriginalText(MessageElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return TryMetadata(element.Attributes, out _) ? Decode(element.Text, visible: false) : element.Text;
    }

    public static string GetVisibleText(MessageElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return TryMetadata(element.Attributes, out _) ? Decode(element.Text, visible: true) : element.Text;
    }

    internal static void Validate(MessageElementKind kind, string text, IReadOnlyDictionary<string, string> attributes)
    {
        _ = kind; // The enclosing constructor validates the existing closed kind.
        if (TryMetadata(attributes, out _)) _ = Decode(text, visible: false);
    }

    /// <summary>Only a complete canonical message can prove group completeness.</summary>
    internal static void ValidateSequence(IReadOnlyList<MessageElement> elements)
    {
        var sources = new HashSet<int>();
        var lastSource = -1;
        for (var index = 0; index < elements.Count; index++)
        {
            var first = elements[index];
            if (!TryMetadata(first.Attributes, out var metadata)) continue;
            if (metadata.Part != 0 || metadata.Source <= lastSource || !sources.Add(metadata.Source) || index + metadata.Parts > elements.Count)
                throw InvalidEncoding();
            lastSource = metadata.Source;
            var source = new StringBuilder();
            var basis = WithoutMetadata(first.Attributes);
            for (var part = 0; part < metadata.Parts; part++)
            {
                var current = elements[index + part];
                if (!TryMetadata(current.Attributes, out var next) || next.Source != metadata.Source ||
                    next.Part != part || next.Parts != metadata.Parts || current.Kind != first.Kind ||
                    !SameAttributes(basis, WithoutMetadata(current.Attributes))) throw InvalidEncoding();
                source.Append(GetOriginalText(current));
                if (source.Length > MaximumSourceTextLength) throw InvalidEncoding();
            }
            if (!source.ToString().Any(IsUnsupportedControl)) throw InvalidEncoding();
            // Canonical chunk boundaries are deterministic, including surrogate
            // pairs and escape tokens. Alternate encodings cannot alter identity.
            var expected = EncodeChunks(source.ToString());
            if (expected.Count != metadata.Parts) throw InvalidEncoding();
            for (var part = 0; part < metadata.Parts; part++)
                if (!string.Equals(elements[index + part].Text, expected[part], StringComparison.Ordinal))
                    throw InvalidEncoding();
            index += metadata.Parts - 1;
        }
    }

    private static IReadOnlyList<string> EncodeChunks(string source)
    {
        var chunks = new List<string>(MaximumParts);
        var buffer = new StringBuilder(Math.Min(MaximumSourceTextLength, source.Length + 16));
        for (var index = 0; index < source.Length; index++)
        {
            var character = source[index];
            var control = IsUnsupportedControl(character);
            var pair = char.IsHighSurrogate(character) && index + 1 < source.Length && char.IsLowSurrogate(source[index + 1]);
            var tokenLength = control ? 6 : character == '\\' || pair ? 2 : 1;
            if (buffer.Length + tokenLength > MaximumSourceTextLength)
            {
                chunks.Add(buffer.ToString());
                buffer.Clear();
            }
            if (control) buffer.Append("\\u").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
            else if (character == '\\') buffer.Append("\\\\");
            else
            {
                buffer.Append(character);
                if (pair) buffer.Append(source[++index]);
            }
        }
        if (buffer.Length != 0) chunks.Add(buffer.ToString());
        if (chunks.Count is < 1 or > MaximumParts) throw InvalidEncoding();
        return chunks.AsReadOnly();
    }

    private static string Decode(string text, bool visible)
    {
        var result = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (IsUnsupportedControl(character)) throw InvalidEncoding();
            if (character != '\\') { result.Append(character); continue; }
            if (++index >= text.Length) throw InvalidEncoding();
            if (text[index] == '\\') { result.Append('\\'); continue; }
            if (text[index] != 'u' || index + 4 >= text.Length) throw InvalidEncoding();
            var value = 0;
            for (var digit = 1; digit <= 4; digit++)
            {
                var current = text[index + digit];
                var number = current is >= '0' and <= '9' ? current - '0'
                    : current is >= 'A' and <= 'F' ? current - 'A' + 10 : -1;
                if (number < 0) throw InvalidEncoding();
                value = value * 16 + number;
            }
            var decoded = (char)value;
            if (!IsUnsupportedControl(decoded)) throw InvalidEncoding();
            if (visible) result.Append("⟦U+").Append(value.ToString("X4", CultureInfo.InvariantCulture)).Append('⟧');
            else result.Append(decoded);
            index += 4;
        }
        return result.ToString();
    }

    private static bool TryMetadata(IReadOnlyDictionary<string, string> attributes, out Metadata metadata)
    {
        metadata = default;
        if (!attributes.Keys.Any(IsReserved)) return false;
        if (attributes.Keys.Any(key => IsReserved(key) && key is not EncodingKey and not SourceKey and not PartKey and not PartsKey) ||
            !attributes.TryGetValue(EncodingKey, out var encoding) || encoding != Version ||
            !attributes.TryGetValue(SourceKey, out var source) || !TryCanonicalInteger(source, 0, 127, out var sourceIndex) ||
            !attributes.TryGetValue(PartKey, out var part) || !TryCanonicalInteger(part, 0, MaximumParts - 1, out var partIndex) ||
            !attributes.TryGetValue(PartsKey, out var parts) || !TryCanonicalInteger(parts, 1, MaximumParts, out var partCount) ||
            partIndex >= partCount) throw InvalidEncoding();
        metadata = new(sourceIndex, partIndex, partCount);
        return true;
    }

    private static bool TryCanonicalInteger(string text, int minimum, int maximum, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= minimum && value <= maximum &&
        value.ToString(CultureInfo.InvariantCulture) == text;

    private static bool IsReserved(string key) => key?.StartsWith(ReservedPrefix, StringComparison.Ordinal) == true;
    private static bool IsUnsupportedControl(char character) => char.IsControl(character) && character is not '\r' and not '\n' and not '\t';
    private static Dictionary<string, string> WithoutMetadata(IReadOnlyDictionary<string, string> attributes) =>
        attributes.Where(pair => !IsReserved(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    private static bool SameAttributes(IReadOnlyDictionary<string, string> first, IReadOnlyDictionary<string, string> second) =>
        first.Count == second.Count && first.All(pair => second.TryGetValue(pair.Key, out var value) && pair.Value == value);
    private static ArgumentException InvalidEncoding() => new("Source text encoding metadata or content is invalid.");
    private readonly record struct Metadata(int Source, int Part, int Parts);
}
