using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Tool-free client for the user's OpenAI-compatible API connection (Aliyun Bailian, DeepSeek, OpenAI or another
/// service). No credential persistence, automatic retry, provider fallback or billing-setting API.
/// </summary>
public sealed class QwenAiClient : IStreamingLocalAiClient, ILocalAiRequestInputSizer, ILocalAiRequestInputLimit, IConcurrentLocalAiClient, IReportsFullReadBatchDispatch, IDisposable
{
    public int MaxConcurrentTurns => 3;
    private static readonly TimeSpan DefaultRequestTimeout = LocalAiClient.DefaultRequestTimeout;
    // SSE repeats its JSON envelope for each token; bound it separately from the
    // assembled answer and from the size of any individual event.
    // Every streamed token carries a JSON envelope: a 65,536-token answer plus its thinking can exceed 10 MiB on the wire.
    public const int MaximumStreamingResponseBytes = 32 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly Func<string?> _readApiKey;
    private readonly TimeSpan _requestTimeout;
    private readonly AuthorizedMaterialTransport _citations = new();
    private readonly StructuredOutputCapabilityCache _capabilityCache;
    private readonly Uri? _baseUriOverride;
    private bool _disposed;

    public QwenAiClient(Func<string?> readApiKey, HttpMessageHandler? handler = null,
        TimeSpan? requestTimeout = null)
        : this(readApiKey, handler, requestTimeout, StructuredOutputCapabilityCache.Shared, baseUriOverride: null) { }

    internal QwenAiClient(Func<string?> readApiKey, HttpMessageHandler? handler,
        TimeSpan? requestTimeout, StructuredOutputCapabilityCache capabilityCache, Uri? baseUriOverride = null)
    {
        _readApiKey = readApiKey ?? throw new ArgumentNullException(nameof(readApiKey));
        _requestTimeout = requestTimeout ?? DefaultRequestTimeout;
        if (_requestTimeout < TimeSpan.FromMilliseconds(50) || _requestTimeout > DefaultRequestTimeout)
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        _capabilityCache = capabilityCache ?? throw new ArgumentNullException(nameof(capabilityCache));
        _baseUriOverride = baseUriOverride;
        _http = new HttpClient(handler ?? CreateHandler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>The service's own model list (GET /models); a successful listing also confirms the key.</summary>
    public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return GetModelsCoreAsync(ReadApiKey(), cancellationToken);
    }

    private async Task<IReadOnlyList<AiModel>> GetModelsCoreAsync(string key, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var modelsEndpoint = _baseUriOverride is not null
            ? new Uri(_baseUriOverride, "models")
            : ApiConnection.ModelsEndpoint;
        using var message = new HttpRequestMessage(HttpMethod.Get, modelsEndpoint);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            await ValidateResponseStatusAsync(response, timeout.Token);
            if (response.Content.Headers.ContentLength > MaximumModelListBytes) throw Error("response_too_large");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var read = await input.ReadAsync(buffer.AsMemory(), timeout.Token);
                if (read == 0) break;
                if (output.Length + read > MaximumModelListBytes) throw Error("response_too_large");
                output.Write(buffer, 0, read);
            }
            var ids = ParseModelIds(output.ToArray());
            if (ids.Length == 0) throw Error("invalid_models");
            ApiConnection.SetModels(ids);
            return Array.AsReadOnly(ids.Select(id => new AiModel(id)).ToArray());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) { throw Error("timeout"); }
        catch (Exception exception) when (exception is HttpRequestException or IOException) { throw Error("connection_failed"); }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        { throw Error("invalid_models"); }
    }

    private const int MaximumModelListBytes = 4 * 1024 * 1024;

    /// <summary>OpenAI-style {"data":[{"id":...}]}; ids outside the model-id vocabulary are skipped.</summary>
    internal static string[] ParseModelIds(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        return document.RootElement.GetProperty("data").EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id) &&
                id.ValueKind == JsonValueKind.String ? id.GetString() : null)
            .Where(QwenAiDefaults.IsWorkspaceModel).Select(id => id!).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).Take(500).ToArray();
    }

    internal Task<IReadOnlyList<AiModel>> GetInteractiveModelsAsync(bool tokenPlanConfigured, CancellationToken token) =>
        GetModelsAsync(token);

    /// <summary>
    /// Runs a tiny 1-token micro-probe against custom/unknown OpenAI-compatible endpoints to discover
    /// and cache whether the (endpoint, model) pair supports strict json_schema, relaxed json_object,
    /// or prompt-only JSON. Verified official endpoints return immediately without network I/O.
    /// </summary>
    internal async Task<StructuredOutputTier> ProbeStructuredOutputAsync(string modelId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var baseUri = _baseUriOverride ?? ApiConnection.Current?.BaseUri;
        if (baseUri is null || string.IsNullOrWhiteSpace(modelId)) return StructuredOutputTier.PromptOnly;
        if (!_capabilityCache.NeedsProbe(baseUri, modelId))
            return _capabilityCache.ResolveTier(baseUri, modelId);

        foreach (var candidate in new[] { StructuredOutputTier.JsonSchema, StructuredOutputTier.JsonObject })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = new Dictionary<string, object?>
            {
                ["model"] = modelId,
                ["messages"] = new[] { new { role = "user", content = "Return JSON {\"ok\":true}" } },
                ["max_tokens"] = 16,
                ["stream"] = false,
                ["response_format"] = StructuredOutputPolicy.BuildOpenAiResponseFormat(StructuredOutputPolicy.ProbeSpec, candidate)
            };
            var payload = JsonSerializer.SerializeToUtf8Bytes(body);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var msg = CreateMessage(payload, streaming: false);
            try
            {
                using var response = await _http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    _capabilityCache.Set(baseUri, modelId, candidate);
                    return candidate;
                }
                if ((int)response.StatusCode is 400 or 422) continue;
                // Auth, rate-limit, or server errors do not reveal schema capability; stop probing without poisoning cache.
                return _capabilityCache.ResolveTier(baseUri, modelId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { return _capabilityCache.ResolveTier(baseUri, modelId); }
        }
        _capabilityCache.Set(baseUri, modelId, StructuredOutputTier.PromptOnly);
        return StructuredOutputTier.PromptOnly;
    }

    public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var stopwatch = Stopwatch.StartNew();
        StructuredOutputTier? tierOverride = null;
        while (true)
        {
            PreparedApiRequest prepared;
            try { prepared = PrepareRequest(request, streaming: false, structuredTierOverride: tierOverride); }
            catch (LocalAiException error) when (tierOverride is null && error.Code == "input_too_large")
            {
                error.RejectedBeforeDispatch = true;
                throw;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var audit = TokenAuditEvents.ShouldMeasure(request)
                ? TokenAuditEvents.Measure(request, prepared.Payload.Length, prepared.SystemInstructionBytes, prepared.SystemInstructionChars, streaming: false)
                : null;
            using var activity = ModelActivityHub.TryBeginCall(TokenAuditProvider.QwenApi, request, request.ModelId, prepared.ResolvedEffort,
                prepared.Payload.Length, prepared.SystemInstructionBytes, prepared.SystemInstructionChars, null,
                hasMaterialTools: false, streaming: false, cancellationToken, out var effectiveToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(effectiveToken);
            timeout.CancelAfter(_requestTimeout);
            using var message = CreateMessage(prepared.Payload, streaming: false);
            AiTokenUsage? recordedUsage = null;
            try
            {
                timeout.Token.ThrowIfCancellationRequested();
                request.OnFullReadBatchDispatched?.Invoke();
                using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (RecordRejectedStructuredOutput(response.StatusCode, request, prepared) is { } nextTier)
                {
                    activity?.Discard();
                    tierOverride = nextTier;
                    continue;
                }
                await ValidateResponseStatusAsync(response, timeout.Token);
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
                var completion = AiCompletionParser.Parse(document.RootElement, effectiveToken, Error);
                recordedUsage = completion.Usage;
                effectiveToken.ThrowIfCancellationRequested();
                var restored = RecordAndRestoreCompletion(request, prepared, completion);
                activity?.CompleteSucceeded(restored);
                if (audit is not null)
                    TokenAuditEvents.Record(TokenAuditProvider.QwenApi, audit, request.ModelId, prepared.ResolvedEffort,
                        DiagnosticOutcome.Succeeded, DiagnosticFailure.None, stopwatch.ElapsedMilliseconds, restored.Usage);
                return restored;
            }
            catch (OperationCanceledException) when (effectiveToken.IsCancellationRequested)
            {
                activity?.CompleteCancelled(recordedUsage);
                if (audit is not null)
                    TokenAuditEvents.Record(TokenAuditProvider.QwenApi, audit, request.ModelId, prepared.ResolvedEffort,
                        DiagnosticOutcome.Cancelled, DiagnosticFailure.Cancelled, stopwatch.ElapsedMilliseconds, recordedUsage);
                throw new OperationCanceledException(effectiveToken);
            }
            catch (OperationCanceledException)
            {
                var timeoutError = Error("timeout");
                activity?.CompleteFailed(timeoutError, recordedUsage);
                if (audit is not null)
                    TokenAuditEvents.Record(TokenAuditProvider.QwenApi, audit, request.ModelId, prepared.ResolvedEffort,
                        DiagnosticOutcome.Failed, DiagnosticFailure.ModelTimeout, stopwatch.ElapsedMilliseconds, recordedUsage);
                throw timeoutError;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            {
                var connError = Error("connection_failed");
                activity?.CompleteFailed(connError, recordedUsage);
                if (audit is not null)
                    TokenAuditEvents.Record(TokenAuditProvider.QwenApi, audit, request.ModelId, prepared.ResolvedEffort,
                        DiagnosticOutcome.Failed, DiagnosticFailure.ModelConnection, stopwatch.ElapsedMilliseconds, recordedUsage);
                throw connError;
            }
            catch (JsonException)
            {
                var invalidError = Error("invalid_response");
                activity?.CompleteFailed(invalidError, recordedUsage);
                if (audit is not null)
                    TokenAuditEvents.Record(TokenAuditProvider.QwenApi, audit, request.ModelId, prepared.ResolvedEffort,
                        DiagnosticOutcome.Failed, DiagnosticFailure.ModelIncomplete, stopwatch.ElapsedMilliseconds, recordedUsage);
                throw invalidError;
            }
            catch (Exception error)
            {
                activity?.CompleteFailed(error, recordedUsage);
                if (audit is not null)
                    TokenAuditEvents.Record(TokenAuditProvider.QwenApi, audit, request.ModelId, prepared.ResolvedEffort,
                        DiagnosticOutcome.Failed, DiagnosticEvents.ForAskAi(error), stopwatch.ElapsedMilliseconds, recordedUsage);
                throw;
            }
        }
    }

    /// <summary>
    /// One streaming request, never a network/rate-limit retry or non-streaming fallback; only downgrades
    /// response_format tier on HTTP 400/422 before streaming begins. Only the final DONE-terminated and
    /// citation-restored response can become a completed answer.
    /// </summary>
    public async Task<AiCompletion> CompleteStreamingAsync(AiRequest request,
        IProgress<AiStreamingProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var stopwatch = Stopwatch.StartNew();
        StructuredOutputTier? tierOverride = null;
        while (true)
        {
            PreparedApiRequest prepared;
            try { prepared = PrepareRequest(request, streaming: true, structuredTierOverride: tierOverride); }
            catch (LocalAiException error) when (tierOverride is null && error.Code == "input_too_large")
            {
                error.RejectedBeforeDispatch = true;
                throw;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var audit = TokenAuditEvents.ShouldMeasure(request)
                ? TokenAuditEvents.Measure(request, prepared.Payload.Length, prepared.SystemInstructionBytes, prepared.SystemInstructionChars, streaming: true)
                : null;
            using var activity = ModelActivityHub.TryBeginCall(TokenAuditProvider.QwenApi, request, request.ModelId, prepared.ResolvedEffort,
                prepared.Payload.Length, prepared.SystemInstructionBytes, prepared.SystemInstructionChars, null,
                hasMaterialTools: false, streaming: true, cancellationToken, out var effectiveToken);
            var effectiveProgress = ModelActivityHub.CombineProgress(progress, activity);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(effectiveToken);
            timeout.CancelAfter(_requestTimeout);
            using var message = CreateMessage(prepared.Payload, streaming: true);
            AiTokenUsage? recordedUsage = null;
            try
            {
                timeout.Token.ThrowIfCancellationRequested();
                request.OnFullReadBatchDispatched?.Invoke();
                using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (RecordRejectedStructuredOutput(response.StatusCode, request, prepared) is { } nextTier)
                {
                    activity?.Discard();
                    tierOverride = nextTier;
                    continue;
                }
                await ValidateResponseStatusAsync(response, timeout.Token);
                if (response.Content.Headers.ContentLength > MaximumStreamingResponseBytes)
                    throw Error("response_too_large");
                if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream",
                        StringComparison.OrdinalIgnoreCase)) throw Error("unsupported_response");
                await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                var completion = await SseCompletionReader.ReadAsync(input, effectiveProgress, timeout.Token, Error,
                    discardReasoning: ReasoningEffortPolicy.Resolve(true, request.ModelId, request.ReasoningEffort) != "none");
                recordedUsage = completion.Usage;
                effectiveToken.ThrowIfCancellationRequested();
                var restored = RecordAndRestoreCompletion(request, prepared, completion);
                activity?.CompleteSucceeded(restored);
                if (audit is not null)
                    TokenAuditEvents.Record(TokenAuditProvider.QwenApi, audit, request.ModelId, prepared.ResolvedEffort,
                        DiagnosticOutcome.Succeeded, DiagnosticFailure.None, stopwatch.ElapsedMilliseconds, restored.Usage);
                return restored;
            }
            catch (OperationCanceledException) when (effectiveToken.IsCancellationRequested)
            {
                activity?.CompleteCancelled(recordedUsage);
                if (audit is not null)
                    TokenAuditEvents.Record(TokenAuditProvider.QwenApi, audit, request.ModelId, prepared.ResolvedEffort,
                        DiagnosticOutcome.Cancelled, DiagnosticFailure.Cancelled, stopwatch.ElapsedMilliseconds, recordedUsage);
                throw new OperationCanceledException(effectiveToken);
            }
            catch (OperationCanceledException)
            {
                var timeoutError = Error("timeout");
                activity?.CompleteFailed(timeoutError, recordedUsage);
                if (audit is not null)
                    TokenAuditEvents.Record(TokenAuditProvider.QwenApi, audit, request.ModelId, prepared.ResolvedEffort,
                        DiagnosticOutcome.Failed, DiagnosticFailure.ModelTimeout, stopwatch.ElapsedMilliseconds, recordedUsage);
                throw timeoutError;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            {
                var connError = Error("connection_failed");
                activity?.CompleteFailed(connError, recordedUsage);
                if (audit is not null)
                    TokenAuditEvents.Record(TokenAuditProvider.QwenApi, audit, request.ModelId, prepared.ResolvedEffort,
                        DiagnosticOutcome.Failed, DiagnosticFailure.ModelConnection, stopwatch.ElapsedMilliseconds, recordedUsage);
                throw connError;
            }
            catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
            {
                var invalidError = Error("invalid_response");
                activity?.CompleteFailed(invalidError, recordedUsage);
                if (audit is not null)
                    TokenAuditEvents.Record(TokenAuditProvider.QwenApi, audit, request.ModelId, prepared.ResolvedEffort,
                        DiagnosticOutcome.Failed, DiagnosticFailure.ModelIncomplete, stopwatch.ElapsedMilliseconds, recordedUsage);
                throw invalidError;
            }
            catch (Exception error)
            {
                activity?.CompleteFailed(error, recordedUsage);
                if (audit is not null)
                    TokenAuditEvents.Record(TokenAuditProvider.QwenApi, audit, request.ModelId, prepared.ResolvedEffort,
                        DiagnosticOutcome.Failed, DiagnosticEvents.ForAskAi(error), stopwatch.ElapsedMilliseconds, recordedUsage);
                throw;
            }
        }
    }

    private StructuredOutputTier? RecordRejectedStructuredOutput(HttpStatusCode status, AiRequest request,
        PreparedApiRequest prepared) =>
        (int)status is 400 or 422 && !request.IsNoFindingsAnswer && prepared.Spec is not null &&
        prepared.EffectiveTier != StructuredOutputTier.PromptOnly
            ? _capabilityCache.RecordFailureAndDowngrade(prepared.EndpointBaseUri, request.ModelId, prepared.EffectiveTier)
            : null;

    private AiCompletion RecordAndRestoreCompletion(AiRequest request, PreparedApiRequest prepared, AiCompletion completion)
    {
        if (prepared.Spec is not null && _capabilityCache.NeedsProbe(prepared.EndpointBaseUri, request.ModelId))
            _capabilityCache.Set(prepared.EndpointBaseUri, request.ModelId, prepared.EffectiveTier);
        // An append-only continuation needs the provider's original answer, including its wire aliases.
        if (prepared.AppendSession is { } session && completion is { Status: AiCompletionStatus.Completed, FinishReason: "stop" })
            session.RecordCompletedTurn(prepared.SystemPrompt, prepared.LastUserPrompt, completion.Answer, prepared.Citations);
        return prepared.Citations?.Restore(completion) ?? completion;
    }

    public long GetInputUtf8ByteUpperBound(AiRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return PreparePrompt(request, enforceInputBudget: false).InputBytes;
    }

    public long GetInputUtf8ByteLimit(AiRequest request) => QwenAiDefaults.InputByteBudgetFor(request.ModelId);

    public int GetPlanningInputByteBudget(int requestedBudget) => Math.Min(requestedBudget,
        QwenAiDefaults.InputByteBudgetFor(ApiConnection.Current?.Model));

    private sealed record PreparedApiRequest(
        CitationAliasTransport? Citations,
        byte[] Payload,
        long InputUtf8ByteUpperBound,
        string ResolvedEffort,
        long SystemInstructionBytes,
        long SystemInstructionChars,
        string SystemPrompt,
        string LastUserPrompt,
        Uri EndpointBaseUri,
        StructuredOutputSpec? Spec,
        StructuredOutputTier EffectiveTier,
        AiAppendSession? AppendSession);

    // Planning needs the same model-visible text as dispatch, without constructing the outer JSON or image data URIs.
    private (AiRequest Wire, CitationAliasTransport? Citations, IReadOnlyList<LocalAiRequestSizer.AiWireMessage> Messages,
        long InputBytes) PreparePrompt(AiRequest request, bool enforceInputBudget)
    {
        var validated = AiRequestPolicy.ValidateAndCapture(request,
            QwenAiDefaults.IsWorkspaceModel, Error);
        try { validated = validated with { ReasoningEffort = ReasoningEffortPolicy.Resolve(true, validated.ModelId, validated.ReasoningEffort) }; }
        catch (ArgumentException) { throw Error("invalid_input"); }
        var budget = QwenAiDefaults.InputByteBudgetFor(validated.ModelId);
        var captured = LocalAiRequestSizer.FitConversationTurns(validated, budget, 2048);
        // Academic extraction and learning validate their own m1 and r1 record IDs.
        CitationAliasTransport? citations = null;
        if (!captured.IsMemoryEditing && !captured.IsAcademicMemoryLearning && !captured.IsAcademicExtraction &&
            !captured.IsChatRouting && !captured.IsKnowledgeReading && !captured.IsNoFindingsAnswer)
        {
            if (captured.AppendSession is { HasPriorTurns: true } session)
            {
                citations = session.ActiveCitations?.TryReuseForContinuation(captured);
                if (citations is null) captured = captured with { AppendSession = null };
            }
            citations ??= _citations.CreateCitations(captured);
        }
        var wire = LocalAiRequestSizer.FitConversationTurns(AiRequestPolicy.ValidateAndCapture(citations?.WireRequest ?? captured,
            QwenAiDefaults.IsWorkspaceModel, Error),
            budget, 2048);
        var messages = QwenWireCachePolicy.BuildMessages(wire);
        var inputBytes = QwenWireCachePolicy.InputUtf8ByteUpperBound(messages);
        if (enforceInputBudget && inputBytes > budget) throw Error("input_too_large");
        return (wire, citations, messages, inputBytes);
    }

    private PreparedApiRequest PrepareRequest(AiRequest request, bool streaming, StructuredOutputTier? structuredTierOverride = null)
    {
        var (wire, citations, messages, inputBytes) = PreparePrompt(request, enforceInputBudget: true);
        var maximumOutputTokens = Math.Min(wire.MaximumOutputTokens ?? QwenAiDefaults.MaximumOutputTokens,
            QwenAiDefaults.MaximumOutputTokens);
        object wireMessages = wire.AcademicImages is { Count: > 0 }
            ? messages.Select((msg, idx) => idx < messages.Count - 1
                ? (object)msg
                : new
                {
                    msg.role,
                    content = new object[]
                    {
                        new { type = "text", text = msg.content }
                    }.Concat(wire.AcademicImages.Select(img => (object)new
                    {
                        type = "image_url",
                        image_url = new { url = $"data:{img.MimeType};base64,{Convert.ToBase64String(img.EncodedBytes.Span)}" }
                    })).ToArray()
                }).ToArray()
            : messages;
        var body = new Dictionary<string, object?> { ["model"] = wire.ModelId, ["messages"] = wireMessages };
        if (QwenAiDefaults.IsApprovedModel(wire.ModelId))
        {
            // Bailian qwen3.8: one explicit thinking budget, never paired with reasoning_effort.
            var thinking = wire.ReasoningEffort != "none";
            body["enable_thinking"] = thinking;
            if (thinking)
            {
                body["thinking_budget"] = QwenOutputPolicy.ThinkingTokens(wire.ModelId, wire.ReasoningEffort);
                body["preserve_thinking"] = false;
                body["max_completion_tokens"] = QwenOutputPolicy.MaximumCompletionTokens(wire.ModelId, wire.ReasoningEffort, maximumOutputTokens);
            }
            else body["max_tokens"] = maximumOutputTokens;
        }
        else
        {
            // Another service: standard fields only. Its reasoning options are unknown, so none is set.
            body["max_tokens"] = Math.Min(maximumOutputTokens, 8192);
            if (wire.ModelId.StartsWith("qwen", StringComparison.OrdinalIgnoreCase)) body["enable_thinking"] = false;
        }
        var endpointBaseUri = _baseUriOverride ?? ApiConnection.Current?.BaseUri ?? new Uri(ApiConnection.BailianBaseUrl + "/");
        var spec = StructuredOutputPolicy.SpecFor(wire);
        var resolvedTier = spec is null
            ? StructuredOutputTier.PromptOnly
            : StructuredOutputPolicy.EffectiveTier(spec, structuredTierOverride ?? _capabilityCache.ResolveTier(endpointBaseUri, wire.ModelId));
        if (spec is not null && StructuredOutputPolicy.BuildOpenAiResponseFormat(spec, resolvedTier) is { } responseFormat)
            body["response_format"] = responseFormat;
        body["stream"] = streaming;
        if (streaming) body["stream_options"] = new { include_usage = true };
        var payload = JsonSerializer.SerializeToUtf8Bytes(body);
        if (payload.Length > LocalAiClient.MaximumRequestBytes) throw Error("input_too_large");
        var systemText = messages[0].content;
        var lastUserText = messages[^1].content;
        return new(citations, payload, inputBytes, wire.ReasoningEffort ?? "",
            Encoding.UTF8.GetByteCount(systemText), systemText.Length,
            systemText, lastUserText, endpointBaseUri, spec, resolvedTier, wire.AppendSession);
    }

    private HttpRequestMessage CreateMessage(byte[] payload, bool streaming)
    {
        var key = ReadApiKey();
        var endpoint = _baseUriOverride is not null
            ? new Uri(_baseUriOverride, "chat/completions")
            : ApiConnection.ChatCompletionsEndpoint;
        var message = new HttpRequestMessage(HttpMethod.Post, endpoint);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(streaming ? "text/event-stream" : "application/json"));
        message.Content = new ByteArrayContent(payload);
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return message;
    }

    private static async Task ValidateResponseStatusAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return;
        var code = (int)response.StatusCode switch
        {
            401 or 403 => "authentication_failed",
            402 or 429 => "rate_limited",
            >= 300 and < 400 => "redirect_rejected",
            _ => "request_failed"
        };
        throw await ProviderQuotaDetails.HttpErrorAsync(response, Error, code, token);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _citations.Dispose();
        _http.Dispose();
    }

    private string ReadApiKey()
    {
        string? key;
        try { key = _readApiKey(); }
        catch { throw Error("credential_unavailable"); }
        if (!QwenProtectedCredentialStore.IsWorkspaceApiKey(key)) throw Error("credential_unavailable");
        return key!;
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        // The system proxy applies: a service abroad is usually reached through it.
        UseProxy = true,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 8
    };

    private static LocalAiException Error(string code) => new(code, code switch
    {
        "credential_unavailable" => "API Key 尚未设置或无法由当前 Windows 用户解锁；请在「模型」设置里设置，勿发到聊天。",
        "authentication_failed" => "API 服务未接受这个 Key 或当前模型权限；请检查 Key 和接口地址。",
        "model_not_listed" => "所选模型不在这个 API 服务的模型列表里，请换一个模型。",
        "invalid_models" => "API 服务没有返回可用的模型列表；请检查接口地址。",
        "input_too_large" => "本次输入超过这个模型的字节预算；请分段阅读或缩小时间范围，没有截断或抽样。",
        "invalid_input" => "问题或证据格式无效；未发送请求。",
        "rate_limited" => "API 服务的额度、余额或请求频率受限；本次已停止，不自动重试或切换服务。",
        "redirect_rejected" => "API 接口返回重定向；已拒绝跟随，未向其他地址转发 Key。",
        "response_too_large" => "API 响应超过大小限制；已停止接收。",
        "unsupported_response" => "API 服务返回了工具调用或不支持的结果；未将其当作回答。",
        "empty_response" => "API 服务没有返回可用正文；此次问答未完成。",
        "invalid_response" => "API 响应格式无效；此次问答未完成。",
        "incomplete_stream" => "API 流式响应中断或缺少完成标记；本次未完成，没有把已生成片段当作完整回答。",
        "timeout" => "API 请求超时；未自动重试或切换服务。",
        "connection_failed" => "无法连接这个 API 接口；请检查网络、代理和接口地址。",
        _ => "API 请求未完成；请检查模型权限和额度。本次没有自动重试或切换服务。"
    });
}
