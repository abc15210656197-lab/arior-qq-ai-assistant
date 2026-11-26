using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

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
