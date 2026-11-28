using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Platform.Windows.Storage;
using Windows.Graphics.Imaging;

namespace QqAiAssistant.App.Services;

internal sealed class AcademicOriginalImage(OpenedAttachmentStore store, Action<ProcessStartInfo>? launch = null)
{
    internal const string Unavailable = "原图暂时无法打开，可打开 QQ 原消息查看。";

    internal async Task OpenAsync(string identity, Stream original, Action verifySource, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        verifySource();
        var extension = await ReadImageExtensionAsync(original, token).ConfigureAwait(false);
        var path = await store.MaterializeAsync(identity, "QQ原图" + extension, original, verifySource, token)
            .ConfigureAwait(false);
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The local picture is unavailable.");

        token.ThrowIfCancellationRequested();
        verifySource();
        var start = new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" };
        if (launch is not null)
            launch(start);
        else
        {
            using var process = Process.Start(start);
        }
    }

    private static async Task<string> ReadImageExtensionAsync(Stream original, CancellationToken token)
    {
        using var input = new AttachmentReadStream(original).AsRandomAccessStream();
        input.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(input).AsTask(token).ConfigureAwait(false);
        if (decoder.FrameCount == 0 || decoder.PixelWidth == 0 || decoder.PixelHeight == 0)
            throw new InvalidDataException("The original has no readable image.");
        return decoder.DecoderInformation.FileExtensions.Select(extension => extension.ToLowerInvariant())
            .FirstOrDefault(extension => extension.Length > 1 && extension[0] == '.' &&
                AttachmentWorkspace.IsImageFormat(extension[1..]))
            ?? throw new InvalidDataException("The original has no supported image format.");
    }
}
