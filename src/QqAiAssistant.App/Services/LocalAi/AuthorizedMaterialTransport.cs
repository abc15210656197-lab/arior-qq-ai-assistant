using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Serializes authorized material and derives stable citation aliases for the lifetime of a client or question.
/// </summary>
internal sealed class AuthorizedMaterialTransport : IDisposable
{
    private readonly Lock _sync = new();
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private bool _disposed;

    internal CitationAliasTransport CreateCitations(AiRequest request, IReadOnlyList<string>? additionalSourceIds = null)
    {
        var materialHash = SHA256.HashData(Encoding.UTF8.GetBytes(BuildContent(request)));
        try
        {
            var attempt = 0;
            return CitationAliasTransport.Create(request, () => DeriveNonce(materialHash, attempt++), additionalSourceIds);
        }
        finally { CryptographicOperations.ZeroMemory(materialHash); }
    }

    private string DeriveNonce(byte[] materialHash, int attempt)
    {
        Span<byte> input = stackalloc byte[36];
        materialHash.AsSpan().CopyTo(input);
        BinaryPrimitives.WriteInt32BigEndian(input[32..], attempt);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Span<byte> digest = stackalloc byte[32];
            HMACSHA256.HashData(_key, input, digest);
            // Compact 4-hex nonce (65,536 distinct values per request, collision-checked by CitationAliasTransport).
            var nonce = Convert.ToHexString(digest[..2]).ToLowerInvariant();
            CryptographicOperations.ZeroMemory(digest);
            return nonce;
        }
    }

    internal static string BuildContent(AiRequest request)
    {
        using var source = JsonDocument.Parse(BackgroundGroupBindingTransport.AddToBody(
            LocalAiRequestSizer.BuildUserContent(request with
                { Question = string.Empty, WorkspaceMemory = null }), request));
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            foreach (var property in source.RootElement.EnumerateObject())
                if (!property.NameEquals("question") && !property.NameEquals("dynamic_context_memory"))
                    property.WriteTo(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            CryptographicOperations.ZeroMemory(_key);
        }
    }
}
