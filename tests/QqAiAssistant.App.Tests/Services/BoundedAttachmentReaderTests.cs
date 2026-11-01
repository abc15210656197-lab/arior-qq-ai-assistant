using QqAiAssistant.App.Services.Attachments;

namespace QqAiAssistant.App.Tests.Services;

public sealed class BoundedAttachmentReaderTests
{
    [Fact]
    public void OneVeryLongLineAndMultibyteBoundaryContinueWithoutTruncation()
    {
        var original = new string('x', 7999) + "😀" + new string('中', 18000);
        var chunks = BoundedAttachmentReader.Chunk([new(1, "第 2 页", original)]);
        Assert.Equal(original, string.Concat(chunks.Select(unit => unit.Text)));
        Assert.All(chunks, chunk => Assert.InRange(chunk.Text.Length, 1, 8000));
        Assert.All(chunks, chunk => Assert.False(char.IsLowSurrogate(chunk.Text[0])));
        Assert.Contains("字符", chunks[1].Locator);
    }

    [Fact]
    public void CancellationDoesNotReturnPartialSuccess()
    {
        using var source = new CancellationTokenSource(); source.Cancel();
        Assert.Throws<OperationCanceledException>(() => BoundedAttachmentReader.Chunk([new(1, "正文", "合成文本")], source.Token));
    }

    [Theory]
    [InlineData("http://127.0.0.1/private")]
    [InlineData("https://qq.com.evil.invalid/file")]
    [InlineData("file:///D:/private")]
    [InlineData("https://user:pass@qq.com/file")]
    [InlineData("https://qq.com:8443/file")]
    public void QqAttachmentDownloadRejectsUntrustedOrigins(string url) =>
        Assert.Throws<AttachmentReadException>(() => QqAiAssistant.App.Services.LiveDesktopSession.ValidateQqDownload(url));
}
