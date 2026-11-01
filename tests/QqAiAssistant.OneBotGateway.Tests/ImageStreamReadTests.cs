using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

/// <summary>Synthetic image-ID downloads only; no live QQ, image decoder, paths, or model requests.</summary>
public sealed class ImageStreamReadTests
{
    private const string Native = "48132";
    private const string ImageFile = "0123456789abcdef0123456789abcdef.jpg";
    private const long Sent = 1787209200;
    private static readonly byte[] Bytes = Enumerable.Range(0, 65547).Select(index => (byte)(index % 251)).ToArray();

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExactImageWithOrWithoutSizeNeedsNoCdnUrlAndKeepsItsOriginalMd5Name(bool privateChat, bool knownSize)
    {
        using var handler = new ImageHandler(privateChat);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        using var result = await client.ReadMessageImageStreamAsync(Expected(privateChat, knownSize), Native, 0);
        Assert.Equal(0, result.Position); Assert.Equal(Bytes, result.ToArray());
        Assert.Equal(ImageFile, handler.RequestedId);
        Assert.Equal(new[] { "/get_login_info", "/get_msg", "/download_file_stream", "/get_msg", "/get_login_info" }, handler.Routes);
        Assert.Equal(2, handler.ExactReads); Assert.True(handler.StreamDisposed);
        Assert.All(handler.Headers, header => Assert.Equal("Bearer local-test-token", header));
    }

    [Theory]
    [InlineData("frame-name")]
    [InlineData("known-frame-size")]
    [InlineData("known-raw-size")]
    [InlineData("raw-file")]
    [InlineData("raw-sender")]
    [InlineData("raw-peer")]
    [InlineData("raw-time")]
    public async Task MetadataAndExactSourceMismatchesNeverReturnImageBytes(string change)
    {
        var raw = Payload();
        switch (change)
        {
            case "known-raw-size": raw["message"]![0]!["data"]!["file_size"] = (Bytes.Length + 1).ToString(); break;
            case "raw-file": raw["message"]![0]!["data"]!["file"] = new string('f', 32) + ".jpg"; break;
            case "raw-sender": raw["user_id"] = "30004"; raw["sender"]!["user_id"] = "30004"; break;
            case "raw-peer": raw["group_id"] = "20004"; break;
            case "raw-time": raw["time"] = Sent + 1; break;
        }
        var frames = Frames();
        if (change == "frame-name") frames[0]["data"]!["file_name"] = new string('f', 32) + ".jpg";
        if (change == "known-frame-size") frames[0]["data"]!["file_size"] = Bytes.Length + 1;
        using var handler = new ImageHandler(false) { FreshMessage = raw, StreamBytes = Wire(frames) };
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.ReadMessageImageStreamAsync(Expected(false, change.StartsWith("known", StringComparison.Ordinal)), Native, 0));
        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, error.Failure);
        Assert.Equal(change is "frame-name" or "known-frame-size" ? 1 : 0, handler.StreamRequests);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(ImageFile, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangedAccountBeforeOrAfterTheImageDownloadIsRejected(bool after)
    {
        using var handler = new ImageHandler(false) { WrongLoginAt = after ? 2 : 1 };
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.ReadMessageImageStreamAsync(Expected(), Native, 0));
        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, error.Failure);
        Assert.Equal(after ? 1 : 0, handler.StreamRequests);
    }

    [Fact]
    public async Task SourceIsRevalidatedAfterTheCompleteStreamBeforeAnyBytesAreReturned()
    {
        var changed = Payload(); changed["message"]![0]!["data"]!["file"] = new string('e', 32) + ".jpg";
        using var handler = new ImageHandler(false) { FreshAfterStream = changed };
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.ReadMessageImageStreamAsync(Expected(), Native, 0));
        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, error.Failure);
        Assert.Equal(1, handler.StreamRequests); Assert.Equal(2, handler.ExactReads); Assert.True(handler.StreamDisposed);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("12582913")]
    [InlineData("invalid")]
    public async Task AnInvalidRetainedImageSizeIsRejectedBeforeSourceAccess(string size)
    {
        var original = Expected(); var elements = original.Elements.ToArray();
        var attributes = elements[0].Attributes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        attributes["size"] = size;
        elements[0] = new(0, MessageElementKind.Image, "[图片]", attributes);
        var message = Clone(original, elements);
        using var handler = new ImageHandler(false);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        Assert.Equal(OneBotGatewayFailure.PayloadTooLarge, (await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.ReadMessageImageStreamAsync(message, Native, 0))).Failure);
        Assert.Empty(handler.Routes);
    }

    [Fact]
    public async Task UnknownSizeIsStillBoundedByTheImageLimitAtTheFirstMetadataFrame()
    {
        var frames = Frames(); frames[0]["data"]!["file_size"] = LoopbackOneBotClient.MaximumImageStreamBytes + 1;
        using var handler = new ImageHandler(false) { StreamBytes = Wire(frames) };
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        Assert.Equal(OneBotGatewayFailure.PayloadTooLarge, (await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.ReadMessageImageStreamAsync(Expected(), Native, 0))).Failure);
        Assert.Equal(1, handler.StreamRequests); Assert.True(handler.StreamDisposed);
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("path")]
    [InlineData("url")]
    public async Task AFileOrArbitraryPathNeverBecomesAnImageStreamCapability(string wrong)
    {
        var original = Expected(); var attributes = original.Elements[0].Attributes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (wrong == "path") attributes["file"] = @"D:\synthetic-private\file.jpg";
        if (wrong == "url") attributes["file"] = "https://example.test/file.jpg";
        var message = Clone(original, [new(0, wrong == "kind" ? MessageElementKind.File : MessageElementKind.Image, "[图片]", attributes)]);
        using var handler = new ImageHandler(false);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        await Assert.ThrowsAsync<ArgumentException>(() => client.ReadMessageImageStreamAsync(message, Native, 0));
        Assert.Empty(handler.Routes);
    }

    [Fact]
    public async Task CancellationAndWrongStreamTypesNeverReturnPartialImageBytes()
    {
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        using var handler = new ImageHandler(false);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadMessageImageStreamAsync(Expected(), Native, 0, cancelled.Token));
        Assert.Empty(handler.Routes);
        using var during = new CancellationTokenSource();
        using var interrupted = new ImageHandler(false) { OnStreamRead = count => { if (count > 5000) during.Cancel(); } };
        using var other = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), interrupted);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other.ReadMessageImageStreamAsync(Expected(), Native, 0, during.Token));
        Assert.True(interrupted.StreamDisposed); Assert.Equal(1, interrupted.ExactReads);

        var frames = Frames(); frames[1]["data"]!["data_type"] = "image_chunk";
        using var malformed = new ImageHandler(false) { StreamBytes = Wire(frames) };
        using var last = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), malformed);
        Assert.Equal(OneBotGatewayFailure.InvalidShape, (await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            last.ReadMessageImageStreamAsync(Expected(), Native, 0))).Failure);
        Assert.True(malformed.StreamDisposed);
    }

    private static CanonicalMessage Expected(bool privateChat = false, bool knownSize = false)
    {
        using var json = JsonDocument.Parse(Payload(privateChat).ToJsonString());
        var conversation = new ConversationRef("10001", privateChat ? ConversationKind.Private : ConversationKind.Group,
            privateChat ? "30003" : "20002");
        var original = privateChat
            ? OneBotMessageNormalizer.NormalizePrivateMessage(json.RootElement, new(conversation, "synthetic"), DateTimeOffset.UtcNow,
                MessageSourceType.NapCatBackfill, "synthetic_image_stream").Message
            : OneBotMessageNormalizer.NormalizeGroupMessage(json.RootElement, "synthetic", DateTimeOffset.UtcNow,
                MessageSourceType.NapCatBackfill, "synthetic_image_stream", conversation).Message;
        if (!knownSize) return original;
        var attributes = original.Elements[0].Attributes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        attributes["size"] = Bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Clone(original, [new(0, MessageElementKind.Image, "[图片]", attributes)]);
    }
    private static CanonicalMessage Clone(CanonicalMessage original, IReadOnlyList<MessageElement> elements) => new(original.Identity,
        original.GroupId, original.GroupDisplayName, original.SenderId, original.SenderDisplayName, original.ServerTimestampUtc,
        original.FirstObservedAtUtc, original.LastObservedAtUtc, elements, original.Conversation);
    private static JsonObject Payload(bool privateChat = false) => new()
    {
        ["message_type"] = privateChat ? "private" : "group", ["self_id"] = "10001", ["user_id"] = "30003",
        ["group_id"] = privateChat ? null : "20002", ["target_id"] = privateChat ? "30003" : null,
        ["message_id"] = Native, ["time"] = Sent,
        ["sender"] = new JsonObject { ["user_id"] = "30003", ["nickname"] = "synthetic sender" },
        ["message"] = new JsonArray(new JsonObject { ["type"] = "image", ["data"] = new JsonObject
            { ["file"] = ImageFile, ["file_size"] = Bytes.Length.ToString() } })
    };
    private static List<JsonObject> Frames()
    {
        var frames = new List<JsonObject> { Envelope(new JsonObject { ["type"] = "stream", ["data_type"] = "file_info",
            ["file_name"] = ImageFile, ["file_size"] = Bytes.Length, ["chunk_size"] = 65536 }) };
        var index = 0;
        for (var offset = 0; offset < Bytes.Length; offset += 65536)
        {
            var size = Math.Min(65536, Bytes.Length - offset); var encoded = Convert.ToBase64String(Bytes, offset, size);
            frames.Add(Envelope(new JsonObject { ["type"] = "stream", ["data_type"] = "file_chunk", ["index"] = index++, ["data"] = encoded,
                ["size"] = size, ["progress"] = (int)Math.Round((offset + size) / (double)Bytes.Length * 100), ["base64_size"] = encoded.Length }));
        }
        frames.Add(Envelope(new JsonObject { ["type"] = "response", ["data_type"] = "file_complete", ["total_chunks"] = index,
            ["total_bytes"] = Bytes.Length, ["message"] = "Download completed" }));
        return frames;
    }
    private static JsonObject Envelope(JsonNode data) => new() { ["status"] = "ok", ["retcode"] = 0, ["data"] = data,
        ["message"] = "", ["wording"] = "", ["echo"] = "synthetic", ["stream"] = "stream-action" };
    private static byte[] Wire(IEnumerable<JsonObject> frames) => Encoding.UTF8.GetBytes(string.Concat(frames.Select(frame => frame.ToJsonString() + "\r\n\r\n")));

    private sealed class ImageHandler(bool privateChat) : HttpMessageHandler
    {
        internal readonly List<string> Routes = [];
        internal readonly List<string?> Headers = [];
        internal JsonObject? FreshMessage { get; init; }
        internal JsonObject? FreshAfterStream { get; init; }
        internal byte[] StreamBytes { get; init; } = Wire(Frames());
        internal Action<int>? OnStreamRead { get; init; }
        internal int WrongLoginAt { get; init; }
        internal int ExactReads, StreamRequests, LoginRequests;
        internal bool StreamDisposed;
        internal string? RequestedId;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Routes.Add(request.RequestUri!.AbsolutePath); Headers.Add(request.Headers.Authorization?.ToString());
            object? data;
            switch (request.RequestUri.AbsolutePath)
            {
                case "/get_login_info": data = new { user_id = ++LoginRequests == WrongLoginAt ? "10002" : "10001", nickname = "synthetic account" }; break;
                case "/get_msg":
                    ExactReads++; data = StreamRequests > 0 && FreshAfterStream is not null ? FreshAfterStream : FreshMessage ?? Payload(privateChat); break;
                case "/download_file_stream":
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token)))
                    {
                        Assert.Equal(2, body.RootElement.EnumerateObject().Count());
                        RequestedId = body.RootElement.GetProperty("file_id").GetString();
                        Assert.Equal(65536, body.RootElement.GetProperty("chunk_size").GetInt32());
                    }
                    StreamRequests++;
                    return new(HttpStatusCode.OK) { Content = new StreamContent(new FragmentedStream(StreamBytes, () => StreamDisposed = true, OnStreamRead)) };
                default: throw new InvalidOperationException("Unexpected synthetic image stream route.");
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { status = "ok", retcode = 0, data }), Encoding.UTF8, "application/json") };
        }
    }

    private sealed class FragmentedStream(byte[] bytes, Action onDispose, Action<int>? onRead) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onRead?.Invoke(_position); cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(buffer.Length, Math.Min(4093, bytes.Length - _position));
            bytes.AsMemory(_position, count).CopyTo(buffer); _position += count; return ValueTask.FromResult(count);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) onDispose(); base.Dispose(disposing); }
    }
}
