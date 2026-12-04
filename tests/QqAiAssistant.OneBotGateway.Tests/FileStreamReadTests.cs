using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

/// <summary>Synthetic loopback handlers only; no live QQ, filesystem download, or model.</summary>
public sealed class FileStreamReadTests
{
    private const string Native = "48132";
    private const string FileId = "/01234567-89ab-cdef-0123-456789abcdef";
    private const string Name = "合成通知.pdf";
    private const long Sent = 1787209200;
    private static readonly byte[] Bytes = Enumerable.Range(0, 65547).Select(index => (byte)(index % 251)).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactGroupAndPrivateFilesUseOnlyTheClosedNativeStreamAndReturnCompleteBytes(bool privateChat)
    {
        using var handler = new FileHandler(privateChat);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        using var result = await client.ReadMessageFileStreamAsync(Normalize(Payload(privateChat), privateChat), Native, 0);
        Assert.Equal(0, result.Position); Assert.Equal(Bytes, result.ToArray());
        Assert.Equal(new[] { "/get_login_info", "/get_msg", "/download_file_stream", "/get_login_info" }, handler.Routes);
        Assert.True(handler.StreamDisposed);
        Assert.Equal(FileId, handler.RequestedFileId); // Slash-prefixed native UUID is never rewritten.
        Assert.Equal(65536, handler.RequestedChunkSize);
        Assert.All(handler.Headers, header => Assert.Equal("Bearer local-test-token", header));
    }

    [Fact]
    public async Task OnlyTheFileBodyUsesTheSeparateTransport()
    {
        using var rpc = new FileHandler(false);
        using var files = new FileHandler(false);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), rpc, fileStreamHandler: files);

        using var result = await client.ReadMessageFileStreamAsync(Normalize(Payload(), false), Native, 0);

        Assert.Equal(Bytes, result.ToArray());
        Assert.Equal(new[] { "/get_login_info", "/get_msg", "/get_login_info" }, rpc.Routes);
        Assert.Equal(new[] { "/download_file_stream" }, files.Routes);
        Assert.True(files.StreamDisposed);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task FrameDelimiterCanSpanAnyReadBoundary(int delimiterBytesInFirstRead)
    {
        var frames = Frames();
        var firstFrame = Encoding.UTF8.GetBytes(frames[0].ToJsonString());
        using var handler = new FileHandler(false)
        {
            // A carriage return before the delimiter is legal JSON whitespace.
            StreamBytes = [.. firstFrame, .. "\r\r\n\r\n"u8, .. Wire(frames.Skip(1))],
            FirstFragmentSize = firstFrame.Length + 1 + delimiterBytesInFirstRead
        };
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);

        using var result = await client.ReadMessageFileStreamAsync(Normalize(Payload(), false), Native, 0);

        Assert.Equal(Bytes, result.ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task FrameByteLimitIncludesOnlyBytesBeforeTheDelimiter(int extraBytes)
    {
        var frames = Frames();
        var info = frames[0].ToJsonString();
        var padding = LoopbackOneBotClient.MaximumFileStreamFrameBytes - Encoding.UTF8.GetByteCount(info) + extraBytes;
        using var handler = new FileHandler(false)
        {
            StreamBytes = [.. Encoding.UTF8.GetBytes(info + new string(' ', padding)), .. "\r\n\r\n"u8, .. Wire(frames.Skip(1))]
        };
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);

        if (extraBytes == 0)
        {
            using var result = await client.ReadMessageFileStreamAsync(Normalize(Payload(), false), Native, 0);
            Assert.Equal(Bytes, result.ToArray());
        }
        else
        {
            var error = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
                client.ReadMessageFileStreamAsync(Normalize(Payload(), false), Native, 0));
            Assert.Equal(OneBotGatewayFailure.PayloadTooLarge, error.Failure);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAccountChangeBeforeOrAfterStreamingNeverReturnsBytes(bool after)
    {
        using var handler = new FileHandler(false) { WrongLoginAt = after ? 2 : 1 };
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.ReadMessageFileStreamAsync(Normalize(Payload(), false), Native, 0));
        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, error.Failure);
        Assert.Equal(after ? 1 : 0, handler.StreamRequests);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("sender")]
    [InlineData("peer")]
    [InlineData("time")]
    public async Task AChangedExactMessageNeverStartsAFileDownload(string field)
    {
        var changed = Payload();
        switch (field)
        {
            case "file": changed["message"]![0]!["data"]!["file_id"] = "/ffffffff-ffff-ffff-ffff-ffffffffffff"; break;
            case "sender": changed["user_id"] = "30004"; changed["sender"]!["user_id"] = "30004"; break;
            case "peer": changed["group_id"] = "20003"; break;
            case "time": changed["time"] = Sent + 1; break;
        }
        using var handler = new FileHandler(false) { FreshMessage = changed };
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.ReadMessageFileStreamAsync(Normalize(Payload(), false), Native, 0));
        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, error.Failure);
        Assert.Equal(0, handler.StreamRequests);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("size")]
    [InlineData("chunk-size")]
    [InlineData("index")]
    [InlineData("base64")]
    [InlineData("base64-size")]
    [InlineData("data-size")]
    [InlineData("chunk-before-info")]
    [InlineData("duplicate-info")]
    [InlineData("missing-complete")]
    [InlineData("complete-count")]
    [InlineData("complete-size")]
    [InlineData("extra-frame")]
    [InlineData("trailing-bytes")]
    [InlineData("unterminated-frame")]
    [InlineData("duplicate-property")]
    [InlineData("duplicate-escaped-property")]
    [InlineData("unknown-field")]
    [InlineData("missing-field")]
    [InlineData("unknown-data-type")]
    public async Task InvalidOrIncompleteStreamsAreNeverReturnedAsFiles(string kind)
    {
        var frames = Frames();
        switch (kind)
        {
            case "name": frames[0]["data"]!["file_name"] = "another.pdf"; break;
            case "size": frames[0]["data"]!["file_size"] = Bytes.Length + 1; break;
            case "chunk-size": frames[0]["data"]!["chunk_size"] = 131072; break;
            case "index": frames[1]["data"]!["index"] = 1; break;
            case "base64": frames[1]["data"]!["data"] = "not base64!!"; break;
            case "base64-size": frames[1]["data"]!["base64_size"] = 1; break;
            case "data-size": frames[1]["data"]!["size"] = 2; break;
            case "chunk-before-info": frames.RemoveAt(0); break;
            case "duplicate-info": frames.Insert(1, (JsonObject)frames[0].DeepClone()); break;
            case "missing-complete": frames.RemoveAt(frames.Count - 1); break;
            case "complete-count": frames[^1]["data"]!["total_chunks"] = 1; break;
            case "complete-size": frames[^1]["data"]!["total_bytes"] = Bytes.Length - 1; break;
            case "extra-frame": frames.Add((JsonObject)frames[0].DeepClone()); break;
            case "unknown-field": frames[1]["data"]!["extra"] = true; break;
            case "missing-field": ((JsonObject)frames[1]["data"]!).Remove("index"); break;
            case "unknown-data-type": frames[1]["data"]!["data_type"] = "path_or_url"; break;
        }
        var wire = Wire(frames);
        if (kind == "trailing-bytes") wire = [.. wire, (byte)'x'];
        if (kind == "unterminated-frame") wire = wire[..^2];
        if (kind == "duplicate-property")
            wire = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(wire).Replace("\"status\":\"ok\"", "\"status\":\"ok\",\"status\":\"ok\"", StringComparison.Ordinal));
        if (kind == "duplicate-escaped-property")
            wire = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(wire).Replace("\"status\":\"ok\"", "\"status\":\"ok\",\"st\\u0061tus\":\"ok\"", StringComparison.Ordinal));
        using var handler = new FileHandler(false) { StreamBytes = wire };
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.ReadMessageFileStreamAsync(Normalize(Payload(), false), Native, 0));
        Assert.True(error.Failure is OneBotGatewayFailure.InvalidShape or OneBotGatewayFailure.IdentityMismatch);
        Assert.True(handler.StreamDisposed); Assert.Equal(1, handler.LoginRequests);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(Name, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(FileId, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SourceErrorsAndOversizedFramesAreClosedWithoutRawBodiesOrPartialFiles()
    {
        var failure = Wire([new JsonObject { ["status"] = "failed", ["retcode"] = 200, ["data"] = null,
            ["message"] = "synthetic-private-body-and-path", ["stream"] = "stream-action" }]);
        using var handler = new FileHandler(false) { StreamBytes = failure };
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.ReadMessageFileStreamAsync(Normalize(Payload(), false), Native, 0));
        Assert.Equal(OneBotGatewayFailure.ApiRejected, error.Failure); Assert.Equal(200, error.ApiReturnCode);
        Assert.DoesNotContain("synthetic-private", error.ToString(), StringComparison.Ordinal);

        using var oversized = new FileHandler(false)
        { StreamBytes = Encoding.UTF8.GetBytes(new string('a', LoopbackOneBotClient.MaximumFileStreamFrameBytes + 5)) };
        using var second = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), oversized);
        Assert.Equal(OneBotGatewayFailure.PayloadTooLarge, (await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            second.ReadMessageFileStreamAsync(Normalize(Payload(), false), Native, 0))).Failure);
    }

    [Fact]
    public async Task SourceSizeLimitAndCancellationNeverReturnPartialBytes()
    {
        var tooLarge = Payload(); tooLarge["message"]![0]!["data"]!["file_size"] = (LoopbackOneBotClient.MaximumFileStreamBytes + 1).ToString();
        using var handler = new FileHandler(false);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        await Assert.ThrowsAsync<OneBotGatewayException>(() => client.ReadMessageFileStreamAsync(Normalize(tooLarge, false), Native, 0));
        Assert.Empty(handler.Routes);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.ReadMessageFileStreamAsync(Normalize(Payload(), false), Native, 0, cancelled.Token));
        Assert.Empty(handler.Routes);

        using var during = new CancellationTokenSource();
        using var interrupted = new FileHandler(false) { OnStreamRead = count => { if (count > 5000) during.Cancel(); } };
        using var otherClient = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), interrupted);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            otherClient.ReadMessageFileStreamAsync(Normalize(Payload(), false), Native, 0, during.Token));
        Assert.True(interrupted.StreamDisposed);
        Assert.Equal(1, interrupted.LoginRequests);
    }

    private static JsonObject Payload(bool privateChat = false) => new()
    {
        ["message_type"] = privateChat ? "private" : "group", ["self_id"] = "10001", ["user_id"] = "30003",
        ["group_id"] = privateChat ? null : "20002", ["target_id"] = privateChat ? "30003" : null,
        ["message_id"] = Native, ["time"] = Sent,
        ["sender"] = new JsonObject { ["user_id"] = "30003", ["nickname"] = "synthetic sender" },
        ["message"] = new JsonArray(new JsonObject { ["type"] = "file", ["data"] = new JsonObject
        { ["file"] = Name, ["file_id"] = FileId, ["file_size"] = Bytes.Length.ToString() } })
    };

    private static CanonicalMessage Normalize(JsonObject payload, bool privateChat)
    {
        using var json = JsonDocument.Parse(payload.ToJsonString());
        var conversation = new ConversationRef("10001", privateChat ? ConversationKind.Private : ConversationKind.Group,
            privateChat ? "30003" : "20002");
        return privateChat
            ? OneBotMessageNormalizer.NormalizePrivateMessage(json.RootElement, new(conversation, "synthetic"),
                DateTimeOffset.UtcNow, MessageSourceType.NapCatBackfill, "synthetic_stream").Message
            : OneBotMessageNormalizer.NormalizeGroupMessage(json.RootElement, "synthetic", DateTimeOffset.UtcNow,
                MessageSourceType.NapCatBackfill, "synthetic_stream", conversation).Message;
    }

    private static List<JsonObject> Frames()
    {
        var frames = new List<JsonObject> { Envelope(new JsonObject { ["type"] = "stream", ["data_type"] = "file_info",
            ["file_name"] = Name, ["file_size"] = Bytes.Length, ["chunk_size"] = 65536 }) };
        var index = 0;
        for (var offset = 0; offset < Bytes.Length; offset += 65536)
        {
            var size = Math.Min(65536, Bytes.Length - offset); var encoded = Convert.ToBase64String(Bytes, offset, size);
            frames.Add(Envelope(new JsonObject { ["type"] = "stream", ["data_type"] = "file_chunk", ["index"] = index++,
                ["data"] = encoded, ["size"] = size, ["progress"] = (int)Math.Round((offset + size) / (double)Bytes.Length * 100),
                ["base64_size"] = encoded.Length }));
        }
        frames.Add(Envelope(new JsonObject { ["type"] = "response", ["data_type"] = "file_complete", ["total_chunks"] = index,
            ["total_bytes"] = Bytes.Length, ["message"] = "Download completed" }));
        return frames;
    }
    private static JsonObject Envelope(JsonNode data) => new() { ["status"] = "ok", ["retcode"] = 0, ["data"] = data,
        ["message"] = "", ["wording"] = "", ["echo"] = "synthetic", ["stream"] = "stream-action" };
    private static byte[] Wire(IEnumerable<JsonObject> frames) => Encoding.UTF8.GetBytes(string.Concat(frames.Select(frame => frame.ToJsonString() + "\r\n\r\n")));

    private sealed class FileHandler(bool privateChat) : HttpMessageHandler
    {
        internal readonly List<string> Routes = [];
        internal readonly List<string?> Headers = [];
        internal int WrongLoginAt { get; init; }
        internal JsonObject? FreshMessage { get; init; }
        internal byte[] StreamBytes { get; init; } = Wire(Frames());
        internal Action<int>? OnStreamRead { get; init; }
        internal int? FirstFragmentSize { get; init; }
        internal int LoginRequests, StreamRequests;
        internal bool StreamDisposed;
        internal string? RequestedFileId;
        internal int RequestedChunkSize;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Routes.Add(request.RequestUri!.AbsolutePath); Headers.Add(request.Headers.Authorization?.ToString());
            object? data;
            switch (request.RequestUri.AbsolutePath)
            {
                case "/get_login_info":
                    data = new { user_id = ++LoginRequests == WrongLoginAt ? "10002" : "10001", nickname = "synthetic account" }; break;
                case "/get_msg": data = FreshMessage ?? Payload(privateChat); break;
                case "/download_file_stream":
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token)))
                    {
                        Assert.Equal(2, body.RootElement.EnumerateObject().Count());
                        RequestedFileId = body.RootElement.GetProperty("file_id").GetString();
                        RequestedChunkSize = body.RootElement.GetProperty("chunk_size").GetInt32();
                    }
                    StreamRequests++;
                    return new(HttpStatusCode.OK) { Content = new StreamContent(new FragmentedStream(StreamBytes,
                        () => StreamDisposed = true, OnStreamRead, FirstFragmentSize)) };
                default: throw new InvalidOperationException("Unexpected synthetic file stream route.");
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { status = "ok", retcode = 0, data }),
                Encoding.UTF8, "application/json") };
        }
    }

    private sealed class FragmentedStream(byte[] bytes, Action onDispose, Action<int>? onRead, int? firstFragmentSize) : Stream
    {
        private static readonly int[] FragmentSizes = [1, 3, 4096, 17];
        private int _position, _calls;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onRead?.Invoke(_position); cancellationToken.ThrowIfCancellationRequested();
            var call = _calls++;
            var fragmentSize = call == 0 && firstFragmentSize is { } first ? first : FragmentSizes[call % FragmentSizes.Length];
            var count = Math.Min(buffer.Length, Math.Min(fragmentSize, bytes.Length - _position));
            bytes.AsMemory(_position, count).CopyTo(buffer); _position += count;
            return ValueTask.FromResult(count);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) onDispose(); base.Dispose(disposing); }
    }
}
