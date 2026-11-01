using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.OneBotGateway.Tests;

/// <summary>Entirely synthetic text; no runtime, archive, source service or file.</summary>
public sealed class SourceTextEncodingTests
{
    [Theory]
    [InlineData("Ordinary 中文 😀 \\u0014 ⟦U+0014⟧\r\n\t")]
    [InlineData("\\\\ plain slash \\")]
    public void OrdinaryTextKeepsTheLegacySingleElementAndAttributes(string original)
    {
        var attributes = new Dictionary<string, string> { ["file_id"] = "synthetic" };
        var result = SourceTextEncoding.CreateElements(3, MessageElementKind.File, original, attributes, 127);
        var element = Assert.Single(result);
        Assert.Equal(3, element.Position);
        Assert.Equal(original, element.Text);
        Assert.Equal(original, SourceTextEncoding.GetOriginalText(element));
        Assert.Equal(original, SourceTextEncoding.GetVisibleText(element));
        Assert.Equal(attributes, element.Attributes);
        attributes["file_id"] = "changed";
        Assert.Equal("synthetic", element.Attributes["file_id"]);
        Assert.DoesNotContain(element.Attributes.Keys, key => key.StartsWith("qqai_text_", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(MessageElementKind.Text)]
    [InlineData(MessageElementKind.Link)]
    [InlineData(MessageElementKind.File)]
    [InlineData(MessageElementKind.Image)]
    [InlineData(MessageElementKind.Mention)]
    [InlineData(MessageElementKind.ReplyReference)]
    [InlineData(MessageElementKind.Unknown)]
    public void EncodingIsReversibleAndNeverMistakesLiteralEscapesOrMarkersForControls(MessageElementKind kind)
    {
        const string original = "前😀\\u0014 ⟦U+0014⟧\\后\u0014\u007F\u0085\r\n\t末";
        var result = SourceTextEncoding.CreateElements(0, kind, original,
            new Dictionary<string, string> { ["source_reference"] = "synthetic" }, 12);
        var element = Assert.Single(result);
        Assert.Equal(original, SourceTextEncoding.GetOriginalText(element));
        Assert.Equal("前😀\\u0014 ⟦U+0014⟧\\后⟦U+0014⟧⟦U+007F⟧⟦U+0085⟧\r\n\t末", SourceTextEncoding.GetVisibleText(element));
        Assert.Equal(SourceTextEncoding.Version, element.Attributes[SourceTextEncoding.EncodingKey]);
        Assert.Equal("12", element.Attributes[SourceTextEncoding.SourceKey]);
        Assert.Equal("synthetic", element.Attributes["source_reference"]);
        Assert.DoesNotContain(element.Text, c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t');
        var repeated = SourceTextEncoding.CreateElements(0, kind, original,
            new Dictionary<string, string> { ["source_reference"] = "synthetic" }, 12);
        Assert.Equal(element.Text, repeated[0].Text);
        Assert.Equal(element.Attributes, repeated[0].Attributes);
        Assert.Equal(SourceTextEncoding.GetVisibleText(element), Message(result).VisibleText);
    }

    [Fact]
    public void EveryUnsupportedControlRoundTripsWhileTheThreeAllowedControlsStayPlain()
    {
        var original = new string(Enumerable.Range(0, 256).Select(value => (char)value).Where(char.IsControl).ToArray());
        var elements = SourceTextEncoding.CreateElements(0, MessageElementKind.Text, original);
        Assert.Equal(original, string.Concat(elements.Select(SourceTextEncoding.GetOriginalText)));
        Assert.Contains('\r', elements[0].Text);
        Assert.Contains('\n', elements[0].Text);
        Assert.Contains('\t', elements[0].Text);
        _ = Message(elements);
    }

    [Fact]
    public void MaximumOriginalTextWithOnlyControlsIsRetainedInSevenBoundedCompleteParts()
    {
        var original = new string('\u0014', SourceTextEncoding.MaximumSourceTextLength);
        var elements = SourceTextEncoding.CreateElements(0, MessageElementKind.Text, original, sourceSegmentIndex: 127);
        Assert.Equal(7, elements.Count);
        Assert.All(elements, element =>
        {
            Assert.InRange(element.Text.Length, 1, 65536);
            Assert.Equal(0, element.Text.Length % 6);
            Assert.Equal("127", element.Attributes[SourceTextEncoding.SourceKey]);
            Assert.Equal("7", element.Attributes[SourceTextEncoding.PartsKey]);
        });
        Assert.Equal(Enumerable.Range(0, 7), elements.Select(element => element.Position));
        Assert.Equal(original, string.Concat(elements.Select(SourceTextEncoding.GetOriginalText)));
        Assert.Equal(string.Concat(Enumerable.Repeat("⟦U+0014⟧", 65536)), Message(elements).VisibleText);
    }

    [Fact]
    public void SplittingCannotCutBackslashTokensOrAValidSurrogatePair()
    {
        foreach (var original in new[]
        {
            "\u0014" + new string('x', 65529) + "😀",
            "\u0014" + new string('x', 65529) + "\\",
            new string('x', 65530) + "\u0014末"
        })
        {
            var elements = SourceTextEncoding.CreateElements(0, MessageElementKind.Text, original);
            Assert.Equal(original, string.Concat(elements.Select(SourceTextEncoding.GetOriginalText)));
            foreach (var element in elements)
            {
                Assert.False(char.IsHighSurrogate(element.Text[^1]));
                Assert.False(char.IsLowSurrogate(element.Text[0]));
            }
            _ = Message(elements);
        }
    }

    [Fact]
    public void OverlongOrUnboundedFactoryInputsAreStillRejected()
    {
        Assert.Throws<ArgumentException>(() => SourceTextEncoding.CreateElements(0, MessageElementKind.Text, new string('x', 65537)));
        Assert.Throws<ArgumentException>(() => SourceTextEncoding.CreateElements(0, MessageElementKind.Text, new string('\u0014', 65537)));
        Assert.Throws<ArgumentOutOfRangeException>(() => SourceTextEncoding.CreateElements(-1, MessageElementKind.Text, "x"));
        Assert.Throws<ArgumentOutOfRangeException>(() => SourceTextEncoding.CreateElements(0, MessageElementKind.Text, "x", sourceSegmentIndex: 128));
    }

    [Theory]
    [InlineData("\\")]
    [InlineData("\\x14")]
    [InlineData("\\u001")]
    [InlineData("\\u001g")]
    [InlineData("\\u007f")]
    [InlineData("\\u000A")]
    [InlineData("\\u0041")]
    [InlineData("\\uD800")]
    public void MalformedAndNoncanonicalEscapesAreRejectedWithoutEchoingTheirContent(string text)
    {
        var error = Assert.Throws<ArgumentException>(() => new MessageElement(0, MessageElementKind.Text, text, Metadata()));
        Assert.DoesNotContain(text, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SourceTextEncoding.EncodingKey, "future")]
    [InlineData(SourceTextEncoding.SourceKey, "128")]
    [InlineData(SourceTextEncoding.SourceKey, "01")]
    [InlineData(SourceTextEncoding.PartKey, "1")]
    [InlineData(SourceTextEncoding.PartsKey, "0")]
    [InlineData(SourceTextEncoding.PartsKey, "8")]
    [InlineData("qqai_text_unknown", "synthetic")]
    public void CorruptOrUnknownReservedMetadataCannotReachCanonicalStorage(string key, string value)
    {
        var metadata = Metadata(); metadata[key] = value;
        Assert.Throws<ArgumentException>(() => new MessageElement(0, MessageElementKind.Text, "\\u0014", metadata));
    }

    [Fact]
    public void MissingMetadataAndFactoryMetadataInjectionAreRejected()
    {
        foreach (var key in Metadata().Keys)
        {
            var incomplete = Metadata(); incomplete.Remove(key);
            Assert.Throws<ArgumentException>(() => new MessageElement(0, MessageElementKind.Text, "\\u0014", incomplete));
        }
        Assert.Throws<ArgumentException>(() => SourceTextEncoding.CreateElements(0, MessageElementKind.Text, "plain", Metadata()));
        Assert.Throws<ArgumentException>(() => SourceTextEncoding.CreateElements(0, MessageElementKind.Text, "\u0014", Metadata()));
    }

    [Fact]
    public void CompleteCanonicalMessageRejectsMissingDuplicateAndOutOfOrderParts()
    {
        var parts = SourceTextEncoding.CreateElements(0, MessageElementKind.Text, new string('\u0014', 65536));
        Assert.Throws<ArgumentException>(() => Message(parts.Take(6).ToArray()));
        var duplicate = parts.ToArray(); duplicate[1] = CloneAt(parts[0], 1);
        Assert.Throws<ArgumentException>(() => Message(duplicate));
        var swapped = parts.ToArray(); swapped[0] = CloneAt(parts[1], 0); swapped[1] = CloneAt(parts[0], 1);
        Assert.Throws<ArgumentException>(() => Message(swapped));
    }

    [Fact]
    public void CompleteCanonicalMessageRejectsInconsistentKindAttributesAndSourceGroups()
    {
        var parts = SourceTextEncoding.CreateElements(0, MessageElementKind.Text, new string('\u0014', 65536));
        var differentKind = parts.ToArray();
        differentKind[1] = new MessageElement(1, MessageElementKind.File, parts[1].Text, parts[1].Attributes);
        Assert.Throws<ArgumentException>(() => Message(differentKind));
        var differentAttribute = parts.ToArray();
        var altered = new Dictionary<string, string>(parts[1].Attributes) { ["synthetic"] = "changed" };
        differentAttribute[1] = new MessageElement(1, parts[1].Kind, parts[1].Text, altered);
        Assert.Throws<ArgumentException>(() => Message(differentAttribute));
        var twice = SourceTextEncoding.CreateElements(0, MessageElementKind.Text, "a\u0014", sourceSegmentIndex: 5)
            .Concat(SourceTextEncoding.CreateElements(1, MessageElementKind.Text, "b\u0014", sourceSegmentIndex: 5)).ToArray();
        Assert.Throws<ArgumentException>(() => Message(twice));
        var reverse = SourceTextEncoding.CreateElements(0, MessageElementKind.Text, "a\u0014", sourceSegmentIndex: 5)
            .Concat(SourceTextEncoding.CreateElements(1, MessageElementKind.Text, "b\u0014", sourceSegmentIndex: 4)).ToArray();
        Assert.Throws<ArgumentException>(() => Message(reverse));
    }

    [Fact]
    public void PlainTextInAClaimedEncodedGroupAndNoncanonicalChunkBoundariesAreRejected()
    {
        Assert.Throws<ArgumentException>(() => Message([new(0, MessageElementKind.Text, "plain", Metadata())]));
        var first = Metadata(); first[SourceTextEncoding.PartsKey] = "2";
        var second = new Dictionary<string, string>(first) { [SourceTextEncoding.PartKey] = "1" };
        Assert.Throws<ArgumentException>(() => Message([
            new(0, MessageElementKind.Text, "\\u0014", first), new(1, MessageElementKind.Text, "\\u0014", second)]));
    }

    private static Dictionary<string, string> Metadata() => new(StringComparer.Ordinal)
    {
        [SourceTextEncoding.EncodingKey] = SourceTextEncoding.Version,
        [SourceTextEncoding.SourceKey] = "0", [SourceTextEncoding.PartKey] = "0", [SourceTextEncoding.PartsKey] = "1"
    };
    private static MessageElement CloneAt(MessageElement element, int position) => new(position, element.Kind, element.Text, element.Attributes);
    private static CanonicalMessage Message(IReadOnlyList<MessageElement> elements) => new(
        MessageIdentity.CreateStableNative("synthetic", "message"), "synthetic", "Synthetic", "sender", "Sender",
        DateTimeOffset.Parse("2026-10-24T01:00:00Z"), DateTimeOffset.Parse("2026-10-24T02:00:00Z"),
        DateTimeOffset.Parse("2026-10-24T02:00:00Z"), elements);
}
