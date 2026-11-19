using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.Attachments;

namespace QqAiAssistant.App.Services;

/// <summary>URL-first, then an exact native file capability. No path is accepted or exposed.</summary>
internal static class QqFileSnapshotReader
{
    internal static async Task<T> ReadAsync<T>(Func<CancellationToken, Task<Uri>> resolve,
        Func<Uri, CancellationToken, Task<T>> download,
        Func<CancellationToken, Task<T>>? readNative, Action verifySource, CancellationToken token) where T : Stream
    {
        T? bytes = null;
        try
        {
            Check();
            try
            {
                var url = await resolve(token).ConfigureAwait(false); Check();
                bytes = await download(url, token).ConfigureAwait(false);
            }
            catch (AttachmentReadException error) when (readNative is not null && CanUseNative(error.Code))
            { Check(); bytes = await readNative(token).ConfigureAwait(false); }
            Check();
            if (bytes.Length < 1) throw QqAttachmentFailures.Create("file_size");
            bytes.Position = 0;
            var result = bytes; bytes = null; return result;
        }
        finally
        {
            if (bytes is MemoryStream memory && memory.TryGetBuffer(out var raw)) CryptographicOperations.ZeroMemory(raw.AsSpan());
            bytes?.Dispose();
        }
        void Check() { token.ThrowIfCancellationRequested(); verifySource(); token.ThrowIfCancellationRequested(); }
    }
    private static bool CanUseNative(string code) => code is "qq_source_rejected" or "qq_source_invalid_reference" or
        "qq_download_address_rejected" or "qq_download_rejected" or "qq_source_transport" or "qq_download_transport" or
        "qq_source_timeout" or "qq_download_timeout";
}
