using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QqAiAssistant.Mcp;

/// <summary>Reads only through a current-user-only local pipe owned by the live GUI.</summary>
public sealed class McpNamedPipeClient
{
    private readonly string _pipeName;
    private readonly McpNamedPipeOptions _options;

    public McpNamedPipeClient(string pipeName = McpNamedPipeOptions.DefaultPipeName, McpNamedPipeOptions? options = null)
    {
        McpNamedPipeOptions.ValidatePipeName(pipeName);
        _options = options ?? new McpNamedPipeOptions();
        _options.Validate();
        _pipeName = pipeName;
    }

    public async ValueTask<JsonObject> CallAsync(string toolName, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        if (!McpToolCatalog.Names.Contains(toolName, StringComparer.Ordinal) || arguments.ValueKind != JsonValueKind.Object)
        {
            throw McpNamedPipeProtocol.SafeException("invalid_arguments");
        }
        var request = new JsonObject
        {
            ["version"] = 1,
            ["tool"] = toolName,
            ["arguments"] = JsonNode.Parse(arguments.GetRawText())
        };
        if (JsonSerializer.SerializeToUtf8Bytes(request).Length > McpNamedPipeOptions.MaximumRequestBytes)
        {
            throw McpNamedPipeProtocol.SafeException("invalid_arguments");
        }
        using var connectionLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectionLifetime.CancelAfter(_options.ConnectTimeout);
        using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Anonymous);
        try
        {
            await pipe.ConnectAsync(connectionLifetime.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw McpNamedPipeProtocol.SafeException("read_service_unavailable");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw McpNamedPipeProtocol.SafeException("read_service_unavailable");
        }

        using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestLifetime.CancelAfter(_options.RequestTimeout);
        try
        {
            await McpNamedPipeProtocol.WriteFrameAsync(pipe, request, McpNamedPipeOptions.MaximumRequestBytes, requestLifetime.Token);
            var bytes = await McpNamedPipeProtocol.ReadFrameAsync(pipe, McpNamedPipeOptions.MaximumResponseBytes, requestLifetime.Token);
            using var document = JsonDocument.Parse(bytes, McpNamedPipeProtocol.JsonOptions);
            var root = document.RootElement;
            if (!root.TryGetProperty("version", out var version) || !version.TryGetInt32(out var number) || number != 1 ||
                !root.TryGetProperty("success", out var success) || success.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw McpNamedPipeProtocol.SafeException("read_service_error");
            }
            if (!success.GetBoolean())
            {
                if (!McpNamedPipeProtocol.HasExactProperties(root, "version", "success", "error_code") ||
                    root.GetProperty("error_code").ValueKind != JsonValueKind.String)
                {
                    throw McpNamedPipeProtocol.SafeException("read_service_error");
                }
                throw McpNamedPipeProtocol.SafeException(root.GetProperty("error_code").GetString()!);
            }
            if (!McpNamedPipeProtocol.HasExactProperties(root, "version", "success", "data") || root.GetProperty("data").ValueKind != JsonValueKind.Object)
            {
                throw McpNamedPipeProtocol.SafeException("read_service_error");
            }
            var data = JsonNode.Parse(root.GetProperty("data").GetRawText())!.AsObject();
            if (data.ToJsonString(ScopedMcpToolService.WireJson).Length > ScopedMcpToolService.MaximumResultCharacters)
            {
                throw McpNamedPipeProtocol.SafeException("response_too_large");
            }
            cancellationToken.ThrowIfCancellationRequested();
            return data;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw McpNamedPipeProtocol.SafeException("read_service_timeout");
        }
        catch (Exception exception) when (exception is not McpToolExecutionException &&
            exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            throw McpNamedPipeProtocol.SafeException("read_service_error");
        }
    }
}
