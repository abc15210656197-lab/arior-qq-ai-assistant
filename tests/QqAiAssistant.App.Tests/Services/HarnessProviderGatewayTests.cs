using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.Harness;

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
        using var client = Client(gateway);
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
        using var json = JsonDocument.Parse(handler.Body!);
        Assert.Equal("qwen3.8-max", json.RootElement.GetProperty("model").GetString());
        Assert.Equal(128, json.RootElement.GetProperty("max_completion_tokens").GetInt32());
        Assert.True(json.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.False(json.RootElement.GetProperty("store").GetBoolean());
        Assert.Equal(HarnessBudgetState.Open, gateway.GetStatus(lease).State);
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
        using var client = Client(gateway);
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
        await gateway.StartAsync(); using var client = Client(gateway);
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
        await gateway.StartAsync(); using var client = Client(gateway);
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
        await gateway.StartAsync(); using var client = Client(gateway);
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

    [Fact]
    public async Task UpstreamErrorsAndRedirectsAreNotRetriedOrExposed()
    {
        const string secret = "synthetic-key-body-that-must-not-leak";
        var handler = new SyntheticHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
        { Content = new StringContent(secret), Headers = { Location = new Uri("https://synthetic.invalid/redirect") } }));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync(); using var client = Client(gateway);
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
        await gateway.StartAsync(); using var client = Client(gateway);
        using var response = await Send(client);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("event: error", text, StringComparison.Ordinal);
        Assert.DoesNotContain(privateText, text, StringComparison.Ordinal);
        Assert.Equal(HarnessBudgetState.UsageUnknown, gateway.GetStatus(lease).State);
    }

    [Fact]
    public async Task AuthenticationAndExactOriginAreRequiredWithoutLookingUpCredentials()
    {
        var handler = new SyntheticHandler((_, _) => Task.FromResult(Sse(ChatEvents())));
        await using var gateway = Gateway(handler);
        var lease = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync(); using var client = Client(gateway);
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
        await gateway.StartAsync(); using var client = Client(gateway);
        using var response = await Send(client);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, handler.Calls);
        Assert.Equal(0, gateway.GetStatus(lease).StartedRequests);
        Assert.Equal(0, gateway.GetStatus(lease).PendingReservationTokens);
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
        await gateway.StartAsync(); using var client = Client(gateway);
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
        _ = gateway.BeginRootQuestion(Binding(), true);
        await gateway.StartAsync(); using var client = Client(gateway);
        var models = await client.GetStringAsync("models");
        Assert.Contains("qwen3.8-max", models, StringComparison.Ordinal);
        Assert.Equal(0, handler.Calls);
        using var request = Request();
        request.Content = new ChunkedBody(Encoding.UTF8.GetBytes(Body));
        using var response = await client.SendAsync(request);
        Assert.Contains("[DONE]", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    private const string Body = "{\"model\":\"untrusted-selection\",\"messages\":[{\"role\":\"user\",\"content\":\"synthetic question\"}]}";
    private static HarnessQuestionBinding Binding(string session = "ses_root", string message = "msg_root", string provider = "qwen") =>
        new(session, message, Scope, provider, provider == "qwen" ? "qwen3.8-max" : "gpt-6.1-sol", "low", [], maximumOutputTokens: 128);
    private static HarnessProviderGateway Gateway(SyntheticHandler handler, string provider = "qwen") => new(new(_ => true),
        (binding, kind) => new(HarnessProviderGateway.GetApprovedEndpoint(binding.Provider, kind), provider == "qwen" ? UpstreamKey : new string('A', 64)), Dummy, handler);
    private static HttpClient Client(HarnessProviderGateway gateway)
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = gateway.BaseUri, Timeout = TimeSpan.FromSeconds(15) };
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
        internal int Calls; internal string? Body; internal string? Authorization; internal Uri? Endpoint; internal bool HadSidecarHeaders;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls); Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Authorization = request.Headers.Authorization?.Parameter; Endpoint = request.RequestUri;
            HadSidecarHeaders = request.Headers.Contains("x-opencode-session-id") || request.Headers.Contains("x-qqai-user-message-id");
            return await respond(request, cancellationToken);
        }
    }
    private sealed class ChunkedBody(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(body).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }
}
