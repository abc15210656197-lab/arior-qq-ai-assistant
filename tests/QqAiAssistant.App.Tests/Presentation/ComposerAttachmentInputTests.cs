using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ComposerAttachmentInputTests
{
    [Fact]
    public async Task CaptureSnapshotAndSaveAsPngSucceedsAcrossThreadsForUnfrozenDispatcherBitmap()
    {
        var tempRoot = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "composer-img-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var pngPath = Path.Combine(tempRoot, "pasted.png");
        try
        {
            DetachedBitmapSnapshot? snapshot = null;
            Exception? staError = null;
            var thread = new Thread(() =>
            {
                try
                {
                    // WriteableBitmap is unfrozen and owned by its creating STA thread,
                    // reproducing clipboard InteropBitmap cross-thread InvalidOperationException.
                    var bitmap = new WriteableBitmap(16, 12, 96, 96, PixelFormats.Bgra32, null);
                    var pixels = new byte[16 * 12 * 4];
                    for (var i = 0; i < pixels.Length; i += 4)
                    {
                        pixels[i] = 0x20;
                        pixels[i + 1] = 0x40;
                        pixels[i + 2] = 0x80;
                        pixels[i + 3] = 0xFF;
                    }
                    bitmap.WritePixels(new Int32Rect(0, 0, 16, 12), pixels, 16 * 4, 0);
                    Assert.False(bitmap.IsFrozen);
                    snapshot = ComposerAttachmentInput.CaptureSnapshot(bitmap);
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            Assert.Null(staError);
            Assert.NotNull(snapshot);

            await Task.Run(() => ComposerAttachmentInput.SaveSnapshotAsPng(snapshot!, pngPath));

            Assert.True(File.Exists(pngPath));
            var bytes = await File.ReadAllBytesAsync(pngPath);
            Assert.True(bytes.Length > 8);
            using var stream = new MemoryStream(bytes, writable: false);
            var decoded = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            Assert.Equal(16, decoded.PixelWidth);
            Assert.Equal(12, decoded.PixelHeight);

            var dataObject = new DataObject();
            dataObject.SetData("PNG", new MemoryStream(bytes, writable: false));
            var rawPng = ComposerAttachmentInput.TryReadPngBytes(dataObject);
            Assert.NotNull(rawPng);
            Assert.Equal(bytes, rawPng);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
