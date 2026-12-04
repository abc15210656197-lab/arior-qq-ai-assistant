using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace QqAiAssistant.App.Tests.Services;

public sealed class LocalAttachmentDeferredOcrTests
{
    private static readonly Lazy<byte[]> ScanImage = new(CreateScanImage);

    [Fact]
    public async Task ImageImportReturnsVisualAndPendingOcrWithoutWaitingForRecognition()
    {
        var ocr = new RecordingOcr();
        var parser = new LocalAttachmentParser(ocr);
        IDeferredVisualAttachmentParser foreground = parser;
        var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/dDYAAAAASUVORK5CYII=");
        using var source = new MemoryStream(image, writable: false);

        Assert.True(foreground.CanDeferVisualOcr("画面.PNG"));
        Assert.False(foreground.CanDeferVisualOcr("说明.txt"));
        var pending = await foreground.ParseWithoutOcrAsync(source, "画面.PNG", default);
        Assert.True(pending.HasPendingOcr);
        Assert.True(pending.HasUnreadVisuals);
        var visualUnit = Assert.Single(pending.Units);
        Assert.Empty(visualUnit.Text);
        Assert.False(visualUnit.IsOcr);
        Assert.Equal(0, ocr.ImageCalls);

        source.Position = 0;
        var complete = await parser.ParseAsync(source, "画面.PNG");
        Assert.False(complete.HasPendingOcr);
        Assert.Equal("Image transcription", Assert.Single(complete.Units).Text);
        Assert.Equal(1, ocr.ImageCalls);
    }

    [Fact]
    public async Task MixedPdfForegroundPreservesNativeTextAndPhysicalScanPosition()
    {
        var ocr = new RecordingOcr();
        var parser = new LocalAttachmentParser(ocr);
        IDeferredVisualAttachmentParser foreground = parser;
        using var source = new MemoryStream(MixedPdf(), writable: false);

        var pending = await foreground.ParseWithoutOcrAsync(source, "混合资料.pdf", default);
        Assert.True(pending.HasPendingOcr);
        Assert.Equal(3, pending.PdfPageCount);
        Assert.Equal(new[] { "第 1 页", "第 2 页", "第 3 页" }, pending.Units.Select(unit => unit.Locator));
        Assert.Equal(new[] { "Native opening", "", "Native ending" }, pending.Units.Select(unit => unit.Text.Trim()));
        Assert.True(pending.Units[1].HasUnreadVisuals);
        Assert.False(pending.Units[1].IsOcr);
        Assert.Empty(ocr.RequestedPages);

        source.Position = 0;
        var complete = await parser.ParseAsync(source, "混合资料.pdf");
        Assert.False(complete.HasPendingOcr);
        Assert.Equal(3, complete.PdfPageCount);
        Assert.Equal(2, Assert.Single(ocr.RequestedPages));
        Assert.Equal(new[] { "Native opening", "Scan transcription", "Native ending" }, complete.Units.Select(unit => unit.Text.Trim()));
        Assert.Equal("第 2 页 · OCR", complete.Units[1].Locator);
    }

    [Fact]
    public async Task VisionLeaseReleasesSuccessfulScanBitmapAndReusesFailedRenderBitmapForOcr()
    {
        var file = new HarnessFileMaterialDescriptor(new string('A', 64), "source", "mixed.pdf", "test", DateTimeOffset.UtcNow, 0);
        var info = new AttachmentDocumentInfo(file.Id, file.DisplayName, "pdf", 3, 0, true, "");
        var authorized = true;
        var rejectFirstRender = true;
        AttachmentPdfPageReader.RenderSession? scanRenderer = null;
        using var original = new MemoryStream(MixedPdf(), writable: false);
        using var lease = LocalAttachmentParser.OpenFullReadDocument(original, file,
            token =>
            {
                token.ThrowIfCancellationRequested();
                if (!authorized) throw new AttachmentReadException("outside_scope", "Scope revoked.");
            },
            async (renderer, page, token) =>
            {
                if (scanRenderer is null)
                {
                    Assert.Equal(0, renderer.PageRenderCount);
                    scanRenderer = renderer;
                }
                else Assert.Same(scanRenderer, renderer);
                Assert.Equal(2, page);
                var visual = await renderer.PrepareAsync(info, page, token, file.SourceMessageId, retainBitmap: true);
                if (!rejectFirstRender) return visual.Image;
                rejectFirstRender = false;
                visual.Image.Dispose();
                throw new AttachmentReadException("pdf_page_unavailable", "Synthetic render failure after bitmap decode.");
            }, default, preferPdfPageImages: true);

        var fallback = Assert.IsType<Func<int, CancellationToken, Task<string?>>>(lease.ReadPdfPageTextFallback);
        var first = await lease.ReadAsync(1, 0, 7000, default);
        Assert.Equal("Native opening", first.Text.Trim());
        Assert.Null(first.VisualPageNumber);
        Assert.Equal("invalid_file_page", (await Assert.ThrowsAsync<HarnessMaterialReadException>(() =>
            fallback(1, default))).Code);
        var scan = await lease.ReadAsync(2, 0, 7000, default);
        Assert.Empty(scan.Text);
        Assert.Equal("第 2 页", scan.Locator);
        Assert.Equal(2, scan.VisualPageNumber);
        Assert.Equal("pdf_page_unavailable", (await Assert.ThrowsAsync<AttachmentReadException>(() =>
            lease.ReadPageImageAsync(2, default))).Code);
        Assert.NotNull(scanRenderer);
        Assert.Equal(1, scanRenderer.PageRenderCount);

        authorized = false;
        Assert.Equal("outside_scope", (await Assert.ThrowsAsync<AttachmentReadException>(() => fallback(2, default))).Code);
        authorized = true;
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fallback(2, canceled.Token));
        }
        var recognized = await fallback(2, default);
        if (global::Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages() is not null)
            Assert.Contains("47829", recognized ?? string.Empty);
        else
            Assert.Null(recognized);
        Assert.Equal(1, scanRenderer.PageRenderCount);

        using var rendered = await lease.ReadPageImageAsync(2, default);
        Assert.Equal(2, scanRenderer.PageRenderCount);
        _ = await scanRenderer.GetBitmapAsync(2, default);
        Assert.Equal(3, scanRenderer.PageRenderCount);
        scanRenderer.ReleasePage();

        var last = await lease.ReadAsync(3, 0, 7000, default);
        Assert.Equal("Native ending", last.Text.Trim());
        Assert.Null(last.VisualPageNumber);
        Assert.Null(last.NextUnitNumber);
        Assert.Equal("invalid_file_page", (await Assert.ThrowsAsync<HarnessMaterialReadException>(() =>
            fallback(2, default))).Code);
    }

    [Fact]
    public async Task AcademicVisionUsesAvailableOcrForAcceptedVisualAndEnforcesFirstPageByteLimit()
    {
        const string fileName = "mixed.pdf";
        var info = new AttachmentDocumentInfo(new string('A', 64), fileName, "pdf", 3, 0, true, "");
        using var original = new MemoryStream(MixedPdf(), writable: false);
        using var renderer = new AttachmentPdfPageReader.RenderSession(original);
        var images = new List<HarnessImageAsset>();
        var cachePages = new List<int>();
        try
        {
            var parser = new LocalAttachmentParser();
            var parsed = await parser.ParseAcademicPdfAsync(renderer, info, images, long.MaxValue, default,
                preferPreparedVisualToOcr: true, readAvailablePageOcr: (page, visualAccepted) =>
                {
                    Assert.True(visualAccepted);
                    cachePages.Add(page);
                    return "Cached scan";
                });
            Assert.Equal(2, Assert.Single(cachePages));
            Assert.Equal(3, parsed.PdfPageCount);
            Assert.Equal(3, images.Count);
            Assert.Equal(3, renderer.PageRenderCount);
            Assert.Equal("Cached scan", parsed.Units[1].Text);
            Assert.True(parsed.Units[1].IsOcr);
        }
        finally
        {
            foreach (var image in images) image.Dispose();
        }

        images.Clear();
        cachePages.Clear();
        using var limitedOriginal = new MemoryStream(MixedPdf(), writable: false);
        using var limitedRenderer = new AttachmentPdfPageReader.RenderSession(limitedOriginal);
        var limited = await new LocalAttachmentParser().ParseAcademicPdfAsync(limitedRenderer, info, images, 1, default,
            preferPreparedVisualToOcr: true, readAvailablePageOcr: (page, visualAccepted) =>
            {
                Assert.False(visualAccepted);
                cachePages.Add(page);
                return "Cached without visual";
            });
        Assert.Empty(images);
        Assert.Equal(2, Assert.Single(cachePages));
        Assert.Equal("Cached without visual", limited.Units[1].Text);
        Assert.Equal("第 2 页 · OCR", limited.Units[1].Locator);

        var recognizedPages = new List<(int Page, string? Text)>();
        using var textOriginal = new MemoryStream(MixedPdf(), writable: false);
        using var textRenderer = new AttachmentPdfPageReader.RenderSession(textOriginal);
        var withoutImages = await new LocalAttachmentParser().ParseAcademicPdfAsync(textRenderer, info, images, 0, default,
            preferPreparedVisualToOcr: true, rememberPageOcr: (page, text) => recognizedPages.Add((page, text)));
        var recognition = Assert.Single(recognizedPages);
        Assert.Equal(2, recognition.Page);
        Assert.Empty(images);
        Assert.Equal(recognition.Text ?? string.Empty, withoutImages.Units[1].Text);
        if (global::Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages() is not null)
            Assert.Contains("47829", recognition.Text ?? string.Empty);
        else
            Assert.Null(recognition.Text);
    }

    private static byte[] MixedPdf()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(PageSize.A4).AddText("Native opening", 12, new PdfPoint(30, 700), font);
        builder.AddPage(PageSize.A4).AddJpeg(ScanImage.Value, new PdfRectangle(40, 500, 552, 596));
        builder.AddPage(PageSize.A4).AddText("Native ending", 12, new PdfPoint(30, 700), font);
        return builder.Build();
    }

    private static byte[] CreateScanImage()
    {
        byte[]? bytes = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var visual = new DrawingVisual();
                using (var context = visual.RenderOpen())
                {
                    context.DrawRectangle(Brushes.White, null, new Rect(0, 0, 640, 120));
                    context.DrawText(new FormattedText("SCANNED SHEET 47829", CultureInfo.GetCultureInfo("en-US"),
                        FlowDirection.LeftToRight, new Typeface("Arial"), 36, Brushes.Black, 1), new Point(20, 32));
                }
                var bitmap = new RenderTargetBitmap(640, 120, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var encoder = new JpegBitmapEncoder { QualityLevel = 95 };
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var memory = new MemoryStream();
                encoder.Save(memory);
                bytes = memory.ToArray();
            }
            catch (Exception error) { failure = error; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.Null(failure);
        return bytes ?? throw new InvalidOperationException("Could not create the non-empty synthetic scan.");
    }

    private sealed class RecordingOcr : IAttachmentOcr
    {
        internal int ImageCalls { get; private set; }
        internal List<int> RequestedPages { get; } = [];

        public Task<string?> ReadImageTextAsync(byte[] image, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ImageCalls++;
            return Task.FromResult<string?>("Image transcription");
        }

        public Task<IReadOnlyList<AttachmentOcrPage>> ReadPdfTextAsync(byte[] pdf, IReadOnlyList<int> pages,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestedPages.AddRange(pages);
            return Task.FromResult<IReadOnlyList<AttachmentOcrPage>>(pages.Select(page => new AttachmentOcrPage(page, "Scan transcription")).ToArray());
        }
    }
}
