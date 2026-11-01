using System.Text;

namespace QqAiAssistant.Mcp;

public static class McpStdioTransport
{
    public static async Task RunAsync(
        McpJsonRpcServer server,
        Stream input,
        Stream output,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var outputGate = new SemaphoreSlim(1, 1);
        using var frame = new MemoryStream();
        var pending = new List<Task>();
        var buffer = new byte[4096];
        var oversized = false;
        var encoding = new UTF8Encoding(false, true);

        async Task DrainCompletedAsync()
        {
            for (var index = pending.Count - 1; index >= 0; index--)
            {
                if (pending[index].IsCompleted)
                {
                    await pending[index];
                    pending.RemoveAt(index);
                }
            }
        }

        async Task WriteResponseAsync(string? response)
        {
            if (response is null || lifetime.IsCancellationRequested)
            {
                return;
            }
            await outputGate.WaitAsync(lifetime.Token);
            try
            {
                var bytes = Encoding.UTF8.GetBytes(response + "\n");
                await output.WriteAsync(bytes, lifetime.Token);
                await output.FlushAsync(lifetime.Token);
            }
            finally
            {
                outputGate.Release();
            }
        }

        async Task ProcessFrameAsync(byte[] bytes, bool tooLarge)
        {
            string? response;
            if (tooLarge)
            {
                response = McpJsonRpcServer.ParseError();
            }
            else
            {
                try
                {
                    response = await server.ProcessMessageAsync(encoding.GetString(bytes), lifetime.Token);
                }
                catch (DecoderFallbackException)
                {
                    response = McpJsonRpcServer.ParseError();
                }
            }
            await WriteResponseAsync(response);
        }

        try
        {
            int read;
            while ((read = await input.ReadAsync(buffer, lifetime.Token)) > 0)
            {
                for (var index = 0; index < read; index++)
                {
                    if (buffer[index] == (byte)'\n')
                    {
                        await DrainCompletedAsync();
                        if (pending.Count >= 32)
                        {
                            await Task.WhenAny(pending);
                            await DrainCompletedAsync();
                        }
                        pending.Add(ProcessFrameAsync(frame.ToArray(), oversized));
                        frame.SetLength(0);
                        oversized = false;
                    }
                    else if (!oversized)
                    {
                        if (frame.Length >= McpJsonRpcServer.MaximumMessageBytes)
                        {
                            oversized = true;
                            frame.SetLength(0);
                        }
                        else
                        {
                            frame.WriteByte(buffer[index]);
                        }
                    }
                }
            }
            if (frame.Length > 0 || oversized)
            {
                pending.Add(ProcessFrameAsync(frame.ToArray(), oversized));
            }
            // Completed local reads are flushed. In-flight asynchronous reads
            // are cancelled at EOF so the process can terminate promptly.
            lifetime.Cancel();
            try
            {
                await Task.WhenAll(pending);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        }
        finally
        {
            lifetime.Cancel();
        }
    }
}
