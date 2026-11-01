using System.Net.WebSockets;
using System.Text;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

public sealed class WebSocketPayloadTests
{
    [Fact]
    public async Task ReassemblesTextFramesWithinOnePayloadBudget()
    {
        using var socket = new FixtureSocket(
            new Frame("{\"data\":", WebSocketMessageType.Text, false),
            new Frame("\"样例\"}", WebSocketMessageType.Text, true));
        var payload = await LoopbackOneBotClient.ReadSocketMessageAsync(socket, 1024, TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal("{\"data\":\"样例\"}", Encoding.UTF8.GetString(payload!));
    }

    [Fact]
    public async Task FragmentationCannotBypassThePayloadCap()
    {
        using var socket = new FixtureSocket(
            new Frame(new string('x', 600), WebSocketMessageType.Text, false),
            new Frame(new string('y', 600), WebSocketMessageType.Text, true));
        await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            LoopbackOneBotClient.ReadSocketMessageAsync(socket, 1024, TimeSpan.FromSeconds(1), CancellationToken.None));
    }

    [Fact]
    public async Task BinaryFramesAreRejectedAndCloseEndsTheStream()
    {
        using var binary = new FixtureSocket(new Frame("payload", WebSocketMessageType.Binary, true));
        using var close = new FixtureSocket(new Frame("", WebSocketMessageType.Close, true));
        await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            LoopbackOneBotClient.ReadSocketMessageAsync(binary, 1024, TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.Null(await LoopbackOneBotClient.ReadSocketMessageAsync(close, 1024, TimeSpan.FromSeconds(1), CancellationToken.None));
    }

    private sealed record Frame(string Text, WebSocketMessageType Type, bool EndOfMessage);

    private sealed class FixtureSocket(params Frame[] frames) : WebSocket
    {
        private readonly Queue<Frame> _frames = new(frames);
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frame = _frames.Dequeue();
            var bytes = Encoding.UTF8.GetBytes(frame.Text);
            bytes.CopyTo(buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(bytes.Length, frame.Type, frame.EndOfMessage));
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Event-only fixture cannot send actions.");
    }
}
