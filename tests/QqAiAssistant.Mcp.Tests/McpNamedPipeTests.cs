using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QqAiAssistant.Mcp.Tests;

public sealed class McpNamedPipeTests
{
    [Fact]
    public async Task PipeQueriesUseTheGuisLiveScopeAndKeepCitations()
    {
        var data = new McpTestData();
        var active = data.Authorize();
        var source = data.Add("allowed", McpTestData.Group, McpTestData.Start, "校园卡在服务台领取。");
        data.Add("hidden", McpTestData.HiddenGroup, McpTestData.Start, "校园卡不允许读取。");
        await WithServerAsync(data.Tools, async client =>
        {
            var scope = await client.CallAsync("qq_get_active_scope", EmptyArguments);
            Assert.Equal(active.Generation.ToString(), scope["scope_generation"]!.GetValue<string>());
            var response = await client.CallAsync("qq_search_messages", McpTestData.Arguments(active.Generation, ("query", "校园卡")));
            var match = Assert.Single(response["matches"]!.AsArray());
            Assert.Equal(source.MessageId, match!["message_id"]!.GetValue<string>());
            Assert.Contains(source.MessageId, match["citation"]!.GetValue<string>());
            Assert.DoesNotContain("不允许读取", response.ToJsonString());
            data.Scopes.Revoke();
            var error = await Assert.ThrowsAsync<McpToolExecutionException>(() => client.CallAsync("qq_search_messages",
                McpTestData.Arguments(active.Generation, ("query", "校园卡"))).AsTask());
            Assert.Equal("no_active_scope", error.Code);
            Assert.False((await client.CallAsync("qq_get_active_scope", EmptyArguments))["active"]!.GetValue<bool>());
        });
    }

    [Fact]
    public async Task UnknownToolsAndInvalidArgumentsDoNotReachTheArchive()
    {
        var data = new McpTestData();
        await WithServerAsync(data.Tools, async client =>
        {
            var invalid = await Assert.ThrowsAsync<McpToolExecutionException>(() => client.CallAsync("send_group_msg", EmptyArguments).AsTask());
            Assert.Equal("invalid_arguments", invalid.Code);
            var extra = await Assert.ThrowsAsync<McpToolExecutionException>(() => client.CallAsync("qq_get_active_scope",
                JsonSerializer.SerializeToElement(new { token = "NEVER_RETURN_ME" })).AsTask());
            Assert.Equal("invalid_arguments", extra.Code);
            Assert.DoesNotContain("NEVER_RETURN_ME", extra.Message);
            Assert.Equal(0, data.MessageReads);
            Assert.Equal(0, data.MetadataReads);
        });
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("qq_ai_")]
    [InlineData("qq_ai_../archive")]
    [InlineData("qq_ai_\\archive")]
    [InlineData("qq_ai_host:123")]
    [InlineData("qq_ai_群")]
    [InlineData("qq_ai_\nsecret")]
    public void NamesCannotSelectRemoteServersPathsOrUnboundedIdentifiers(string name)
    {
        Assert.Throws<ArgumentException>(() => new McpNamedPipeClient(name));
        Assert.Throws<ArgumentException>(() => new McpNamedPipeServer(name, new McpTestData().Tools));
    }

    [Fact]
    public void TransportOptionsAndNameLengthAreBounded()
    {
        Assert.Throws<ArgumentException>(() => new McpNamedPipeClient("qq_ai_" + new string('a', 100)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpNamedPipeClient(options: new McpNamedPipeOptions { ConnectTimeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpNamedPipeClient(options: new McpNamedPipeOptions { RequestTimeout = TimeSpan.FromSeconds(31) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpNamedPipeServer(McpNamedPipeOptions.DefaultPipeName,
            new McpTestData().Tools, new McpNamedPipeOptions { MaximumConcurrentClients = 17 }));
    }

    [Fact]
    public async Task MissingGuiReturnsOnlyASafeUnavailableError()
    {
        var client = new McpNamedPipeClient(NewName(), new McpNamedPipeOptions { ConnectTimeout = TimeSpan.FromMilliseconds(100) });
        var error = await Assert.ThrowsAsync<McpToolExecutionException>(() => client.CallAsync("qq_get_active_scope", EmptyArguments).AsTask());
        Assert.Equal("read_service_unavailable", error.Code);
        Assert.DoesNotContain("qq_ai_", error.Message);
    }

    [Fact]
    public async Task BackendExceptionDetailsNeverCrossThePipe()
    {
        await WithServerAsync((_, _, _) => throw new InvalidOperationException("PRIVATE_TOKEN_D:\\secret\\messages.db"), async client =>
        {
            var error = await Assert.ThrowsAsync<McpToolExecutionException>(() => client.CallAsync("qq_get_active_scope", EmptyArguments).AsTask());
            Assert.Equal("read_service_error", error.Code);
            Assert.DoesNotContain("PRIVATE_TOKEN", error.Message);
            Assert.DoesNotContain("messages.db", error.Message);
        });
    }

    [Fact]
    public async Task OverlargeServiceResponseIsRejectedWithoutReturningPartialText()
    {
        await WithServerAsync((_, _, _) => ValueTask.FromResult(new JsonObject
        {
            ["private_text"] = new string('a', ScopedMcpToolService.MaximumResultCharacters)
        }), async client =>
        {
            var error = await Assert.ThrowsAsync<McpToolExecutionException>(() => client.CallAsync("qq_get_active_scope", EmptyArguments).AsTask());
            Assert.Equal("response_too_large", error.Code);
            Assert.DoesNotContain("private_text", error.Message);
        });
    }

    [Fact]
    public async Task ClientCancellationAndRequestTimeoutCannotReturnLateSourceText()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var name = NewName();
        using var serverLifetime = new CancellationTokenSource();
        var server = new McpNamedPipeServer(name, async (_, _, cancellationToken) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return new JsonObject { ["late_source"] = "NEVER_RETURN_AFTER_CANCEL" };
        });
        var running = server.RunAsync(serverLifetime.Token);
        try
        {
            using var requestLifetime = new CancellationTokenSource();
            var client = new McpNamedPipeClient(name);
            var pending = client.CallAsync("qq_get_active_scope", EmptyArguments, requestLifetime.Token).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            requestLifetime.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            var boundedClient = new McpNamedPipeClient(name, new McpNamedPipeOptions { RequestTimeout = TimeSpan.FromMilliseconds(100) });
            var timedOut = await Assert.ThrowsAsync<McpToolExecutionException>(() => boundedClient.CallAsync("qq_get_active_scope", EmptyArguments).AsTask());
            Assert.Equal("read_service_timeout", timedOut.Code);
            Assert.DoesNotContain("NEVER_RETURN", timedOut.Message);
        }
        finally
        {
            release.TrySetResult();
            serverLifetime.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(McpNamedPipeOptions.MaximumRequestBytes + 1)]
    public async Task InvalidFrameLengthsAreClosedAndCannotBreakTheNextClient(int length)
    {
        var name = NewName();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = new McpNamedPipeServer(name, new McpTestData().Tools);
        var running = server.RunAsync(lifetime.Token);
        try
        {
            using (var raw = NewRawClient(name))
            {
                await raw.ConnectAsync(lifetime.Token);
                var header = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(header, length);
                await raw.WriteAsync(header, lifetime.Token);
                await raw.FlushAsync(lifetime.Token);
                var remaining = new byte[1];
                Assert.Equal(0, await raw.ReadAsync(remaining, lifetime.Token));
            }
            Assert.False((await new McpNamedPipeClient(name).CallAsync("qq_get_active_scope", EmptyArguments, lifetime.Token))["active"]!.GetValue<bool>());
        }
        finally
        {
            lifetime.Cancel();
            await running;
        }
    }

    [Theory]
    [InlineData("{\"version\":1,\"tool\":\"send_group_msg\",\"arguments\":{}}")]
    [InlineData("{\"version\":1,\"tool\":\"qq_get_active_scope\",\"arguments\":{},\"extra\":true}")]
    [InlineData("{\"version\":1,\"tool\":\"qq_get_active_scope\",\"arguments\":{},\"tool\":\"qq_search_messages\"}")]
    [InlineData("{\"version\":1,\"tool\":\"qq_get_active_scope\",\"arguments\":{\"a\":1,\"a\":2}}")]
    public async Task RawRequestsCannotBypassWhitelistOrDuplicatePropertyChecks(string request)
    {
        var calls = 0;
        var name = NewName();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = new McpNamedPipeServer(name, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult(new JsonObject { ["private_source"] = "MUST_NOT_BE_READ" });
        });
        var running = server.RunAsync(lifetime.Token);
        try
        {
            using var raw = NewRawClient(name);
            await raw.ConnectAsync(lifetime.Token);
            await WriteRawFrameAsync(raw, request, lifetime.Token);
            var response = await ReadRawFrameAsync(raw, lifetime.Token);
            Assert.False(response["success"]!.GetValue<bool>());
            Assert.Equal("invalid_arguments", response["error_code"]!.GetValue<string>());
            Assert.Equal(0, calls);
            Assert.DoesNotContain("MUST_NOT_BE_READ", response.ToJsonString());
        }
        finally
        {
            lifetime.Cancel();
            await running;
        }
    }

    [Fact]
    public async Task MalformedServerResponseDoesNotReachTheMcpResult()
    {
        var name = NewName();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var rawServer = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var responding = Task.Run(async () =>
        {
            await rawServer.WaitForConnectionAsync(lifetime.Token);
            await ReadRawFrameAsync(rawServer, lifetime.Token);
            await WriteRawFrameAsync(rawServer, "{\"version\":1,\"success\":true,\"data\":{\"secret\":true},\"token\":\"PRIVATE_TOKEN\"}", lifetime.Token);
        }, lifetime.Token);
        var client = new McpNamedPipeClient(name);
        var error = await Assert.ThrowsAsync<McpToolExecutionException>(() => client.CallAsync("qq_get_active_scope", EmptyArguments, lifetime.Token).AsTask());
        Assert.Equal("read_service_error", error.Code);
        Assert.DoesNotContain("PRIVATE_TOKEN", error.Message);
        await responding;
    }

    [Fact]
    public async Task WindowsPipeHasProtectedActualUserOnlyAclAndExplicitNetworkDeny()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = NewName();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = new McpNamedPipeServer(name, new McpTestData().Tools).RunAsync(lifetime.Token);
        try
        {
            using var client = NewRawClient(name);
            await client.ConnectAsync(lifetime.Token);
            var security = client.GetAccessControl();
            using var currentIdentity = WindowsIdentity.GetCurrent();
            Assert.Equal(currentIdentity.Owner, security.GetOwner(typeof(SecurityIdentifier)));
            var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<PipeAccessRule>().ToArray();
            PipeAccessRule? allowed = null;
            PipeAccessRule? denied = null;
            foreach (var rule in rules)
            {
                if (rule.AccessControlType == AccessControlType.Allow)
                {
                    Assert.Null(allowed);
                    allowed = rule;
                }
                else
                {
                    Assert.Null(denied);
                    denied = rule;
                }
            }
            Assert.Equal(currentIdentity.User, Assert.IsType<PipeAccessRule>(allowed).IdentityReference);
            Assert.Equal(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), Assert.IsType<PipeAccessRule>(denied).IdentityReference);
            Assert.True(security.AreAccessRulesProtected);
        }
        finally
        {
            lifetime.Cancel();
            await running;
        }
    }

    private static JsonElement EmptyArguments => JsonSerializer.SerializeToElement(new { });
    private static string NewName() => "qq_ai_test_" + Guid.NewGuid().ToString("N");
    private static NamedPipeClientStream NewRawClient(string name) => new(".", name, PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static Task WithServerAsync(ScopedMcpToolService tools, Func<McpNamedPipeClient, Task> action) =>
        WithServerAsync((name, arguments, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(tools.Call(name, arguments));
        }, action);

    private static async Task WithServerAsync(Func<string, JsonElement, CancellationToken, ValueTask<JsonObject>> tools,
        Func<McpNamedPipeClient, Task> action)
    {
        var name = NewName();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var running = new McpNamedPipeServer(name, tools).RunAsync(lifetime.Token);
        try
        {
            await action(new McpNamedPipeClient(name));
        }
        finally
        {
            lifetime.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static async Task WriteRawFrameAsync(Stream stream, string text, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static async Task<JsonObject> ReadRawFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        Assert.InRange(length, 1, McpNamedPipeOptions.MaximumResponseBytes);
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        return JsonNode.Parse(bytes)!.AsObject();
    }
}
