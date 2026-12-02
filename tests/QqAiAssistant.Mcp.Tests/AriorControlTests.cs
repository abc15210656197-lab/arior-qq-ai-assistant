using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QqAiAssistant.Mcp.Tests;

public sealed class AriorControlTests
{
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });

    [Fact]
    public async Task ControlToolsAndServerIdentityAreSeparateFromTheEightArchiveTools()
    {
        var control = McpJsonRpcServer.CreateAriorControl((_, _, _) => throw new InvalidOperationException());
        var tools = Parse(await control.ProcessMessageAsync(Request("tools/list")))["result"]!["tools"]!.AsArray();
        Assert.Equal(AriorControlToolCatalog.Names, tools.Select(tool => tool!["name"]!.GetValue<string>()).ToArray());
        Assert.Equal(new[] { true, true, true, false, false, false, false, true, false },
            tools.Select(tool => tool!["annotations"]!["readOnlyHint"]!.GetValue<bool>()).ToArray());
        var reset = Assert.IsType<JsonObject>(Assert.Single(tools, tool => tool!["name"]!.GetValue<string>() == "arior_reset_review_rule_learning"));
        Assert.True(reset["annotations"]!["destructiveHint"]!.GetValue<bool>());
        Assert.False(reset["annotations"]!["idempotentHint"]!.GetValue<bool>());
        Assert.Equal(new[] { true, true, true, false, true, false, false, true, false },
            tools.Select(tool => tool!["annotations"]!["idempotentHint"]!.GetValue<bool>()).ToArray());
        Assert.All(tools, tool => Assert.False(tool!["inputSchema"]!["additionalProperties"]!.GetValue<bool>()));
        var recheck = Assert.Single(tools, tool => tool!["name"]!.GetValue<string>() == AriorControlProtocol.RecheckAcademicItem)!;
        Assert.Equal("item_id", Assert.Single(recheck["inputSchema"]!["required"]!.AsArray())!.GetValue<string>());
        Assert.Equal("^[0-9a-f]{32}$", recheck["inputSchema"]!["properties"]!["item_id"]!["pattern"]!.GetValue<string>());
        var discovery = Parse(await control.ProcessMessageAsync(Request("server/discover")));
        Assert.Equal("arior_control", discovery["result"]!["_meta"]!["io.modelcontextprotocol/serverInfo"]!["name"]!.GetValue<string>());
        var archive = new McpJsonRpcServer(new McpTestData().Tools);
        var archiveTools = Parse(await archive.ProcessMessageAsync(Request("tools/list")))["result"]!["tools"]!.AsArray();
        Assert.Equal(McpToolCatalog.Names, archiveTools.Select(tool => tool!["name"]!.GetValue<string>()).ToArray());
        Assert.Equal(8, archiveTools.Count);
        Assert.Equal(-32602, Parse(await archive.ProcessMessageAsync(Call("arior_status", new { })))["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task ControlForwardsCompleteResultsWithoutDoubleWrappingAndKeepsApplicationErrors()
    {
        var calls = new List<string>();
        var server = McpJsonRpcServer.CreateAriorControl((name, _, _) =>
        {
            calls.Add(name);
            return ValueTask.FromResult(name == "arior_retry_failed_recent_week"
                ? AriorControlProtocol.Result(new JsonObject { ["accepted"] = true, ["job_id"] = "synthetic-job", ["state"] = "running" })
                : AriorControlProtocol.Error("no_account", "No account is connected."));
        });
        var retry = Parse(await server.ProcessMessageAsync(Call("arior_retry_failed_recent_week", new { })))["result"]!;
        Assert.True(retry["structuredContent"]!["accepted"]!.GetValue<bool>());
        Assert.Equal("running", retry["structuredContent"]!["state"]!.GetValue<string>());
        Assert.Null(retry["structuredContent"]!["content"]);
        Assert.False(retry["isError"]!.GetValue<bool>());
        var error = Parse(await server.ProcessMessageAsync(Call("arior_status", new { })))["result"]!;
        Assert.True(error["isError"]!.GetValue<bool>());
        Assert.Equal("no_account", error["structuredContent"]!["error_code"]!.GetValue<string>());
        Assert.Equal(new[] { "arior_retry_failed_recent_week", "arior_status" }, calls);
    }

    [Fact]
    public async Task RuleResetForwardsTheScopedVerifiedResultOnceWithoutChangingGroupMemory()
    {
        var calls = 0;
        var server = McpJsonRpcServer.CreateAriorControl((name, arguments, _) =>
        {
            Assert.Equal("arior_reset_review_rule_learning", name);
            Assert.Empty(arguments.EnumerateObject());
            calls++;
            return ValueTask.FromResult(AriorControlProtocol.Result(new JsonObject
            {
                ["cleared"] = true, ["scope"] = "current_account_review_rule_learning",
                ["group_backgrounds_reset"] = false,
                ["verification"] = new JsonObject
                {
                    ["remaining_rules"] = 0, ["remaining_pending_records"] = 0, ["remaining_recent_records"] = 0
                }
            }));
        });
        var result = Parse(await server.ProcessMessageAsync(Call("arior_reset_review_rule_learning", new { })))["result"]!;
        Assert.False(result["isError"]!.GetValue<bool>());
        Assert.True(result["structuredContent"]!["cleared"]!.GetValue<bool>());
        Assert.False(result["structuredContent"]!["group_backgrounds_reset"]!.GetValue<bool>());
        Assert.Equal(0, result["structuredContent"]!["verification"]!["remaining_rules"]!.GetValue<int>());
        Assert.Null(result["structuredContent"]!["content"]);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(AriorControlProtocol.RecheckAcademicItem, "{}")]
    [InlineData(AriorControlProtocol.RecheckAcademicItem, "{\"item_id\":123}")]
    [InlineData(AriorControlProtocol.RecheckAcademicItem, "{\"item_id\":[\"123\"]}")]
    [InlineData(AriorControlProtocol.RecheckAcademicItem, "{\"item_id\":\"123\"}")]
    [InlineData(AriorControlProtocol.RecheckAcademicItem, "{\"item_id\":\"ABCDEF0123456789ABCDEF0123456789\"}")]
    [InlineData(AriorControlProtocol.RecheckAcademicItem, "{\"item_id\":\"0123456789abcdef0123456789abcdef\",\"force\":true}")]
    [InlineData("arior_status", "{\"extra\":true}")]
    [InlineData("arior_retry_failed_recent_week", "{\"group_id\":\"20001\"}")]
    [InlineData("arior_reset_review_rule_learning", "{\"account\":\"20001\"}")]
    [InlineData("arior_reset_review_rule_learning", "{\"clear_group_backgrounds\":true}")]
    [InlineData("arior_get_group_memory", "{}")]
    [InlineData("arior_get_group_memory", "{\"group_id\":\"qqdm:20001\"}")]
    [InlineData("arior_get_group_memory", "{\"group_id\":\"20001\",\"hidden\":true}")]
    [InlineData("arior_retry_group_backfill", "{\"group_id\":\"20001\",\"start_utc\":\"2026-11-13T07:23:09\",\"end_utc\":\"2026-11-14T07:23:09Z\"}")]
    [InlineData("arior_retry_group_backfill", "{\"group_id\":\"20001\",\"start_utc\":\"2026-11-14T07:23:09Z\",\"end_utc\":\"2026-11-13T07:23:09Z\"}")]
    [InlineData("arior_retry_group_backfill", "{\"group_id\":\"20001\",\"start_utc\":\"2026-11-13T07:23:09Z\",\"end_utc\":\"2026-11-14T07:23:09Z\",\"force\":true}")]
    public async Task InvalidArgumentsNeverReachTheDesktop(string tool, string arguments)
    {
        var called = false;
        var server = McpJsonRpcServer.CreateAriorControl((_, _, _) =>
        { called = true; return ValueTask.FromResult(AriorControlProtocol.Result(new JsonObject())); });
        var result = Parse(await server.ProcessMessageAsync(Call(tool, JsonSerializer.Deserialize<JsonElement>(arguments))));
        Assert.True(result["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("invalid_arguments", result["result"]!["structuredContent"]!["error_code"]!.GetValue<string>());
        Assert.False(called);
        Assert.Equal(-32602, Parse(await server.ProcessMessageAsync(Call("qq_search_messages", new { })))["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task LegacyControlHandshakeIdentifiesItselfAndUsesOnlyControlTools()
    {
        var server = McpJsonRpcServer.CreateAriorControl((_, _, _) => ValueTask.FromResult(AriorControlProtocol.Result(new JsonObject())));
        var initialization = Parse(await server.ProcessMessageAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "initialize", @params = new
            { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "test", version = "1" } }
        })));
        Assert.Equal("arior_control", initialization["result"]!["serverInfo"]!["name"]!.GetValue<string>());
        Assert.Null(await server.ProcessMessageAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}"));
        var listing = Parse(await server.ProcessMessageAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}"));
        Assert.Equal(AriorControlToolCatalog.Names.Count, listing["result"]!["tools"]!.AsArray().Count);
    }

    [Fact]
    public async Task RecheckForwardsOneSavedItemAndReturnsItsReceipt()
    {
        const string id = "0123456789abcdef0123456789abcdef";
        var calls = 0;
        var server = McpJsonRpcServer.CreateAriorControl((tool, arguments, _) =>
        {
            Assert.Equal(AriorControlProtocol.RecheckAcademicItem, tool);
            Assert.Equal(id, Assert.Single(arguments.EnumerateObject()).Value.GetString());
            calls++;
            return ValueTask.FromResult(AriorControlProtocol.Result(new JsonObject { ["accepted"] = true, ["command_id"] = "test-command" }));
        });

        var response = Parse(await server.ProcessMessageAsync(Call(AriorControlProtocol.RecheckAcademicItem, new { item_id = id })));
        Assert.True(response["result"]!["structuredContent"]!["accepted"]!.GetValue<bool>());
        Assert.Equal("test-command", response["result"]!["structuredContent"]!["command_id"]!.GetValue<string>());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task StandaloneReviewOperationsValidateLocallyAndDoNotReachModelFacingMcp()
    {
        var token = new string('a', 64);
        var choice = JsonSerializer.SerializeToElement(new
        {
            review_context = token, item_id = "saved-item-1", revision = token, decision = "ignore", reason = "仅限本群的转发"
        });
        AriorControlProtocol.ValidateLocalReviewArguments(AriorControlProtocol.SubmitReviewChoice, choice);
        var replay = JsonSerializer.SerializeToElement(new { review_context = token });
        AriorControlProtocol.ValidateLocalReviewArguments(AriorControlProtocol.RelearnStandaloneReview, replay);
        AriorControlProtocol.ValidateLocalReviewArguments(AriorControlProtocol.JointLearnStandaloneReview, replay);
        Assert.Throws<ArgumentException>(() => AriorControlProtocol.ValidateLocalReviewArguments(AriorControlProtocol.RelearnStandaloneReview, choice));
        Assert.Throws<ArgumentException>(() => AriorControlProtocol.ValidateArguments(AriorControlProtocol.SubmitReviewChoice, choice));
        Assert.Throws<ArgumentException>(() => AriorControlProtocol.ValidateLocalReviewArguments(AriorControlProtocol.GetReviewItem, choice));
        Assert.Throws<ArgumentException>(() => AriorControlProtocol.ValidateLocalReviewArguments(AriorControlProtocol.ListReviewItems, choice));
        Assert.Throws<ArgumentException>(() => AriorControlProtocol.ValidateLocalReviewArguments(AriorControlProtocol.SubmitReviewChoice,
            JsonSerializer.SerializeToElement(new { review_context = token, item_id = "saved-item-1", revision = token, decision = "approve" })));

        var server = McpJsonRpcServer.CreateAriorControl((_, _, _) => throw new InvalidOperationException());
        var result = Parse(await server.ProcessMessageAsync(Call(AriorControlProtocol.SubmitReviewChoice, choice)));
        Assert.Equal(-32602, result["error"]!["code"]!.GetValue<int>());
        var replayResult = Parse(await server.ProcessMessageAsync(Call(AriorControlProtocol.RelearnStandaloneReview, replay)));
        Assert.Equal(-32602, replayResult["error"]!["code"]!.GetValue<int>());
        var jointResult = Parse(await server.ProcessMessageAsync(Call(AriorControlProtocol.JointLearnStandaloneReview, replay)));
        Assert.Equal(-32602, jointResult["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public void PipeNamesUseTheExactSidHashAndRejectArbitraryDestinations()
    {
        const string sid = "S-1-5-21-101-202-303-1001";
        var expected = "arior-control-v1-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sid))).ToLowerInvariant();
        Assert.Equal(expected, AriorControlProtocol.PipeNameForSid(sid));
        AriorControlProtocol.ValidatePipeName(expected);
        Assert.NotEqual(expected, AriorControlProtocol.PipeNameForSid("S-1-5-21-101-202-303-1002"));
        Assert.Throws<ArgumentException>(() => new AriorControlPipeClient("qq_ai_archive_v1"));
        Assert.Throws<ArgumentException>(() => new AriorControlPipeClient("\\\\remote\\pipe\\arior-control"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AriorControlPipeClient(expected, requestTimeout: TimeSpan.FromMinutes(1)));
    }

    [Theory]
    [InlineData("{\"tool\":\"a\",\"tool\":\"b\"}\n")]
    [InlineData("{}\n{}\n")]
    [InlineData("{}")]
    public async Task FramingRejectsDuplicateTruncatedAndMultipleRequests(string frame)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(frame));
        var error = await Record.ExceptionAsync(() => AriorControlProtocol.ReadLineAsync(input, 1024, default).AsTask());
        Assert.True(error is JsonException or InvalidDataException);
    }

    [Fact]
    public async Task Utf8FrameLimitsNeverReturnTruncatedMemory()
    {
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => AriorControlProtocol.WriteLineAsync(output,
            new JsonObject { ["text"] = new string('文', 30) }, 64, default).AsTask());
        Assert.Equal(0, output.Length);
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("{\"text\":\"" + new string('文', 30) + "\"}\n"));
        await Assert.ThrowsAsync<InvalidDataException>(() => AriorControlProtocol.ReadLineAsync(input, 64, default).AsTask());
    }

    [Fact]
    public async Task PipeClientSendsToolArgumentsAndItsOwnRequestDeadlineAndPreservesUserText()
    {
        var name = NewPipe();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var requestedTimeout = TimeSpan.FromSeconds(3);
        var earliestDeadline = DateTimeOffset.UtcNow.Add(requestedTimeout);
        var serverTask = ServeAsync();
        var client = new AriorControlPipeClient(name, requestTimeout: requestedTimeout);
        var result = await client.CallAsync("arior_get_group_memory", JsonSerializer.SerializeToElement(new { group_id = "20001" }), lifetime.Token);
        await serverTask;
        Assert.Equal("用户修改的完整正文\n下一行", result["structuredContent"]!["text"]!.GetValue<string>());

        async Task ServeAsync()
        {
            await pipe.WaitForConnectionAsync(lifetime.Token);
            var request = Assert.IsType<JsonObject>(await AriorControlProtocol.ReadLineAsync(pipe,
                AriorControlProtocol.MaximumRequestBytes, lifetime.Token));
            Assert.Equal(new[] { "tool", "arguments", AriorControlProtocol.DeadlineField }, request.Select(pair => pair.Key).ToArray());
            Assert.InRange(request[AriorControlProtocol.DeadlineField]!.GetValue<long>(), earliestDeadline.UtcTicks,
                DateTimeOffset.UtcNow.Add(requestedTimeout).UtcTicks);
            Assert.Equal("arior_get_group_memory", request["tool"]!.GetValue<string>());
            Assert.Equal("20001", request["arguments"]!["group_id"]!.GetValue<string>());
            await AriorControlProtocol.WriteLineAsync(pipe, AriorControlProtocol.Result(new JsonObject
                { ["text"] = "用户修改的完整正文\n下一行" }), AriorControlProtocol.MaximumResponseBytes, lifetime.Token);
        }
    }

    [Fact]
    public async Task UnavailableAppReturnsSafeToolErrorWithoutLaunchingAnything()
    {
        var name = NewPipe();
        var result = await new AriorControlPipeClient(name, connectTimeout: TimeSpan.FromMilliseconds(50))
            .CallAsync("arior_status", Empty);
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Equal("arior_unavailable", result["structuredContent"]!["error_code"]!.GetValue<string>());
        Assert.DoesNotContain(name, result.ToJsonString());
    }

    private static string NewPipe() => "arior-control-v1-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    private static JsonObject Parse(string? text) => JsonNode.Parse(text!)!.AsObject();
    private static string Call(string name, object arguments) => Request("tools/call", new JsonObject
        { ["name"] = name, ["arguments"] = JsonSerializer.SerializeToNode(arguments) });
    private static string Request(string method, JsonObject? parameters = null)
    {
        parameters ??= new JsonObject();
        parameters["_meta"] = new JsonObject
        {
            ["io.modelcontextprotocol/protocolVersion"] = McpJsonRpcServer.ModernProtocolVersion,
            ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject()
        };
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters }.ToJsonString();
    }
}
