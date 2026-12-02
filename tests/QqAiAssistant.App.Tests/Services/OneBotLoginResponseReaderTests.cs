using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class OneBotLoginResponseReaderTests
{
    [Fact]
    public async Task AcceptsAnUnadvertisedBodyAtTheLimit()
    {
        using var body = new SyntheticBody(OneBotLoginResponseReader.MaximumJsonBytes);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        Assert.Null(response.Content.Headers.ContentLength);

        using var document = await OneBotLoginResponseReader.ReadDocumentAsync(response, Parse, CancellationToken.None);

        Assert.Equal(1, document.RootElement.GetInt32());
        Assert.Equal(OneBotLoginResponseReader.MaximumJsonBytes, body.BytesRead);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(OneBotLoginResponseReader.MaximumJsonBytes + 1, OneBotLoginResponseReader.MaximumJsonBytes + 1)]
    [InlineData(OneBotLoginResponseReader.MaximumJsonBytes * 64, OneBotLoginResponseReader.MaximumJsonBytes + 1)]
    public async Task RejectsEmptyOrOversizedUnadvertisedBodiesWithoutBufferingTheRest(int length, int expectedBytes)
    {
        using var body = new SyntheticBody(length);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        Assert.Null(response.Content.Headers.ContentLength);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OneBotLoginResponseReader.ReadDocumentAsync(response, RejectUnexpectedParse, CancellationToken.None));

        Assert.Equal(expectedBytes, body.BytesRead);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.BadGateway, false)]
    public async Task RejectsFailedStatusOrAdvertisedOversizeBeforeReading(HttpStatusCode status, bool advertiseOversize)
    {
        using var body = new SyntheticBody(OneBotLoginResponseReader.MaximumJsonBytes + 1);
        using var response = new HttpResponseMessage(status) { Content = new StreamContent(body) };
        if (advertiseOversize) response.Content.Headers.ContentLength = OneBotLoginResponseReader.MaximumJsonBytes + 1;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OneBotLoginResponseReader.ReadDocumentAsync(response, RejectUnexpectedParse, CancellationToken.None));

        Assert.Equal(0, body.BytesRead);
    }

    [Fact]
    public async Task StopsReadingWhenCancelledBetweenChunks()
    {
        using var cancellation = new CancellationTokenSource();
        using var body = new SyntheticBody(OneBotLoginResponseReader.MaximumJsonBytes, cancellation.Cancel);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OneBotLoginResponseReader.ReadDocumentAsync(response, RejectUnexpectedParse, cancellation.Token));

        Assert.Equal(SyntheticBody.ChunkSize, body.BytesRead);
    }

    private static JsonDocument Parse(ReadOnlyMemory<byte> bytes) => JsonDocument.Parse(bytes.ToArray());

    private static JsonDocument RejectUnexpectedParse(ReadOnlyMemory<byte> _) =>
        throw new InvalidOperationException("The response must be rejected before parsing.");

    private sealed class SyntheticBody(int length, Action? afterFirstRead = null) : Stream
    {
        internal const int ChunkSize = 97;
        internal int BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => ReadChunk(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadChunk(buffer.Span));
        }

        private int ReadChunk(Span<byte> buffer)
        {
            var count = Math.Min(Math.Min(buffer.Length, ChunkSize), length - BytesRead);
            if (count == 0) return 0;
            var firstRead = BytesRead == 0;
            buffer[..count].Fill((byte)' ');
            if (firstRead) buffer[0] = (byte)'1';
            BytesRead += count;
            if (firstRead) afterFirstRead?.Invoke();
            return count;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
