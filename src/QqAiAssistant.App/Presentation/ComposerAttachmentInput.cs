using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

internal sealed record DetachedBitmapSnapshot(
    int PixelWidth,
    int PixelHeight,
    double DpiX,
    double DpiY,
    PixelFormat Format,
    IReadOnlyList<Color>? PaletteColors,
    int Stride,
    byte[] Pixels);

internal static class ComposerAttachmentInput
{
    private static readonly string[] PngFormats = ["PNG", "image/png"];
    private static readonly string[] DibFormats = ["Format17", "DeviceIndependentBitmapV5", DataFormats.Dib];
    private const int MaximumImageBytes = 64 * 1024 * 1024;

    internal static bool HasAttachment(IDataObject data) => ReadPaths(data).Length > 0 ||
        data.GetDataPresent(DataFormats.Bitmap) ||
        PngFormats.Concat(DibFormats).Any(format => data.GetDataPresent(format, autoConvert: false));

    internal static string[] ReadPaths(IDataObject data) =>
        data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] paths
            ? paths.Where(MainWindowViewModel.IsSupportedLocalAttachmentPath).ToArray() : [];

    /// <summary>
    /// Reads raw PNG bytes directly when the clipboard already carries a PNG payload, avoiding a decode+re-encode pass.
    /// </summary>
    internal static byte[]? TryReadPngBytes(IDataObject data)
    {
        foreach (var format in PngFormats)
        {
            if (!data.GetDataPresent(format, autoConvert: false)) continue;
            var value = data.GetData(format, autoConvert: false);
            try
            {
                var bytes = value switch
                {
                    byte[] { Length: > 8 and <= MaximumImageBytes } array => array,
                    Stream { CanRead: true, CanSeek: true, Length: > 8 and <= MaximumImageBytes } stream => ReadBytes(stream),
                    _ => null
                };
                if (bytes is not null && IsPngHeader(bytes)) return bytes;
            }
            catch (Exception error) when (error is FileFormatException or NotSupportedException or IOException) { }
        }
        return null;
    }

    /// <summary>
    /// Copies raw pixels from a UI-thread BitmapSource (such as a non-freezable clipboard InteropBitmap)
    /// into a thread-independent snapshot that can be PNG-encoded safely on a background thread.
    /// </summary>
    internal static DetachedBitmapSnapshot CaptureSnapshot(BitmapSource image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var width = image.PixelWidth;
        var height = image.PixelHeight;
        if (width <= 0 || height <= 0)
            throw new ArgumentException("Image dimensions must be positive.", nameof(image));
        var format = image.Format;
        var bitsPerPixel = format.BitsPerPixel;
        if (bitsPerPixel <= 0)
            throw new NotSupportedException("Unsupported image pixel format.");
        var stride = checked((width * bitsPerPixel + 7) / 8);
        var totalBytes = checked(stride * height);
        if (totalBytes > MaximumImageBytes)
            throw new NotSupportedException("Image exceeds maximum supported clipboard size.");
        var pixels = new byte[totalBytes];
        image.CopyPixels(pixels, stride, 0);
        var dpiX = image.DpiX > 0 ? image.DpiX : 96.0;
        var dpiY = image.DpiY > 0 ? image.DpiY : 96.0;
        var paletteColors = image.Palette?.Colors is { Count: > 0 } colors ? colors.ToArray() : null;
        return new DetachedBitmapSnapshot(width, height, dpiX, dpiY, format, paletteColors, stride, pixels);
    }

    internal static void SaveSnapshotAsPng(DetachedBitmapSnapshot snapshot, string targetPath)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var palette = snapshot.PaletteColors is { Count: > 0 } colors ? new BitmapPalette(colors.ToList()) : null;
        var bitmap = BitmapSource.Create(
            snapshot.PixelWidth, snapshot.PixelHeight,
            snapshot.DpiX, snapshot.DpiY,
            snapshot.Format, palette,
            snapshot.Pixels, snapshot.Stride);
        bitmap.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        encoder.Save(stream);
    }

    private static bool IsPngHeader(byte[] bytes) =>
        bytes.Length >= 8 &&
        bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
        bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

    internal static BitmapSource? ReadImage(IDataObject data)
    {
        foreach (var format in PngFormats.Concat(DibFormats))
        {
            if (!data.GetDataPresent(format, autoConvert: false)) continue;
            var value = data.GetData(format, autoConvert: false);
            try
            {
                var bytes = value switch
                {
                    byte[] { Length: > 0 and <= MaximumImageBytes } array => array,
                    Stream { CanRead: true, CanSeek: true, Length: > 0 and <= MaximumImageBytes } stream => ReadBytes(stream),
                    _ => null
                };
                if (bytes is null) continue;
                using var input = PngFormats.Contains(format) ? new MemoryStream(bytes, writable: false) : WrapDib(bytes);
                if (input is null) continue;
                return BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            }
            catch (Exception error) when (error is FileFormatException or NotSupportedException or IOException) { }
        }
        return data.GetData(DataFormats.Bitmap) as BitmapSource;
    }

    private static byte[] ReadBytes(Stream stream)
    {
        var originalPosition = stream.Position;
        try
        {
            stream.Position = 0;
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            return bytes;
        }
        finally { stream.Position = originalPosition; }
    }

    private static MemoryStream? WrapDib(byte[] bytes)
    {
        // The clipboard DIB starts at the information header. WPF's BMP decoder also needs a file header.
        if (bytes.Length < 40) return null;
        var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (size is not (40 or 52 or 56 or 108 or 124) || size > bytes.Length) return null;
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(14));
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16));
        var colors = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(32));
        if (colors == 0 && bits is 1 or 4 or 8) colors = 1u << bits;
        var masks = size == 40 ? compression switch { 3 => 12, 6 => 16, _ => 0 } : 0;
        var offset = 14L + size + masks + colors * 4L;
        if (offset >= 14L + bytes.Length) return null;
        Span<byte> header = stackalloc byte[14];
        header.Clear();
        header[0] = (byte)'B';
        header[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(header[2..], 14 + bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header[10..], (int)offset);
        var stream = new MemoryStream(14 + bytes.Length);
        stream.Write(header);
        stream.Write(bytes);
        stream.Position = 0;
        return stream;
    }
}
