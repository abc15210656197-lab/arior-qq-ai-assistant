using System.IO;
using System.Text;
using System.Text.Json;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Bounded OpenAI-compatible SSE assembler. It retains generated text only in memory,
/// never interprets it as instructions, and requires both a finish reason and DONE.
/// </summary>
internal static class SseCompletionReader
{
    // Sized for the 65,536-token answer allowance, not for a short reply.
    private const int MaximumAnswerCharacters = 400_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static async Task<AiCompletion> ReadAsync(Stream input,
        IProgress<AiStreamingProgress>? progress, CancellationToken token,
        Func<string, LocalAiException> error, bool discardReasoning = false)
    {
        var state = new AssemblyState(progress, token, error, discardReasoning);
        using var line = new MemoryStream();
        var buffer = new byte[4096];
        var receivedBytes = 0;
        var firstLine = true;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0) break;
            receivedBytes = checked(receivedBytes + count);
            if (receivedBytes > QwenAiClient.MaximumStreamingResponseBytes) throw error("response_too_large");
            for (var index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                if (buffer[index] != (byte)'\n')
                {
                    line.WriteByte(buffer[index]);
                    if (line.Length > LocalAiClient.MaximumResponseBytes) throw error("response_too_large");
                    continue;
                }
                if (ReadLine()) return state.Complete();
            }
        }
        if (line.Length > 0 && ReadLine()) return state.Complete();
        if (state.EndEvent()) return state.Complete();
        throw error("incomplete_stream");

        bool ReadLine()
        {
            var length = checked((int)line.Length);
            var bytes = line.GetBuffer();
            if (length > 0 && bytes[length - 1] == (byte)'\r') length--;
            var text = StrictUtf8.GetString(bytes, 0, length);
            line.SetLength(0);
            if (firstLine) { text = text.TrimStart('\uFEFF'); firstLine = false; }
            return state.Line(text);
        }
    }

    private sealed class AssemblyState(IProgress<AiStreamingProgress>? progress,
        CancellationToken token, Func<string, LocalAiException> error, bool discardReasoning)
    {
        private readonly StringBuilder _data = new();
        private readonly StringBuilder _answer = new();
        private string? _eventName;
        private string? _finishReason;
        private string? _refusal;
        private AiTokenUsage? _usage;
        private bool _usageReceived;
        private bool _invalidUsage;
        private bool _done;
        private int _eventBytes;

        internal bool Line(string line)
        {
            token.ThrowIfCancellationRequested();
            if (line.Length == 0) return EndEvent();
            if (line[0] == ':') return false;
            var separator = line.IndexOf(':');
            var name = separator < 0 ? line : line[..separator];
            var value = separator < 0 ? string.Empty : line[(separator + 1)..];
            if (value.StartsWith(' ')) value = value[1..];
            switch (name)
            {
                case "data":
                    _eventBytes = checked(_eventBytes + StrictUtf8.GetByteCount(value) + (_data.Length == 0 ? 0 : 1));
                    if (_eventBytes > LocalAiClient.MaximumResponseBytes) throw error("response_too_large");
                    if (_data.Length != 0) _data.Append('\n');
                    _data.Append(value);
                    if (_data.Length > LocalAiClient.MaximumResponseBytes) throw error("response_too_large");
                    break;
                case "event":
                    if (_eventName is not null) throw error("invalid_response");
                    _eventName = value;
                    break;
                // SSE id/retry and unknown extension fields have no effect on the answer.
            }
            return false;
        }

        internal bool EndEvent()
        {
            token.ThrowIfCancellationRequested();
            var eventName = _eventName;
            _eventName = null;
            _eventBytes = 0;
            if (eventName is "error")
            {
                try
                {
                    using var body = JsonDocument.Parse(_data.ToString(), new JsonDocumentOptions { MaxDepth = 16 });
                    var rootError = body.RootElement;
                    var errorPayload = rootError.ValueKind == JsonValueKind.Object && rootError.TryGetProperty("error", out var inner)
                        ? inner : rootError;
                    throw ProviderQuotaDetails.EnvelopeError(errorPayload, error, "request_failed");
                }
                catch (JsonException) { throw error("request_failed"); }
            }
            if (eventName is not (null or "" or "message")) throw error("unsupported_response");
            if (_data.Length == 0) return false;
            var data = _data.ToString();
            _data.Clear();
            if (data == "[DONE]")
            {
                if (_finishReason is null) throw error("incomplete_stream");
                _done = true;
                return true;
            }
            using var json = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 16 });
            var root = json.RootElement;
            if (Optional(root, "error") is { ValueKind: not JsonValueKind.Null } failure)
                throw ProviderQuotaDetails.EnvelopeError(failure, error, "request_failed");
            var choices = Required(root, "choices");
            if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() > 1)
                throw error("invalid_response");
            var usage = Optional(root, "usage");
            if (usage is { ValueKind: not JsonValueKind.Null })
            {
                if (_usageReceived) throw error("invalid_response");
                if (usage.Value.ValueKind != JsonValueKind.Object) throw error("invalid_response");
                _usageReceived = true;
                _usage = AiTokenUsage.ReadOptional(root, out _invalidUsage);
            }
            if (choices.GetArrayLength() == 0)
            {
                if (_finishReason is null || usage is null or { ValueKind: JsonValueKind.Null })
                    throw error("invalid_response");
                return false;
            }
            var choice = choices[0];
            var index = Required(choice, "index");
            if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var choiceIndex) || choiceIndex != 0)
                throw error("invalid_response");
            var delta = Required(choice, "delta");
            if (delta.ValueKind != JsonValueKind.Object) throw error("invalid_response");
            if (NonNull(delta, "tool_calls") || NonNull(delta, "function_call")) throw error("unsupported_response");
            var role = StringOrNull(delta, "role");
            if (role is not null && role != "assistant") throw error("unsupported_response");
            var reasoning = StringOrNull(delta, "reasoning_content");
            if (!string.IsNullOrEmpty(reasoning))
            {
                if (!discardReasoning) throw error("unsupported_response");
                if (_finishReason is not null) throw error("invalid_response");
                // The stream byte limit still applies; reasoning is never appended, previewed or retained.
            }
            var refusal = StringOrNull(delta, "refusal");
            if (!string.IsNullOrEmpty(refusal))
            {
                if ((_refusal?.Length ?? 0) + refusal.Length > MaximumAnswerCharacters) throw error("response_too_large");
                _refusal += refusal;
            }
            var content = StringOrNull(delta, "content");
            if (!string.IsNullOrEmpty(content))
            {
                if (_finishReason is not null) throw error("invalid_response");
                if (_answer.Length + content.Length > MaximumAnswerCharacters) throw error("response_too_large");
                _answer.Append(content);
                progress?.Report(new(_answer.Length, _answer.ToString()));
                token.ThrowIfCancellationRequested();
            }
            var finish = StringOrNull(choice, "finish_reason");
            if (finish is not null)
            {
                if (_finishReason is not null) throw error("invalid_response");
                if (finish is "tool_calls" or "function_call") throw error("unsupported_response");
                if (finish is not ("stop" or "length" or "content_filter")) throw error("unsupported_response");
                _finishReason = finish;
            }
            return false;
        }

        internal AiCompletion Complete()
        {
            token.ThrowIfCancellationRequested();
            if (!_done || _finishReason is null) throw error("incomplete_stream");
            var response = JsonSerializer.SerializeToElement(new
            {
                choices = new[] { new { message = new { role = "assistant", content = _answer.ToString(), refusal = _refusal }, finish_reason = _finishReason } }
            });
            return AiCompletionParser.Parse(response, token, error) with { Usage = _usage, HasInvalidTokenUsage = _invalidUsage };
        }

        private JsonElement Required(JsonElement value, string name) => Optional(value, name) ?? throw error("invalid_response");

        private JsonElement? Optional(JsonElement value, string name)
        {
            if (value.ValueKind != JsonValueKind.Object) throw error("invalid_response");
            JsonElement? found = null;
            foreach (var property in value.EnumerateObject())
            {
                if (!property.NameEquals(name)) continue;
                if (found is not null) throw error("invalid_response");
                found = property.Value;
            }
            return found;
        }

        private bool NonNull(JsonElement value, string name) => Optional(value, name) is { ValueKind: not JsonValueKind.Null };

        private string? StringOrNull(JsonElement value, string name)
        {
            var element = Optional(value, name);
            if (element is null or { ValueKind: JsonValueKind.Null }) return null;
            if (element.Value.ValueKind != JsonValueKind.String) throw error("invalid_response");
            var text = element.Value.GetString();
            if (text?.IndexOf('\0') >= 0) throw error("invalid_response");
            return text;
        }
    }
}
