using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HarnessProviderGatewayTests
{
    private const string Dummy = "synthetic-sidecar-only-token";
    private const string UpstreamKey = "sk-synthetic-provider-only-key";
    private static readonly Guid Scope = Guid.Parse("c550b989-0aa0-42af-a88a-c68ab0024029");

    [Fact]
    public async Task ChatSseIsForwardedOnlyAfterBudgetCaptureAndTerminalUsageIsChargedOnce()
    {
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse(ChatEvents())));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync();
        using var client = Client(gateway, lease);
        using var response = await Send(client);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("[DONE]", text, StringComparison.Ordinal);
        Assert.Contains("合成回答", text, StringComparison.Ordinal);
        Assert.Equal(110, gateway.GetStatus(lease).ActualTotalTokens);
        Assert.Equal(1, gateway.GetStatus(lease).UsageReportedRequests);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(UpstreamKey, handler.Authorization);
        Assert.False(handler.HadSidecarHeaders);
        Assert.False(handler.ConnectionClose);
        using var json = JsonDocument.Parse(handler.Body!);
        Assert.Equal("qwen3.8-max", json.RootElement.GetProperty("model").GetString());
        // Qwen counts thinking under max_completion_tokens: the 128-token answer room plus "low" thinking (4096).
        Assert.Equal(128 + 4096, json.RootElement.GetProperty("max_completion_tokens").GetInt32());
        Assert.True(json.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.False(json.RootElement.GetProperty("store").GetBoolean());
        Assert.Equal(HarnessBudgetState.Open, gateway.GetStatus(lease).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QwenChatUsesOnlyTheEndpointAndCredentialForItsSelectedModel(bool preview)
    {
        const string tokenPlanKey = "sk-sp-synthetic-token-plan-only-key";
        var workspaceReads = 0;
        var tokenPlanReads = 0;
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse(ChatEvents())));
        await using var gateway = new HarnessProviderGateway(_ => true,
            () => { workspaceReads++; return UpstreamKey; }, () => null, Dummy, handler,
            readQwenTokenPlanKey: () => { tokenPlanReads++; return tokenPlanKey; });
        var model = preview ? QwenAiDefaults.TokenPlanModelId : QwenAiDefaults.ModelId;
        var lease = gateway.BeginRootQuestion(new("ses_root", "msg_root", Scope, "qwen", model, "low", [], maximumOutputTokens: 128), true);
        await gateway.StartAsync();
        using var client = Client(gateway, lease);
        using var response = await Send(client);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(preview ? 0 : 1, workspaceReads);
        Assert.Equal(preview ? 1 : 0, tokenPlanReads);
        Assert.Equal(preview ? tokenPlanKey : UpstreamKey, handler.Authorization);
        var baseEndpoint = preview ? QwenAiDefaults.TokenPlanBaseEndpoint : ApiConnection.BailianBaseUrl;
        Assert.Equal(baseEndpoint + "/chat/completions", handler.Endpoint!.AbsoluteUri);
        using var wire = JsonDocument.Parse(handler.Body!);
        Assert.Equal(model, wire.RootElement.GetProperty("model").GetString());
        // Only Bailian qwen3.8 is tuned; the retired Token Plan preview model gets the generic fields.
        Assert.Equal(!preview, wire.RootElement.TryGetProperty("preserve_thinking", out var preserve));
        if (!preview) Assert.False(preserve.GetBoolean());
    }

    [Fact]
    public async Task MissingTokenPlanCredentialDoesNotFallBackToWorkspace()
    {
        var workspaceReads = 0;
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse(ChatEvents())));
        await using var gateway = new HarnessProviderGateway(_ => true,
            () => { workspaceReads++; return UpstreamKey; }, () => null, Dummy, handler);
        var lease = gateway.BeginRootQuestion(new("ses_root", "msg_root", Scope, "qwen", QwenAiDefaults.TokenPlanModelId,
            "low", [], maximumOutputTokens: 128), true);
        await gateway.StartAsync();
        using var client = Client(gateway, lease);
        using var response = await Send(client);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, workspaceReads);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ResponsesCompletedEventIncludesReasoningAndCacheOnlyAsSubsets()
    {
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse("""
            event: response.output_text.delta
            data: {"type":"response.output_text.delta","delta":"synthetic answer"}

            event: response.completed
            data: {"type":"response.completed","response":{"status":"completed","usage":{"input_tokens":100,"output_tokens":10,"total_tokens":110,"input_tokens_details":{"cached_tokens":80},"output_tokens_details":{"reasoning_tokens":7}}}}


            """)));
        await using var gateway = Gateway(handler, provider: "codex");
        var lease = gateway.BeginRootQuestion(Binding(provider: "codex"), true);
        await gateway.StartAsync();
        using var client = Client(gateway, lease);
        using var response = await Send(client, path: "responses", body: "{\"input\":\"question\"}");
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("response.completed", text, StringComparison.Ordinal);
        Assert.DoesNotContain("event: error", text, StringComparison.Ordinal);
        Assert.Equal(110, gateway.GetStatus(lease).ActualTotalTokens);
        Assert.Equal(80, gateway.GetStatus(lease).ActualUsage!.CachedInputTokens);
        Assert.Equal("http://127.0.0.1:8317/v1/responses", handler.Endpoint!.AbsoluteUri);
    }

    [Theory]
    [InlineData("chat/completions", "{\"choices\":[{\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":10,\"total_tokens\":110}}")]
    [InlineData("responses", "{\"status\":\"completed\",\"usage\":{\"input_tokens\":100,\"output_tokens\":10,\"total_tokens\":110}}")]
    public async Task JsonResponsesAreAlsoSettledBeforeDelivery(string path, string json)
    {
        var handler = new SyntheticHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") }));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync(); using var client = Client(gateway, lease);
        using var response = await Send(client, path: path, body: path == "responses" ? "{\"input\":\"question\"}" : null);
        Assert.Equal(json, await response.Content.ReadAsStringAsync());
        Assert.Equal(110, gateway.GetStatus(lease).ActualTotalTokens);
    }

    [Fact]
    public async Task MultipleBatchSessionsShareOneRootAndAnOriginCannotBeRebound()
    {
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse(ChatEvents())));
        await using var gateway = Gateway(handler);
        var first = gateway.BeginRootQuestion(Binding(), true);
        gateway.Register("ses_batch", "msg_batch", first);
        var second = gateway.BeginRootQuestion(Binding("ses_second", "msg_second"), true);
        Assert.Throws<InvalidOperationException>(() => gateway.Register("ses_batch", "msg_batch", second));
        await gateway.StartAsync(); using var client = Client(gateway, first);
        using var original = await Send(client);
        _ = await original.Content.ReadAsStringAsync();
        using var batch = await Send(client, "ses_batch", "msg_batch");
        _ = await batch.Content.ReadAsStringAsync();
        Assert.Equal(220, gateway.GetStatus(first).ActualTotalTokens);
        Assert.Equal(0, gateway.GetStatus(second).StartedRequests);
        gateway.CompleteQuestion(first);
        using var late = await Send(client, "ses_batch", "msg_batch");
        Assert.Equal((HttpStatusCode)422, late.StatusCode);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task ActiveCapacityIsBoundedAndClosedQuestionUrlsCannotUseRecycledOrigins()
    {
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse(ChatEvents())));
        await using var gateway = Gateway(handler);
        await gateway.StartAsync();
        var roots = Enumerable.Range(0, 4096).Select(i => gateway.BeginRootQuestion(Binding("s" + i, "m" + i), true)).ToArray();
        Assert.Throws<InvalidOperationException>(() => gateway.BeginRootQuestion(Binding(), true));
        using var oldClient = Client(gateway, roots[0]);
        for (var i = 0; i < roots.Length; i++)
        {
            if (i % 2 == 0) gateway.CompleteQuestion(roots[i]);
            else gateway.RevokeQuestion(roots[i]);
        }
        var next = gateway.BeginRootQuestion(Binding("s0", "m0"), true);
        using var late = await Send(oldClient, "s0", "m0");
        Assert.Equal((HttpStatusCode)422, late.StatusCode);
        Assert.Equal(0, gateway.GetStatus(next).StartedRequests);
        using var newClient = Client(gateway, next);
        using var current = await Send(newClient, "s0", "m0");
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingUsageOrMissingDoneSealsUnknownAndPreventsAutomaticRetry(bool missingDone)
    {
        var events = missingDone ? ChatEvents().Replace("data: [DONE]\n\n", "", StringComparison.Ordinal) :
            "data: {\"choices\":[{\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse(events)));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync(); using var client = Client(gateway, lease);
        using var response = await Send(client);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("event: error", text, StringComparison.Ordinal);
        Assert.DoesNotContain("data: [DONE]", text, StringComparison.Ordinal);
        Assert.Equal(HarnessBudgetState.UsageUnknown, gateway.GetStatus(lease).State);
        Assert.True(gateway.GetStatus(lease).UncertainReservedTokens > 0);
        using var retry = await Send(client);
        Assert.Equal((HttpStatusCode)422, retry.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(0L, "stop", "", true)]
    [InlineData(0L, "stop", ",\"usage\":null", true)]
    [InlineData(0L, "length", "", false)]
    [InlineData(0L, "content_filter", "", false)]
    [InlineData(0L, "tool_calls", "", false)]
    [InlineData(0L, "stop", ",\"usage\":{}", false)]
    [InlineData(0L, "stop", ",\"usage\":null,\"usage\":null", false)]
    [InlineData(50000L, "stop", "", false)]
    public async Task OnlyUnlimitedCompleteTextWithoutUsageCanDeliverTheTerminalMarker(long tokenLimit, string finish, string usage, bool deliver)
    {
        var events = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"合成完整回答\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"finish_reason\":\"" + finish + "\"}]}\n\n" +
            "data: {\"choices\":[]" + usage + "}\n\ndata: [DONE]\n\n";
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse(events)));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(tokenLimit: tokenLimit), true);
        gateway.RegisterAlias(lease, "ses_next", "msg_next");
        await gateway.StartAsync(); using var client = Client(gateway, lease);

        using var response = await Send(client);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(deliver, text.Contains("data: [DONE]", StringComparison.Ordinal));
        Assert.Equal(!deliver, text.Contains("event: error", StringComparison.Ordinal));
        var status = gateway.GetStatus(lease);
        Assert.Equal(HarnessBudgetState.UsageUnknown, status.State);
        Assert.Equal(deliver, status.HasCompletedReplyWithUnknownUsage);
        Assert.Equal(0, status.PendingReservationTokens);
        Assert.Null(status.ActualUsage);
        Assert.True(status.UncertainReservedTokens > 0);

        using var retry = await Send(client, "ses_next", "msg_next");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, retry.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task ResponsesRequiresCompletedAssistantTextAndRejectsToolsInTheSameRound(bool streaming, bool hasTool, bool deliver)
    {
        var responseJson = "{\"status\":\"completed\",\"error\":null,\"usage\":null,\"output\":[{\"type\":\"reasoning\"}," +
            "{\"type\":\"message\",\"role\":\"assistant\",\"status\":\"completed\",\"content\":[{\"type\":\"output_text\",\"text\":\"合成回答\"}]}" +
            (hasTool && !streaming ? ",{\"type\":\"function_call\"}" : "") + "]}";
        var events = (hasTool ? "data: {\"type\":\"response.output_item.done\",\"item\":{\"type\":\"function_call\"}}\n\n" : "") +
            "data: {\"type\":\"response.completed\",\"response\":" + responseJson + "}\n\n";
        var handler = new SyntheticHandler((_, _) => Task.FromResult(streaming ? Sse(events) : new(HttpStatusCode.OK)
        { Content = new StringContent(responseJson, Encoding.UTF8, "application/json") }));
        await using var gateway = Gateway(handler, provider: "codex");
        var lease = gateway.BeginRootQuestion(Binding(provider: "codex"), true);
        await gateway.StartAsync(); using var client = Client(gateway, lease);

        using var response = await Send(client, path: "responses", body: "{\"input\":\"question\"}");
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(deliver, body.Contains("合成回答", StringComparison.Ordinal));
        Assert.Equal(deliver, gateway.GetStatus(lease).HasCompletedReplyWithUnknownUsage);
        Assert.Equal(HarnessBudgetState.UsageUnknown, gateway.GetStatus(lease).State);
        Assert.Null(gateway.GetStatus(lease).ActualUsage);
        Assert.Null(gateway.TakeCompleteResponsesReplyWithoutUsage(lease, "ses_root", "msg_other"));
        Assert.Equal(deliver ? "合成回答" : null, gateway.TakeCompleteResponsesReplyWithoutUsage(lease, "ses_root", "msg_root"));
        Assert.Null(gateway.TakeCompleteResponsesReplyWithoutUsage(lease, "ses_root", "msg_root"));
    }

    [Fact]
    public async Task UpstreamErrorsAndRedirectsAreNotRetriedOrExposed()
    {
        const string secret = "synthetic-key-body-that-must-not-leak";
        var handler = new SyntheticHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
        { Content = new StringContent(secret), Headers = { Location = new Uri("https://synthetic.invalid/redirect") } }));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync(); using var client = Client(gateway, lease);
        using var rejected = await Send(client);
        Assert.Equal(HttpStatusCode.BadGateway, rejected.StatusCode);
        Assert.DoesNotContain(secret, await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HarnessBudgetState.UsageUnknown, gateway.GetStatus(lease).State);
        using var retry = await Send(client);
        Assert.Equal((HttpStatusCode)422, retry.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ProviderSseErrorsAreSanitizedBeforeTheyCanExposeInputOrKeys()
    {
        const string privateText = "synthetic-private-provider-error";
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse("data: {\"error\":{\"message\":\"" + privateText + "\"}}\n\n")));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync(); using var client = Client(gateway, lease);
        using var response = await Send(client);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("event: error", text, StringComparison.Ordinal);
        Assert.DoesNotContain(privateText, text, StringComparison.Ordinal);
        Assert.Equal(HarnessBudgetState.UsageUnknown, gateway.GetStatus(lease).State);
    }

    [Theory]
    [InlineData(401, "qwen_authentication_failed")]
    [InlineData(403, "qwen_access_denied")]
    [InlineData(429, "qwen_rate_limited")]
    public async Task QwenRejectionPreservesItsCauseAndUsageProtection(int statusCode, string expected)
    {
        var handler = new SyntheticHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode)
        { Content = new StringContent("synthetic-private-error-body") }));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync();
        using var client = Client(gateway, lease);
        using var response = await Send(client);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(expected, body, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-private-error-body", body, StringComparison.Ordinal);
        var status = gateway.GetStatus(lease);
        Assert.Equal(expected, status.ProviderFailureCode);
        Assert.Equal(HarnessBudgetState.UsageUnknown, status.State);
        using var retry = await Send(client);
        Assert.Equal((HttpStatusCode)422, retry.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task AuthenticationAndExactOriginAreRequiredWithoutLookingUpCredentials()
    {
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse(ChatEvents())));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync(); using var client = Client(gateway, lease);
        using var unknown = await Send(client, message: "not_registered");
        Assert.Equal(HttpStatusCode.Forbidden, unknown.StatusCode);
        using var noHeader = new HttpRequestMessage(HttpMethod.Post, "chat/completions") { Content = new StringContent(Body) };
        using var noOrigin = await client.SendAsync(noHeader);
        Assert.Equal(HttpStatusCode.Forbidden, noOrigin.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "wrong-synthetic-token");
        using var wrongKey = await Send(client);
        Assert.Equal(HttpStatusCode.Forbidden, wrongKey.StatusCode);
        Assert.Equal(0, handler.Calls);
        Assert.Equal(0, gateway.GetStatus(lease).StartedRequests);
    }

    [Fact]
    public async Task AHostDelegateCannotChangeTheApprovedProviderDestination()
    {
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse(ChatEvents())));
        await using var gateway = new HarnessProviderGateway(new(_ => true), (_, _) =>
            new(new Uri("https://synthetic.invalid/not-approved"), UpstreamKey), Dummy, handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync(); using var client = Client(gateway, lease);
        using var response = await Send(client);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, handler.Calls);
        Assert.Equal(0, gateway.GetStatus(lease).StartedRequests);
        Assert.Equal(0, gateway.GetStatus(lease).PendingReservationTokens);
    }

    [Fact]
    public async Task RevokedQuestionRetainsItsOriginsWhileAnUpstreamIsStillUnwinding()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new SyntheticHandler(async (_, _) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return Sse(ChatEvents());
        });
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync();
        using var client = Client(gateway, lease);
        var pending = Send(client);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            gateway.RevokeQuestion(lease);
            Assert.Throws<InvalidOperationException>(() => gateway.BeginRootQuestion(Binding(), true));
            using var late = await Send(client);
            Assert.Equal((HttpStatusCode)422, late.StatusCode);
            Assert.Equal(1, handler.Calls);
        }
        finally { release.TrySetResult(); }
        using var canceled = await pending;
        Assert.NotEqual(HttpStatusCode.OK, canceled.StatusCode);
    }

    [Fact]
    public async Task RevokeCancelsAnInFlightCallAndItsQueuedAliases()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new SyntheticHandler(async (_, token) =>
        { started.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); return Sse(ChatEvents()); });
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        gateway.Register("ses_child", "msg_child", lease);
        await gateway.StartAsync(); using var client = Client(gateway, lease);
        var pending = Send(client);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queued = Send(client, "ses_child", "msg_child");
        gateway.RevokeScope(Scope);
        using var canceled = await pending;
        using var denied = await queued;
        Assert.Equal(HarnessBudgetState.Revoked, gateway.GetStatus(lease).State);
        Assert.True(gateway.GetStatus(lease).UncertainReservedTokens > 0);
        Assert.Equal(1, handler.Calls);
        Assert.NotEqual(HttpStatusCode.OK, canceled.StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, denied.StatusCode);
    }

    [Fact]
    public async Task ModelsAreLocalOnlyAndChunkedBodiesAreBoundedAndSupported()
    {
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse(ChatEvents())));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync(); using var client = Client(gateway, lease);
        var models = await client.GetStringAsync("models");
        Assert.Contains("qwen3.8-max", models, StringComparison.Ordinal);
        Assert.Equal(0, handler.Calls);
        using var request = Request();
        request.Content = new ChunkedBody(Encoding.UTF8.GetBytes(Body));
        using var response = await client.SendAsync(request);
        Assert.Contains("[DONE]", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(8192, false)]
    [InlineData(8192, true)]
    public async Task BufferedRequestReadsPreserveHeadersAndBodyAcrossReadBoundaries(int readSize, bool chunked)
    {
        var framing = chunked ? "Transfer-Encoding: chunked" : "Content-Length: 5";
        var body = chunked ? "2\r\nab\r\n3\r\ncde\r\n0\r\n\r\n" : "abcde";
        var padding = new string('a', 8190);
        var wire = Encoding.ASCII.GetBytes($"POST /v1/fixture HTTP/1.1\r\nX-Padding: {padding}\r\n{framing}\r\n\r\n{body}");
        using var stream = new SegmentedReadStream(wire, readSize);

        var request = await HarnessProviderGateway.ReadRequestAsync(stream, CancellationToken.None);

        Assert.Equal("POST", request.Method);
        Assert.Equal("/v1/fixture", request.Path);
        Assert.Equal(padding, request.Headers["X-Padding"]);
        Assert.Equal("abcde", Encoding.ASCII.GetString(request.Body));
    }

    [Theory]
    [InlineData("GET /v1/models HTTP/1.1\r\n\r\n")]
    [InlineData("POST /v1/fixture HTTP/1.1\r\nContent-Length: 3\r\n\r\nabc")]
    [InlineData("POST /v1/fixture HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabc\r\n0\r\n\r\n")]
    public async Task BufferedRequestRejectsDataAlreadyReadPastTheRequestBoundary(string request)
    {
        var bytes = Encoding.ASCII.GetBytes(request + "x");
        using var sameRead = new SegmentedReadStream(bytes, bytes.Length);

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            HarnessProviderGateway.ReadRequestAsync(sameRead, CancellationToken.None));
        Assert.Equal("Provider gateway rejected the operation.", error.Message);
        Assert.Equal(bytes.Length, sameRead.Position);

        using var separateRead = new SegmentedReadStream(bytes, bytes.Length - 1);
        await HarnessProviderGateway.ReadRequestAsync(separateRead, CancellationToken.None);
        Assert.Equal((int)'x', separateRead.ReadByte());
    }

    [Fact]
    public async Task BufferedHeadersStillRejectOversizedRequestsBeforeForwarding()
    {
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse(ChatEvents())));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync();
        using var client = Client(gateway, lease);
        using var request = Request();
        request.Headers.Add("X-Padding", new string('a', 32 * 1024));

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestHeaderFieldsTooLarge, response.StatusCode);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(HarnessProviderRequestKind.ChatCompletions, false)]
    [InlineData(HarnessProviderRequestKind.ChatCompletions, true)]
    [InlineData(HarnessProviderRequestKind.Responses, false)]
    [InlineData(HarnessProviderRequestKind.Responses, true)]
    public async Task TextOnlyRepairOriginCannotUseRootToolsOrImagesOrBeUpgraded(
        HarnessProviderRequestKind kind, bool image)
    {
        byte[] imageBytes = [1, 2, 3, 4, 5];
        var imageHash = Convert.ToHexString(SHA256.HashData(imageBytes));
        var binding = new HarnessQuestionBinding("ses_root", "msg_root", Scope, "qwen", "qwen3.8-max", "low",
            ["qq_read"], maximumOutputTokens: 128,
            authorizedImageTokenBounds: new Dictionary<string, long> { [imageHash] = 512 });
        var handler = new SyntheticHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(kind == HarnessProviderRequestKind.ChatCompletions
                ? """{"choices":[{"finish_reason":"stop"}],"usage":{"prompt_tokens":100,"completion_tokens":10,"total_tokens":110}}"""
                : """{"status":"completed","usage":{"input_tokens":100,"output_tokens":10,"total_tokens":110}}""",
                Encoding.UTF8, "application/json")
        }));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(binding, true);
        gateway.RegisterAlias(lease, "ses_repair", "msg_repair", textOnly: true);
        // Registration is immutable: the public alias API cannot restore the root's capabilities.
        Assert.Throws<InvalidOperationException>(() => gateway.Register("ses_repair", "msg_repair", lease));
        gateway.RegisterAlias(lease, "ses_repair", "msg_repair", textOnly: true);
        await gateway.StartAsync();
        using var client = Client(gateway, lease);
        var path = kind == HarnessProviderRequestKind.ChatCompletions ? "chat/completions" : "responses";
        var privilegedBody = RepairCapabilityBody(kind, image, imageBytes);

        using var original = await Send(client, path: path, body: privilegedBody);
        _ = await original.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, original.StatusCode);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(110, gateway.GetStatus(lease).ActualTotalTokens);

        using var denied = await Send(client, "ses_repair", "msg_repair", path, privilegedBody);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.Contains(image ? "harness_image_not_authorized" : "harness_tool_not_authorized",
            await denied.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, gateway.GetStatus(lease).StartedRequests);
        Assert.Equal(110, gateway.GetStatus(lease).ActualTotalTokens);
        Assert.Equal(0, gateway.GetStatus(lease).PendingReservationTokens);
        Assert.Equal(HarnessBudgetState.Open, gateway.GetStatus(lease).State);

        // A denied capability neither opens a new budget nor blocks valid text correction.
        using var correction = await Send(client, "ses_repair", "msg_repair", path,
            kind == HarnessProviderRequestKind.ChatCompletions ? Body : """{"input":"synthetic correction"}""");
        _ = await correction.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, correction.StatusCode);
        Assert.Equal(220, gateway.GetStatus(lease).ActualTotalTokens);
        using var originalAgain = await Send(client, path: path, body: privilegedBody);
        _ = await originalAgain.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, originalAgain.StatusCode);
        Assert.Equal(3, handler.Calls);
        Assert.Equal(3, gateway.GetStatus(lease).StartedRequests);
        Assert.Equal(3, gateway.GetStatus(lease).UsageReportedRequests);
        Assert.Equal(330, gateway.GetStatus(lease).ActualTotalTokens);
        Assert.Same(binding, lease.Binding);
        Assert.Contains("qq_read", lease.Binding.AllowedToolNames);
        Assert.Equal(512, lease.Binding.AuthorizedImageTokenBounds[imageHash]);
    }

    [Fact]
    public async Task TextOnlyRepairChargesTheRootAllowanceAndCannotResetAnExhaustedBudget()
    {
        var captured = HarnessProviderRequestPolicy.Capture(Binding(), HarnessProviderRequestKind.ChatCompletions,
            Encoding.UTF8.GetBytes(Body), providerAllowed: true);
        // Both requests have exactly the same text framing. Two 110-token completions leave
        // less than one further reservation, despite that request using the other origin.
        var reservation = captured.InputReservationTokens + captured.MaximumOutputTokens;
        var binding = new HarnessQuestionBinding("ses_root", "msg_root", Scope, "qwen", "qwen3.8-max", "low",
            [], tokenLimit: reservation + 150, maximumOutputTokens: 128);
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse(ChatEvents())));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(binding, true);
        gateway.RegisterAlias(lease, "ses_repair", "msg_repair", textOnly: true);
        await gateway.StartAsync();
        using var client = Client(gateway, lease);

        using var original = await Send(client);
        _ = await original.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, original.StatusCode);
        using var correction = await Send(client, "ses_repair", "msg_repair");
        _ = await correction.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, correction.StatusCode);
        Assert.Equal(220, gateway.GetStatus(lease).ActualTotalTokens);
        Assert.Equal(2, gateway.GetStatus(lease).UsageReportedRequests);

        using var blocked = await Send(client, "ses_repair", "msg_repair");
        Assert.Equal((HttpStatusCode)422, blocked.StatusCode);
        Assert.Contains("harness_budget_exceeded", await blocked.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HarnessBudgetState.BudgetExceeded, gateway.GetStatus(lease).State);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(2, gateway.GetStatus(lease).StartedRequests);
        Assert.Equal(220, gateway.GetStatus(lease).ActualTotalTokens);
        Assert.Equal(binding.TokenLimit, gateway.GetStatus(lease).TokenLimit);
        Assert.Throws<InvalidOperationException>(() => gateway.RegisterAlias(lease, "ses_new_repair", "msg_new_repair", textOnly: true));
        using var rootAfterLimit = await Send(client);
        Assert.Equal((HttpStatusCode)422, rootAfterLimit.StatusCode);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task UnauthenticatedRequestWithLargeContentLengthIsRejectedBeforeBodyIsRead()
    {
        var handler = new SyntheticHandler((_, _) => throw new InvalidOperationException("Upstream should not run."));
        await using var gateway = Gateway(handler);
        await gateway.StartAsync();
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(System.Net.IPAddress.Loopback, gateway.BaseUri.Port);
        await using var stream = tcp.GetStream();
        // Send ONLY headers with an invalid Bearer token and a large Content-Length (zero body bytes sent).
        var headers =
            $"POST /v1/models HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{gateway.BaseUri.Port}\r\n" +
            $"Authorization: Bearer wrong-token\r\n" +
            $"Content-Length: 4194304\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
        await stream.FlushAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var responseText = await reader.ReadToEndAsync(cts.Token);
        Assert.Contains("403", responseText, StringComparison.Ordinal);
        Assert.Contains("harness_authentication_failed", responseText, StringComparison.Ordinal);
        Assert.Equal(0, handler.Calls);
    }

    private static string RepairCapabilityBody(HarnessProviderRequestKind kind, bool image, byte[] imageBytes)
    {
        if (image)
        {
            var uri = "data:image/png;base64," + Convert.ToBase64String(imageBytes);
            return kind == HarnessProviderRequestKind.ChatCompletions
                ? JsonSerializer.Serialize(new { messages = new[] { new { role = "user", content = new[] {
                    new { type = "image_url", image_url = new { url = uri } } } } } })
                : JsonSerializer.Serialize(new { input = new[] { new { role = "user", content = new[] {
                    new { type = "input_image", image_url = uri } } } } });
        }
        return kind == HarnessProviderRequestKind.ChatCompletions
            ? """{"messages":[{"role":"user","content":"synthetic question"}],"tools":[{"type":"function","function":{"name":"qq_read","parameters":{"type":"object","properties":{}}}}]}"""
            : """{"input":"synthetic question","tools":[{"type":"function","name":"qq_read","parameters":{"type":"object","properties":{}}}]}""";
    }

    private const string Body = "{\"model\":\"untrusted-selection\",\"messages\":[{\"role\":\"user\",\"content\":\"synthetic question\"}]}";
    private static HarnessQuestionBinding Binding(string session = "ses_root", string message = "msg_root", string provider = "qwen", long tokenLimit = 0) =>
        new(session, message, Scope, provider, provider == "qwen" ? "qwen3.8-max" : "gpt-6.1-sol", "low", [], tokenLimit, maximumOutputTokens: 128);
    private static HarnessProviderGateway Gateway(SyntheticHandler handler, string provider = "qwen") => new(new(_ => true),
        (binding, kind) => new(HarnessProviderGateway.GetApprovedEndpoint(binding.Provider, kind), provider == "qwen" ? UpstreamKey : new string('A', 64)), Dummy, handler);
    private static HttpClient Client(HarnessProviderGateway gateway, HarnessQuestionLease lease)
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = gateway.QuestionBaseUri(lease), Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Dummy);
        return client;
    }
    private static HttpRequestMessage Request(string session = "ses_root", string message = "msg_root", string path = "chat/completions", string? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body ?? Body, Encoding.UTF8, "application/json") };
        request.Headers.Add("x-opencode-session-id", session); request.Headers.Add("x-qqai-user-message-id", message);
        return request;
    }
    private static async Task<HttpResponseMessage> Send(HttpClient client, string session = "ses_root", string message = "msg_root", string path = "chat/completions", string? body = null)
    { using var request = Request(session, message, path, body); return await client.SendAsync(request); }
    private static HttpResponseMessage Sse(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };
    private static string ChatEvents() => "data: {\"choices\":[{\"delta\":{\"content\":\"合成回答\"},\"finish_reason\":null}]}\n\n" +
        "data: {\"choices\":[{\"finish_reason\":\"tool_calls\"}]}\n\n" +
        "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":10,\"total_tokens\":110}}\n\n" + "data: [DONE]\n\n";
    private sealed class SyntheticHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        internal int Calls; internal string? Body; internal string? Authorization; internal Uri? Endpoint;
        internal bool HadSidecarHeaders, ConnectionClose;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls); Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Authorization = request.Headers.Authorization?.Parameter; Endpoint = request.RequestUri;
            HadSidecarHeaders = request.Headers.Contains("x-opencode-session-id") || request.Headers.Contains("x-qqai-user-message-id");
            ConnectionClose = request.Headers.ConnectionClose == true;
            return await respond(request, cancellationToken);
        }
    }
    private sealed class ChunkedBody(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(body).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private sealed class SegmentedReadStream(byte[] wire, int readSize) : MemoryStream(wire, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, readSize)], cancellationToken);
    }
}
