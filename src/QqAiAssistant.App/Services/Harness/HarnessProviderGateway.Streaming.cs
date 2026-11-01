using System.IO;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.Harness;

public sealed partial class HarnessProviderGateway
{
    private const int MaximumEventBytes = 512 * 1024;
    private static async Task ForwardEventsAsync(Stream input, Stream output, HarnessProviderRequestKind kind,
        HarnessBudgetCall call, CancellationToken token)
    {
        var buffer = new byte[8192];
        using var frame = new MemoryStream();
        var lineLength = 0;
        byte previous = 0;
        var total = 0;
        var finishedChoice = false;
        AiTokenUsage? usage = null;
        while (true)
        {
            var read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) throw new GatewayFailure("harness_stream_incomplete", 502);
            total = checked(total + read);
            if (total > MaximumResponseBytes) throw new GatewayFailure("harness_upstream_too_large", 502);
            for (var index = 0; index < read; index++)
            {
                var value = buffer[index];
                frame.WriteByte(value);
                if (frame.Length > MaximumEventBytes) throw new GatewayFailure("harness_upstream_too_large", 502);
                var endFrame = value == '\n' && (lineLength == 0 || lineLength == 1 && previous == '\r');
                if (value == '\n') lineLength = 0; else lineLength++;
                previous = value;
                if (!endFrame) continue;
                var bytes = frame.ToArray();
                frame.SetLength(0);
                var text = StrictUtf8.GetString(bytes);
                var data = string.Join("\n", text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
                    .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
                    .Select(line => line[5..].StartsWith(' ') ? line[6..] : line[5..]));
                var terminal = false;
                var failed = false;
                if (data == "[DONE]")
                {
                    if (kind != HarnessProviderRequestKind.ChatCompletions || !finishedChoice) throw new GatewayFailure("harness_stream_incomplete", 502);
                    terminal = true;
                }
                else if (data.Length != 0)
                {
                    using var json = JsonDocument.Parse(data);
                    var root = json.RootElement;
                    if (root.TryGetProperty("error", out _)) throw new GatewayFailure("harness_upstream_rejected", 502);
                    if (kind == HarnessProviderRequestKind.ChatCompletions)
                    {
                        if (root.TryGetProperty("usage", out var reported) && reported.ValueKind != JsonValueKind.Null)
                        {
                            var next = ReadUsage(root, kind);
                            if (next is null || usage is not null && usage != next) throw new GatewayFailure("harness_usage_invalid", 502);
                            usage = next;
                        }
                        if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
                            foreach (var choice in choices.EnumerateArray())
                                if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String) finishedChoice = true;
                    }
                    else
                    {
                        var type = root.TryGetProperty("type", out var eventType) && eventType.ValueKind == JsonValueKind.String ? eventType.GetString() : null;
                        if (type == "error") throw new GatewayFailure("harness_upstream_rejected", 502);
                        if (type is "response.completed" or "response.incomplete" or "response.failed")
                        {
                            usage = root.TryGetProperty("response", out var response) ? ReadUsage(response, kind) : null;
                            terminal = true; failed = type == "response.failed";
                        }
                    }
                }
                if (terminal)
                {
                    // Settle before exposing the terminal marker or allowing a queued tool loop to continue.
                    call.Complete(usage);
                    if (failed) throw new GatewayFailure("harness_upstream_rejected", 502);
                }
                await output.WriteAsync(bytes, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
                if (terminal) return;
            }
        }
    }

    private static AiTokenUsage? ReadUsage(JsonElement root, HarnessProviderRequestKind kind)
    {
        if (kind == HarnessProviderRequestKind.ChatCompletions) return AiTokenUsage.ReadOptional(root);
        if (!Single(root, "usage", out var usage) || !Count(usage, "input_tokens", out var input) ||
            !Count(usage, "output_tokens", out var output) || !Count(usage, "total_tokens", out var total) ||
            input > long.MaxValue - output || input + output != total) return null;
        long? cached = null;
        if (Single(usage, "input_tokens_details", out var details) && Count(details, "cached_tokens", out var cache) && cache <= input) cached = cache;
        return new(input, output, total) { CachedInputTokens = cached, CachedInputReportedRequests = cached.HasValue ? 1 : 0 };
    }
    private static bool Count(JsonElement root, string key, out long value)
    {
        value = 0;
        return Single(root, key, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out value) && value is >= 0 and <= 1_000_000_000_000;
    }
    private static bool Single(JsonElement root, string key, out JsonElement item)
    {
        item = default;
        if (root.ValueKind != JsonValueKind.Object) return false;
        var found = false;
        foreach (var property in root.EnumerateObject())
            if (property.NameEquals(key)) { if (found) return false; found = true; item = property.Value; }
        return found;
    }
}
