using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.OneBotGateway;

public sealed partial class LoopbackOneBotClient
{
    internal const int MaximumFileStreamBytes = 100 * 1024 * 1024;
    internal const int MaximumImageStreamBytes = 12 * 1024 * 1024;
    internal const int FileStreamChunkBytes = 64 * 1024;
    internal const int MaximumFileStreamFrameBytes = 128 * 1024;

    private static readonly FileStreamPropertySet FileStreamEnvelopeProperties =
        new(3, "status", "retcode", "data", "message", "wording", "echo", "stream");
    private static readonly FileStreamPropertySet FileInfoProperties =
        new(5, "type", "data_type", "file_name", "file_size", "chunk_size");
    private static readonly FileStreamPropertySet FileChunkProperties =
        new(7, "type", "data_type", "index", "data", "size", "progress", "base64_size");
    private static readonly FileStreamPropertySet FileCompleteProperties =
        new(4, "type", "data_type", "total_chunks", "total_bytes", "message");

    /// <summary>
    /// Downloads only the exact retained QQ file through the pinned native stream route.
    /// No source-returned path or URL is opened, returned, or added to a model capability.
    /// The caller owns the complete returned memory stream; failures never return partial bytes.
    /// </summary>
    public Task<MemoryStream> ReadMessageFileStreamAsync(CanonicalMessage expected, string nativeMessageId,
        int elementPosition, CancellationToken cancellationToken = default) =>
        CollectMediaAsync((write, token) => CopyMessageFileStreamCoreAsync(expected, nativeMessageId, elementPosition,
            write, MaximumFileStreamBytes, token), cancellationToken);

    public Task CopyMessageFileStreamAsync(CanonicalMessage expected, string nativeMessageId, int elementPosition,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write, CancellationToken cancellationToken = default) =>
        CopyMessageFileStreamCoreAsync(expected, nativeMessageId, elementPosition, write, null, cancellationToken);

    private async Task CopyMessageFileStreamCoreAsync(CanonicalMessage expected, string nativeMessageId,
        int elementPosition, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write, long? maximumBytes, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();
        // The native stream route and its parameters are the pinned NapCat contract.
        if (SnowLuma) throw new OneBotGatewayException("The native media stream is NapCat-only.", OneBotGatewayFailure.UnsupportedOperation);
        _ = expected.Conversation ?? throw new ArgumentException("An account-qualified source is required.", nameof(expected));
        if (elementPosition < 0 || elementPosition >= expected.Elements.Count)
            throw new ArgumentOutOfRangeException(nameof(elementPosition));
        var selected = expected.Elements[elementPosition];
        if (selected.Kind != MessageElementKind.File || !selected.Text.StartsWith("[文件 ", StringComparison.Ordinal) ||
            !selected.Text.EndsWith(']') || !selected.Attributes.TryGetValue("file_id", out var fileId))
            throw new ArgumentException("The retained position must identify a file.", nameof(elementPosition));
        RequireReference(fileId, nameof(expected), 2048);
        // Raw native IDs may be slash-prefixed UUIDs or opaque FTN values. Preserve them exactly;
        // forbid paths/URLs while requiring an exact get_msg match before the only stream request.
        if (fileId.Length < 16 || fileId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '/' or '+' or '=')))
            throw new OneBotGatewayException("The retained native file ID is unsupported.", OneBotGatewayFailure.UnsupportedOperation);
        var name = selected.Text[4..^1];
        if (name.Length is < 1 or > 1024 || name.Any(char.IsControl) ||
            !selected.Attributes.TryGetValue("size", out var sizeText) ||
            !long.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out var expectedSize) ||
            (expectedSize < 1 || expectedSize > maximumBytes))
            throw new OneBotGatewayException("The retained file has no bounded size and name.", OneBotGatewayFailure.InvalidShape);

        await ReadNativeMessageStreamAsync(expected, fileId, name, expectedSize, maximumBytes, write,
            async token =>
            {
                var fresh = await GetMessageFileReferenceAsync(expected, nativeMessageId, elementPosition, token).ConfigureAwait(false);
                if (fresh.FileId != fileId) throw MediaSourceMismatch();
            }, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads one exact retained image through QQ's native stream without depending on a working CDN URL.</summary>
    public Task<MemoryStream> ReadMessageImageStreamAsync(CanonicalMessage expected, string nativeMessageId,
        int elementPosition, CancellationToken cancellationToken = default) =>
        CollectMediaAsync((write, token) => CopyMessageImageStreamCoreAsync(expected, nativeMessageId, elementPosition,
            write, MaximumImageStreamBytes, token), cancellationToken);

    public Task CopyMessageImageStreamAsync(CanonicalMessage expected, string nativeMessageId, int elementPosition,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write, CancellationToken cancellationToken = default) =>
        CopyMessageImageStreamCoreAsync(expected, nativeMessageId, elementPosition, write, null, cancellationToken);

    private async Task CopyMessageImageStreamCoreAsync(CanonicalMessage expected, string nativeMessageId,
        int elementPosition, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write, long? maximumBytes, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();
        // The native stream route and its parameters are the pinned NapCat contract.
        if (SnowLuma) throw new OneBotGatewayException("The native media stream is NapCat-only.", OneBotGatewayFailure.UnsupportedOperation);
        _ = expected.Conversation ?? throw new ArgumentException("An account-qualified source is required.", nameof(expected));
        if (elementPosition < 0 || elementPosition >= expected.Elements.Count)
            throw new ArgumentOutOfRangeException(nameof(elementPosition));
        var image = expected.Elements[elementPosition];
        if (image.Kind != MessageElementKind.Image || !image.Attributes.TryGetValue("file", out var reference) ||
            !IsNativeImageReference(reference))
            throw new ArgumentException("The retained position must identify a native image.", nameof(elementPosition));
        long? expectedSize = null;
        if (image.Attributes.TryGetValue("size", out var sizeText))
        {
            if (!long.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || (size < 1 || size > maximumBytes))
                throw new OneBotGatewayException("The retained image size is invalid or too large.", OneBotGatewayFailure.PayloadTooLarge);
            expectedSize = size;
        }
        // The established image canonical codec intentionally keeps file/url only.
        // If a retained image additionally has size, validate that exact value from
        // raw get_msg without changing legacy normalization or its other consumers.
        var exactExpected = expected;
        if (expectedSize.HasValue)
        {
            var elements = expected.Elements.ToArray();
            elements[elementPosition] = new(image.Position, image.Kind, image.Text,
                image.Attributes.Where(pair => pair.Key != "size").ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
            exactExpected = new(expected.Identity, expected.GroupId, expected.GroupDisplayName, expected.SenderId,
                expected.SenderDisplayName, expected.ServerTimestampUtc, expected.FirstObservedAtUtc,
                expected.LastObservedAtUtc, elements, expected.Conversation);
        }
        Action<JsonElement>? rawSize = expectedSize is { } retainedSize ? raw =>
        {
            if (!raw.TryGetProperty("message", out var segments) || segments.ValueKind != JsonValueKind.Array) throw MediaSourceMismatch();
            var ordinal = expected.Elements.Take(elementPosition).Count(element => element.Kind == MessageElementKind.Image);
            var images = segments.EnumerateArray().Where(segment => segment.ValueKind == JsonValueKind.Object &&
                segment.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "image").ToArray();
            if (ordinal >= images.Length || !images[ordinal].TryGetProperty("data", out var data) ||
                JsonFields.Text(data, "file", 40) != reference || JsonFields.Integer(data, "file_size") != retainedSize)
                throw MediaSourceMismatch();
        } : null;
        async Task Verify(CancellationToken token)
        {
            var fresh = await ReadExactMessageElementAsync(exactExpected, nativeMessageId, elementPosition,
                MessageElementKind.Image, token, rawSize).ConfigureAwait(false);
            if (fresh.Attributes.GetValueOrDefault("file") != reference) throw MediaSourceMismatch();
        }
        await ReadNativeMessageStreamAsync(expected, reference, reference, expectedSize, maximumBytes, write,
            Verify, Verify, cancellationToken).ConfigureAwait(false);
    }

    // Only the typed file/image entry points can construct this parent-owned capability.
    // A missing image size is learned once from bounded, exact-name file_info metadata.
    private async Task ReadNativeMessageStreamAsync(CanonicalMessage expected, string reference, string name,
        long? expectedSize, long? maximumBytes, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write,
        Func<CancellationToken, Task> verifyBefore,
        Func<CancellationToken, Task>? verifyAfter, CancellationToken cancellationToken)
    {
        var conversation = expected.Conversation!;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // 90 s suited the old 100 MiB / 12 MiB caps. Uncapped files get time in proportion to their size (at least
        // 0.5 MiB/s, which also covers the caller's encrypt-and-write); an unknown size gets the longest allowance.
        var streamBytes = expectedSize ?? maximumBytes;
        deadline.CancelAfter(streamBytes is > 0
            ? TimeSpan.FromSeconds(Math.Min(90 + streamBytes.Value / (512.0 * 1024), 6 * 3600))
            : TimeSpan.FromMinutes(30));
        var token = deadline.Token;
        try
        {
            if ((await GetLoginInfoAsync(token).ConfigureAwait(false)).UserId != conversation.AccountId) throw MediaSourceMismatch();
            await verifyBefore(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.HttpEndpoint, "download_file_stream"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.AccessToken);
            request.Content = new StringContent(JsonSerializer.Serialize(new { file_id = reference, chunk_size = FileStreamChunkBytes }),
                Encoding.UTF8, "application/json");
            using var response = await _fileStreamHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new OneBotGatewayException("The local source rejected the file stream.", OneBotGatewayFailure.HttpRejected,
                    httpStatusCode: (int)response.StatusCode);
            // The stream is base64 JSON, not an ordinary bounded OneBot response body.
            var wireSize = expectedSize ?? maximumBytes;
            if (wireSize is > 0 and <= long.MaxValue / 4 &&
                response.Content.Headers.ContentLength > (wireSize.Value + 2) / 3 * 4 +
                    (ChunkCount(wireSize.Value) + 2) * 2048)
                throw FileStreamTooLarge();
            await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var frames = new FileStreamFrameReader(body);
            var informationSeen = false; var complete = false; var progress = 0;
            long index = 0, written = 0;
            var actualSize = expectedSize ?? 0;
            var expectedChunks = ChunkCount(actualSize);
            var decoded = new byte[FileStreamChunkBytes];
            try
            {
                while (await frames.ReadAsync(token).ConfigureAwait(false) is { } frame)
                {
                    try
                    {
                        if (complete) throw InvalidFileStream();
                        using var document = ParseFileStreamFrame(frame);
                        var root = document.RootElement;
                        RequireFileStreamProperties(root, FileStreamEnvelopeProperties);
                        var status = FileStreamText(root, "status", 16);
                        var returnCode = FileStreamInteger(root, "retcode");
                        if (status != "ok" || returnCode != 0)
                            throw new OneBotGatewayException("The local source could not complete the file stream.", OneBotGatewayFailure.ApiRejected,
                                apiReturnCode: returnCode is >= int.MinValue and <= int.MaxValue ? (int)returnCode : null);
                        if (FileStreamText(root, "stream", 32) != "stream-action") throw InvalidFileStream();
                        var data = RequiredProperty(root, "data");
                        var type = FileStreamText(data, "type", 16); var dataType = FileStreamText(data, "data_type", 32);
                        switch (dataType)
                        {
                            case "file_info":
                                RequireFileStreamProperties(data, FileInfoProperties);
                                if (informationSeen || index != 0 || type != "stream") throw InvalidFileStream();
                                var declared = FileStreamInteger(data, "file_size");
                                if (FileStreamText(data, "file_name", 1024) != name || expectedSize.HasValue && declared != expectedSize.Value)
                                    throw MediaSourceMismatch();
                                if (declared < 1) throw InvalidFileStream();
                                if (declared > maximumBytes) throw FileStreamTooLarge();
                                if (FileStreamInteger(data, "chunk_size") != FileStreamChunkBytes) throw InvalidFileStream();
                                actualSize = declared;
                                expectedChunks = ChunkCount(actualSize);
                                informationSeen = true;
                                break;
                            case "file_chunk":
                                RequireFileStreamProperties(data, FileChunkProperties);
                                if (!informationSeen || type != "stream" || index >= expectedChunks || FileStreamInteger(data, "index") != index)
                                    throw InvalidFileStream();
                                var remaining = checked((int)Math.Min(FileStreamChunkBytes, actualSize - written));
                                var encoded = FileStreamText(data, "data", (FileStreamChunkBytes + 2) / 3 * 4);
                                var size = FileStreamInteger(data, "size"); var nextProgress = FileStreamInteger(data, "progress");
                                if (size != remaining || size is < 1 or > FileStreamChunkBytes ||
                                    FileStreamInteger(data, "base64_size") != encoded.Length || encoded.Length % 4 != 0 ||
                                    encoded.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('+' or '/' or '=')) ||
                                    !Convert.TryFromBase64String(encoded, decoded, out var count) || count != size ||
                                    nextProgress < progress || nextProgress > 100)
                                    throw InvalidFileStream();
                                try { await write(decoded.AsMemory(0, count), token).ConfigureAwait(false); }
                                catch (IOException local) { throw new LocalWriteFailedException(local); }
                                written += count;
                                if (written > actualSize || written > maximumBytes) throw FileStreamTooLarge();
                                index++; progress = checked((int)nextProgress);
                                break;
                            case "file_complete":
                                RequireFileStreamProperties(data, FileCompleteProperties);
                                if (!informationSeen || type != "response" || index != expectedChunks || written != actualSize ||
                                    FileStreamInteger(data, "total_chunks") != index || FileStreamInteger(data, "total_bytes") != actualSize || progress != 100)
                                    throw InvalidFileStream();
                                complete = true;
                                break;
                            default: throw InvalidFileStream();
                        }
                    }
                    finally { CryptographicOperations.ZeroMemory(frame); }
                }
            }
            finally { CryptographicOperations.ZeroMemory(decoded); }
            if (!complete) throw InvalidFileStream();
            if (verifyAfter is not null) await verifyAfter(token).ConfigureAwait(false);
            if ((await GetLoginInfoAsync(token).ConfigureAwait(false)).UserId != conversation.AccountId) throw MediaSourceMismatch();
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new OneBotGatewayException("The bounded local file stream did not complete.", OneBotGatewayFailure.Timeout); }
        // A failure of the caller's own write (a full disk, say) is not a QQ transport problem: rethrow it unchanged.
        catch (LocalWriteFailedException local) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(local.InnerException!); throw; }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is HttpRequestException or IOException)
        { throw new OneBotGatewayException("The local file stream was interrupted.", OneBotGatewayFailure.Transport); }
    }

    private sealed class LocalWriteFailedException(IOException inner) : Exception(inner.Message, inner);

    private static long ChunkCount(long size) => size == 0 ? 0 : (size - 1) / FileStreamChunkBytes + 1;

    private static async Task<MemoryStream> CollectMediaAsync(
        Func<Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>, CancellationToken, Task> receive, CancellationToken token)
    {
        // Grow the buffer ourselves so every superseded buffer holding earlier media bytes is zeroed; a MemoryStream
        // would drop those copies on each capacity doubling and only the final buffer could be cleared on failure.
        var buffer = new byte[64 * 1024];
        var length = 0;
        try
        {
            await receive((chunk, cancellation) =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (chunk.Length > buffer.Length - length)
                {
                    var next = new byte[checked((int)Math.Max((long)buffer.Length * 2, (long)length + chunk.Length))];
                    buffer.AsSpan(0, length).CopyTo(next);
                    CryptographicOperations.ZeroMemory(buffer);
                    buffer = next;
                }
                chunk.Span.CopyTo(buffer.AsSpan(length));
                length += chunk.Length;
                return ValueTask.CompletedTask;
            }, token).ConfigureAwait(false);
            return new MemoryStream(buffer, 0, length, writable: false, publiclyVisible: true);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(buffer);
            throw;
        }
    }

    private static JsonDocument ParseFileStreamFrame(byte[] frame)
    {
        try { return JsonDocument.Parse(frame, new JsonDocumentOptions { MaxDepth = 8 }); }
        catch (JsonException) { throw new OneBotGatewayException("The local file stream contained malformed JSON.", OneBotGatewayFailure.InvalidJson); }
    }

    private sealed class FileStreamPropertySet(int requiredCount, params string[] names)
    {
        internal ReadOnlySpan<string> Allowed => names;
        // Required names appear first in each set.
        internal int RequiredMask { get; } = (1 << requiredCount) - 1;
    }

    private static void RequireFileStreamProperties(JsonElement value, FileStreamPropertySet properties)
    {
        if (value.ValueKind != JsonValueKind.Object) throw InvalidFileStream();
        var allowed = properties.Allowed;
        var seen = 0;
        foreach (var property in value.EnumerateObject())
        {
            var index = 0;
            while (index < allowed.Length && !property.NameEquals(allowed[index])) index++;
            var bit = 1 << index;
            if (index == allowed.Length || (seen & bit) != 0) throw InvalidFileStream();
            seen |= bit;
        }
        if ((seen & properties.RequiredMask) != properties.RequiredMask) throw InvalidFileStream();
    }

    private static string FileStreamText(JsonElement value, string name, int maximum)
    {
        var property = RequiredProperty(value, name);
        if (property.ValueKind != JsonValueKind.String || property.GetString() is not { } text || text.Length > maximum)
            throw InvalidFileStream();
        return text;
    }

    private static long FileStreamInteger(JsonElement value, string name)
    {
        var property = RequiredProperty(value, name);
        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt64(out var number)) throw InvalidFileStream();
        return number;
    }

    private static OneBotGatewayException InvalidFileStream() => new("The local file stream did not match its exact retained source.", OneBotGatewayFailure.InvalidShape);
    private static OneBotGatewayException FileStreamTooLarge() => new("The local file stream exceeded its byte limit.", OneBotGatewayFailure.PayloadTooLarge);

    private sealed class FileStreamFrameReader(Stream input) : IDisposable
    {
        private static ReadOnlySpan<byte> Delimiter => "\r\n\r\n"u8;
        private readonly byte[] _readBuffer = new byte[8192];
        private readonly byte[] _frame = new byte[MaximumFileStreamFrameBytes + Delimiter.Length];
        private int _offset, _count, _frameLength;
        internal async Task<byte[]?> ReadAsync(CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (_offset == _count)
                {
                    _count = await input.ReadAsync(_readBuffer, token).ConfigureAwait(false);
                    _offset = 0;
                    if (_count == 0)
                    {
                        if (_frameLength != 0) throw InvalidFileStream();
                        return null;
                    }
                }
                var appended = Math.Min(_count - _offset, _frame.Length - _frameLength);
                if (appended == 0) throw FileStreamTooLarge();
                var previousLength = _frameLength;
                _readBuffer.AsSpan(_offset, appended).CopyTo(_frame.AsSpan(previousLength));
                _frameLength += appended;

                // Keep enough overlap to detect a delimiter split across two input blocks.
                var searchStart = Math.Max(0, previousLength - Delimiter.Length + 1);
                var delimiterOffset = _frame.AsSpan(searchStart, _frameLength - searchStart).IndexOf(Delimiter);
                if (delimiterOffset >= 0)
                {
                    var frameEnd = searchStart + delimiterOffset;
                    if (frameEnd == 0) throw InvalidFileStream();
                    // Leave any following frame bytes in the input block for the next read.
                    _offset += frameEnd + Delimiter.Length - previousLength;
                    var result = _frame.AsSpan(0, frameEnd).ToArray();
                    CryptographicOperations.ZeroMemory(_frame.AsSpan(0, _frameLength));
                    _frameLength = 0;
                    return result;
                }
                _offset += appended;
            }
        }
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_readBuffer);
            CryptographicOperations.ZeroMemory(_frame);
        }
    }
}
