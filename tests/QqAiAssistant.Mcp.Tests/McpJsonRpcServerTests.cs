using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QqAiAssistant.Mcp.Tests;

public sealed class McpJsonRpcServerTests
{
    [Fact]
    public async Task LegacyHandshakeNegotiatesVersionAndRequiresInitializedNotification()
    {
        var server = new McpJsonRpcServer(new McpTestData().Tools);
        var before = Parse(await server.ProcessMessageAsync(Request("tools/list")));
        Assert.Equal(-32002, before["error"]!["code"]!.GetValue<int>());
        var initialization = Parse(await server.ProcessMessageAsync(Initialize("2025-06-18")));
        Assert.Equal("2025-06-18", initialization["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.False(initialization["result"]!["capabilities"]!["tools"]!["listChanged"]!.GetValue<bool>());
        Assert.Equal(-32002, Parse(await server.ProcessMessageAsync(Request("tools/list")))["error"]!["code"]!.GetValue<int>());
        Assert.Null(await server.ProcessMessageAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}"));
        Assert.NotNull(Parse(await server.ProcessMessageAsync(Request("tools/list")))["result"]);
        Assert.Equal(-32600, Parse(await server.ProcessMessageAsync(Initialize("2025-11-25")))["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task UnsupportedLegacyVersionRespondsWithImplementedFallback()
    {
        var server = new McpJsonRpcServer(new McpTestData().Tools);
        var result = Parse(await server.ProcessMessageAsync(Initialize("2099-01-01")));
        Assert.Equal(McpJsonRpcServer.LegacyProtocolVersion, result["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal(-32602, Parse(await new McpJsonRpcServer(new McpTestData().Tools)
            .ProcessMessageAsync(Request("initialize")))["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task ModernDiscoveryAndToolsUsePerRequestMetadataWithoutHandshake()
    {
        var server = new McpJsonRpcServer(new McpTestData().Tools);
        var discovery = Parse(await server.ProcessMessageAsync(Request("server/discover", modern: true)));
        Assert.Contains(McpJsonRpcServer.ModernProtocolVersion,
            discovery["result"]!["supportedVersions"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Equal("complete", discovery["result"]!["resultType"]!.GetValue<string>());
        Assert.Equal("qq_ai", discovery["result"]!["_meta"]!["io.modelcontextprotocol/serverInfo"]!["name"]!.GetValue<string>());
        var listed = Parse(await server.ProcessMessageAsync(Request("tools/list", modern: true)));
        Assert.Equal(8, listed["result"]!["tools"]!.AsArray().Count);
        Assert.Equal("complete", listed["result"]!["resultType"]!.GetValue<string>());
    }

    [Fact]
    public async Task ModernMetadataRequiresCapabilitiesAndReportsSupportedVersion()
    {
        var server = new McpJsonRpcServer(new McpTestData().Tools);
        var unknown = Parse(await server.ProcessMessageAsync(Request("server/discover", modern: true, protocolVersion: "2099-01-01")));
        Assert.Equal(-32022, unknown["error"]!["code"]!.GetValue<int>());
        Assert.Contains(McpJsonRpcServer.ModernProtocolVersion,
            unknown["error"]!["data"]!["supported"]!.AsArray().Select(node => node!.GetValue<string>()));
        var missing = JsonNode.Parse(Request("server/discover", modern: true))!.AsObject();
        missing["params"]!["_meta"]!.AsObject().Remove("io.modelcontextprotocol/clientCapabilities");
        Assert.Equal(-32602, Parse(await server.ProcessMessageAsync(missing.ToJsonString()))["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task ToolListHasExactEightReadonlyToolsAndStrictGenerationSchemas()
    {
        var server = new McpJsonRpcServer(new McpTestData().Tools);
        var result = Parse(await server.ProcessMessageAsync(Request("tools/list", modern: true)));
        var definitions = result["result"]!["tools"]!.AsArray();
        Assert.Equal(McpToolCatalog.Names, definitions.Select(node => node!["name"]!.GetValue<string>()).ToArray());
        foreach (var definition in definitions)
        {
            Assert.True(definition!["annotations"]!["readOnlyHint"]!.GetValue<bool>());
            Assert.False(definition["annotations"]!["destructiveHint"]!.GetValue<bool>());
            Assert.False(definition["inputSchema"]!["additionalProperties"]!.GetValue<bool>());
            var required = definition["inputSchema"]!["required"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
            if (definition["name"]!.GetValue<string>() == "qq_get_active_scope")
            {
                Assert.Empty(required);
                Assert.Empty(definition["inputSchema"]!["properties"]!.AsObject());
            }
            else
            {
                Assert.Contains("scope_generation", required);
            }
        }
    }

    [Fact]
    public async Task UnknownToolIsProtocolErrorButKnownArgumentAndScopeFailuresAreToolErrors()
    {
        var data = new McpTestData();
        var server = new McpJsonRpcServer(data.Tools);
        var unknown = Parse(await server.ProcessMessageAsync(Call("send_group_msg", new { }, modern: true)));
        Assert.Equal(-32602, unknown["error"]!["code"]!.GetValue<int>());
        var missing = Parse(await server.ProcessMessageAsync(Call("qq_search_messages", new { query = "校园卡" }, modern: true)));
        Assert.True(missing["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("invalid_arguments", missing["result"]!["structuredContent"]!["error_code"]!.GetValue<string>());
        var noScope = Parse(await server.ProcessMessageAsync(Call("qq_list_scope_groups",
            new { scope_generation = Guid.NewGuid().ToString() }, modern: true)));
        Assert.Equal("no_active_scope", noScope["result"]!["structuredContent"]!["error_code"]!.GetValue<string>());
        Assert.Equal(0, data.MessageReads);
    }

    [Fact]
    public async Task ToolResultsKeepFullOriginalAndStableCitationAsStructuredData()
    {
        var data = new McpTestData();
        var active = data.Authorize();
        var expectedText = "校园卡 " + new string('字', 700);
        var source = data.Add("visible", McpTestData.Group, McpTestData.Start, expectedText);
        var server = new McpJsonRpcServer(data.Tools);
        var result = Parse(await server.ProcessMessageAsync(Call("qq_search_messages",
            new { scope_generation = active.Generation, query = "校园卡" }, modern: true)));
        Assert.False(result["result"]!["isError"]!.GetValue<bool>());
        var match = Assert.Single(result["result"]!["structuredContent"]!["matches"]!.AsArray());
        Assert.Equal(expectedText, match!["original_text"]!.GetValue<string>());
        Assert.Contains(source.MessageId, match["citation"]!.GetValue<string>());
        var serializedText = result["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Equal(result["result"]!["structuredContent"]!.ToJsonString(), JsonNode.Parse(serializedText)!.ToJsonString());
    }

    [Fact]
    public async Task ScopeRevocationDuringQueryReturnsErrorWithNoSourceText()
    {
        var data = new McpTestData();
        var active = data.Authorize();
        data.Add("visible", McpTestData.Group, McpTestData.Start, "未授权返回的原文");
        data.OnMessagesRead = data.Scopes.Revoke;
        var result = await new McpJsonRpcServer(data.Tools).ProcessMessageAsync(Call("qq_search_messages",
            new { scope_generation = active.Generation, query = "原文" }, modern: true));
        Assert.DoesNotContain("未授权返回的原文", result!);
        Assert.True(Parse(result)["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task UnexpectedBackendErrorsNeverExposeExceptionData()
    {
        var server = new McpJsonRpcServer((_, _, _) => throw new InvalidOperationException("SECRET_TOKEN_AND_LOCAL_PATH"));
        var response = await server.ProcessMessageAsync(Call("qq_get_active_scope", new { }, modern: true));
        Assert.Equal(-32603, Parse(response)["error"]!["code"]!.GetValue<int>());
        Assert.DoesNotContain("SECRET_TOKEN", response!);
    }

    [Fact]
    public async Task CancellationSuppressesPendingToolResponse()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new McpJsonRpcServer(async (_, _, cancellationToken) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new JsonObject { ["unexpected"] = true };
        });
        var pending = server.ProcessMessageAsync(Call("qq_get_active_scope", new { }, modern: true, id: "pending-read")).AsTask();
        await entered.Task;
        Assert.Null(await server.ProcessMessageAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":\"pending-read\"}}"));
        Assert.Null(await pending);
    }

    [Theory]
    [InlineData("not-json", -32700)]
    [InlineData("[]", -32600)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":null,\"method\":\"ping\"}", -32600)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1.5,\"method\":\"ping\"}", -32600)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"method\":\"tools/call\"}", -32600)]
    public async Task MalformedEnvelopesReceiveSafeProtocolErrors(string request, int errorCode)
    {
        var response = Parse(await new McpJsonRpcServer(new McpTestData().Tools).ProcessMessageAsync(request));
        Assert.Equal(errorCode, response["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task StdioWritesOnlyNewlineDelimitedJsonAndHonorsEof()
    {
        var frames = Initialize("2025-11-25") + "\n" +
                     "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n" +
                     Request("tools/list", id: "list") + "\n" + Request("ping", id: "ping") + "\n";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(frames));
        using var output = new MemoryStream();
        await McpStdioTransport.RunAsync(new McpJsonRpcServer(new McpTestData().Tools), input, output);
        var lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.All(lines, line => Assert.Equal("2.0", JsonNode.Parse(line)!["jsonrpc"]!.GetValue<string>()));
        Assert.Contains(lines, line => JsonNode.Parse(line)!["id"]!.GetValue<string>() == "list");
        Assert.Contains(lines, line => JsonNode.Parse(line)!["id"]!.GetValue<string>() == "ping");
    }

    [Fact]
    public async Task OversizedStdioFrameCannotConsumeAnUnboundedMessage()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', McpJsonRpcServer.MaximumMessageBytes + 10) + "\n"));
        using var output = new MemoryStream();
        await McpStdioTransport.RunAsync(new McpJsonRpcServer(new McpTestData().Tools), input, output);
        var response = JsonNode.Parse(Encoding.UTF8.GetString(output.ToArray()))!;
        Assert.Equal(-32700, response["error"]!["code"]!.GetValue<int>());
    }

    private static JsonObject Parse(string? response) => JsonNode.Parse(Assert.IsType<string>(response))!.AsObject();

    private static string Initialize(string version) => Request("initialize", new
    {
        protocolVersion = version,
        capabilities = new { },
        clientInfo = new { name = "fixture-client", version = "1.0" }
    }, id: "initialize");

    private static string Call(string tool, object arguments, bool modern, string id = "call") =>
        Request("tools/call", new { name = tool, arguments }, modern, id: id);

    private static string Request(string method, object? parameters = null, bool modern = false,
        string protocolVersion = McpJsonRpcServer.ModernProtocolVersion, string id = "request")
    {
        var parameterNode = JsonSerializer.SerializeToNode(parameters ?? new { })!.AsObject();
        if (modern)
        {
            parameterNode["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = protocolVersion,
                ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(),
                ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "fixture-client", ["version"] = "1.0" }
            };
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameterNode }.ToJsonString();
    }
}
