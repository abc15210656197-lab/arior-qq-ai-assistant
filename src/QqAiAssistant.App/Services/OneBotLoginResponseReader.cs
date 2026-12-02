using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace QqAiAssistant.App.Services;

internal static class OneBotLoginResponseReader
{
    internal const int MaximumJsonBytes = 16 * 1024;

    internal static async Task<JsonDocument> ReadDocumentAsync(HttpResponseMessage response,
        Func<ReadOnlyMemory<byte>, JsonDocument> parse, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumJsonBytes)
            throw new InvalidDataException();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        // One extra byte distinguishes a body exactly at the limit from a larger unadvertised body.
        var bytes = new byte[MaximumJsonBytes + 1];
        try
        {
            var length = 0;
            while (length < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(length), cancellationToken);
                if (read == 0) break;
                length += read;
            }
            if (length is <= 0 or > MaximumJsonBytes) throw new InvalidDataException();

            // Each backend parser copies the bytes so its document can outlive this buffer.
            return parse(bytes.AsMemory(0, length));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
