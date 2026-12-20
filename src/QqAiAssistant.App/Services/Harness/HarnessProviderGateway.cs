using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App.Services.Harness;

/// <summary>Selected by the trusted host, never by an incoming request.</summary>
public sealed class HarnessProviderGatewayUpstream(Uri endpoint, string apiKey)
{
    public Uri Endpoint { get; } = endpoint;
    public string ApiKey { get; } = apiKey;
    public override string ToString() => "Host-selected model upstream";
}

/// <summary>Loopback provider gateway. Every immutable origin shares its registered root lease.</summary>
public sealed partial class HarnessProviderGateway : IAsyncDisposable
{
    private sealed class RootQuestion(HarnessQuestionLease lease)
    {
        internal HarnessQuestionLease Lease { get; } = lease;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal HarnessImageMaterialView? Images;
        internal HashSet<Origin> Origins { get; } = [];
        internal int ActiveRequests;
        internal bool Retiring;
        internal bool Canceled;
    }
    private readonly record struct Origin(string SessionId, string UserMessageId);
    private sealed record RegisteredOrigin(RootQuestion Root, bool TextOnly, int? SingleCallOutputTokens, string? ReasoningEffort)
    {
        internal IReadOnlyList<HarnessFullReadImagePart>? FullReadImages;
        internal bool AllowProviderSizeRecovery;
        internal bool Used;
        internal bool InputSizeRejected;
        internal string? CompleteResponsesReplyWithoutUsage;
    }
    private readonly Func<HarnessQuestionBinding, HarnessProviderRequestKind, HarnessProviderGatewayUpstream> _resolveUpstream;
    private readonly HttpClient _http;
    private readonly byte[] _sidecarToken;
    private readonly TimeSpan _requestTimeout;
    private readonly ConcurrentDictionary<Origin, RegisteredOrigin> _origins = new();
    private readonly ConcurrentDictionary<Guid, RootQuestion> _roots = new();
    private readonly ConcurrentDictionary<int, TcpClient> _clients = new();
    private readonly ConcurrentDictionary<int, Task> _requests = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _lifecycle = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;
    private Uri? _baseUri;
    private int _nextClient;
    private bool _disposed;

    public HarnessProviderGateway(HarnessQuestionBudget budget,
        Func<HarnessQuestionBinding, HarnessProviderRequestKind, HarnessProviderGatewayUpstream> resolveUpstream,
        string sidecarBearerToken, HttpMessageHandler? testHandler = null, TimeSpan? requestTimeout = null)
    {
        Budget = budget ?? throw new ArgumentNullException(nameof(budget));
        _resolveUpstream = resolveUpstream ?? throw new ArgumentNullException(nameof(resolveUpstream));
        if (sidecarBearerToken is not { Length: >= 16 and <= 256 } || sidecarBearerToken.Any(c => c is < '!' or > '~'))
            throw new ArgumentException("Invalid sidecar authentication token.", nameof(sidecarBearerToken));
        _sidecarToken = Encoding.ASCII.GetBytes(sidecarBearerToken);
        _requestTimeout = requestTimeout ?? LocalAi.LocalAiClient.DefaultRequestTimeout;
        if (_requestTimeout < TimeSpan.FromMilliseconds(50) || _requestTimeout > TimeSpan.FromMinutes(30))
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        _http = new HttpClient(testHandler ?? new SocketsHttpHandler
        {
            // The system proxy applies to a service abroad; loopback (the local Codex proxy) bypasses it.
            UseProxy = true, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(10), MaxConnectionsPerServer = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        }, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public HarnessProviderGateway(Func<Guid, bool> scopeIsActive, Func<string?> readQwenApiKey,
        Func<string?> readLocalProxyClientKey, string sidecarBearerToken, HttpMessageHandler? testHandler = null,
        TimeSpan? requestTimeout = null, Func<string?>? readQwenTokenPlanKey = null)
        : this(new HarnessQuestionBudget(scopeIsActive), (binding, kind) => new(
            GetApprovedEndpoint(binding.Provider, kind, binding.Model),
            (binding.Provider == "qwen"
                ? binding.Model == QwenAiDefaults.TokenPlanModelId ? readQwenTokenPlanKey?.Invoke() : readQwenApiKey()
                : readLocalProxyClientKey()) ?? string.Empty),
            sidecarBearerToken, testHandler, requestTimeout)
    { ArgumentNullException.ThrowIfNull(readQwenApiKey); ArgumentNullException.ThrowIfNull(readLocalProxyClientKey); }

    public HarnessQuestionBudget Budget { get; }
    public Uri BaseUri => _baseUri ?? throw new InvalidOperationException("Provider gateway is not running.");
    public Uri QuestionBaseUri(HarnessQuestionLease lease) => new(BaseUri, lease.Id.ToString("N") + "/");
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is not null) return Task.CompletedTask;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(32);
            _baseUri = new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1/");
            _acceptLoop = AcceptAsync(_listener, _shutdown.Token);
            return Task.CompletedTask;
        }
    }

    public HarnessQuestionLease BeginRootQuestion(HarnessQuestionBinding binding, bool providerAllowed) => RegisterQuestion(binding, providerAllowed);
    public HarnessQuestionLease RegisterQuestion(HarnessQuestionBinding binding, bool providerAllowed)
    {
        _ = GetApprovedEndpoint(binding.Provider, HarnessProviderRequestKind.ChatCompletions);
        var lease = Budget.BeginQuestion(binding, providerAllowed);
        try { Register(binding.SessionId, binding.UserMessageId, lease); return lease; }
        catch { Budget.Revoke(lease); throw; }
    }
    public void RegisterAlias(HarnessQuestionLease lease, string sessionId, string userMessageId) => Register(sessionId, userMessageId, lease);
    internal void RegisterAlias(HarnessQuestionLease lease, string sessionId, string userMessageId, bool textOnly,
        int? singleCallOutputTokens = null, bool allowProviderSizeRecovery = false,
        IReadOnlyList<HarnessFullReadImagePart>? fullReadImages = null, string? reasoningEffort = null) =>
        Register(sessionId, userMessageId, lease, textOnly, singleCallOutputTokens, allowProviderSizeRecovery, fullReadImages, reasoningEffort);
    public void Register(string sessionId, string userMessageId, HarnessQuestionLease lease) =>
        Register(sessionId, userMessageId, lease, textOnly: false);
    private void Register(string sessionId, string userMessageId, HarnessQuestionLease lease, bool textOnly,
        int? singleCallOutputTokens = null, bool allowProviderSizeRecovery = false,
        IReadOnlyList<HarnessFullReadImagePart>? fullReadImages = null, string? reasoningEffort = null)
    {
        if (!HarnessQuestionBinding.Identifier(sessionId) || !HarnessQuestionBinding.Identifier(userMessageId))
            throw new ArgumentException("Invalid sidecar origin.");
        if (singleCallOutputTokens is { } cap && (!textOnly || cap < 1 || cap > lease.Binding.MaximumOutputTokens))
            throw new ArgumentOutOfRangeException(nameof(singleCallOutputTokens));
        if (textOnly && fullReadImages is { Count: > 0 }) throw new ArgumentException("Text-only origin cannot carry images.", nameof(fullReadImages));
        if (reasoningEffort is not null && (!textOnly || reasoningEffort is not ("none" or "low")))
            throw new ArgumentOutOfRangeException(nameof(reasoningEffort));
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Budget.GetStatus(lease).State != HarnessBudgetState.Open) throw new InvalidOperationException("Question lease is closed.");
            _ = GetApprovedEndpoint(lease.Binding.Provider, HarnessProviderRequestKind.ChatCompletions);
            var origin = new Origin(sessionId, userMessageId);
            if (_origins.TryGetValue(origin, out var previous))
            {
                if (!ReferenceEquals(previous.Root.Lease, lease) || previous.TextOnly != textOnly ||
                    previous.SingleCallOutputTokens != singleCallOutputTokens || previous.ReasoningEffort != reasoningEffort ||
                    previous.AllowProviderSizeRecovery != allowProviderSizeRecovery ||
                    !ReferenceEquals(previous.FullReadImages, fullReadImages))
                    throw new InvalidOperationException("Sidecar origin is already registered.");
                return;
            }
            if (_roots.Count >= 4096 && !_roots.ContainsKey(lease.Id) || _origins.Count >= 32768)
                throw new InvalidOperationException("Provider gateway registration limit reached.");
            var root = _roots.GetOrAdd(lease.Id, _ => new RootQuestion(lease));
            root.Origins.Add(origin);
            _origins[origin] = new(root, textOnly, singleCallOutputTokens, reasoningEffort)
            {
                AllowProviderSizeRecovery = allowProviderSizeRecovery,
                FullReadImages = fullReadImages
            };
        }
    }
    internal void UnregisterAlias(HarnessQuestionLease lease, string sessionId, string userMessageId)
    {
        lock (_lifecycle)
        {
            var originId = new Origin(sessionId, userMessageId);
            if (_origins.TryGetValue(originId, out var origin) && ReferenceEquals(origin.Root.Lease, lease))
            {
                _origins.TryRemove(originId, out _);
                origin.Root.Origins.Remove(originId);
            }
        }
    }
    public HarnessQuestionBudgetStatus GetStatus(HarnessQuestionLease lease) => Budget.GetStatus(lease);
    internal bool WasInputSizeRejected(HarnessQuestionLease lease, string sessionId, string userMessageId)
    {
        lock (_lifecycle)
            return _origins.TryGetValue(new(sessionId, userMessageId), out var origin) &&
                ReferenceEquals(origin.Root.Lease, lease) && origin.InputSizeRejected;
    }
    internal string? TakeCompleteResponsesReplyWithoutUsage(HarnessQuestionLease lease, string sessionId, string userMessageId)
    {
        lock (_lifecycle)
        {
            if (!_origins.TryGetValue(new(sessionId, userMessageId), out var origin) || !ReferenceEquals(origin.Root.Lease, lease))
                return null;
            return Interlocked.Exchange(ref origin.CompleteResponsesReplyWithoutUsage, null);
        }
    }
    internal void SetImageMaterials(HarnessQuestionLease lease, HarnessImageMaterialView? images)
    {
        lock (_lifecycle)
        {
            if (_roots.TryGetValue(lease.Id, out var root) && ReferenceEquals(root.Lease, lease)) root.Images = images;
            else if (images is not null) throw new InvalidOperationException("Question image owner is unavailable.");
        }
    }
    public void CompleteQuestion(HarnessQuestionLease lease)
    { Budget.CompleteQuestion(lease); Retire(lease); }
    public void RevokeQuestion(HarnessQuestionLease lease)
    { Budget.Revoke(lease); Retire(lease); }

    private void Retire(HarnessQuestionLease lease)
    {
        RootQuestion root;
        lock (_lifecycle)
        {
            if (!_roots.TryGetValue(lease.Id, out root!) || root.Retiring) return;
            root.Retiring = true;
        }
        try { root.Cancellation.Cancel(); }
        finally
        {
            lock (_lifecycle)
            {
                root.Canceled = true;
                ReleaseIfIdle(root);
            }
        }
    }

    // Called under the lifecycle lock. A canceled upstream can still be unwinding or writing its terminal response.
    private void ReleaseIfIdle(RootQuestion root)
    {
        if (!root.Canceled || root.ActiveRequests != 0) return;
        foreach (var origin in root.Origins) _origins.TryRemove(origin, out _);
        _roots.TryRemove(root.Lease.Id, out _);
        root.Images = null;
        root.Cancellation.Dispose();
    }
    public void RevokeScope(Guid scopeGeneration)
    { foreach (var root in _roots.Values) if (root.Lease.Binding.ScopeGeneration == scopeGeneration) RevokeQuestion(root.Lease); }

    private async Task AcceptAsync(TcpListener listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                if (_clients.Count >= 32) { client.Dispose(); continue; }
                client.NoDelay = true;
                var id = Interlocked.Increment(ref _nextClient);
                _clients[id] = client;
                var request = HandleAsync(client, token);
                _requests[id] = request;
                _ = ObserveAsync(id, request);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }
    private async Task ObserveAsync(int id, Task request)
    {
        try { await request.ConfigureAwait(false); } catch { }
        finally { _clients.TryRemove(id, out _); _requests.TryRemove(id, out _); }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken shutdown)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown))
        {
            timeout.CancelAfter(_requestTimeout);
            var stream = client.GetStream();
            var streaming = false;
            RootQuestion? activeRoot = null;
            RegisteredOrigin? activeOrigin = null;
            try
            {
                var request = await ReadRequestAsync(stream, timeout.Token,
                    validateHeaders: (_, _, headers) => AuthenticateHeaders(headers)).ConfigureAwait(false);
                var path = request.Path.Split('/', 3, StringSplitOptions.RemoveEmptyEntries);
                var questionId = Guid.Empty;
                var scoped = path.Length == 3 && path[0] == "v1" && Guid.TryParseExact(path[1], "N", out questionId);
                if (request.Method == "GET" && (request.Path == "/v1/models" || scoped && path[2] == "models"))
                {
                    var models = _roots.Values.Where(registered => (!scoped || registered.Lease.Id == questionId) &&
                            Budget.GetStatus(registered.Lease).State == HarnessBudgetState.Open)
                        .Select(registered => registered.Lease.Binding.Model).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
                    var body = JsonSerializer.SerializeToUtf8Bytes(new { @object = "list", data = models.Select(id => new { id, @object = "model", owned_by = "local-approved" }) });
                    await WriteJsonAsync(stream, 200, body, timeout.Token).ConfigureAwait(false);
                    return;
                }
                if (request.Method != "POST" || !scoped) throw new GatewayFailure("harness_route_denied", 404);
                var kind = path[2] switch
                {
                    "chat/completions" => HarnessProviderRequestKind.ChatCompletions,
                    "responses" => HarnessProviderRequestKind.Responses,
                    _ => throw new GatewayFailure("harness_route_denied", 404)
                };
                if (!request.Headers.TryGetValue("x-opencode-session-id", out var session) ||
                    !request.Headers.TryGetValue("x-qqai-user-message-id", out var message))
                    throw new GatewayFailure("harness_origin_not_registered", 403);
                RegisteredOrigin origin;
                RootQuestion root;
                lock (_lifecycle)
                {
                    if (!_roots.TryGetValue(questionId, out root!) || root.Retiring)
                        throw new GatewayFailure("harness_question_closed", 422);
                    if (!_origins.TryGetValue(new(session, message), out origin!) || !ReferenceEquals(origin.Root, root))
                        throw new GatewayFailure("harness_origin_not_registered", 403);
                    if (origin.AllowProviderSizeRecovery && origin.InputSizeRejected)
                        throw new GatewayFailure("harness_request_too_large", 413);
                    if (origin.SingleCallOutputTokens.HasValue)
                    {
                        if (origin.Used) throw new GatewayFailure("harness_duplicate_call", 422);
                        origin.Used = true;
                    }
                    root.ActiveRequests++;
                    activeRoot = root;
                    activeOrigin = origin;
                }
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, root.Cancellation.Token);
                var token = operation.Token;
                var disconnected = MonitorDisconnectAsync(stream, operation);
                try
                {
                    var callId = request.Headers.TryGetValue("x-qqai-call-id", out var supplied) ? supplied : Guid.NewGuid().ToString("N");
                    var visual = origin.TextOnly ? null : root.Images;
                    await using var call = await Budget.BeginCallWithImagesAsync(root.Lease, callId, kind, request.Body,
                        visual?.Capture() ?? [], token, origin.TextOnly, origin.SingleCallOutputTokens, origin.FullReadImages,
                        estimateTextTokens: origin.AllowProviderSizeRecovery, reasoningEffort: origin.ReasoningEffort).ConfigureAwait(false);
                    var upstream = Resolve(root.Lease.Binding, kind);
                    using var forward = new HttpRequestMessage(HttpMethod.Post, upstream.Endpoint)
                    {
                        Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                        Content = call.Request.CreateHttpContent()
                    };
                    forward.Headers.Authorization = new AuthenticationHeaderValue("Bearer", upstream.ApiKey);
                    forward.Headers.Accept.Add(new("text/event-stream"));
                    call.MarkSent();
                    using var response = await _http.SendAsync(forward, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        if (origin.AllowProviderSizeRecovery && await IsProviderInputRejectedAsync(response, token).ConfigureAwait(false))
                        {
                            lock (_lifecycle) origin.InputSizeRejected = true;
                            call.RejectedByProvider();
                            throw new GatewayFailure("harness_request_too_large", 413);
                        }
                        var code = root.Lease.Binding.Provider == "qwen" ? (int)response.StatusCode switch
                        {
                            401 => "qwen_authentication_failed",
                            403 => "qwen_access_denied",
                            402 or 429 => "qwen_rate_limited",
                            _ => "harness_upstream_rejected"
                        } : "harness_upstream_rejected";
                        lock (root.Lease.Sync) root.Lease.ProviderFailureCode = code;
                        throw new GatewayFailure(code, 502);
                    }
                    visual?.MarkDelivered(call.Request.InjectedImageIds);
                    if (response.Content.Headers.ContentEncoding.Count != 0) throw new GatewayFailure("harness_upstream_format", 502);
                    var media = response.Content.Headers.ContentType?.MediaType;
                    await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    if (media == "text/event-stream")
                    {
                        await WriteHeadersAsync(stream, 200, "text/event-stream", null, token).ConfigureAwait(false);
                        streaming = true;
                        await ForwardEventsAsync(input, stream, kind, call,
                            text => Volatile.Write(ref origin.CompleteResponsesReplyWithoutUsage, text), token).ConfigureAwait(false);
                    }
                    else if (media == "application/json")
                    {
                        var body = await ReadBoundedAsync(input, MaximumResponseBytes, token).ConfigureAwait(false);
                        using var json = JsonDocument.Parse(body);
                        if (kind == HarnessProviderRequestKind.Responses ? HasNonNullField(json.RootElement, "error") :
                            json.RootElement.TryGetProperty("error", out _))
                            throw new GatewayFailure("harness_upstream_rejected", 502);
                        var usage = ReadUsage(json.RootElement, kind, out var invalidUsage);
                        var usageAbsent = usage is null && !invalidUsage && root.Lease.Binding.TokenLimit == 0;
                        var responsesReply = usageAbsent && kind == HarnessProviderRequestKind.Responses
                            ? ReadFinalResponsesReply(json.RootElement) : null;
                        call.Complete(usage, responsesReply is not null ||
                            usageAbsent && kind == HarnessProviderRequestKind.ChatCompletions && IsFinalChatJsonReply(json.RootElement));
                        if (responsesReply is not null) Volatile.Write(ref origin.CompleteResponsesReplyWithoutUsage, responsesReply);
                        await WriteJsonAsync(stream, 200, body, token).ConfigureAwait(false);
                    }
                    else throw new GatewayFailure("harness_upstream_format", 502);
                }
                finally
                {
                    await operation.CancelAsync().ConfigureAwait(false);
                    try { await disconnected.ConfigureAwait(false); } catch (OperationCanceledException) { }
                }
            }
            catch (Exception exception)
            {
                // The request policy rejects these before forwarding upstream. Record the
                // origin because the sidecar may replace the gateway error with a generic one.
                if (activeOrigin is not null && exception is HarnessProviderRequestException
                    { Code: "harness_context_window_exceeded" or "harness_request_too_large" })
                    lock (_lifecycle) activeOrigin.InputSizeRejected = true;
                var (code, status) = exception switch
                {
                    HarnessQuestionBudgetException failure => (failure.Code, 422),
                    HarnessProviderRequestException failure => (failure.Code, 400),
                    GatewayFailure failure => (failure.Code, failure.Status),
                    OperationCanceledException => ("harness_request_canceled", 422),
                    _ => ("harness_upstream_unavailable", 502)
                };
                using var errorTimeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
                errorTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                try { await WriteErrorAsync(stream, status, code, streaming, errorTimeout.Token).ConfigureAwait(false); }
                catch (Exception failure) when (failure is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
            }
            finally
            {
                if (activeRoot is not null)
                {
                    lock (_lifecycle)
                    {
                        activeRoot.ActiveRequests--;
                        ReleaseIfIdle(activeRoot);
                    }
                }
            }
        }
    }

    private static async Task<bool> IsProviderInputRejectedAsync(HttpResponseMessage response, CancellationToken token)
    {
        if ((int)response.StatusCode == 413) return true;
        if ((int)response.StatusCode is not (400 or 422) ||
            response.Content.Headers.ContentType?.MediaType != "application/json") return false;
        const int maximumErrorBytes = 16 * 1024;
        if (response.Content.Headers.ContentLength > maximumErrorBytes) return false;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var error = JsonDocument.Parse(await ReadBoundedAsync(stream, maximumErrorBytes, token).ConfigureAwait(false));
            if (error.RootElement.ValueKind != JsonValueKind.Object) return false;
            var details = error.RootElement.TryGetProperty("error", out var nested) ? nested : error.RootElement;
            if (details.ValueKind != JsonValueKind.Object ||
                !details.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.String) return false;
            var name = code.GetString();
            if (name is "context_length_exceeded" or "request_too_large" or "image_size_exceeded" or
                "image_file_size_exceeded" or "image_count_exceeded")
                return true;
            // Bailian also uses a general validation code with an input-length-specific message.
            if (name is not ("InvalidParameter" or "InternalError.Algo.InvalidParameter" or "invalid_parameter_error") ||
                !details.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.String) return false;
            var errorMessage = message.GetString()!;
            return errorMessage.StartsWith("Range of input length should be [", StringComparison.Ordinal) ||
                errorMessage.StartsWith("Exceeded limit on max bytes per data-uri item", StringComparison.Ordinal) ||
                errorMessage.StartsWith("Multimodal file size is too large", StringComparison.Ordinal);
        }
        catch (Exception error) when (error is JsonException or GatewayFailure or IOException)
        { return false; }
    }

    private HarnessProviderGatewayUpstream Resolve(HarnessQuestionBinding binding, HarnessProviderRequestKind kind)
    {
        if (binding.Provider == "qwen" && binding.Model == QwenAiDefaults.TokenPlanModelId &&
            kind != HarnessProviderRequestKind.ChatCompletions)
            throw new GatewayFailure("harness_route_denied", 404);
        try
        {
            var upstream = _resolveUpstream(binding, kind);
            if (upstream is null || upstream.Endpoint != GetApprovedEndpoint(binding.Provider, kind, binding.Model))
                throw new GatewayFailure("harness_upstream_not_approved", 403);
            var valid = binding.Provider != "qwen"
                ? LocalProxyCredentialStore.IsValidDecodedKey(Encoding.ASCII.GetBytes(upstream.ApiKey ?? string.Empty))
                : binding.Model == QwenAiDefaults.TokenPlanModelId
                    ? QwenProtectedCredentialStore.IsTokenPlanApiKey(upstream.ApiKey)
                    : QwenProtectedCredentialStore.IsWorkspaceApiKey(upstream.ApiKey);
            if (!valid) throw new GatewayFailure("harness_credential_unavailable", 403);
            return upstream;
        }
        catch (GatewayFailure) { throw; }
        catch { throw new GatewayFailure("harness_credential_unavailable", 403); }
    }
    public static Uri GetApprovedEndpoint(string provider, HarnessProviderRequestKind kind, string? model = null)
    {
        var baseUrl = provider switch
        {
            "qwen" when model == QwenAiDefaults.TokenPlanModelId => QwenAiDefaults.TokenPlanBaseEndpoint,
            // The user's API connection; without one the channel is closed.
            "qwen" => ApiConnection.Current?.BaseUri.AbsoluteUri.TrimEnd('/') ??
                throw new ArgumentException("API connection is not configured.", nameof(provider)),
            "codex" => "http://127.0.0.1:8317/v1",
            _ => throw new ArgumentException("Provider channel is not approved.", nameof(provider))
        };
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        return new(baseUrl + (kind == HarnessProviderRequestKind.ChatCompletions ? "/chat/completions" : "/responses"));
    }
    private void AuthenticateHeaders(Dictionary<string, string> headers)
    {
        if (headers.ContainsKey("origin") || !headers.TryGetValue("host", out var host) ||
            host != $"127.0.0.1:{BaseUri.Port}" || !headers.TryGetValue("authorization", out var authorization) ||
            !authorization.StartsWith("Bearer ", StringComparison.Ordinal)) throw new GatewayFailure("harness_authentication_failed", 403);
        var supplied = Encoding.UTF8.GetBytes(authorization[7..]);
        try { if (!CryptographicOperations.FixedTimeEquals(_sidecarToken, supplied)) throw new GatewayFailure("harness_authentication_failed", 403); }
        finally { CryptographicOperations.ZeroMemory(supplied); }
    }
    private static async Task MonitorDisconnectAsync(Stream stream, CancellationTokenSource cancellation)
    {
        try { _ = await stream.ReadAsync(new byte[1], cancellation.Token).ConfigureAwait(false); if (!cancellation.IsCancellationRequested) await cancellation.CancelAsync().ConfigureAwait(false); }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        { if (!cancellation.IsCancellationRequested) await cancellation.CancelAsync().ConfigureAwait(false); }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_lifecycle) { if (_disposed) return; _disposed = true; _shutdown.Cancel(); _listener?.Stop(); }
        foreach (var root in _roots.Values) RevokeQuestion(root.Lease);
        foreach (var client in _clients.Values) client.Dispose();
        if (_acceptLoop is not null) await _acceptLoop.ConfigureAwait(false);
        try { await Task.WhenAll(_requests.Values).ConfigureAwait(false); } catch { }
        _http.Dispose(); _shutdown.Dispose(); CryptographicOperations.ZeroMemory(_sidecarToken);
    }
    private sealed class GatewayFailure(string code, int status) : Exception("Provider gateway rejected the operation.")
    { internal string Code { get; } = code; internal int Status { get; } = status; }
}
