using System.Buffers.Binary;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Services.LocalAi;

internal static class VisualInputTokenEstimator
{
    private const string TerraModelId = "gpt-6.1-terra";
    private const int CodexImageFramingReserve = 64;

    internal static long ForCodex(HarnessImageAsset image, string? modelId)
    {
        if (modelId != TerraModelId || image.MimeType != "image/jpeg" ||
            image.InputTokenUpperBound != AttachmentImageReader.InputTokenUpperBound)
            return image.InputTokenUpperBound;

        var width = image.PixelWidth;
        var height = image.PixelHeight;
        if ((width <= 0 || height <= 0) &&
            (!image.TryGetInMemoryEncodedBytes(out var encoded) ||
                !TryReadJpegDimensions(encoded.Span, out width, out height)))
            return image.InputTokenUpperBound;
        if (width > AttachmentImageReader.MaximumDimension || height > AttachmentImageReader.MaximumDimension)
            return image.InputTokenUpperBound;

        // The published 32 px grid and 1.2 multiplier for the earlier Terra model
        // also fit sampled Terra turn usage with room for Codex image framing.
        // Count the entire prepared JPEG grid without assuming any later resize.
        var patches = (long)((width + 31) / 32) * ((height + 31) / 32);
        return (6 * patches + 4) / 5 + CodexImageFramingReserve;
    }

    internal static bool TryReadJpegDimensions(ReadOnlySpan<byte> jpeg, out int width, out int height)
    {
        width = height = 0;
        if (jpeg.Length < 4 || jpeg[0] != 0xff || jpeg[1] != 0xd8) return false;

        var offset = 2;
        while (offset < jpeg.Length && jpeg[offset++] == 0xff)
        {
            // A marker may be preceded by additional 0xff fill bytes.
            while (offset < jpeg.Length && jpeg[offset] == 0xff) offset++;
            if (offset >= jpeg.Length) break;
            var marker = jpeg[offset++];
            if (marker is 0x00 or 0xd8 or 0xd9 or 0xda || jpeg.Length - offset < 2) break;
            var length = BinaryPrimitives.ReadUInt16BigEndian(jpeg[offset..]);
            if (length < 2 || length > jpeg.Length - offset) break;
            if (marker is 0xc0 or 0xc1 or 0xc2)
            {
                if (length < 11 || length != 8 + 3 * jpeg[offset + 7]) break;
                height = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(offset + 3)..]);
                width = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(offset + 5)..]);
                return width > 0 && height > 0;
            }
            offset += length;
        }
        return false;
    }
}
