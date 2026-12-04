using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Only synthetic, in-memory PDFs, with no QQ, downloads, model requests, or Office processes.</summary>
public sealed class AttachmentPdfPageReaderTests
{
    private static readonly AttachmentDocumentInfo Info = new(new string('A', 64), "synthetic.pdf", "pdf", 2, 0, true, "");

    [Fact]
    public async Task ActualWindowsRendererReturnsTheRequestedPageWithBoundedPixelsAndRetainsOriginal()
    {
        var pdf = CreatePdf();
        var original = pdf.ToArray();
        var first = await AttachmentPdfPageReader.PrepareAsync(Info, pdf, 1, default);
        var second = await AttachmentPdfPageReader.PrepareAsync(Info, pdf, 2, default, "synthetic_pdf_original");
        using var firstImage = first.Image;
        using var secondImage = second.Image;
        Assert.Equal(original, pdf);
        Assert.Equal(1, first.Page); Assert.Equal(2, second.Page);
        Assert.Equal(2, first.PageCount); Assert.Equal(2, second.PageCount);
        Assert.Equal("attachment_" + Info.Id + "_1", first.SourceMessageId);
        Assert.Equal("synthetic_pdf_original", second.SourceMessageId);
        Assert.NotEqual(firstImage.Id, secondImage.Id);
        Assert.NotEqual(firstImage.Sha256, secondImage.Sha256);
        Assert.Equal("image/jpeg", firstImage.MimeType);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(firstImage.EncodedBytes.Span)), firstImage.Sha256);
        Assert.False(firstImage.EncodedBytes.IsEmpty);
        Assert.Contains("1 / 2", firstImage.Notice, StringComparison.Ordinal);
        using var input = new MemoryStream(firstImage.EncodedBytes.ToArray());
        var frame = BitmapDecoder.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        Assert.InRange(frame.PixelWidth, 1, 2048); Assert.InRange(frame.PixelHeight, 1, 2048);
        Assert.Equal(2048, Math.Max(frame.PixelWidth, frame.PixelHeight));
    }

    [Fact]
    public async Task TheSameDocumentPageHasAStableImageIdentityAndFreshOwnedBytes()
    {
        var pdf = CreatePdf();
        var a = await AttachmentPdfPageReader.PrepareAsync(Info, pdf, 1, default);
        var b = await AttachmentPdfPageReader.PrepareAsync(Info, pdf, 1, default);
        using var imageA = a.Image;
        using var imageB = b.Image;
        Assert.Equal(imageA.Id, imageB.Id); Assert.Equal(imageA.Sha256, imageB.Sha256);
        imageA.Dispose();
        Assert.Contains(imageB.EncodedBytes.ToArray(), value => value != 0);
        var changed = await AttachmentPdfPageReader.PrepareAsync(Info with { Id = new string('B', 64) }, pdf, 1, default);
        using var changedImage = changed.Image;
        Assert.NotEqual(imageB.Id, changedImage.Id);
    }

    [Fact]
    public async Task OcrAndVisualEncodingShareOnePageAndALaterReadRecoversFromAnInvalidPage()
    {
        using var original = new MemoryStream(CreatePdf(), writable: false);
        using var renderer = new AttachmentPdfPageReader.RenderSession(original);
        original.Position = 7;
        var bitmap = await renderer.GetBitmapAsync(1, default);
        Assert.Same(bitmap, await renderer.GetBitmapAsync(1, default));
        var first = await renderer.PrepareAsync(Info, 1, default);
        using var firstImage = first.Image;
        Assert.Equal(1, renderer.PageRenderCount);
        Assert.Equal(7, original.Position);

        var invalid = await Assert.ThrowsAsync<AttachmentReadException>(() => renderer.PrepareAsync(Info, 3, default));
        Assert.Equal("invalid_file_page", invalid.Code);
        var second = await renderer.PrepareAsync(Info, 2, default);
        using var secondImage = second.Image;
        Assert.Equal(1, renderer.DocumentOpenCount);
        Assert.Equal(2, renderer.PageRenderCount);
        Assert.NotEqual(firstImage.Sha256, secondImage.Sha256);
    }

    [Fact]
    public async Task AcademicPdfPreservesPhysicalPageOrderWithOneDocumentAndOneRenderPerPage()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(PageSize.A4).AddText("Synthetic embedded text", 30, new PdfPoint(40, 700), font);
        builder.AddPage(PageSize.A4);
        builder.AddPage(PageSize.A4);
        using var original = new MemoryStream(builder.Build(), writable: false);
        using var renderer = new AttachmentPdfPageReader.RenderSession(original);
        var images = new List<HarnessImageAsset>();
        try
        {
            var parsed = await new LocalAttachmentParser().ParseAcademicPdfAsync(renderer, Info, images, long.MaxValue, default);
            Assert.Equal("Synthetic embedded text", parsed.Units[0].Text.Trim());
            Assert.Equal(new[] { "第 1 页", "第 2 页 · OCR", "第 3 页 · OCR" }, parsed.Units.Select(unit => unit.Locator));
            Assert.True(parsed.HasUnreadVisuals);
            Assert.Equal(3, images.Count);
            for (var number = 1; number <= images.Count; number++)
                Assert.Contains($"{number} / 3", images[number - 1].Notice, StringComparison.Ordinal);
            Assert.Equal(1, renderer.DocumentOpenCount);
            Assert.Equal(3, renderer.PageRenderCount);
        }
        finally
        {
            foreach (var image in images) image.Dispose();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(10001)]
    public async Task InvalidOrNonexistentPageNeverReturnsAnImage(int page)
    {
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() =>
            AttachmentPdfPageReader.PrepareAsync(Info, CreatePdf(), page, default));
        Assert.Equal("invalid_file_page", failure.Code);
    }

    [Fact]
    public async Task CorruptPdfFailsWithAClosedErrorAndCancellationPropagates()
    {
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() =>
            AttachmentPdfPageReader.PrepareAsync(Info, Encoding.UTF8.GetBytes("synthetic invalid PDF only"), 1, default));
        Assert.Equal("pdf_page_unavailable", failure.Code);
        Assert.Null(failure.InnerException);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AttachmentPdfPageReader.PrepareAsync(Info, [1], 1, cancelled.Token));
    }

    [Theory]
    [InlineData("docx", "synthetic_original", "pdf_format_unsupported")]
    [InlineData("pdf", "[message_id:untrusted]", "outside_scope")]
    public async Task NonPdfOrAnInvalidSourceCannotCreateAVisualAsset(string format, string source, string code)
    {
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() =>
            AttachmentPdfPageReader.PrepareAsync(Info with { Format = format }, [1], 1, default, source));
        Assert.Equal(code, failure.Code);
    }

    [Fact]
    public async Task EmptyOriginalIsRejectedBeforeDecoding()
    {
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() =>
            AttachmentPdfPageReader.PrepareAsync(Info, Array.Empty<byte>(), 1, default));
        Assert.Equal("file_empty", failure.Code);
    }

    private static byte[] CreatePdf()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(PageSize.A4).AddText("Synthetic first page 24163", 30, new PdfPoint(40, 700), font);
        builder.AddPage(PageSize.A4).AddText("Different synthetic page 97352", 30, new PdfPoint(40, 600), font);
        return builder.Build();
    }
}
