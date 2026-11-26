using System.IO;
using System.Text;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AriorMemoryDocumentTests
{
    [Theory]
    [InlineData("")]
    [InlineData("# 背景资料\r\n请分开列出班级与日期。")]
    public void Utf8_markdown_roundtrips_without_reformatting(string text)
    {
        var bytes = AriorMemoryDocument.Encode(text);
        Assert.Equal(text, AriorMemoryDocument.Decode(bytes));
        Assert.Equal(text, AriorMemoryDocument.Decode([0xef, 0xbb, 0xbf, .. bytes]));
    }

    [Fact]
    public void Document_bound_is_measured_in_utf8_bytes()
    {
        var text = new string('课', AriorMemoryDocument.MaximumUtf8Bytes / 3)
            + new string('x', AriorMemoryDocument.MaximumUtf8Bytes % 3);
        Assert.Equal(AriorMemoryDocument.MaximumUtf8Bytes, AriorMemoryDocument.Encode(text).Length);
        Assert.Throws<InvalidDataException>(() => AriorMemoryDocument.Encode(text + "x"));
        Assert.Throws<InvalidDataException>(() =>
            AriorMemoryDocument.Decode(new byte[AriorMemoryDocument.MaximumUtf8Bytes + 1]));
    }

    [Fact]
    public void Refuses_binary_and_malformed_utf8()
    {
        Assert.Throws<InvalidDataException>(() => AriorMemoryDocument.Encode("正文\0"));
        Assert.Throws<InvalidDataException>(() => AriorMemoryDocument.Decode([0]));
        Assert.Throws<DecoderFallbackException>(() => AriorMemoryDocument.Decode([0xc3, 0x28]));
    }
}
