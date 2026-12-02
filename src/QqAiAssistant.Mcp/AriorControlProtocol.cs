using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.Mcp;

/// <summary>Local control IPC, deliberately separate from the authorized archive read protocol.</summary>
public static class AriorControlProtocol
{
    public const int MaximumRequestBytes = 16 * 1024;
    public const string DeadlineField = "deadline_utc_ticks";
    public const int MaximumResponseBytes = 2 * 1024 * 1024;
    public const string RecheckAcademicItem = "arior_recheck_academic_item";
    public const string ListReviewItems = "arior_list_review_items";
    public const string GetReviewItem = "arior_get_review_item";
    public const string SubmitReviewChoice = "arior_submit_review_choice";
    public const string RelearnStandaloneReview = "arior_relearn_standalone_review";
    public const string JointLearnStandaloneReview = "arior_joint_learn_standalone_review";
    private const string Prefix = "arior-control-v1-";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Wire = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string PipeNameForCurrentUser()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Arior control requires Windows.");
        using var identity = WindowsIdentity.GetCurrent();
        return PipeNameForSid(identity.User?.Value ?? throw new InvalidOperationException("Windows user identity is unavailable."));
    }

    public static string PipeNameForSid(string sid)
    {
        if (sid is null || sid.Length is < 7 or > 184 || !sid.StartsWith("S-1-", StringComparison.Ordinal) ||
            sid.AsSpan(4).ContainsAnyExcept("0123456789-"))
            throw new ArgumentException("A Windows user SID is required.", nameof(sid));
        return Prefix + Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(sid))).ToLowerInvariant();
    }

    public static void ValidatePipeName(string name)
    {
        if (name is null || name.Length != Prefix.Length + 64 || !name.StartsWith(Prefix, StringComparison.Ordinal) ||
            name.AsSpan(Prefix.Length).ContainsAnyExcept("0123456789abcdef"))
            throw new ArgumentException("A user-specific local Arior pipe name is required.", nameof(name));
    }

    public static void ValidateArguments(string tool, JsonElement arguments)
    {
        if (!AriorControlToolCatalog.Names.Contains(tool, StringComparer.Ordinal) || arguments.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Unknown Arior tool or invalid arguments.");
        var properties = arguments.EnumerateObject().ToArray();
        if (tool == "arior_get_group_memory")
        {
            if (properties.Length != 1 || properties[0].Name != "group_id" || properties[0].Value.ValueKind != JsonValueKind.String)
                throw new ArgumentException("A single group_id is required.");
            ConversationRef.RequireQqId(properties[0].Value.GetString()!, "group_id");
        }
        else if (tool == RecheckAcademicItem)
        {
            if (properties.Length != 1 || properties[0].Name != "item_id" || properties[0].Value.ValueKind != JsonValueKind.String ||
                properties[0].Value.GetString() is not { Length: 32 } id || id.AsSpan().ContainsAnyExcept("0123456789abcdef"))
                throw new ArgumentException("A single saved academic item_id (32 lowercase hex characters) is required.");
        }
        else if (tool == "arior_retry_group_backfill")
        {
            if (properties.Length != 3 || !arguments.TryGetProperty("group_id", out var group) ||
                group.ValueKind != JsonValueKind.String || !arguments.TryGetProperty("start_utc", out var start) ||
                start.ValueKind != JsonValueKind.String || !arguments.TryGetProperty("end_utc", out var end) ||
                end.ValueKind != JsonValueKind.String || ReadHistoryTime(start.GetString()) >= ReadHistoryTime(end.GetString()))
                throw new ArgumentException("A group and the exact increasing start_utc and end_utc are required.");
            ConversationRef.RequireQqId(group.GetString()!, "group_id");
        }
        else if (properties.Length != 0) throw new ArgumentException("This tool does not accept arguments.");
    }

    // The standalone review window uses these operations directly over the same-user pipe.
    // The model-facing MCP catalog deliberately does not contain them.
    public static bool IsLocalReviewOperation(string tool) =>
        tool is ListReviewItems or GetReviewItem or SubmitReviewChoice or RelearnStandaloneReview or JointLearnStandaloneReview;

    public static void ValidateLocalReviewArguments(string tool, JsonElement arguments)
    {
        if (!IsLocalReviewOperation(tool) || arguments.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Unknown review operation or invalid arguments.");
        var names = arguments.EnumerateObject().Select(property => property.Name).ToArray();
        if (tool == ListReviewItems)
        {
            if (names.Length != 0) throw new ArgumentException("Listing review items does not accept arguments.");
            return;
        }

        string? Read(string name) => arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        static bool ValidToken(string? value) => value is { Length: 64 } &&
            !value.AsSpan().ContainsAnyExcept("0123456789abcdef");
        if (tool is RelearnStandaloneReview or JointLearnStandaloneReview)
        {
            if (names.Length != 1 || !ValidToken(Read("review_context")))
                throw new ArgumentException("A current review context is required.");
            return;
        }
        var itemId = Read("item_id");
        if (!ValidToken(Read("review_context")) || !ValidToken(Read("revision")) || string.IsNullOrWhiteSpace(itemId) ||
            itemId.Length > 160 || itemId.Any(char.IsControl) || names.Length != names.Distinct(StringComparer.Ordinal).Count() ||
            names.Any(name => name is not ("review_context" or "item_id" or "revision") &&
                !(tool == SubmitReviewChoice && name is "decision" or "reason")))
            throw new ArgumentException("A current review context, item identifier and revision are required.");
        if (tool == SubmitReviewChoice && (Read("decision") is not ("read" or "hold" or "ignore") ||
            arguments.TryGetProperty("reason", out _) && Read("reason") is not { Length: <= 240 }))
            throw new ArgumentException("Use a supported review choice and an optional reason of at most 240 characters.");
    }

    public static DateTimeOffset ReadHistoryTime(string? value) => DateTimeOffset.TryParseExact(value,
        ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"], CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp) && timestamp != default
        ? timestamp : throw new ArgumentException("An exact ISO-8601 history timestamp with offset is required.");

    public static async ValueTask<JsonObject?> ReadLineAsync(Stream stream, int maximumBytes, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maximumBytes is < 1 or > MaximumResponseBytes) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        using var bytes = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0)
            {
                if (bytes.Length == 0) return null;
                throw new InvalidDataException("Incomplete Arior control frame.");
            }
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            var count = newline < 0 ? read : newline;
            if (bytes.Length + count > maximumBytes) throw new InvalidDataException("Arior control frame exceeds its limit.");
            bytes.Write(buffer, 0, count);
            if (newline < 0) continue;
            if (newline != read - 1) throw new InvalidDataException("Only one control frame is accepted per connection.");
            return JsonNode.Parse(Utf8.GetString(bytes.GetBuffer(), 0, checked((int)bytes.Length)),
                documentOptions: new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false }) as JsonObject
                ?? throw new InvalidDataException("Arior control frame must be an object.");
        }
    }

    public static async ValueTask WriteLineAsync(Stream stream, JsonObject value, int maximumBytes, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(value);
        if (maximumBytes is < 1 or > MaximumResponseBytes) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        var bytes = Utf8.GetBytes(value.ToJsonString(Wire));
        if (bytes.Length > maximumBytes) throw new InvalidDataException("Arior control frame exceeds its limit.");
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        await stream.WriteAsync(new byte[] { (byte)'\n' }, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    public static JsonObject Result(JsonObject data) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = data.ToJsonString(Wire) }),
        ["structuredContent"] = data,
        ["isError"] = false
    };

    public static JsonObject Error(string code, string message)
    {
        var result = Result(new JsonObject { ["error_code"] = code, ["message"] = message });
        result["isError"] = true;
        return result;
    }

    public static void ValidateResult(JsonObject result)
    {
        if (result["content"] is not JsonArray content || result["structuredContent"] is not JsonObject ||
            result["isError"] is not JsonValue flag || !flag.TryGetValue<bool>(out _) ||
            result.Any(property => property.Key is not ("content" or "structuredContent" or "isError")) ||
            content.Any(block => block is not JsonObject item || item["type"]?.GetValue<string>() != "text" ||
                item["text"] is not JsonValue text || !text.TryGetValue<string>(out _)))
            throw new InvalidDataException("Invalid Arior control result.");
        if (Utf8.GetByteCount(result.ToJsonString(Wire)) > MaximumResponseBytes)
            throw new InvalidDataException("Arior control result exceeds its limit.");
    }
}
