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
}

/// <summary>Only local directory organization; it contains no message text or AI authorization.</summary>
public sealed class ConversationGroupingPreferences : IConversationGroupingPreferences
{
    private const string Schema = "qq-ai-conversation-grouping/v2";
    private const string LegacySchema = "qq-ai-conversation-grouping/v1";
    internal const int MaximumBytes = 2 * 1024 * 1024;
    private readonly ProtectedConversationGroupingStore _store = new();

    public ConversationGroupingState Load(string accountKey)
    {
        var digest = AccountDigest(accountKey);
        var bytes = _store.Read(digest);
        if (bytes is null) return ConversationGroupingDefaults.CreateState();
        try { return Decode(accountKey, bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public void Save(string accountKey, ConversationGroupingState state)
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
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = Schema,
            account = AccountDigest(accountKey),
            categories = state.Categories.Select(category => new { id = category.Id, name = category.Name, builtIn = category.IsBuiltIn }),
            assignments = state.Assignments.OrderBy(item => item.Key, StringComparer.Ordinal).ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal),
            collapsed = state.CollapsedCategoryIds.OrderBy(item => item, StringComparer.Ordinal),
            discovery = state.Discovery is null ? null : new
            {
                known = state.Discovery.KnownScopeKeys.Order(StringComparer.Ordinal).ToArray(),
                pending = state.Discovery.PendingScopeKeys.Order(StringComparer.Ordinal).ToArray(),
                notified = state.Discovery.NotifiedScopeKeys.Order(StringComparer.Ordinal).ToArray()
            }
        });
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
            if (schema == LegacySchema) RequireProperties(root, "schema", "account", "categories", "assignments", "collapsed");
            else RequireProperties(root, "schema", "account", "categories", "assignments", "collapsed", "discovery");
            if (schema is not (Schema or LegacySchema) || root.GetProperty("account").GetString() != AccountDigest(accountKey))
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
            if (schema == Schema && root.GetProperty("discovery") is var review && review.ValueKind != JsonValueKind.Null)
            {
                RequireProperties(review, "known", "pending", "notified");
                discovery = new(ReadDiscoverySet(review.GetProperty("known")), ReadDiscoverySet(review.GetProperty("pending")), ReadDiscoverySet(review.GetProperty("notified")));
            }
            var state = new ConversationGroupingState(Array.AsReadOnly(categories), new ReadOnlyDictionary<string, string>(assignments), collapsed) { Discovery = discovery };
            Validate(state);
            return state;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        { throw new InvalidDataException("Invalid grouping preference."); }
    }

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
        if (state.Discovery is { } discovery)
        {
            foreach (var set in new[] { discovery.KnownScopeKeys, discovery.PendingScopeKeys, discovery.NotifiedScopeKeys })
                if (set.Count > 10_000 || set.Any(id => !IsText(id, 128))) throw new InvalidDataException();
            if (!discovery.PendingScopeKeys.IsSubsetOf(discovery.KnownScopeKeys) ||
                !discovery.NotifiedScopeKeys.IsSubsetOf(discovery.PendingScopeKeys)) throw new InvalidDataException();
        }
    }

    private static IReadOnlySet<string> ReadDiscoverySet(JsonElement value)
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
