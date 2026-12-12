using System.Text.Json.Nodes;

namespace QqAiAssistant.Mcp.Tests;

public sealed class McpRequestIdentityTests
{
    [Theory]
    [InlineData("\"r\\u0065ad\"", "\"read\"")]
    [InlineData("\"读\"", "\"\\u8bfb\"")]
    [InlineData("-0", "0")]
    public async Task EquivalentIdsRejectDuplicatesCancelOriginalAndAllowReuse(string original, string equivalent)
    {
        var release = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        CancellationToken firstToken = default;
        var server = new McpJsonRpcServer((_, _, token) =>
        {
            if (++calls != 1) return ValueTask.FromResult(new JsonObject());
            firstToken = token;
            return new ValueTask<JsonObject>(release.Task);
        });

        var first = server.ProcessMessageAsync(Call(original)).AsTask();
        var duplicate = await server.ProcessMessageAsync(Call(equivalent));
        var notification = await server.ProcessMessageAsync(Cancel(equivalent));
        release.SetResult(new JsonObject());
        var response = await first;

        Assert.Equal(1, calls);
        Assert.Equal(-32000, JsonNode.Parse(duplicate!)!["error"]!["code"]!.GetValue<int>());
        Assert.Null(notification);
        Assert.True(firstToken.IsCancellationRequested);
        Assert.Null(response);
        var retry = await server.ProcessMessageAsync(Call(equivalent));
        Assert.NotNull(JsonNode.Parse(retry!)!["result"]);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CancellingStringIdLeavesMatchingIntegerIdActive()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new McpJsonRpcServer(async (_, _, _) =>
        {
            await release.Task;
            return new JsonObject();
        });

        var number = server.ProcessMessageAsync(Call("1")).AsTask();
        var text = server.ProcessMessageAsync(Call("\"1\"")).AsTask();
        var notification = await server.ProcessMessageAsync(Cancel("\"1\""));
        release.SetResult();

        Assert.Null(notification);
        Assert.Null(await text);
        var response = JsonNode.Parse((await number)!)!;
        Assert.Equal(1, response["id"]!.GetValue<int>());
        Assert.NotNull(response["result"]);
    }

    private static string Call(string id) => $$"""
        {
          "jsonrpc":"2.0", "id":{{id}}, "method":"tools/call",
          "params":{
            "name":"qq_get_active_scope",
            "_meta":{
              "io.modelcontextprotocol/protocolVersion":"{{McpJsonRpcServer.ModernProtocolVersion}}",
              "io.modelcontextprotocol/clientCapabilities":{}
            }
          }
        }
        """;

    private static string Cancel(string id) => $$"""
        {
          "jsonrpc":"2.0", "method":"notifications/cancelled",
          "params":{"requestId":{{id}}}
        }
        """;
}
