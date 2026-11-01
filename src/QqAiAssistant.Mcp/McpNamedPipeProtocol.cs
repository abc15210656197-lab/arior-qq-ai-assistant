using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QqAiAssistant.Mcp;

internal static class McpNamedPipeProtocol
{
    internal static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 32 };
    private static readonly IReadOnlyDictionary<string, string> SafeErrors = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["no_active_scope"] = "Authorize a query scope in the client before reading archive data.",
        ["stale_scope"] = "The scope changed or was revoked. Obtain the new active generation.",
        ["invalid_arguments"] = "Arguments must match the published bounded tool schema.",
        ["outside_scope"] = "Arguments may only narrow the current authorized scope.",
        ["object_unavailable"] = "The requested object is unavailable in the current scope.",
        ["context_not_authorized"] = "The current scope does not authorize message context.",
        ["text_not_available"] = "This attachment has no safely parsed text in the local archive.",
        ["response_too_large"] = "Narrow the query to fit the result limit.",
        ["scope_too_large"] = "The requested range exceeds the local full-read limit. Narrow the tool's range arguments, or the authorized time range in the client.",
        ["read_service_timeout"] = "The local read request timed out. Try a narrower query.",
        ["read_service_unavailable"] = "Open the QQ assistant client before reading the local archive.",
        ["read_service_error"] = "The local read service could not complete this request."
    };

    internal static McpToolExecutionException SafeException(string code) => SafeErrors.TryGetValue(code, out var message)
        ? new McpToolExecutionException(code, message)
        : new McpToolExecutionException("read_service_error", SafeErrors["read_service_error"]);

    internal static JsonObject Error(string code) => new()
    {
        ["version"] = 1,
        ["success"] = false,
        ["error_code"] = SafeException(code).Code
    };

    internal static bool HasExactProperties(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(property => names.Contains(property.Name, StringComparer.Ordinal) && seen.Add(property.Name)) &&
               seen.Count == names.Length && !HasDuplicateProperties(value);
    }

    private static bool HasDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            return value.EnumerateObject().Any(property => !seen.Add(property.Name) || HasDuplicateProperties(property.Value));
        }
        return value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(HasDuplicateProperties);
    }

    internal static async Task<byte[]> ReadFrameAsync(Stream stream, int maximumBytes, CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 1 || length > maximumBytes)
        {
            throw new InvalidDataException("Local IPC frame size is invalid.");
        }
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        return bytes;
    }

    internal static async Task WriteFrameAsync(Stream stream, JsonObject message, int maximumBytes, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, ScopedMcpToolService.WireJson);
        if (bytes.Length > maximumBytes)
        {
            throw new InvalidDataException("Local IPC frame exceeds the limit.");
        }
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }
}
