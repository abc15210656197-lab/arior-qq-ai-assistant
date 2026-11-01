using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

public sealed class LoopbackOneBotOptionsTests
{
    [Theory]
    [InlineData("http://127.0.0.1:3000/", "ws://127.0.0.1:3001/event")]
    [InlineData("http://[::1]:3000/", "ws://[::1]:3001/")]
    public void AcceptsOnlyNumericLocalEndpoints(string http, string events)
    {
        var options = new LoopbackOneBotOptions(new Uri(http), new Uri(events), "local-test-token");
        Assert.Equal(new Uri(http), options.HttpEndpoint);
        Assert.DoesNotContain("local-test-token", options.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://localhost:3000/")]
    [InlineData("http://192.168.1.5:3000/")]
    [InlineData("https://127.0.0.1:3000/")]
    [InlineData("http://127.0.0.1:3000/?access_token=secret")]
    [InlineData("http://user:secret@127.0.0.1:3000/")]
    [InlineData("http://127.0.0.1:3000/api/")]
    public void RejectsNonloopbackOrCredentialContainingHttpEndpoints(string http)
    {
        Assert.Throws<ArgumentException>(() => new LoopbackOneBotOptions(
            new Uri(http), new Uri("ws://127.0.0.1:3001/event"), "local-test-token"));
    }

    [Theory]
    [InlineData("ws://localhost:3001/event")]
    [InlineData("wss://127.0.0.1:3001/event")]
    [InlineData("ws://127.0.0.1:3001/api")]
    [InlineData("ws://127.0.0.1:3001/event?access_token=secret")]
    public void RejectsUnsafeEventEndpoints(string events)
    {
        Assert.Throws<ArgumentException>(() => new LoopbackOneBotOptions(
            new Uri("http://127.0.0.1:3000/"), new Uri(events), "local-test-token"));
    }

    [Theory]
    [InlineData(0, 50, 20)]
    [InlineData(9 * 1024 * 1024, 50, 20)]
    [InlineData(1024, 101, 20)]
    [InlineData(1024, 50, 51)]
    public void BoundsPayloadAndHistoryWork(int bytes, int pageSize, int pages)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LoopbackOneBotOptions(
            new Uri("http://127.0.0.1:3000/"), new Uri("ws://127.0.0.1:3001/event"),
            "local-test-token", maximumPayloadBytes: bytes, historyPageSize: pageSize, maximumHistoryPages: pages));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc\r\nAuthorization: injected")]
    [InlineData("token with spaces")]
    public void RejectsMissingOrHeaderUnsafeTokens(string token)
    {
        Assert.ThrowsAny<ArgumentException>(() => new LoopbackOneBotOptions(
            new Uri("http://127.0.0.1:3000/"), new Uri("ws://127.0.0.1:3001/event"), token));
    }
}
