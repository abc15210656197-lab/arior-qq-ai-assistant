using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Mcp;

/// <summary>
/// Hosts the GUI's read-only service for local current-user clients. Each bounded
/// connection carries exactly one tool request. This endpoint cannot authorize a scope.
/// </summary>
public sealed class McpNamedPipeServer
{
    private readonly string _pipeName;
    private readonly McpNamedPipeOptions _options;
    private readonly Func<string, JsonElement, CancellationToken, ValueTask<JsonObject>> _callTool;
    private int _started;

    public McpNamedPipeServer(string pipeName,
        Func<string, JsonElement, CancellationToken, ValueTask<JsonObject>> callTool,
        McpNamedPipeOptions? options = null)
    {
        McpNamedPipeOptions.ValidatePipeName(pipeName);
        _options = options ?? new McpNamedPipeOptions();
        _options.Validate();
        _pipeName = pipeName;
        _callTool = callTool ?? throw new ArgumentNullException(nameof(callTool));
    }

    public McpNamedPipeServer(string pipeName, ScopedMcpToolService tools, McpNamedPipeOptions? options = null)
        : this(pipeName, (name, arguments, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(tools.Call(name, arguments));
        }, options)
    {
        ArgumentNullException.ThrowIfNull(tools);
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("A pipe server instance can only be started once.");
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var workers = Enumerable.Range(0, _options.MaximumConcurrentClients).Select(_ => RunWorkerAsync(lifetime.Token)).ToArray();
        try
        {
            // A failed listener cancels its siblings rather than leaving a partially running host.
            await Task.WhenAny(workers);
        }
        finally
        {
            lifetime.Cancel();
        }
        try
        {
            await Task.WhenAll(workers);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
    }

    private async Task RunWorkerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using var pipe = McpNamedPipeServerFactory.Create(_pipeName, _options.MaximumConcurrentClients);
            await pipe.WaitForConnectionAsync(cancellationToken);
            using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestLifetime.CancelAfter(_options.RequestTimeout);
            try
            {
                var bytes = await McpNamedPipeProtocol.ReadFrameAsync(pipe, McpNamedPipeOptions.MaximumRequestBytes, requestLifetime.Token);
                var response = await ProcessAsync(bytes, requestLifetime.Token);
                await McpNamedPipeProtocol.WriteFrameAsync(pipe, response, McpNamedPipeOptions.MaximumResponseBytes, requestLifetime.Token);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or OperationCanceledException)
            {
                // A disconnected, malformed or idle client is closed without logging source text.
            }
        }
    }

    private async Task<JsonObject> ProcessAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes, McpNamedPipeProtocol.JsonOptions);
            var root = document.RootElement;
            if (!McpNamedPipeProtocol.HasExactProperties(root, "version", "tool", "arguments") ||
                !root.GetProperty("version").TryGetInt32(out var version) || version != 1 ||
                root.GetProperty("tool").ValueKind != JsonValueKind.String ||
                !McpToolCatalog.Names.Contains(root.GetProperty("tool").GetString()!, StringComparer.Ordinal) ||
                root.GetProperty("arguments").ValueKind != JsonValueKind.Object)
            {
                return McpNamedPipeProtocol.Error("invalid_arguments");
            }
            var data = await _callTool(root.GetProperty("tool").GetString()!, root.GetProperty("arguments"), cancellationToken)
                .AsTask().WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (data.ToJsonString(ScopedMcpToolService.WireJson).Length > ScopedMcpToolService.MaximumResultCharacters)
            {
                return McpNamedPipeProtocol.Error("response_too_large");
            }
            return new JsonObject { ["version"] = 1, ["success"] = true, ["data"] = data };
        }
        catch (McpToolExecutionException exception)
        {
            return McpNamedPipeProtocol.Error(exception.Code);
        }
        catch (NoActiveScopeException)
        {
            return McpNamedPipeProtocol.Error("no_active_scope");
        }
        catch (StaleScopeException)
        {
            return McpNamedPipeProtocol.Error("stale_scope");
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException)
        {
            return McpNamedPipeProtocol.Error("invalid_arguments");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return McpNamedPipeProtocol.Error("read_service_error");
        }
    }
}
