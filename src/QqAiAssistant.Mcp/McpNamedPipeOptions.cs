namespace QqAiAssistant.Mcp;

/// <summary>Fixed local IPC limits; no network address or account credential is accepted.</summary>
public sealed class McpNamedPipeOptions
{
    public const string DefaultPipeName = "qq_ai_archive_v1";
    public const int MaximumRequestBytes = McpJsonRpcServer.MaximumMessageBytes;
    public const int MaximumResponseBytes = 512 * 1024;

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public int MaximumConcurrentClients { get; init; } = 4;

    internal void Validate()
    {
        if (ConnectTimeout <= TimeSpan.Zero || ConnectTimeout > TimeSpan.FromSeconds(30) ||
            RequestTimeout <= TimeSpan.Zero || RequestTimeout > TimeSpan.FromSeconds(30) ||
            MaximumConcurrentClients is < 1 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(McpNamedPipeOptions), "Pipe limits must be positive and bounded.");
        }
    }

    public static void ValidatePipeName(string pipeName)
    {
        if (pipeName is null || !pipeName.StartsWith("qq_ai_", StringComparison.Ordinal) ||
            pipeName.Length is < 7 or > 100 ||
            pipeName.Any(character => !(character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or
                >= '0' and <= '9' or '_' or '-')))
        {
            throw new ArgumentException("Only a bounded qq_ai_ local pipe name is accepted.", nameof(pipeName));
        }
    }
}
