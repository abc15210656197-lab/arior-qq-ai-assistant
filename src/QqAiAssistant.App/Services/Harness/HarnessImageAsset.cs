using System.Security.Cryptography;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.Harness;

/// <summary>A parent-selected, in-memory visual asset, bound to one original evidence unit. Never a filesystem path or remote URL.</summary>
public sealed class HarnessImageAsset : IDisposable
{
    private readonly byte[] _encoded;
    public HarnessImageAsset(string id, string sourceEvidenceId, string mimeType, ReadOnlyMemory<byte> encodedBytes,
        long inputTokenUpperBound, string? notice = null)
    {
        if (id.Length != 64 || !id.All(char.IsAsciiHexDigit) || sourceEvidenceId != "attachment_" + id + "_1" ||
            mimeType is not ("image/jpeg" or "image/png") || encodedBytes.Length is < 1 or > 2 * 1024 * 1024 ||
            inputTokenUpperBound is < 1 or > 65536 || notice?.Length > 256) throw new ArgumentException("Invalid selected visual asset.");
        Id = id; SourceEvidenceId = sourceEvidenceId; MimeType = mimeType;
        _encoded = encodedBytes.ToArray();
        Sha256 = Convert.ToHexString(SHA256.HashData(_encoded));
        InputTokenUpperBound = inputTokenUpperBound; Notice = notice ?? string.Empty;
    }
    public string Id { get; }
    public string SourceEvidenceId { get; }
    public string MimeType { get; }
    public ReadOnlyMemory<byte> EncodedBytes => _encoded;
    public string Sha256 { get; }
    public long InputTokenUpperBound { get; }
    public string Notice { get; }
    internal AiQqMessageSource? QqSource { get; set; }
    internal string? AcademicEvidenceAlias { get; init; }
    internal HarnessImageAsset WithAcademicAlias(string alias) =>
        new(Id, SourceEvidenceId, MimeType, _encoded, InputTokenUpperBound, Notice)
        {
            AcademicEvidenceAlias = alias,
            QqSource = QqSource
        };
    public void Dispose() => CryptographicOperations.ZeroMemory(_encoded);
    public override string ToString() => "Explicitly selected visual asset";
}
