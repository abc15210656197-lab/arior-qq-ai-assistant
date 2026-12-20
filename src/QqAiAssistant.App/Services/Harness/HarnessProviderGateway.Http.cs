using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace QqAiAssistant.App.Services.Harness;

public sealed partial class HarnessProviderGateway
{
    internal sealed record Incoming(string Method, string Path, Dictionary<string, string> Headers, byte[] Body);
    private const int MaximumHeaderBytes = 32 * 1024;
    // Streamed answers of the 65,536-token allowance plus thinking, with per-token envelopes.
    private const int MaximumResponseBytes = 32 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static async Task<Incoming> ReadRequestAsync(Stream input, CancellationToken token,
        Action<string, string, Dictionary<string, string>>? validateHeaders = null,
        int maximumBodyBytes = HarnessProviderRequestPolicy.MaximumRequestBytes)
    {
        var reader = new BufferedRequestReader(input);
        var bytes = await reader.ReadThroughAsync(MaximumHeaderBytes, header: true, token).ConfigureAwait(false);
        if (bytes.Any(b => b > 127 || b == 0)) throw new GatewayFailure("harness_invalid_http", 400);
        var lines = Encoding.ASCII.GetString(bytes).Split("\r\n", StringSplitOptions.None);
        var first = lines[0].Split(' ');
        if (first.Length != 3 || first[2] != "HTTP/1.1" || first[0] is not ("GET" or "POST") ||
            !first[1].StartsWith("/v1/", StringComparison.Ordinal) || first[1].Any(c => c <= ' ' || c >= 127))
            throw new GatewayFailure("harness_invalid_http", 400);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1).Where(line => line.Length > 0))
        {
            var colon = line.IndexOf(':');
            if (colon < 1 || line[0] is ' ' or '\t') throw new GatewayFailure("harness_invalid_http", 400);
            var name = line[..colon];
            var value = line[(colon + 1)..].Trim(' ', '\t');
            if (name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') || value.Any(c => c < ' ' && c != '\t') ||
                !headers.TryAdd(name, value)) throw new GatewayFailure("harness_invalid_http", 400);
        }
        if (headers.ContainsKey("expect") || headers.ContainsKey("content-encoding")) throw new GatewayFailure("harness_invalid_http", 400);
        validateHeaders?.Invoke(first[0], first[1], headers);
        var hasLength = headers.TryGetValue("content-length", out var lengthText);
        var chunked = headers.TryGetValue("transfer-encoding", out var transfer);
        if (hasLength && chunked || chunked && transfer != "chunked") throw new GatewayFailure("harness_invalid_http", 400);
        byte[] body;
        if (chunked) body = await ReadChunksAsync(reader, maximumBodyBytes, token).ConfigureAwait(false);
        else
        {
            var length = 0;
            if (hasLength && (!int.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out length) || length < 0 ||
                length > maximumBodyBytes)) throw new GatewayFailure("harness_request_too_large", 413);
            if (first[0] == "GET" && length != 0) throw new GatewayFailure("harness_invalid_http", 400);
            body = length == 0 ? [] : await ReadFixedLengthAsync(reader, length, token).ConfigureAwait(false);
        }
        // This connection serves one request. The disconnect monitor reads directly from the stream.
        if (reader.HasBufferedData || first[0] == "GET" && body.Length != 0)
            throw new GatewayFailure("harness_invalid_http", 400);
        return new(first[0], first[1], headers, body);
    }

    private static async Task<byte[]> ReadFixedLengthAsync(BufferedRequestReader input, int length, CancellationToken token)
    {
        // Grow incrementally so an unverified or slow Content-Length header cannot pre-allocate megabytes up front.
        using var body = new MemoryStream(Math.Min(length, 16 * 1024));
        var buffer = new byte[Math.Min(length, 8192)];
        var remaining = length;
        while (remaining > 0)
        {
            var read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(remaining, buffer.Length)), token).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException();
            body.Write(buffer, 0, read);
            remaining -= read;
        }
        return body.ToArray();
    }

    private static async Task<byte[]> ReadChunksAsync(BufferedRequestReader input, int maximumBodyBytes, CancellationToken token)
    {
        using var body = new MemoryStream();
        var buffer = new byte[8192];
        var ending = new byte[2];
        while (true)
        {
            var line = await ReadAsciiLineAsync(input, 32, token).ConfigureAwait(false);
            if (!int.TryParse(line, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var size) || size < 0 ||
                (long)size + body.Length > maximumBodyBytes)
                throw new GatewayFailure("harness_request_too_large", 413);
            if (size == 0)
            {
                if ((await ReadAsciiLineAsync(input, 2, token).ConfigureAwait(false)).Length != 0)
                    throw new GatewayFailure("harness_invalid_http", 400);
                return body.ToArray();
            }
            for (var remaining = size; remaining > 0;)
            {
                var read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(remaining, buffer.Length)), token).ConfigureAwait(false);
                if (read == 0) throw new GatewayFailure("harness_invalid_http", 400);
                body.Write(buffer, 0, read); remaining -= read;
            }
            await input.ReadExactlyAsync(ending, token).ConfigureAwait(false);
            if (ending[0] != '\r' || ending[1] != '\n') throw new GatewayFailure("harness_invalid_http", 400);
        }
    }
    private static async Task<string> ReadAsciiLineAsync(BufferedRequestReader input, int maximum, CancellationToken token)
    {
        var bytes = await input.ReadThroughAsync(maximum + 2, header: false, token).ConfigureAwait(false);
        if (bytes.Length < 2 || bytes[^2] != '\r' || bytes.Any(value => value > 127))
            throw new GatewayFailure("harness_invalid_http", 400);
        return Encoding.ASCII.GetString(bytes, 0, bytes.Length - 2);
    }

    // A single reader owns over-read bytes from the header through the final chunk.
    private sealed class BufferedRequestReader(Stream input)
    {
        private readonly byte[] _buffer = new byte[8192];
        private int _start;
        private int _end;

        public bool HasBufferedData => _start < _end;

        public async Task<byte[]> ReadThroughAsync(int maximum, bool header, CancellationToken token)
        {
            using var output = new MemoryStream();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (_start == _end)
                {
                    _end = await input.ReadAsync(_buffer, token).ConfigureAwait(false);
                    _start = 0;
                    if (_end == 0) throw new GatewayFailure("harness_invalid_http", 400);
                }

                var newline = _buffer.AsSpan(_start, _end - _start).IndexOf((byte)'\n');
                var count = newline < 0 ? _end - _start : newline + 1;
                var length = output.Length + count;
                if (length > maximum || !header && newline < 0 && length == maximum)
                    throw new GatewayFailure("harness_invalid_http", header ? 431 : 400);

                output.Write(_buffer, _start, count);
                _start += count;
                if (newline >= 0 && (!header || length >= 4 &&
                    output.GetBuffer().AsSpan((int)length - 4, 4).SequenceEqual("\r\n\r\n"u8)))
                    return output.ToArray();
            }
        }

        public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (_start == _end) return input.ReadAsync(destination, token);
            var count = Math.Min(destination.Length, _end - _start);
            _buffer.AsMemory(_start, count).CopyTo(destination);
            _start += count;
            return ValueTask.FromResult(count);
        }

        public async Task ReadExactlyAsync(Memory<byte> destination, CancellationToken token)
        {
            while (!destination.IsEmpty)
            {
                var read = await ReadAsync(destination, token).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException();
                destination = destination[read..];
            }
        }
    }
    private static async Task<byte[]> ReadBoundedAsync(Stream input, int maximum, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) return output.ToArray();
            if (output.Length + read > maximum) throw new GatewayFailure("harness_upstream_too_large", 502);
            output.Write(buffer, 0, read);
        }
    }
    internal static async Task WriteHeadersAsync(Stream output, int status, string contentType, int? length, CancellationToken token)
    {
        var reason = status == 200 ? "OK" : "Request Rejected";
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}; charset=utf-8\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n" +
            (length is { } size ? $"Content-Length: {size}\r\n" : string.Empty) + "\r\n";
        await output.WriteAsync(Encoding.ASCII.GetBytes(head), token).ConfigureAwait(false);
    }
    internal static async Task WriteJsonAsync(Stream output, int status, byte[] body, CancellationToken token)
    {
        await WriteHeadersAsync(output, status, "application/json", body.Length, token).ConfigureAwait(false);
        await output.WriteAsync(body, token).ConfigureAwait(false);
        await output.FlushAsync(token).ConfigureAwait(false);
    }
    private static async Task WriteErrorAsync(Stream output, int status, string code, bool streaming, CancellationToken token)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new { error = new { code, type = "local_gateway_rejected", message = "本次模型请求未完成；请查看本题状态后重试。" } });
        if (!streaming) await WriteJsonAsync(output, status, body, token).ConfigureAwait(false);
        else
        {
            await output.WriteAsync(Encoding.UTF8.GetBytes("event: error\ndata: " + Encoding.UTF8.GetString(body) + "\n\n"), token).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
        }
    }
}
