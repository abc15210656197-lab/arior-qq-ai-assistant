using System.IO;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services.Attachments;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AttachmentImageReaderTests
{
    private const string Id = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private static readonly AttachmentDocumentInfo Info = new(Id, "synthetic.png", "png", 1, 0, true, "");

    [Fact]
    public async Task ActualWindowsDecoderCreatesVisualInputWithoutChangingOriginalOrUsingOcr()
    {
        var png = CreatePng(80, 40, transparent: true);
        var original = png.ToArray();
        using var asset = await AttachmentImageReader.PrepareAsync(Info, png, CancellationToken.None);
        Assert.Equal(original, png);
        Assert.Equal("image/jpeg", asset.MimeType);
        Assert.Equal("attachment_" + Id + "_1", asset.SourceEvidenceId);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(asset.EncodedBytes.Span)), asset.Sha256);
        using var input = new MemoryStream(asset.EncodedBytes.ToArray());
        var frame = BitmapDecoder.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        Assert.Equal(80, frame.PixelWidth); Assert.Equal(40, frame.PixelHeight);
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgr24, null, 0);
        var pixels = new byte[frame.PixelWidth * frame.PixelHeight * 3];
        converted.CopyPixels(pixels, frame.PixelWidth * 3, 0);
        Assert.All(pixels, channel => Assert.InRange(channel, (byte)250, (byte)255));
    }

    [Fact]
    public async Task LargeVisualCopyIsBoundedAndOriginalPixelsAreRetainedInSource()
    {
        var original = CreatePng(4096, 32, transparent: false);
        using var asset = await AttachmentImageReader.PrepareAsync(Info, original, CancellationToken.None);
        using var normalized = new MemoryStream(asset.EncodedBytes.ToArray());
        var frame = BitmapDecoder.Create(normalized, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        Assert.Equal(2048, frame.PixelWidth);
        Assert.Contains("2048", asset.Notice);
        using var raw = new MemoryStream(original);
        Assert.Equal(4096, BitmapDecoder.Create(raw, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0].PixelWidth);
    }

    [Fact]
    public async Task CancelledOrCorruptImageNeverProducesAVisualAsset()
    {
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AttachmentImageReader.PrepareAsync(Info, [1, 2, 3], cancel.Token));
        var failure = await Assert.ThrowsAsync<AttachmentReadException>(() => AttachmentImageReader.PrepareAsync(Info, [1, 2, 3], CancellationToken.None));
        Assert.Equal("image_unavailable", failure.Code);
    }

    internal static byte[] CreateDetailedPng() => CreatePng(2048, 2048, transparent: false, noise: true);

    private static byte[] CreatePng(int width, int height, bool transparent, bool noise = false)
    {
        byte[]? result = null; Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var pixels = new byte[width * height * 4];
                if (!transparent)
                {
                    if (noise) new Random(1234).NextBytes(pixels);
                    for (var offset = 0; offset < pixels.Length; offset += 4)
                    {
                        if (!noise) pixels[offset + 2] = 180;
                        pixels[offset + 3] = 255;
                    }
                }
                var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
                image.Freeze();
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
                using var output = new MemoryStream(); encoder.Save(output); result = output.ToArray();
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (failure is not null) throw failure;
        return result!;
    }
}
