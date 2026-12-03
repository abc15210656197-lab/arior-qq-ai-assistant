using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.Harness;

public enum HarnessProviderRequestKind { ChatCompletions, Responses }

public sealed class HarnessProviderRequestException(string code) : Exception(code switch
{
    "harness_provider_denied" => "当前模型渠道尚未获准调用；没有发送请求。",
    "harness_request_too_large" => "模型请求超过本机保护上限；没有发送请求。",
    "harness_image_not_authorized" => "图片来源或视觉保护量尚未获准；没有发送请求。",
    "harness_tool_not_authorized" => "模型请求包含未获准的工具；没有发送请求。",
    "harness_context_window_exceeded" => "本次输入超过模型单次上下文的保护范围；请分段读取，累计用量没有因此限额。",
    _ => "模型请求格式或选项未通过校验；没有发送请求。"
})
{
    public string Code { get; } = code;
}

/// <summary>An immutable wire snapshot. Its ToString deliberately excludes model input.</summary>
public sealed class HarnessPreparedProviderRequest
{
    private readonly HarnessFullReadImageRequest? _fullReadImages;

    internal HarnessPreparedProviderRequest(HarnessProviderRequestKind kind, string json, int output, long visualTokens,
        long inlineImagePayloadUtf8Bytes = 0, long? textTokens = null, HarnessFullReadImageRequest? fullReadImages = null)
    {
        Kind = kind; Json = json; MaximumOutputTokens = output;
        Utf8ByteCount = Encoding.UTF8.GetByteCount(json);
        _fullReadImages = fullReadImages;
        VisualInputReservationTokens = visualTokens + (fullReadImages?.VisualTokens ?? 0);
        InlineImagePayloadUtf8Bytes = inlineImagePayloadUtf8Bytes + (fullReadImages?.ImagePayloadBytes ?? 0);
        var additionalFramingBytes = (fullReadImages?.MetadataBytes ?? Utf8ByteCount) - Utf8ByteCount;
        TextInputReservationTokens = checked((textTokens ?? (Utf8ByteCount - inlineImagePayloadUtf8Bytes)) + additionalFramingBytes);
        InputReservationTokens = checked(TextInputReservationTokens + HarnessProviderRequestPolicy.InputFramingReserve + VisualInputReservationTokens);
    }
    public HarnessProviderRequestKind Kind { get; }
    public string Json { get; }
    public int Utf8ByteCount { get; }
    public int MaximumOutputTokens { get; }
    public long VisualInputReservationTokens { get; }
    public long InlineImagePayloadUtf8Bytes { get; }
    internal long TextInputReservationTokens { get; }
    public long InputReservationTokens { get; }
    internal HttpContent CreateHttpContent() => _fullReadImages ??
        (HttpContent)new StringContent(Json, Encoding.UTF8, "application/json");
    internal IReadOnlyList<string> InjectedImageIds { get; set; } = [];
    /// <summary>
    /// True when no output cap was sent (the model uses its own maximum). <see cref="MaximumOutputTokens"/> is then only
    /// the reservation estimate, so a longer reported output is counted, not treated as unknown usage.
    /// </summary>
    public bool OutputUncapped { get; init; }
    public override string ToString() => "Captured harness provider request";
}

/// <summary>
/// A closed JSON policy, not an HTTP proxy or tokenizer. Counts the entire rewritten
/// UTF-8 body conservatively, including tools/history, and adds authorized visual bounds.
/// Provider approval is supplied by the host; a key cannot establish free-quota safety.
/// </summary>
public static class HarnessProviderRequestPolicy
{
    public const int MaximumRequestBytes = 8 * 1024 * 1024;
    public const int InputFramingReserve = 8192;
    private sealed class ImageAccounting(bool estimateTokens)
    {
        internal readonly bool EstimateTokens = estimateTokens;
        internal long Visual;
        internal long PayloadBytes;
        internal long PayloadTokens;
    }
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly HashSet<string> ChatProperties = new(StringComparer.Ordinal)
    {
        "model", "messages", "stream", "stream_options", "store", "n", "background",
        "max_tokens", "max_completion_tokens", "max_output_tokens", "reasoning_effort", "reasoning",
        "enable_thinking", "thinking_budget", "tools", "tool_choice", "parallel_tool_calls",
        "preserve_thinking",
        "temperature", "top_p", "stop", "presence_penalty", "frequency_penalty", "seed",
        "response_format", "logit_bias", "logprobs", "top_logprobs", "user", "metadata",
        "service_tier", "prompt_cache_key", "prompt_cache_retention"
    };
    private static readonly HashSet<string> ResponsesProperties = new(StringComparer.Ordinal)
    {
        "model", "input", "instructions", "stream", "store", "background", "n",
        "max_tokens", "max_completion_tokens", "max_output_tokens", "reasoning", "reasoning_effort",
        "enable_thinking", "thinking_budget", "tools", "tool_choice", "parallel_tool_calls",
        "temperature", "top_p", "text", "include", "metadata", "service_tier",
        "prompt_cache_key", "prompt_cache_retention", "truncation", "safety_identifier", "user"
    };

    public static HarnessPreparedProviderRequest Capture(HarnessQuestionBinding binding,
        HarnessProviderRequestKind kind, ReadOnlySpan<byte> utf8Json, bool providerAllowed) =>
        Capture(binding, kind, utf8Json, providerAllowed, estimateTextTokens: false);

    internal static HarnessPreparedProviderRequest Capture(HarnessQuestionBinding binding,
        HarnessProviderRequestKind kind, ReadOnlySpan<byte> utf8Json, bool providerAllowed, bool estimateTextTokens)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!providerAllowed) throw Error("harness_provider_denied");
        if (!Enum.IsDefined(kind)) throw Error();
        if (utf8Json.Length is < 2 or > MaximumRequestBytes) throw Error("harness_request_too_large");
        try
        {
            using var parsed = JsonDocument.Parse(utf8Json.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
            ValidateUniqueProperties(parsed.RootElement);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object) throw Error();
            var root = JsonNode.Parse(parsed.RootElement.GetRawText())!.AsObject();
            var allowed = kind == HarnessProviderRequestKind.ChatCompletions ? ChatProperties : ResponsesProperties;
            if (root.Any(property => !allowed.Contains(property.Key))) throw Error();
            if (root["n"] is { } n && (!n.AsValue().TryGetValue<int>(out var count) || count != 1)) throw Error();
            if (root["background"] is { } background && (!Boolean(background, out var enabled) || enabled)) throw Error();
            if (root["parallel_tool_calls"] is { } parallel && !Boolean(parallel, out _)) throw Error();
            if (root["service_tier"] is { } tier && String(tier) is not "default") throw Error();
            if (root["prompt_cache_retention"] is { } retention && String(retention) is not "in_memory") throw Error();
            ValidateTools(root["tools"], kind, binding);
            ValidateToolChoice(root["tool_choice"], kind, binding);
            var images = new ImageAccounting(estimateTextTokens);
            if (kind == HarnessProviderRequestKind.ChatCompletions)
            {
                if (root["messages"] is not JsonArray { Count: > 0 and <= 4096 } messages) throw Error();
                foreach (var message in messages) ValidateMessage(message, kind, binding, images);
            }
            else
            {
                if (root["instructions"] is not null && String(root["instructions"]) is null) throw Error();
                ValidateResponsesInput(root["input"], binding, images);
            }

            root["model"] = binding.Model;
            root["stream"] = true;
            root["store"] = false;
            root.Remove("max_tokens"); root.Remove("max_completion_tokens"); root.Remove("max_output_tokens");
            root.Remove("thinking_budget"); root.Remove("reasoning_effort"); root.Remove("reasoning");
            root.Remove("preserve_thinking");
            var completionTokens = HarnessModelContextPolicy.CompletionReserve(binding.Provider, binding.Model, binding.MaximumOutputTokens);
            if (kind == HarnessProviderRequestKind.ChatCompletions)
            {
                if (binding.Provider == "qwen" && QwenAiDefaults.IsApprovedModel(binding.Model))
                    completionTokens = QwenOutputPolicy.MaximumCompletionTokens(binding.Model, binding.ReasoningEffort, binding.MaximumOutputTokens);
                // Qwen needs an explicit allowance (answer plus thinking); other models use their own maximum.
                if (binding.Provider == "qwen" && QwenAiDefaults.IsApprovedModel(binding.Model)) root["max_completion_tokens"] = completionTokens;
                root["stream_options"] = new JsonObject { ["include_usage"] = true };
                root.Remove("background");
                if (binding.Provider == "qwen" && QwenAiDefaults.IsApprovedModel(binding.Model))
                {
                    var effort = ReasoningEffortPolicy.Resolve(true, binding.Model, binding.ReasoningEffort);
                    root["enable_thinking"] = effort != "none";
                    root["preserve_thinking"] = false;
                    if (effort != "none") root["thinking_budget"] = QwenOutputPolicy.ThinkingTokens(binding.Model, effort);
                }
                else
                {
                    // "none" is this app's "service default": another API service gets no reasoning field.
                    if (binding.ReasoningEffort is { } effort && !(binding.Provider == "qwen" && effort == "none"))
                        root["reasoning_effort"] = effort;
                    if (root.ContainsKey("enable_thinking") || binding.Provider is "qwen" or "aliyun" ||
                        binding.Model.StartsWith("qwen", StringComparison.OrdinalIgnoreCase))
                        root["enable_thinking"] = binding.ReasoningEffort is not null and not "none";
                }
            }
            else
            {
                root["background"] = false;
                root["truncation"] = "disabled";
                root.Remove("enable_thinking");
                if (binding.ReasoningEffort is { } effort) root["reasoning"] = new JsonObject { ["effort"] = effort };
                if (root["include"] is { } include && (include is not JsonArray includes ||
                    includes.Any(item => String(item) != "reasoning.encrypted_content"))) throw Error();
            }
            var json = root.ToJsonString(JsonOptions);
            if (Encoding.UTF8.GetByteCount(json) > MaximumRequestBytes) throw Error("harness_request_too_large");
            long? textTokens = estimateTextTokens ? RequestTokenEstimator.EstimateUpperTokens(json) - images.PayloadTokens : null;
            var prepared = new HarnessPreparedProviderRequest(kind, json, completionTokens, images.Visual, images.PayloadBytes, textTokens)
            {
                OutputUncapped = kind != HarnessProviderRequestKind.ChatCompletions ||
                    !(binding.Provider == "qwen" && QwenAiDefaults.IsApprovedModel(binding.Model))
            };
            EnsureContextFits(binding, prepared);
            return prepared;
        }
        catch (HarnessProviderRequestException) { throw; }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or
            ArgumentException or OverflowException)
        { throw Error(); }
    }

    internal static HarnessPreparedProviderRequest AddFullReadImages(HarnessQuestionBinding binding,
        HarnessPreparedProviderRequest original, IReadOnlyList<HarnessFullReadImagePart> images)
    {
        if (images.Count == 0) return original;
        var content = new HarnessFullReadImageRequest(original, images);
        var prepared = new HarnessPreparedProviderRequest(original.Kind, original.Json, original.MaximumOutputTokens,
            original.VisualInputReservationTokens, original.InlineImagePayloadUtf8Bytes, original.TextInputReservationTokens, content)
        {
            OutputUncapped = original.OutputUncapped,
            InjectedImageIds = original.InjectedImageIds
        };
        EnsureContextFits(binding, prepared);
        return prepared;
    }

    private static void EnsureContextFits(HarnessQuestionBinding binding, HarnessPreparedProviderRequest request)
    {
        var responseThinkingReserve = request.Kind == HarnessProviderRequestKind.Responses && binding.Provider == "qwen" &&
            binding.ReasoningEffort is not null and not "none" ? 8192 : 0;
        if (request.InputReservationTokens > HarnessModelContextPolicy.Window(binding.Provider, binding.Model) -
            request.MaximumOutputTokens - responseThinkingReserve)
            throw Error("harness_context_window_exceeded");
    }

    private static void ValidateTools(JsonNode? node, HarnessProviderRequestKind kind, HarnessQuestionBinding binding)
    {
        if (node is null) return;
        if (node is not JsonArray { Count: <= 512 } tools) throw Error("harness_tool_not_authorized");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in tools)
        {
            if (item is not JsonObject tool || String(tool["type"]) != "function") throw Error("harness_tool_not_authorized");
            var function = kind == HarnessProviderRequestKind.ChatCompletions ? tool["function"] as JsonObject : tool;
            if (function is null || !AllowedName(function["name"], binding, out var name) || !names.Add(name))
                throw Error("harness_tool_not_authorized");
            string[] properties = kind == HarnessProviderRequestKind.ChatCompletions
                ? new[] { "name", "description", "parameters", "strict" }
                : ["type", "name", "description", "parameters", "strict"];
            if (function.Any(property => !properties.Contains(property.Key, StringComparer.Ordinal)) ||
                kind == HarnessProviderRequestKind.ChatCompletions && tool.Any(property => property.Key is not "type" and not "function"))
                throw Error("harness_tool_not_authorized");
        }
    }

    private static void ValidateToolChoice(JsonNode? choice, HarnessProviderRequestKind kind, HarnessQuestionBinding binding)
    {
        if (choice is null || String(choice) is "none" or "auto" or "required") return;
        if (choice is not JsonObject obj || String(obj["type"]) != "function") throw Error("harness_tool_not_authorized");
        var name = kind == HarnessProviderRequestKind.ChatCompletions ? obj["function"]?["name"] : obj["name"];
        if (!AllowedName(name, binding, out _) ||
            obj.Any(property => property.Key != "type" && property.Key != (kind == HarnessProviderRequestKind.ChatCompletions ? "function" : "name")) ||
            kind == HarnessProviderRequestKind.ChatCompletions && (obj["function"] is not JsonObject function || function.Any(p => p.Key != "name")))
            throw Error("harness_tool_not_authorized");
    }

    private static void ValidateMessage(JsonNode? node, HarnessProviderRequestKind kind,
        HarnessQuestionBinding binding, ImageAccounting images)
    {
        if (node is not JsonObject message || String(message["role"]) is not
            ("system" or "developer" or "user" or "assistant" or "tool")) throw Error();
        if (message.Any(p => p.Key is not ("role" or "content" or "name" or "tool_call_id" or "tool_calls" or
            "refusal" or "reasoning_content" or "type" or "id" or "status"))) throw Error();
        var content = message["content"];
        if (content is JsonArray parts)
            foreach (var part in parts) ValidateContentPart(part, kind, binding, images);
        else if (content is not null && String(content) is null) throw Error();
        if (message["tool_calls"] is { } calls)
        {
            if (calls is not JsonArray toolCalls) throw Error("harness_tool_not_authorized");
            foreach (var toolCall in toolCalls)
                if (toolCall is not JsonObject call || String(call["type"]) != "function" ||
                    !AllowedName(call["function"]?["name"], binding, out _)) throw Error("harness_tool_not_authorized");
        }
        if (message.ContainsKey("function_call")) throw Error("harness_tool_not_authorized");
    }

    private static void ValidateResponsesInput(JsonNode? node, HarnessQuestionBinding binding, ImageAccounting images)
    {
        if (String(node) is { } text && !string.IsNullOrWhiteSpace(text)) return;
        if (node is not JsonArray { Count: > 0 and <= 4096 } input) throw Error();
        foreach (var item in input)
        {
            if (item is not JsonObject entry) throw Error();
            switch (String(entry["type"]))
            {
                case null:
                case "message":
                    ValidateMessage(entry, HarnessProviderRequestKind.Responses, binding, images);
                    break;
                case "function_call":
                    if (!AllowedName(entry["name"], binding, out _)) throw Error("harness_tool_not_authorized");
                    if (entry.Any(p => p.Key is not ("type" or "id" or "call_id" or "name" or "arguments" or "status"))) throw Error();
                    break;
                case "function_call_output":
                    if (entry.Any(p => p.Key is not ("type" or "id" or "call_id" or "output" or "status"))) throw Error();
                    if (entry["output"] is JsonArray output)
                        foreach (var part in output) ValidateContentPart(part, HarnessProviderRequestKind.Responses, binding, images);
                    else if (String(entry["output"]) is null) throw Error();
                    break;
                case "reasoning":
                    // Only inline content; a server-side item reference could conceal unmeasured history.
                    if (entry.Any(p => p.Key is not ("type" or "id" or "encrypted_content" or "summary" or "status")) ||
                        string.IsNullOrEmpty(String(entry["encrypted_content"]))) throw Error();
                    break;
                default: throw Error();
            }
        }
    }

    private static void ValidateContentPart(JsonNode? node, HarnessProviderRequestKind kind,
        HarnessQuestionBinding binding, ImageAccounting images)
    {
        if (node is not JsonObject part) throw Error();
        var type = String(part["type"]);
        if (type is "text" or "input_text" or "output_text")
        { if (String(part["text"]) is null || part.Any(p => p.Key is not ("type" or "text" or "annotations"))) throw Error(); return; }
        if (type == "refusal")
        { if (String(part["refusal"]) is null || part.Any(p => p.Key is not ("type" or "refusal"))) throw Error(); return; }
        string? url = null;
        if (kind == HarnessProviderRequestKind.ChatCompletions && type == "image_url")
        {
            if (part.Any(p => p.Key is not ("type" or "image_url")) || part["image_url"] is JsonObject imageOptions &&
                imageOptions.Any(p => p.Key is not ("url" or "detail"))) throw Error("harness_image_not_authorized");
            url = part["image_url"] is JsonObject image ? String(image["url"]) : String(part["image_url"]);
        }
        else if (kind == HarnessProviderRequestKind.Responses && type == "input_image")
        {
            if (part.Any(p => p.Key is not ("type" or "image_url" or "detail"))) throw Error("harness_image_not_authorized");
            url = String(part["image_url"]);
        }
        else throw Error("harness_image_not_authorized");
        images.Visual = checked(images.Visual + ImageBound(url, binding));
        var comma = url!.IndexOf(',');
        // Keep the JSON field and data-URI prefix; binary data is represented by the host's visual bound.
        images.PayloadBytes = checked(images.PayloadBytes + Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(url, JsonOptions)) -
            Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(url[..(comma + 1)], JsonOptions)));
        if (images.EstimateTokens)
            images.PayloadTokens = checked(images.PayloadTokens + RequestTokenEstimator.EstimateUpperTokens(url.AsSpan(comma + 1)));
    }

    private static long ImageBound(string? url, HarnessQuestionBinding binding)
    {
        if (url is null || !url.StartsWith("data:image/", StringComparison.Ordinal)) throw Error("harness_image_not_authorized");
        var comma = url.IndexOf(',');
        if (comma < 0 || url[..comma] is not ("data:image/png;base64" or "data:image/jpeg;base64" or
            "data:image/webp;base64" or "data:image/gif;base64")) throw Error("harness_image_not_authorized");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(url[(comma + 1)..]); }
        catch (FormatException) { throw Error("harness_image_not_authorized"); }
        try
        {
            if (bytes.Length == 0) throw Error("harness_image_not_authorized");
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            return binding.AuthorizedImageTokenBounds.TryGetValue(hash, out var bound) ? bound :
                throw Error("harness_image_not_authorized");
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void ValidateUniqueProperties(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in node.EnumerateObject())
            { if (!names.Add(property.Name)) throw Error(); ValidateUniqueProperties(property.Value); }
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var item in node.EnumerateArray()) ValidateUniqueProperties(item);
    }
    private static bool AllowedName(JsonNode? node, HarnessQuestionBinding binding, out string name)
    { name = String(node) ?? string.Empty; return binding.AllowedToolNames.Contains(name); }
    private static string? String(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static bool Boolean(JsonNode node, out bool result)
    { result = false; return node is JsonValue value && value.TryGetValue(out result); }
    private static HarnessProviderRequestException Error(string code = "harness_invalid_request") => new(code);
}
