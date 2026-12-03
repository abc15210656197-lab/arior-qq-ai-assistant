using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.Harness;

/// <summary>A parent-selected visual asset bound to one original evidence unit.</summary>
public sealed class HarnessImageAsset : IDisposable
{
    private readonly byte[]? _encoded;
    private readonly Func<Stream>? _openEncoded;
    public HarnessImageAsset(string id, string sourceEvidenceId, string mimeType, ReadOnlyMemory<byte> encodedBytes,
        long inputTokenUpperBound, string? notice = null)
    {
        if (id.Length != 64 || !id.All(char.IsAsciiHexDigit) || sourceEvidenceId != "attachment_" + id + "_1" ||
            mimeType is not ("image/jpeg" or "image/png") || encodedBytes.IsEmpty ||
            inputTokenUpperBound is < 1 or > 65536 || notice?.Length > 256) throw new ArgumentException("Invalid selected visual asset.");
        Id = id; SourceEvidenceId = sourceEvidenceId; MimeType = mimeType;
        _encoded = encodedBytes.ToArray();
        Sha256 = Convert.ToHexString(SHA256.HashData(_encoded));
        EncodedByteCount = _encoded.Length;
        InputTokenUpperBound = inputTokenUpperBound; Notice = notice ?? string.Empty;
    }

    private HarnessImageAsset(string id, HarnessImageAsset source, Func<Stream> open)
    {
        if (id.Length != 64 || !id.All(char.IsAsciiHexDigit)) throw new ArgumentException("Invalid selected visual asset.", nameof(id));
        Id = id;
        SourceEvidenceId = "attachment_" + id + "_1";
        MimeType = source.MimeType;
        Sha256 = source.Sha256;
        EncodedByteCount = source.EncodedByteCount;
        InputTokenUpperBound = source.InputTokenUpperBound;
        Notice = source.Notice;
        PixelWidth = source.PixelWidth;
        PixelHeight = source.PixelHeight;
        QqSource = source.QqSource;
        _openEncoded = open ?? throw new ArgumentNullException(nameof(open));
    }

    internal static HarnessImageAsset WithEncodedReader(string id, HarnessImageAsset source, Func<Stream> open) =>
        new(id, source, open);

    public string Id { get; }
    public string SourceEvidenceId { get; }
    public string MimeType { get; }
    public ReadOnlyMemory<byte> EncodedBytes =>
        _encoded ?? throw new InvalidOperationException("Use the encoded stream for staged visual input.");
    internal int EncodedByteCount { get; }
    internal Stream OpenEncodedRead() =>
        _encoded is not null ? new MemoryStream(_encoded, writable: false) : _openEncoded!();
    internal bool TryGetInMemoryEncodedBytes(out ReadOnlyMemory<byte> encoded)
    {
        encoded = _encoded;
        return _encoded is not null;
    }
    public string Sha256 { get; }
    public long InputTokenUpperBound { get; }
    public string Notice { get; }
    internal int PixelWidth { get; init; }
    internal int PixelHeight { get; init; }
    internal AiQqMessageSource? QqSource { get; set; }
    internal Action<CancellationToken>? VerifySource { get; set; }
    internal string? AcademicEvidenceAlias { get; init; }
    internal HarnessImageAsset WithAcademicAlias(string alias) =>
        new(Id, SourceEvidenceId, MimeType, EncodedBytes, InputTokenUpperBound, Notice)
        {
            AcademicEvidenceAlias = alias,
            QqSource = QqSource,
            PixelWidth = PixelWidth,
            PixelHeight = PixelHeight
        };
    public void Dispose()
    {
        if (_encoded is not null) CryptographicOperations.ZeroMemory(_encoded);
    }
    public override string ToString() => "Explicitly selected visual asset";
}
