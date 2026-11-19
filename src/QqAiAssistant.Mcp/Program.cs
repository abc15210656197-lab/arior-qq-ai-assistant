using System.Text;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Mcp;

public static class Program
{
    public static async Task<int> Main(string[] arguments)
    {
        var useControl = arguments.SequenceEqual(new[] { "--arior-control" }) ||
            arguments.SequenceEqual(new[] { "--stdio", "--arior-control" });
        var usePipe = arguments.Length == 3 && arguments[0] == "--stdio" && arguments[1] == "--pipe";
        if (!useControl && !usePipe && arguments.Length > 0 && (arguments.Length != 1 || arguments[0] != "--stdio"))
        {
            await Console.Error.WriteLineAsync("Use --stdio, --stdio --pipe qq_ai_archive_v1, or --arior-control. No archive or account is implicitly authorized.");
            return 2;
        }
        if (useControl && !OperatingSystem.IsWindows())
        {
            await Console.Error.WriteLineAsync("Arior control requires the Windows desktop app.");
            return 2;
        }
        if (usePipe)
        {
            try
            {
                McpNamedPipeOptions.ValidatePipeName(arguments[2]);
            }
            catch (ArgumentException)
            {
                await Console.Error.WriteLineAsync("A bounded qq_ai_ local pipe name is required.");
                return 2;
            }
        }
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        McpJsonRpcServer server;
        if (useControl)
        {
            var client = new AriorControlPipeClient();
            server = McpJsonRpcServer.CreateAriorControl(client.CallAsync);
        }
        else if (usePipe)
        {
            var client = new McpNamedPipeClient(arguments[2]);
            server = new McpJsonRpcServer(client.CallAsync);
        }
        else
        {
            var store = new EmptyMcpArchiveStore();
            var tools = new ScopedMcpToolService(new ActiveQueryScopeManager(), store, store);
            server = new McpJsonRpcServer(tools);
        }
        await McpStdioTransport.RunAsync(server, Console.OpenStandardInput(), Console.OpenStandardOutput());
        return 0;
    }
}
