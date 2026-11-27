using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace QqAiAssistant.App.Services.LocalAi;

// Only scope and time can leave this parser. Provider messages can contain addresses, keys and prompts.
internal readonly record struct ProviderQuotaDetails(bool Account, DateTimeOffset? RetryAtUtc)
{
    internal LocalAiException Apply(LocalAiException error) =>
        new(error.Code, error.Message) { IsAccountQuota = Account, RetryAtUtc = RetryAtUtc };

    internal static async Task<LocalAiException> HttpErrorAsync(HttpResponseMessage response,
        Func<string, LocalAiException> error, string defaultCode, CancellationToken token)
    {
        if ((int)response.StatusCode is not (402 or 403 or 429 or 503)) return error(defaultCode);
        var now = DateTimeOffset.UtcNow;
        var retry = response.Headers.RetryAfter;
        var headerTime = retry?.Date ?? (retry?.Delta is { } delta && delta <= DateTimeOffset.MaxValue - now ? now + delta : null);
        const int maximum = 16 * 1024;
        ProviderQuotaDetails details = default;
        if (response.Content.Headers.ContentLength is not > maximum)
        {
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var buffer = new byte[maximum + 1];
                var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
                if (length is > 0 and <= maximum)
                {
                    using var body = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 16 });
                    details = Read(Child(body.RootElement, "error") ?? body.RootElement, now);
                }
            }
            catch (Exception e) when (e is IOException or HttpRequestException or JsonException) { }
        }
        var code = details.Account ? "rate_limited" : defaultCode;
        return (details with { RetryAtUtc = Later(details.RetryAtUtc, Future(headerTime, now)) }).Apply(error(code));
    }

    internal static LocalAiException CliError(JsonElement value, LocalAiException? previous, bool terminal)
    {
        var message = Text(value, "message");
        var now = DateTimeOffset.UtcNow;
        var details = Read(value, now, codex: true);
        var info = Text(value, "codexErrorInfo");
        var code = details.Account || info is "usageLimitExceeded" or "rateLimitExceeded" ? "provider_rate_limited" :
            CodexCliAiClient.ClassifyProviderError(message);
        if (code is null)
        {
            if (previous is not null && (!terminal || (info is null &&
                (string.IsNullOrWhiteSpace(message) || message.Trim().Equals("turn failed", StringComparison.OrdinalIgnoreCase)))))
                return previous;
            return CodexCliAiClient.Error("provider_error");
        }
        if (code == "provider_rate_limited" && message is { Length: <= 16384 } &&
            (message.StartsWith("unexpected status 429", StringComparison.OrdinalIgnoreCase) ||
             message.StartsWith("exceeded retry limit, last status: 429", StringComparison.OrdinalIgnoreCase)) &&
            message.IndexOf('{') is >= 0 and var jsonStart)
        {
            // codex exec can include one JSON error envelope followed by "url: ...".
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(message[jsonStart..]), new JsonReaderOptions { MaxDepth = 16 });
            try
            {
                using var body = JsonDocument.ParseValue(ref reader);
                if (Child(body.RootElement, "error") is { ValueKind: JsonValueKind.Object } envelope)
                    details = Read(envelope, now, codex: true);
            }
            catch (JsonException) { }
        }
        if (code == "provider_rate_limited" && details.Account && previous?.IsAccountQuota == true)
            details = details with { RetryAtUtc = Later(details.RetryAtUtc, previous.RetryAtUtc) };
        if (code == "provider_rate_limited" && details.RetryAtUtc is null && message is not null)
            details = details with { RetryAtUtc = ExplicitRetryInMessage(message, now) };
        return details.Apply(CodexCliAiClient.Error(code));
    }

    private static DateTimeOffset? ExplicitRetryInMessage(string message, DateTimeOffset now)
    {
        const string at = "try again at ";
        const string after = "try again in ";
        var index = message.LastIndexOf(at, StringComparison.OrdinalIgnoreCase);
        if (index >= 0) return IsoStamp(message[(index + at.Length)..].Trim().TrimEnd('.'), now);
        index = message.LastIndexOf(after, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;
        var words = message[(index + after.Length)..].Trim().TrimEnd('.').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != 2 || !long.TryParse(words[0], NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count <= 0)
            return null;
        long unit = words[1].ToLowerInvariant() switch
        {
            "second" or "seconds" => TimeSpan.TicksPerSecond,
            "minute" or "minutes" => TimeSpan.TicksPerMinute,
            "hour" or "hours" => TimeSpan.TicksPerHour,
            _ => 0
        };
        return unit > 0 && count <= (DateTimeOffset.MaxValue - now).Ticks / unit ? now.AddTicks(count * unit) : null;
    }

    internal static LocalAiException EnvelopeError(JsonElement value, Func<string, LocalAiException> error, string defaultCode)
    {
        var details = Read(value, DateTimeOffset.UtcNow);
        var limited = details.Account || Text(value, "code") == "rate_limit_exceeded" || Text(value, "type") == "rate_limit_exceeded";
        return details.Apply(error(limited ? "rate_limited" : defaultCode));
    }

    private static ProviderQuotaDetails Read(JsonElement error, DateTimeOffset now, bool codex = false)
    {
        var data = Child(error, "data") ?? error;
        var scope = Text(data, "scope") ?? Text(error, "scope");
        var kind = Text(data, "type") ?? Text(error, "type");
        var code = Text(data, "code") ?? Text(error, "code");
        var message = Text(error, "message")?.Trim();
        bool AccountCode(string? name) => name is "account_quota_exceeded" or
            "workspace_owner_credits_depleted" or "workspace_member_credits_depleted" or
            "workspace_owner_usage_limit_reached" or "workspace_member_usage_limit_reached";
        var account = AccountCode(kind) || AccountCode(code) ||
            ((kind == "usage_limit_reached" || code == "usage_limit_reached") &&
                (codex || scope is "account" or "workspace" || Text(data, "plan_type") is { Length: > 0 })) ||
            (codex && Text(error, "codexErrorInfo") == "usageLimitExceeded") ||
            message?.StartsWith("You've hit your usage limit.", StringComparison.OrdinalIgnoreCase) == true ||
            message?.StartsWith("You’ve hit your usage limit.", StringComparison.OrdinalIgnoreCase) == true ||
            message?.StartsWith("Your workspace is out of credits.", StringComparison.OrdinalIgnoreCase) == true ||
            message?.StartsWith("You hit your spend cap set ", StringComparison.OrdinalIgnoreCase) == true ||
            (scope is "account" or "workspace" && (code is "rate_limit_exceeded" or "insufficient_quota" ||
                kind is "rate_limit_exceeded" or "insufficient_quota"));
        if (scope is not (null or "account" or "workspace") ||
            (Text(data, "limit_id") ?? Text(data, "limitId")) is { Length: > 0 } bucket && bucket != "codex" ||
            Text(data, "normalModelSlug") is { Length: > 0 }) account = false;
        var reset = Stamp(data, "resets_at", now) ?? Stamp(data, "resetsAt", now) ??
            Stamp(data, "retry_at", now) ?? AfterSeconds(data, "resets_in_seconds", now) ?? AfterSeconds(data, "retry_after", now);
        return new(account, reset);
    }

    // Account notifications may also describe an individual model. A model-specific window cannot delay the account.
    internal static bool TryReadCodexAccountWindow(JsonElement snapshot, DateTimeOffset now, out DateTimeOffset? reset)
    {
        reset = null;
        if (snapshot.ValueKind != JsonValueKind.Object || Text(snapshot, "limitId") is not (null or "codex") ||
            (Text(snapshot, "limitId") is null && Text(snapshot, "limitName") is { Length: > 0 }) ||
            Text(snapshot, "normalModelSlug") is { Length: > 0 }) return false;
        if (Text(snapshot, "rateLimitReachedType") is not (null or "rate_limit_reached" or
            "workspace_owner_usage_limit_reached" or "workspace_member_usage_limit_reached")) return true;
        foreach (var (name, threshold) in new[] { ("primary", "usedPercent"), ("secondary", "usedPercent"), ("individualLimit", "remainingPercent") })
        {
            if (Child(snapshot, name) is not { } window || Number(window, threshold) is not { } percent ||
                (threshold == "usedPercent" ? percent < 100 : percent > 0)) continue;
            var stamp = Stamp(window, "resetsAt", now);
            if (stamp is null) { reset = null; return true; }
            reset = Later(reset, stamp);
        }
        return true;
    }

    internal static DateTimeOffset? Later(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null || second > first ? second : first;

    private static DateTimeOffset? Future(DateTimeOffset? stamp, DateTimeOffset now) => stamp > now ? stamp.Value.ToUniversalTime() : null;

    private static DateTimeOffset? Stamp(JsonElement obj, string key, DateTimeOffset now)
    {
        if (Number(obj, key) is long unix && unix is >= 0 and <= 253402300799L)
            return Future(DateTimeOffset.FromUnixTimeSeconds(unix), now);
        return IsoStamp(Text(obj, key), now);
    }

    private static DateTimeOffset? IsoStamp(string? iso, DateTimeOffset now)
    {
        if (iso is not { Length: >= 20 } || iso[10] != 'T' ||
            !(iso.EndsWith('Z') || iso[^6] is '+' or '-' && iso[^3] == ':')) return null;
        return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp) ? Future(stamp, now) : null;
    }

    private static DateTimeOffset? AfterSeconds(JsonElement obj, string key, DateTimeOffset now) =>
        Number(obj, key) is > 0 and var seconds && seconds <= (DateTimeOffset.MaxValue - now).Ticks / TimeSpan.TicksPerSecond
            ? now.AddTicks(seconds * TimeSpan.TicksPerSecond) : null;

    private static JsonElement? Child(JsonElement obj, string key) => obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(key, out var value) ? value : null;
    private static string? Text(JsonElement obj, string key) => Child(obj, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static long? Number(JsonElement obj, string key) => Child(obj, key) is { ValueKind: JsonValueKind.Number } value &&
        value.TryGetInt64(out var n) ? n : null;
}
