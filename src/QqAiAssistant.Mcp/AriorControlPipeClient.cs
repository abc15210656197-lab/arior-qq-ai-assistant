using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QqAiAssistant.Mcp;

public sealed class AriorControlPipeClient
{
    private readonly string _pipeName;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _requestTimeout;

    public AriorControlPipeClient(string? pipeName = null, TimeSpan? connectTimeout = null, TimeSpan? requestTimeout = null)
    {
        _pipeName = pipeName ?? AriorControlProtocol.PipeNameForCurrentUser();
        AriorControlProtocol.ValidatePipeName(_pipeName);
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(2);
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(10);
        if (_connectTimeout <= TimeSpan.Zero || _connectTimeout > TimeSpan.FromSeconds(10) ||
            _requestTimeout <= TimeSpan.Zero || _requestTimeout > TimeSpan.FromSeconds(10))
            throw new ArgumentOutOfRangeException(nameof(connectTimeout), "Control timeouts must be positive and at most ten seconds.");
    }

    public async ValueTask<JsonObject> CallAsync(string tool, JsonElement arguments, CancellationToken token = default)
    {
        AriorControlProtocol.ValidateArguments(tool, arguments);
        token.ThrowIfCancellationRequested();
        using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Anonymous);
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
        connect.CancelAfter(_connectTimeout);
        try { await pipe.ConnectAsync(connect.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return AriorControlProtocol.Error("arior_unavailable", "Arior is not running or its control service is unavailable."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return AriorControlProtocol.Error("arior_unavailable", "Arior is not running or its control service is unavailable."); }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        var deadline = DateTimeOffset.UtcNow.Add(_requestTimeout);
        request.CancelAfter(_requestTimeout);
        try
        {
            await AriorControlProtocol.WriteLineAsync(pipe, new JsonObject
            {
                ["tool"] = tool, ["arguments"] = JsonNode.Parse(arguments.GetRawText()),
                [AriorControlProtocol.DeadlineField] = deadline.UtcTicks
            }, AriorControlProtocol.MaximumRequestBytes, request.Token).ConfigureAwait(false);
            var result = await AriorControlProtocol.ReadLineAsync(pipe, AriorControlProtocol.MaximumResponseBytes, request.Token).ConfigureAwait(false)
                ?? throw new InvalidDataException("Missing control response.");
            AriorControlProtocol.ValidateResult(result);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return AriorControlProtocol.Error("arior_timeout", "Arior control did not respond in time. Check status before retrying an action."); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        { return AriorControlProtocol.Error("arior_control_error", "Arior control returned an invalid or unavailable response."); }
    }
}
