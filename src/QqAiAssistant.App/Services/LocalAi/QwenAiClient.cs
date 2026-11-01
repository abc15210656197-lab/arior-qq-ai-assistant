using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Tool-free client for the single approved Aliyun workspace. No endpoint override,
/// credential persistence, automatic retry, provider fallback or billing-setting API.
/// </summary>
public sealed class QwenAiClient : IStreamingLocalAiClient, ILocalAiRequestInputSizer, IDisposable
{
    // SSE repeats its JSON envelope for each token; bound it separately from the
    // assembled answer and from the size of any individual event.
    public const int MaximumStreamingResponseBytes = 4 * 1024 * 1024;
    private static readonly Uri CompletionEndpoint = new(QwenAiDefaults.BaseEndpoint + "/chat/completions");
    private readonly HttpClient _http;
    private readonly Func<string?> _readApiKey;
    private readonly TimeSpan _requestTimeout;
    private readonly QwenWireCachePolicy _wireCache = new();
    private bool _disposed;

    public QwenAiClient(Func<string?> readApiKey, HttpMessageHandler? handler = null,
        TimeSpan? requestTimeout = null)
    {
        _readApiKey = readApiKey ?? throw new ArgumentNullException(nameof(readApiKey));
        _requestTimeout = requestTimeout ?? TimeSpan.FromMinutes(3);
        if (_requestTimeout < TimeSpan.FromMilliseconds(50) || _requestTimeout > TimeSpan.FromMinutes(3))
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        _http = new HttpClient(handler ?? CreateHandler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>
    /// Returns the pinned configuration only. No network request, model discovery,
    /// authentication success or available free quota is implied by this result.
    /// </summary>
    public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        _ = ReadApiKey();
        return Task.FromResult<IReadOnlyList<AiModel>>(Array.AsReadOnly(QwenAiDefaults.ApprovedModelIds.Select(model => new AiModel(model)).ToArray()));
    }

    public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var (citations, payload, _) = PrepareRequest(request, streaming: false);
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_requestTimeout);
        using var message = CreateMessage(payload, streaming: false);
        try
        {
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            ValidateResponseStatus(response);
            if (response.Content.Headers.ContentLength > LocalAiClient.MaximumResponseBytes)
                throw Error("response_too_large");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var read = await input.ReadAsync(buffer.AsMemory(), timeout.Token);
                if (read == 0) break;
                if (output.Length + read > LocalAiClient.MaximumResponseBytes) throw Error("response_too_large");
                output.Write(buffer, 0, read);
            }
            using var document = JsonDocument.Parse(output.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            var completion = AiCompletionParser.Parse(document.RootElement, cancellationToken, Error);
            cancellationToken.ThrowIfCancellationRequested();
            return citations.Restore(completion);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) { throw Error("timeout"); }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            throw Error("connection_failed");
        }
        catch (JsonException) { throw Error("invalid_response"); }
    }

    /// <summary>
    /// One streaming request, never a retry or a non-streaming fallback. Only the final
    /// DONE-terminated and citation-restored response can become a completed answer.
    /// </summary>
    public async Task<AiCompletion> CompleteStreamingAsync(AiRequest request,
        IProgress<AiStreamingProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var (citations, payload, _) = PrepareRequest(request, streaming: true);
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_requestTimeout);
        using var message = CreateMessage(payload, streaming: true);
        try
        {
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            ValidateResponseStatus(response);
            if (response.Content.Headers.ContentLength > MaximumStreamingResponseBytes)
                throw Error("response_too_large");
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream",
                    StringComparison.OrdinalIgnoreCase)) throw Error("unsupported_response");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            var completion = await SseCompletionReader.ReadAsync(input, progress, timeout.Token, Error,
                discardReasoning: ReasoningEffortPolicy.Resolve(true, request.ModelId, request.ReasoningEffort) != "none");
            cancellationToken.ThrowIfCancellationRequested();
            return citations.Restore(completion);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) { throw Error("timeout"); }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            throw Error("connection_failed");
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
        {
            throw Error("invalid_response");
        }
    }

    public long GetInputUtf8ByteUpperBound(AiRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return PrepareRequest(request, streaming: false, enforceInputBudget: false).InputUtf8ByteUpperBound;
    }

    private (CitationAliasTransport Citations, byte[] Payload, long InputUtf8ByteUpperBound) PrepareRequest(
        AiRequest request, bool streaming, bool enforceInputBudget = true)
    {
        var validated = AiRequestPolicy.ValidateAndCapture(request,
            QwenAiDefaults.IsApprovedModel, Error);
        try { validated = validated with { ReasoningEffort = ReasoningEffortPolicy.Resolve(true, validated.ModelId, validated.ReasoningEffort) }; }
        catch (ArgumentException) { throw Error("invalid_input"); }
        var captured = LocalAiRequestSizer.FitConversationTurns(validated, QwenAiDefaults.InputByteBudget, 2048);
        var citations = _wireCache.CreateCitations(captured);
        var wire = LocalAiRequestSizer.FitConversationTurns(AiRequestPolicy.ValidateAndCapture(citations.WireRequest,
            QwenAiDefaults.IsApprovedModel, Error),
            QwenAiDefaults.InputByteBudget, 2048);
        // Use one explicit thinking budget, never pair it with reasoning_effort.
        // Historical thinking is not retained or read on the next call.
        var messages = QwenWireCachePolicy.BuildMessages(wire);
        var inputBytes = QwenWireCachePolicy.InputUtf8ByteUpperBound(messages);
        if (enforceInputBudget && inputBytes > QwenAiDefaults.InputByteBudget) throw Error("input_too_large");
        var maximumOutputTokens = Math.Min(wire.MaximumOutputTokens ?? QwenAiDefaults.MaximumOutputTokens,
            QwenAiDefaults.MaximumOutputTokens);
        var thinking = wire.ReasoningEffort != "none";
        var body = new Dictionary<string, object?>
        {
            ["model"] = wire.ModelId,
            ["messages"] = messages,
            ["enable_thinking"] = thinking
        };
        if (thinking)
        {
            body["thinking_budget"] = QwenOutputPolicy.ThinkingTokens(wire.ModelId, wire.ReasoningEffort);
            body["preserve_thinking"] = false;
            body["max_completion_tokens"] = QwenOutputPolicy.MaximumCompletionTokens(wire.ModelId, wire.ReasoningEffort, maximumOutputTokens);
        }
        else body["max_tokens"] = maximumOutputTokens;
        body["stream"] = streaming;
        if (streaming) body["stream_options"] = new { include_usage = true };
        var payload = JsonSerializer.SerializeToUtf8Bytes(body);
        if (payload.Length > LocalAiClient.MaximumRequestBytes) throw Error("input_too_large");
        return (citations, payload, inputBytes);
    }

    private HttpRequestMessage CreateMessage(byte[] payload, bool streaming)
    {
        var key = ReadApiKey();
        var message = new HttpRequestMessage(HttpMethod.Post, CompletionEndpoint);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(streaming ? "text/event-stream" : "application/json"));
        message.Content = new ByteArrayContent(payload);
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return message;
    }

    private static void ValidateResponseStatus(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw Error((int)response.StatusCode switch
        {
            401 or 403 => "authentication_failed",
            402 or 429 => "rate_limited",
            >= 300 and < 400 => "redirect_rejected",
            _ => "request_failed"
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wireCache.Dispose();
        _http.Dispose();
    }

    private string ReadApiKey()
    {
        string? key;
        try { key = _readApiKey(); }
        catch { throw Error("credential_unavailable"); }
        if (!QwenProtectedCredentialStore.IsValidApiKey(key)) throw Error("credential_unavailable");
        return key!;
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        MaxConnectionsPerServer = 2
    };

    private static LocalAiException Error(string code) => new(code, code switch
    {
        "credential_unavailable" => "千问 API Key 尚未配置或无法由当前 Windows 用户解锁；请在本机配置，勿发到聊天。",
        "authentication_failed" => "千问未接受 API 凭据或当前模型权限；请检查百炼配置，没有切换其他模型或服务。",
        "model_not_listed" => "千问入口仅允许已确认的 qwen3.8-max 和 qwen3.8-flash；未改用其他模型。",
        "input_too_large" => "千问本次输入超过保守字节预算；请分段阅读或缩小时间范围，没有截断或抽样。",
        "invalid_input" => "千问问题或证据格式无效；未发送请求。",
        "rate_limited" => "千问免费额度、余额或请求频率受限；本次已停止，不自动重试、切换服务或开启付费。",
        "redirect_rejected" => "千问接口返回重定向；已拒绝跟随，未向其他地址转发凭据。",
        "response_too_large" => "千问响应超过大小限制；已停止接收。",
        "unsupported_response" => "千问返回工具调用或不支持的结果；未将其当作回答。",
        "empty_response" => "千问没有返回可用正文；此次问答未完成。",
        "invalid_response" => "千问响应格式无效；此次问答未完成。",
        "incomplete_stream" => "千问流式响应中断或缺少完成标记；本次未完成，没有把已生成片段当作完整回答。",
        "timeout" => "千问请求超时；未自动重试或切换服务。",
        "connection_failed" => "无法连接已配置的千问接口；未自动重试或切换服务。",
        _ => "千问请求未完成；请检查百炼模型权限及免费额度。本次没有自动重试、切换服务或改变计费设置。"
    });
}
