using System.IO;
using System.IO.Compression;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services.Attachments;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Only synthetic streams. No source files, QQ data, Office processes, OCR or model calls.</summary>
public sealed class FileLibraryThumbnailReaderTests
{
    [Fact]
    public async Task CameraJpegLargerThanGeneralPixelLimitHasAThumbnailWithoutEmbeddedPreview()
    {
        const int width = 6600;
        const int height = 5000;
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8,
            null, new byte[width * height], width);
        image.Freeze();
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var source = new MemoryStream();
        encoder.Save(source);
        source.Position = 0;

        var memoryAllowedBefore = WindowsAttachmentOcr.CanDecode(width, height);
        var thumbnail = await FileLibraryThumbnailReader.ReadAsync(source, "jpg");

        // A 33 MP decode needs about 528 MB of free memory. While the whole solution's tests run in
        // parallel this machine can have less; then declining the decode is the intended protection.
        if (thumbnail is null)
        {
            Assert.False(memoryAllowedBefore && WindowsAttachmentOcr.CanDecode(width, height),
                "The decode was declined although enough memory was available.");
            return;
        }
        Assert.True(thumbnail.IsFrozen);
        Assert.Equal(320, thumbnail.PixelWidth);
        Assert.Equal(242, thumbnail.PixelHeight);
    }

    [Fact]
    public async Task NativeImageThumbnailIsFrozenBoundedAndIndependentOfItsOriginalStream()
    {
        var bytes = CreatePng(800, 400);
        var unchanged = bytes.ToArray();
        BitmapSource? thumbnail;
        using (var source = new MemoryStream(bytes, writable: false))
        {
            thumbnail = await FileLibraryThumbnailReader.ReadAsync(source, "png");
            Assert.True(source.CanRead);
        }
        Assert.NotNull(thumbnail);
        Assert.True(thumbnail.IsFrozen);
        Assert.Equal(320, thumbnail.PixelWidth); Assert.Equal(160, thumbnail.PixelHeight);
        Assert.Equal(unchanged, bytes);
        var pixels = Pixels(thumbnail);
        Assert.Contains(pixels, value => value != 0);
    }

    [Fact]
    public async Task PdfThumbnailShowsOnlyTheFirstPageAndCanBeUsedAfterSourceDisposal()
    {
        BitmapSource? first;
        using (var stream = new MemoryStream(CreatePdf("Unrelated second page A")))
            first = await FileLibraryThumbnailReader.ReadAsync(stream, "pdf");
        using var otherStream = new MemoryStream(CreatePdf("Completely changed second page B"));
        var other = await FileLibraryThumbnailReader.ReadAsync(otherStream, "pdf");
        Assert.NotNull(first); Assert.NotNull(other);
        Assert.True(first.IsFrozen); Assert.True(other.IsFrozen);
        Assert.Equal(320, Math.Max(first.PixelWidth, first.PixelHeight));
        Assert.Equal(Pixels(first), Pixels(other));
        Assert.Contains(Pixels(first), value => value < 200);
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("pptx")]
    [InlineData("xlsx")]
    public async Task OfficeUsesOnlyTheActualEmbeddedThumbnail(string format)
    {
        var png = CreatePng(80, 40);
        using var package = CreatePackage(("docProps/thumbnail.png", png),
            ("_rels/.rels", "<Relationships><Relationship TargetMode=\"External\" Target=\"https://example.invalid/preview.png\" /></Relationships>"u8.ToArray()));
        var actual = await FileLibraryThumbnailReader.ReadAsync(package, format);
        using var original = new MemoryStream(png);
        var expected = await FileLibraryThumbnailReader.ReadAsync(original, "png");
        Assert.NotNull(actual); Assert.NotNull(expected);
        Assert.True(actual.IsFrozen); Assert.Equal(Pixels(expected), Pixels(actual));
        Assert.True(package.CanRead);
    }

    [Fact]
    public async Task MissingExternalAmbiguousOrOversizedOfficePreviewUsesFallback()
    {
        using var missing = CreatePackage(("xl/worksheets/sheet1.xml", "<worksheet/>"u8.ToArray()));
        Assert.Null(await FileLibraryThumbnailReader.ReadAsync(missing, "xlsx"));
        using var external = CreatePackage(("_rels/.rels", "<Relationships><Relationship TargetMode=\"External\" Target=\"file:///D:/private.png\" /></Relationships>"u8.ToArray()));
        Assert.Null(await FileLibraryThumbnailReader.ReadAsync(external, "docx"));
        var png = CreatePng(10, 10);
        using var duplicate = CreatePackage(("docProps/thumbnail.png", png), ("docProps/THUMBNAIL.PNG", png));
        Assert.Null(await FileLibraryThumbnailReader.ReadAsync(duplicate, "pptx"));
        using var oversized = CreatePackage(("docProps/thumbnail.png", new byte[2 * 1024 * 1024 + 1]));
        Assert.Null(await FileLibraryThumbnailReader.ReadAsync(oversized, "xlsx"));
    }

    [Theory]
    [InlineData("pdf")]
    [InlineData("png")]
    [InlineData("docx")]
    [InlineData("txt")]
    public async Task CorruptOrUnsupportedSourceReturnsNullWithoutChangingOrClosingSource(string format)
    {
        byte[] bytes = [1, 2, 3, 4];
        using var stream = new MemoryStream(bytes, writable: false);
        Assert.Null(await FileLibraryThumbnailReader.ReadAsync(stream, format));
        Assert.True(stream.CanRead); Assert.Equal(new byte[] { 1, 2, 3, 4 }, bytes);
    }

    [Fact]
    public async Task CancellationPropagatesAndOverBudgetOriginalIsNeverRead()
    {
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        using var image = new MemoryStream([1]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FileLibraryThumbnailReader.ReadAsync(image, "png", cancelled.Token));
        using var oversized = new LengthOnlyStream();
        Assert.Null(await FileLibraryThumbnailReader.ReadAsync(oversized, "pdf"));
    }

    private static byte[] Pixels(BitmapSource image)
    {
        var stride = checked(image.PixelWidth * 4);
        var pixels = new byte[checked(stride * image.PixelHeight)];
        image.CopyPixels(pixels, stride, 0);
        return pixels;
    }

    private static byte[] CreatePng(int width, int height)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (var offset = 0; offset < pixels.Length; offset += 4)
        { pixels[offset] = 30; pixels[offset + 1] = 80; pixels[offset + 2] = 190; pixels[offset + 3] = 255; }
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        image.Freeze();
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = new MemoryStream(); encoder.Save(output); return output.ToArray();
    }

    private static byte[] CreatePdf(string secondPage)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(PageSize.A4).AddText("Real first page preview", 32, new PdfPoint(40, 650), font);
        builder.AddPage(PageSize.A4).AddText(secondPage, 32, new PdfPoint(40, 600), font);
        return builder.Build();
    }

    private static MemoryStream CreatePackage(params (string Name, byte[] Bytes)[] entries)
    {
        var result = new MemoryStream();
        using (var zip = new ZipArchive(result, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, bytes) in entries)
            { using var entry = zip.CreateEntry(name).Open(); entry.Write(bytes); }
        result.Position = 0; return result;
    }

    private sealed class LengthOnlyStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => FileLibraryThumbnailReader.MaximumOriginalBytes + 1;
        public override long Position { get => 0; set => throw new InvalidOperationException("Must not seek."); }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Must not read.");
        public override long Seek(long offset, SeekOrigin origin) => throw new InvalidOperationException("Must not seek.");
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
