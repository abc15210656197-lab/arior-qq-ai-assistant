using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

public interface IConversationGroupingPreferences
{
    ConversationGroupingState Load(string accountKey);
    void Save(string accountKey, ConversationGroupingState state);
    Task SaveAsync(string accountKey, ConversationGroupingState state)
    {
        Save(accountKey, state);
        return Task.CompletedTask;
    }
}

/// <summary>Only local directory organization; it contains no message text or AI authorization.</summary>
public sealed class ConversationGroupingPreferences : IConversationGroupingPreferences
{
    private const string MediaSchema = "qq-ai-conversation-grouping/v4";
    private const string MediaModeSchema = "qq-ai-conversation-grouping/v5";
    private const string Schema = "qq-ai-conversation-grouping/v3";
    private const string DiscoverySchema = "qq-ai-conversation-grouping/v2";
    private const string LegacySchema = "qq-ai-conversation-grouping/v1";
    internal const int MaximumBytes = 2 * 1024 * 1024;
    private readonly ProtectedConversationGroupingStore _store = new();
    private readonly PreferenceSaveQueue<ConversationGroupingState> _saves;

    public ConversationGroupingPreferences() =>
        _saves = new(static (_, latest) => latest, Write);

    public ConversationGroupingState Load(string accountKey)
    {
        var digest = AccountDigest(accountKey);
        _saves.TryReadLatest(accountKey, out var beforeRead);
        var bytes = _store.Read(digest);
        ConversationGroupingState stored;
        try { stored = bytes is null ? ConversationGroupingDefaults.CreateState() : Decode(accountKey, bytes); }
        finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
        return _saves.TryReadLatest(accountKey, out var latest) ? latest : beforeRead ?? stored;
    }

    public void Save(string accountKey, ConversationGroupingState state) =>
        SaveAsync(accountKey, state).GetAwaiter().GetResult();

    public Task SaveAsync(string accountKey, ConversationGroupingState state) => _saves.Enqueue(accountKey, state);

    internal Task DrainSavesAsync() => _saves.DrainAsync();

    private void Write(string accountKey, ConversationGroupingState state)
    {
        var bytes = Encode(accountKey, state);
        try { _store.Write(AccountDigest(accountKey), bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static string AccountDigest(string accountKey)
    {
        if (string.IsNullOrWhiteSpace(accountKey) || accountKey.Length > 256 || accountKey.Any(char.IsControl))
            throw new InvalidDataException("Invalid grouping account binding.");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("qq-ai-grouping/v1:" + accountKey)));
    }

    internal static byte[] Encode(string accountKey, ConversationGroupingState state)
    {
        Validate(state);
        // Older formats stay in use while they can describe the state, so an older build can still read the file.
        var hasMediaAssociations = state.MediaAssociations.Count > 0;
        var hasIgnoredGroups = hasMediaAssociations || state.BulkIgnoredGroupIds.Count > 0;
        var payload = new Dictionary<string, object?>
        {
            ["schema"] = hasMediaAssociations ? MediaModeSchema : hasIgnoredGroups ? Schema : DiscoverySchema,
            ["account"] = AccountDigest(accountKey),
            ["categories"] = state.Categories.Select(category => new { id = category.Id, name = category.Name, builtIn = category.IsBuiltIn }),
            ["assignments"] = state.Assignments.OrderBy(item => item.Key, StringComparer.Ordinal).ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal),
            ["collapsed"] = state.CollapsedCategoryIds.OrderBy(item => item, StringComparer.Ordinal),
            ["discovery"] = state.Discovery is null ? null : new
            {
                known = state.Discovery.KnownScopeKeys.Order(StringComparer.Ordinal).ToArray(),
                pending = state.Discovery.PendingScopeKeys.Order(StringComparer.Ordinal).ToArray(),
                notified = state.Discovery.NotifiedScopeKeys.Order(StringComparer.Ordinal).ToArray()
            }
        };
        if (hasIgnoredGroups) payload["bulkIgnoredGroups"] = state.BulkIgnoredGroupIds.Order(StringComparer.Ordinal);
        if (hasMediaAssociations)
            payload["mediaModes"] = state.MediaAssociations.OrderBy(item => item.Key, StringComparer.Ordinal)
                .ToDictionary(item => item.Key, item => MediaModeName(item.Value), StringComparer.Ordinal);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("Grouping preference is too large.");
        return bytes;
    }

    internal static ConversationGroupingState Decode(string accountKey, ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaximumBytes) throw new InvalidDataException("Invalid grouping preference size.");
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schemaElement)) throw new InvalidDataException();
            var schema = schemaElement.GetString();
            switch (schema)
            {
                case LegacySchema: RequireProperties(root, "schema", "account", "categories", "assignments", "collapsed"); break;
                case DiscoverySchema: RequireProperties(root, "schema", "account", "categories", "assignments", "collapsed", "discovery"); break;
                case Schema: RequireProperties(root, "schema", "account", "categories", "assignments", "collapsed", "discovery", "bulkIgnoredGroups"); break;
                case MediaSchema: RequireProperties(root, "schema", "account", "categories", "assignments", "collapsed", "discovery", "bulkIgnoredGroups", "mediaAssociations"); break;
                case MediaModeSchema: RequireProperties(root, "schema", "account", "categories", "assignments", "collapsed", "discovery", "bulkIgnoredGroups", "mediaModes"); break;
                default: throw new InvalidDataException("Unknown grouping preference format.");
            }
            if (root.GetProperty("account").GetString() != AccountDigest(accountKey))
                throw new InvalidDataException("Grouping preference belongs to another account or format.");
            var categoriesElement = root.GetProperty("categories");
            var assignmentsElement = root.GetProperty("assignments");
            var collapsedElement = root.GetProperty("collapsed");
            if (categoriesElement.ValueKind != JsonValueKind.Array || assignmentsElement.ValueKind != JsonValueKind.Object || collapsedElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException();
            var categories = categoriesElement.EnumerateArray().Select(item =>
            {
                RequireProperties(item, "id", "name", "builtIn");
                return new ConversationCategory(item.GetProperty("id").GetString()!, item.GetProperty("name").GetString()!, item.GetProperty("builtIn").GetBoolean());
            }).ToArray();
            var assignments = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in assignmentsElement.EnumerateObject())
                if (!assignments.TryAdd(item.Name, item.Value.GetString()!)) throw new InvalidDataException("Duplicate grouping assignment.");
            var collapsed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in collapsedElement.EnumerateArray())
                if (!collapsed.Add(item.GetString()!)) throw new InvalidDataException("Duplicate collapsed grouping.");
            ConversationGroupingDiscoveryState? discovery = null;
            if (root.TryGetProperty("discovery", out var review) && review.ValueKind != JsonValueKind.Null)
            {
                RequireProperties(review, "known", "pending", "notified");
                discovery = new(ReadScopeKeySet(review.GetProperty("known")), ReadScopeKeySet(review.GetProperty("pending")), ReadScopeKeySet(review.GetProperty("notified")));
            }
            var state = new ConversationGroupingState(Array.AsReadOnly(categories), new ReadOnlyDictionary<string, string>(assignments), collapsed) { Discovery = discovery };
            if (root.TryGetProperty("bulkIgnoredGroups", out var ignoredGroups))
                state = state with { BulkIgnoredGroupIds = ReadScopeKeySet(ignoredGroups) };
            if (root.TryGetProperty("mediaAssociations", out var media))
            {
                // The earlier on/off icon: on attached everything, off gave nothing.
                if (media.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
                var associations = new Dictionary<string, ConversationMediaMode>(StringComparer.Ordinal);
                foreach (var item in media.EnumerateObject())
                    if (item.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                        !associations.TryAdd(item.Name, item.Value.GetBoolean() ? ConversationMediaMode.All : ConversationMediaMode.None))
                        throw new InvalidDataException("Invalid media association.");
                state = state with { MediaAssociations = new ReadOnlyDictionary<string, ConversationMediaMode>(associations) };
            }
            if (root.TryGetProperty("mediaModes", out var modes))
            {
                if (modes.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
                var associations = new Dictionary<string, ConversationMediaMode>(StringComparer.Ordinal);
                foreach (var item in modes.EnumerateObject())
                    if (item.Value.ValueKind != JsonValueKind.String || ParseMediaMode(item.Value.GetString()) is not { } mode ||
                        !associations.TryAdd(item.Name, mode)) throw new InvalidDataException("Invalid media mode.");
                state = state with { MediaAssociations = new ReadOnlyDictionary<string, ConversationMediaMode>(associations) };
            }
            Validate(state);
            return state;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        { throw new InvalidDataException("Invalid grouping preference."); }
    }

    private static string MediaModeName(ConversationMediaMode mode) => mode switch
    {
        ConversationMediaMode.OnDemand => "on_demand",
        ConversationMediaMode.All => "all",
        _ => "none"
    };

    private static ConversationMediaMode? ParseMediaMode(string? value) => value switch
    {
        "none" => ConversationMediaMode.None,
        "on_demand" => ConversationMediaMode.OnDemand,
        "all" => ConversationMediaMode.All,
        _ => null
    };

    private static void RequireProperties(JsonElement value, params string[] properties)
    {
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != properties.Length ||
            value.EnumerateObject().Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length ||
            properties.Any(property => !value.TryGetProperty(property, out _))) throw new InvalidDataException();
    }

    internal static void Validate(ConversationGroupingState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Categories is null || state.Assignments is null || state.CollapsedCategoryIds is null || state.Categories.Count is < 1 or > 64 ||
            state.Assignments.Count > 10_000 || state.CollapsedCategoryIds.Count > 65) throw new InvalidDataException();
        var defaults = ConversationGroupingDefaults.CreateState().Categories.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in state.Categories)
        {
            if (category is null || !IsCategoryId(category.Id) || !IsText(category.Name, 40) || category.Name.Trim() != category.Name ||
                !ids.Add(category.Id) || !names.Add(category.Name) || category.IsBuiltIn != defaults.Contains(category.Id)) throw new InvalidDataException();
        }
        if (!defaults.IsSubsetOf(ids)) throw new InvalidDataException("Built-in categories must be retained.");
        foreach (var item in state.Assignments)
            if (!IsText(item.Key, 128) || (!ids.Contains(item.Value) && item.Value != "friends")) throw new InvalidDataException();
        if (state.CollapsedCategoryIds.Any(id => id != "friends" && !ids.Contains(id))) throw new InvalidDataException();
        if (state.BulkIgnoredGroupIds is null || state.BulkIgnoredGroupIds.Count > 10_000 ||
            state.BulkIgnoredGroupIds.Any(id => !IsText(id, 128) || id.StartsWith("qqdm:", StringComparison.Ordinal)))
            throw new InvalidDataException("Invalid group IDs in the bulk selection exclusions.");
        // Private chats can be associated too, so unlike the exclusions these keys may be "qqdm:" ones.
        if (state.MediaAssociations is null || state.MediaAssociations.Count > 10_000 ||
            state.MediaAssociations.Keys.Any(id => !IsText(id, 128)))
            throw new InvalidDataException("Invalid conversation IDs in the media associations.");
        if (state.Discovery is { } discovery)
        {
            foreach (var set in new[] { discovery.KnownScopeKeys, discovery.PendingScopeKeys, discovery.NotifiedScopeKeys })
                if (set.Count > 10_000 || set.Any(id => !IsText(id, 128))) throw new InvalidDataException();
            if (!discovery.PendingScopeKeys.IsSubsetOf(discovery.KnownScopeKeys) ||
                !discovery.NotifiedScopeKeys.IsSubsetOf(discovery.PendingScopeKeys)) throw new InvalidDataException();
        }
    }

    private static IReadOnlySet<string> ReadScopeKeySet(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 10_000) throw new InvalidDataException();
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind != JsonValueKind.String || !result.Add(item.GetString()!)) throw new InvalidDataException();
        return result;
    }

    private static bool IsText(string? value, int maximum) => !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && !value.Any(char.IsControl);
    private static bool IsCategoryId(string? value) => value is { Length: > 0 and <= 64 } && value != "friends" && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
