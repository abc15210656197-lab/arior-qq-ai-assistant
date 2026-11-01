using System.Net;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

public sealed class DirectionDiagnosticRequestTests
{
    [Theory]
    [InlineData(ConversationKind.Group, false)]
    [InlineData(ConversationKind.Group, true)]
    [InlineData(ConversationKind.Private, false)]
    [InlineData(ConversationKind.Private, true)]
    public async Task ExplicitComparisonDirectionStaysOneReadAndPreservesIdentityChecks(ConversationKind kind, bool reverse)
    {
        using var handler = new Handler(kind, reverse);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var descriptor = new ConversationDescriptor(new("10000", kind, "20001"), "Synthetic");
        var page = await client.GetConversationHistoryDirectionDiagnosticPageAsync(descriptor, "7", reverse);
        Assert.Equal(1, handler.Reads); Assert.Empty(page);
    }

    private sealed class Handler(ConversationKind kind, bool reverse) : HttpMessageHandler
    {
        public int Reads { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Reads++;
            Assert.Equal(kind == ConversationKind.Group ? "/get_group_msg_history" : "/get_friend_msg_history", request.RequestUri!.AbsolutePath);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.Equal(reverse, json.RootElement.GetProperty("reverse_order").GetBoolean());
            Assert.Equal(reverse, json.RootElement.GetProperty("reverseOrder").GetBoolean());
            Assert.Equal("7", json.RootElement.GetProperty("message_seq").GetString());
            Assert.Equal(50, json.RootElement.GetProperty("count").GetInt32());
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"status":"ok","retcode":0,"data":{"messages":[]}}""", Encoding.UTF8, "application/json") };
        }
    }
}
