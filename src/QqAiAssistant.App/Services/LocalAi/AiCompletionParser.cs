using System.Text.Json;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>Pure closed answer parser shared by independently authenticated providers.</summary>
internal static class AiCompletionParser
{
    // Sized for the 65,536-token answer allowance, not for a short reply.
    private const int MaximumAnswerCharacters = 400_000;

    internal static AiCompletion Parse(JsonElement response, CancellationToken token,
        Func<string, LocalAiException> error)
    {
        if (response.ValueKind == JsonValueKind.Object && response.TryGetProperty("error", out var failure) &&
            failure.ValueKind == JsonValueKind.Object)
            throw ProviderQuotaDetails.EnvelopeError(failure, error, "invalid_response");
        var choices = RequiredProperty(response, "choices", error);
        if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() != 1) throw error("invalid_response");
        var choice = choices[0];
        var message = RequiredProperty(choice, "message", error);
        if (RequiredString(message, "role", 16, error) != "assistant" ||
            HasNonNullProperty(message, "tool_calls", error) || HasNonNullProperty(message, "function_call", error))
            throw error("unsupported_response");
        var finishReason = RequiredString(choice, "finish_reason", 32, error);
        if (finishReason is "tool_calls" or "function_call") throw error("unsupported_response");
        var answer = OptionalString(message, "content", MaximumAnswerCharacters, error)?.Trim() ?? string.Empty;
        var refusal = OptionalString(message, "refusal", MaximumAnswerCharacters, error);
        var usage = AiTokenUsage.ReadOptional(response, out var invalidUsage);
        token.ThrowIfCancellationRequested();
        if (finishReason == "content_filter" || !string.IsNullOrWhiteSpace(refusal))
            return new AiCompletion("模型未提供可用回答；请缩小问题或更换问题。", AiCompletionStatus.Refused,
                finishReason == "content_filter" ? "content_filter" : "refusal") { Usage = usage, HasInvalidTokenUsage = invalidUsage };
        if (finishReason is not "stop" and not "length") throw error("unsupported_response");
        if (string.IsNullOrWhiteSpace(answer)) throw error("empty_response");
        return new AiCompletion(answer, finishReason == "stop" ? AiCompletionStatus.Completed :
            AiCompletionStatus.Incomplete, finishReason) { Usage = usage, HasInvalidTokenUsage = invalidUsage };
    }

    private static JsonElement RequiredProperty(JsonElement value, string name, Func<string, LocalAiException> error)
    {
        if (value.ValueKind != JsonValueKind.Object) throw error("invalid_response");
        var matches = value.EnumerateObject().Where(property => property.NameEquals(name)).ToArray();
        if (matches.Length != 1) throw error("invalid_response");
        return matches[0].Value;
    }

    private static string RequiredString(JsonElement value, string name, int maximumLength,
        Func<string, LocalAiException> error)
    {
        var property = RequiredProperty(value, name, error);
        if (property.ValueKind != JsonValueKind.String) throw error("invalid_response");
        var text = property.GetString();
        if (string.IsNullOrWhiteSpace(text) || text.Length > maximumLength || text.IndexOf('\0') >= 0)
            throw error("invalid_response");
        return text;
    }

    private static string? OptionalString(JsonElement value, string name, int maximumLength,
        Func<string, LocalAiException> error)
    {
        if (value.ValueKind != JsonValueKind.Object) throw error("invalid_response");
        if (!value.TryGetProperty(name, out _)) return null;
        var property = RequiredProperty(value, name, error);
        if (property.ValueKind == JsonValueKind.Null) return null;
        if (property.ValueKind != JsonValueKind.String) throw error("invalid_response");
        var text = property.GetString();
        if (text is null || text.Length > maximumLength || text.IndexOf('\0') >= 0) throw error("invalid_response");
        return text;
    }

    private static bool HasNonNullProperty(JsonElement value, string name, Func<string, LocalAiException> error) =>
        value.TryGetProperty(name, out _) && RequiredProperty(value, name, error).ValueKind != JsonValueKind.Null;
}
