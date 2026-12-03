using System.IO;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Services.Attachments;

/// <summary>A forward reader for one authorized plain-text original, with a bounded validation pass.</summary>
internal sealed class FullReadPlainTextFile(Stream original, StreamReader reader) : IDisposable
{
    private const int UnitCharacters = 24_000;
    private readonly char[] _buffer = new char[UnitCharacters + 1];
    private AttachmentTextUnit? _current;

    internal static bool Supports(string displayName) =>
        Path.GetExtension(displayName).ToLowerInvariant() is ".txt" or ".md" or ".csv" or ".json";

    internal static async Task<HarnessFileReadLease> OpenAsync(Stream original, HarnessFileMaterialDescriptor file,
        Action<CancellationToken> verify, CancellationToken token)
    {
        original.Position = 0;
        var prefix = new byte[4];
        var prefixLength = await original.ReadAtLeastAsync(prefix, prefix.Length, false, token).ConfigureAwait(false);
        var (encoding, preamble) = ReadEncoding(prefix.AsSpan(0, prefixLength));
        original.Position = preamble;
        var reader = new StreamReader(original, encoding, detectEncodingFromByteOrderMarks: false, 8192, leaveOpen: true);
        var state = new FullReadPlainTextFile(original, reader);
        try
        {
            var unitCount = 0;
            long characters = 0;
            while (true)
            {
                var length = await state.ReadUnitAsync(token).ConfigureAwait(false);
                if (length == 0) break;
                unitCount = checked(unitCount + 1);
                characters = checked(characters + length);
            }
            if (unitCount == 0)
                throw new HarnessMaterialReadException("file_content_unavailable");
            reader.DiscardBufferedData();
            original.Position = preamble;
            verify(token);
            var info = new AttachmentDocumentInfo(file.Id, file.DisplayName,
                Path.GetExtension(file.DisplayName).TrimStart('.').ToLowerInvariant(), unitCount, characters, false, string.Empty,
                file.SourceMessageId);
            return new HarnessFileReadLease(async (unit, offset, maximum, readToken) =>
            {
                verify(readToken);
                var current = state._current?.Number ?? 0;
                if (unit < 1 || unit > unitCount || unit != current && unit != current + 1)
                    throw new HarnessMaterialReadException("invalid_file_page");
                if (current != unit)
                {
                    var length = await state.ReadUnitAsync(readToken).ConfigureAwait(false);
                    if (length == 0) throw new HarnessMaterialReadException("file_content_unavailable");
                    state._current = new(unit, $"第 {unit} 段", new string(state._buffer, 0, length));
                }
                verify(readToken);
                return HarnessFileMaterialPageBuilder.Build(file, info, state._current!, offset, maximum);
            }, (_, _) => throw new HarnessMaterialReadException("file_page_image_unsupported"), state, unitCount);
        }
        catch { reader.Dispose(); throw; }
    }

    private async Task<int> ReadUnitAsync(CancellationToken token)
    {
        try
        {
            var length = await reader.ReadBlockAsync(_buffer.AsMemory(0, UnitCharacters), token).ConfigureAwait(false);
            if (length > 0 && char.IsHighSurrogate(_buffer[length - 1]))
                length += await reader.ReadBlockAsync(_buffer.AsMemory(length, 1), token).ConfigureAwait(false);
            for (var index = 0; index < length; index++)
                if (char.IsControl(_buffer[index]) && _buffer[index] is not ('\r' or '\n' or '\t'))
                    throw new AttachmentReadException("attachment_invalid_format", "附件包含无效控制字符，未发送附件正文。");
            return length;
        }
        catch (DecoderFallbackException) { throw InvalidEncoding(); }
        catch (Exception error) when (error is IOException or CryptographicException)
        { throw new HarnessMaterialReadException("file_content_unavailable"); }
    }

    private static (Encoding Encoding, int Preamble) ReadEncoding(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith(new byte[] { 0xff, 0xfe, 0, 0 }) ||
            prefix.StartsWith(new byte[] { 0, 0, 0xfe, 0xff })) throw InvalidEncoding();
        if (prefix.StartsWith(new byte[] { 0xff, 0xfe })) return (new UnicodeEncoding(false, false, true), 2);
        if (prefix.StartsWith(new byte[] { 0xfe, 0xff })) return (new UnicodeEncoding(true, false, true), 2);
        return (new UTF8Encoding(false, true), prefix.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0);
    }

    private static AttachmentReadException InvalidEncoding() =>
        new("attachment_encoding", "附件文字编码不受支持，只接受 UTF-8 或带 BOM 的 UTF-16。");

    public void Dispose()
    {
        reader.Dispose();
        original.Dispose();
        Array.Clear(_buffer);
        _current = null;
    }
}
