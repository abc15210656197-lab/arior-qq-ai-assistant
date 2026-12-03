using System.Text.Json;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>Provider-reported token counts, never an estimate of bytes or billing.</summary>
public sealed record AiTokenUsage(long InputTokens, long OutputTokens, long TotalTokens)
{
    /// <summary>A reported subset of InputTokens; null means the provider did not report a usable cache count.</summary>
    public long? CachedInputTokens { get; init; }
    public int CachedInputReportedRequests { get; init; }

    public static AiTokenUsage? ReadOptional(JsonElement response) => ReadOptional(response, out _);

    internal static AiTokenUsage? ReadOptional(JsonElement response, out bool invalid)
    {
        invalid = false;
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("usage", out _)) return null;
        if (!Single(response, "usage", out var usage))
        {
            invalid = true;
            return null;
        }
        if (usage.ValueKind == JsonValueKind.Null) return null;
        if (usage.ValueKind != JsonValueKind.Object ||
            !Count(usage, "prompt_tokens", out var input) || !Count(usage, "completion_tokens", out var output) ||
            !Count(usage, "total_tokens", out var total) || input + output != total)
        {
            invalid = true;
            return null;
        }
        long? cached = null;
        if (Single(usage, "prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object &&
            Count(details, "cached_tokens", out var reportedCached) && reportedCached <= input)
            cached = reportedCached;
        return new(input, output, total)
        {
            CachedInputTokens = cached,
            CachedInputReportedRequests = cached.HasValue ? 1 : 0
        };
    }

    internal static bool Count(JsonElement value, string name, out long count)
    {
        count = 0;
        return Single(value, name, out var element) && element.ValueKind == JsonValueKind.Number &&
            element.TryGetInt64(out count) && count is >= 0 and <= 1_000_000_000_000;
    }

    internal static bool Single(JsonElement value, string name, out JsonElement element)
    {
        element = default;
        if (value.ValueKind != JsonValueKind.Object) return false;
        var found = false;
        foreach (var property in value.EnumerateObject())
        {
            if (!property.NameEquals(name)) continue;
            if (found) return false;
            found = true;
            element = property.Value;
        }
        return found;
    }
}

public sealed class AiTokenUsageAccumulator
{
    private long _input;
    private long _output;
    private long _total;
    private long _cachedInput;
    public int ReportedRequests { get; private set; }
    public int CachedInputReportedRequests { get; private set; }
    public AiTokenUsage? Usage => ReportedRequests == 0 ? null : new(_input, _output, _total)
    {
        CachedInputTokens = CachedInputReportedRequests == 0 ? null : _cachedInput,
        CachedInputReportedRequests = CachedInputReportedRequests
    };
    public void Add(AiTokenUsage? usage)
    {
        if (usage is null) return;
        _input = checked(_input + usage.InputTokens);
        _output = checked(_output + usage.OutputTokens);
        _total = checked(_total + usage.TotalTokens);
        if (usage.CachedInputTokens is { } cached)
        {
            _cachedInput = checked(_cachedInput + cached);
            CachedInputReportedRequests = checked(CachedInputReportedRequests + 1);
        }
        ReportedRequests++;
    }
}
