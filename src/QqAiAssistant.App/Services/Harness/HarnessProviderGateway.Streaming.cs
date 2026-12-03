using System.IO;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using static QqAiAssistant.App.Services.LocalAi.AiTokenUsage;

namespace QqAiAssistant.App.Services.Harness;

public sealed partial class HarnessProviderGateway
{
    private const int MaximumEventBytes = 512 * 1024;
    private static async Task ForwardEventsAsync(Stream input, Stream output, HarnessProviderRequestKind kind,
        HarnessBudgetCall call, Action<string> retainResponsesReply, CancellationToken token)
    {
        var buffer = new byte[8192];
        using var frame = new MemoryStream();
        var lineLength = 0;
        byte previous = 0;
        var total = 0;
        var finishedChoice = false;
        var chatReply = new ChatFinalReply();
        var responseHasNonTextOutput = false;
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
                var missingUsageOnFinalReply = false;
                string? responsesReply = null;
                if (data == "[DONE]")
                {
                    if (kind != HarnessProviderRequestKind.ChatCompletions || !finishedChoice) throw new GatewayFailure("harness_stream_incomplete", 502);
                    terminal = true;
                    missingUsageOnFinalReply = usage is null && chatReply.IsComplete;
                }
                else if (data.Length != 0)
                {
                    using var json = JsonDocument.Parse(data);
                    var root = json.RootElement;
                    if (root.TryGetProperty("error", out _)) throw new GatewayFailure("harness_upstream_rejected", 502);
                    if (kind == HarnessProviderRequestKind.ChatCompletions)
                    {
                        var next = ReadOptional(root, out var invalidUsage);
                        if (invalidUsage || next is not null && usage is not null && usage != next)
                            throw new GatewayFailure("harness_usage_invalid", 502);
                        usage = next ?? usage;
                        if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
                            foreach (var choice in choices.EnumerateArray())
                                if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String) finishedChoice = true;
                        if (usage is null && call.Lease.Binding.TokenLimit == 0) chatReply.Observe(root, "delta");
                    }
                    else
                    {
                        var type = root.TryGetProperty("type", out var eventType) && eventType.ValueKind == JsonValueKind.String ? eventType.GetString() : null;
                        if (type == "error") throw new GatewayFailure("harness_upstream_rejected", 502);
                        if (type is "response.output_item.added" or "response.output_item.done")
                            responseHasNonTextOutput |= !Single(root, "item", out var item) || !IsTextOrReasoningItem(item);
                        if (type?.StartsWith("response.function_call_arguments.", StringComparison.Ordinal) == true)
                            responseHasNonTextOutput = true;
                        if (type is "response.completed" or "response.incomplete" or "response.failed")
                        {
                            var invalidUsage = true;
                            usage = root.TryGetProperty("response", out var response) ? ReadUsage(response, kind, out invalidUsage) : null;
                            if (usage is null && !invalidUsage && call.Lease.Binding.TokenLimit == 0 &&
                                type == "response.completed" && !responseHasNonTextOutput && Single(root, "response", out response))
                                responsesReply = ReadFinalResponsesReply(response);
                            missingUsageOnFinalReply = responsesReply is not null;
                            terminal = true; failed = type == "response.failed";
                        }
                    }
                }
                if (terminal)
                {
                    // Settle before exposing the terminal marker or allowing a queued tool loop to continue.
                    call.Complete(usage, missingUsageOnFinalReply);
                    if (responsesReply is not null) retainResponsesReply(responsesReply);
                    if (failed) throw new GatewayFailure("harness_upstream_rejected", 502);
                }
                await output.WriteAsync(bytes, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
                if (terminal) return;
            }
        }
    }

    private static bool IsNullOrAbsent(JsonElement root, string key) => root.ValueKind == JsonValueKind.Object &&
        (!root.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null && Single(root, key, out _));

    private static bool IsFinalChatJsonReply(JsonElement root)
    {
        var chatReply = new ChatFinalReply();
        chatReply.Observe(root, "message");
        return chatReply.IsComplete;
    }

    private static string? ReadFinalResponsesReply(JsonElement response)
    {
        if (Field(response, "status") != "completed" || HasNonNullField(response, "error") ||
            HasNonNullField(response, "incomplete_details") || !Single(response, "output", out var output) ||
            output.ValueKind != JsonValueKind.Array) return null;
        var answer = new StringBuilder();
        foreach (var item in output.EnumerateArray())
        {
            if (Field(item, "type") == "reasoning") continue;
            if (Field(item, "type") != "message" || Field(item, "role") != "assistant" ||
                HasNonNullField(item, "status") && Field(item, "status") != "completed" ||
                !Single(item, "content", out var content) || content.ValueKind != JsonValueKind.Array) return null;
            var phase = Field(item, "phase");
            if (HasNonNullField(item, "phase") && phase is not ("commentary" or "final_answer")) return null;
            foreach (var part in content.EnumerateArray())
            {
                if (Field(part, "type") != "output_text" || Field(part, "text") is not { } text) return null;
                if (phase == "commentary") continue;
                if ((long)answer.Length + text.Length > LocalAiClient.MaximumResponseBytes) return null;
                answer.Append(text);
            }
        }
        var result = answer.ToString();
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    private static bool IsTextOrReasoningItem(JsonElement item) => Field(item, "type") is "message" or "reasoning";
    private static string? Field(JsonElement root, string key) =>
        Single(root, key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool HasNonNullField(JsonElement root, string key) => !IsNullOrAbsent(root, key);
    private static bool HasToolCalls(JsonElement root) => root.TryGetProperty("tool_calls", out _) &&
        (!Single(root, "tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Null &&
            (calls.ValueKind != JsonValueKind.Array || calls.GetArrayLength() != 0));

    private sealed class ChatFinalReply
    {
        private bool _hasText;
        private bool _stopped;
        private bool _otherOutput;
        internal bool IsComplete => _hasText && _stopped && !_otherOutput;

        internal void Observe(JsonElement root, string contentProperty)
        {
            if (!root.TryGetProperty("choices", out _)) return;
            if (!Single(root, "choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() > 1)
            {
                _otherOutput = true;
                return;
            }
            if (choices.GetArrayLength() == 0) return;
            var choice = choices[0];
            if (_stopped || choice.ValueKind != JsonValueKind.Object ||
                choice.TryGetProperty("index", out var index) && (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var count) || count != 0))
            {
                _otherOutput = true;
                return;
            }
            if (choice.TryGetProperty(contentProperty, out _))
            {
                if (!Single(choice, contentProperty, out var content) || content.ValueKind != JsonValueKind.Object ||
                    (contentProperty == "message" || HasNonNullField(content, "role")) && Field(content, "role") != "assistant" ||
                    HasNonNullField(content, "function_call") ||
                    HasNonNullField(content, "refusal") || HasNonNullField(content, "audio") ||
                    HasToolCalls(content) ||
                    HasNonNullField(content, "content") && Field(content, "content") is null)
                {
                    _otherOutput = true;
                    return;
                }
                _hasText |= !string.IsNullOrWhiteSpace(Field(content, "content"));
            }
            else if (contentProperty == "message") _otherOutput = true;
            if (HasNonNullField(choice, "finish_reason"))
            {
                _stopped = Field(choice, "finish_reason") == "stop";
                _otherOutput |= !_stopped;
            }
        }
    }

    private static AiTokenUsage? ReadUsage(JsonElement root, HarnessProviderRequestKind kind, out bool invalid)
    {
        if (kind == HarnessProviderRequestKind.ChatCompletions) return ReadOptional(root, out invalid);
        if (!Single(root, "usage", out var usage) || !Count(usage, "input_tokens", out var input) ||
            !Count(usage, "output_tokens", out var output) || !Count(usage, "total_tokens", out var total) ||
            input > long.MaxValue - output || input + output != total)
        {
            invalid = !IsNullOrAbsent(root, "usage");
            return null;
        }
        invalid = false;
        long? cached = null;
        if (Single(usage, "input_tokens_details", out var details) && Count(details, "cached_tokens", out var cache) && cache <= input) cached = cache;
        return new(input, output, total) { CachedInputTokens = cached, CachedInputReportedRequests = cached.HasValue ? 1 : 0 };
    }
}
