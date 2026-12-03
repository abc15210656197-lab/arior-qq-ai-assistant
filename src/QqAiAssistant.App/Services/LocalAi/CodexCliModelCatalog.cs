using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace QqAiAssistant.App.Services.LocalAi;

internal sealed record CodexCatalogModelInfo(
    string Id,
    string DisplayName,
    string DefaultReasoningEffort,
    IReadOnlyList<string> SupportedReasoningEfforts,
    int ContextWindow,
    bool HasReportedContextWindow = false,
    int? MaximumContextWindow = null,
    int EffectiveContextWindowPercent = 95);

/// <summary>
/// Dynamic Codex CLI model catalog backed by Codex CLI's own <c>models_cache.json</c> and live
/// <c>app-server model/list</c> refreshes, with a verified static baseline fallback when no cache exists.
/// Automatically detects file updates on disk with a 3-second stat throttle (zero hot-path I/O and zero
/// background polling threads) so newly released models such as GPT-6.2 appear without hardcoding.
/// </summary>
internal static class CodexCliModelCatalog
{
    private const int MaximumCacheBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan DiskStatInterval = TimeSpan.FromSeconds(3);
    private static readonly Lock Gate = new();

    private static readonly string[] DefaultEffortsNoNone = ["low", "medium", "high", "xhigh", "max"];
    private static readonly string[] DefaultEffortsWithNone = ["none", "low", "medium", "high", "xhigh", "max"];
    internal const int FallbackContextWindow = 131_072;
    private const int DefaultWindowPercent = 95;

    // Effective defaults from the Codex model catalog: 95% of 500k or 272k.
    // A reported default window always supersedes this baseline.
    internal static readonly IReadOnlyList<CodexCatalogModelInfo> BaselineModels = Array.AsReadOnly(new CodexCatalogModelInfo[]
    {
        new("gpt-6.2-sol", "GPT-6.2-Sol", "low", DefaultEffortsNoNone, 258_400),
        new("gpt-6.2-astra", "GPT-6.2-Astra", "low", DefaultEffortsNoNone, 258_400),
        new(LocalAiDefaults.PreferredModelId, LocalAiDefaults.PreferredModelName, "low", DefaultEffortsWithNone, 475_000),
        new("gpt-6.1-sol", "GPT-6.1-Sol", "low", DefaultEffortsNoNone, 258_400),
        new("gpt-6-astra", "GPT-6-Astra", "medium", DefaultEffortsNoNone, 258_400),
        new("gpt-6-sol", "GPT-6-Sol", "medium", DefaultEffortsWithNone, 258_400),
        new("gpt-6-luna", "GPT-6-Luna", "medium", DefaultEffortsWithNone, 258_400)
    });

    private static readonly Dictionary<string, CodexCatalogModelInfo> BaselineById =
        BaselineModels.ToDictionary(m => m.Id, StringComparer.Ordinal);

    internal static bool HasBaseline(string? modelId) => modelId is not null && BaselineById.ContainsKey(modelId);

    private static string? _cachedFilePath;
    private static DateTime _cachedLastWriteUtc;
    private static long _cachedFileLength = -1;
    private static long _lastDiskCheckTimestamp;
    private static DateTimeOffset? _cachedFetchedAtUtc;
    private static IReadOnlyList<CodexCatalogModelInfo>? _fileModels;
    private static IReadOnlyList<CodexCatalogModelInfo>? _liveRpcModels;
    private static DateTimeOffset _liveRpcFetchedAtUtc = DateTimeOffset.MinValue;

    /// <summary>Visible Codex models in priority order (live RPC → ~/.codex/models_cache.json → static baseline).</summary>
    internal static IReadOnlyList<string> GetVisibleModelIds() =>
        GetVisibleModels().Select(m => m.Id).ToArray();

    internal static IReadOnlyList<CodexCatalogModelInfo> GetVisibleModels()
    {
        lock (Gate)
        {
            RefreshFromDiskLocked();
            if (_liveRpcModels is { Count: > 0 } rpc &&
                (_cachedFetchedAtUtc is null || _liveRpcFetchedAtUtc >= _cachedFetchedAtUtc.Value))
                return rpc;
            if (_fileModels is { Count: > 0 } disk) return disk;
            return BaselineModels;
        }
    }

    internal static bool HasDiskModels()
    {
        lock (Gate)
        {
            RefreshFromDiskLocked();
            return _fileModels is { Count: > 0 };
        }
    }

    internal static void InvalidateDiskThrottle()
    {
        lock (Gate) _lastDiskCheckTimestamp = 0;
    }

    internal static bool IsKnownModelId(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return false;
        if (BaselineById.ContainsKey(modelId)) return true;
        lock (Gate)
        {
            RefreshFromDiskLocked();
            if (_liveRpcModels is { Count: > 0 } rpc && rpc.Any(m => m.Id == modelId)) return true;
            if (_fileModels is { Count: > 0 } disk && disk.Any(m => m.Id == modelId)) return true;
        }
        return false;
    }

    internal static CodexCatalogModelInfo? TryGetModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        lock (Gate)
        {
            RefreshFromDiskLocked();
            if (_liveRpcModels is { Count: > 0 } rpc &&
                (_cachedFetchedAtUtc is null || _liveRpcFetchedAtUtc >= _cachedFetchedAtUtc.Value) &&
                rpc.FirstOrDefault(m => m.Id == modelId) is { } fromRpc) return fromRpc;
            if (_fileModels is { Count: > 0 } disk &&
                disk.FirstOrDefault(m => m.Id == modelId) is { } fromDisk) return fromDisk;
            if (_liveRpcModels is { Count: > 0 } fallback &&
                fallback.FirstOrDefault(m => m.Id == modelId) is { } fromOlderRpc)
                return fromOlderRpc with { MaximumContextWindow = null };
        }
        return BaselineById.GetValueOrDefault(modelId);
    }

    internal static string GetDisplayName(string modelId) =>
        TryGetModel(modelId)?.DisplayName ?? modelId;

    internal static int? TryGetContextWindow(string? modelId) =>
        TryGetModel(modelId)?.ContextWindow;

    internal static bool IsCacheStale(TimeSpan? maxAge = null)
    {
        var ttl = maxAge ?? DefaultRefreshInterval;
        lock (Gate)
        {
            RefreshFromDiskLocked();
            var newest = _cachedFetchedAtUtc ?? DateTimeOffset.MinValue;
            if (_liveRpcFetchedAtUtc > newest) newest = _liveRpcFetchedAtUtc;
            return newest == DateTimeOffset.MinValue || DateTimeOffset.UtcNow - newest > ttl;
        }
    }

    internal static void RecordLiveRpcModels(IReadOnlyList<CodexCatalogModelInfo> models)
    {
        if (models.Count == 0) return;
        lock (Gate)
        {
            // Force a fresh disk read so models_cache.json (just updated by Codex CLI) supplies context windows.
            _lastDiskCheckTimestamp = 0;
            RefreshFromDiskLocked();
            var diskById = _fileModels?.ToDictionary(m => m.Id, StringComparer.Ordinal);
            var merged = models.Select(model =>
                diskById is not null && diskById.TryGetValue(model.Id, out var disk)
                    ? ApplyDiskWindowMetadata(model, disk)
                    : model).ToArray();
            _liveRpcModels = Array.AsReadOnly(merged);
            _liveRpcFetchedAtUtc = DateTimeOffset.UtcNow;
        }
    }

    internal static IReadOnlyList<CodexCatalogModelInfo> ParseModelsCacheJson(ReadOnlyMemory<byte> utf8Json, out DateTimeOffset? fetchedAtUtc)
    {
        fetchedAtUtc = null;
        if (utf8Json.Length is < 2 or > MaximumCacheBytes) return [];
        using var document = JsonDocument.Parse(utf8Json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return [];
        if (root.TryGetProperty("fetched_at", out var fetchedProp) && fetchedProp.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(fetchedProp.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsedFetched))
            fetchedAtUtc = parsedFetched.ToUniversalTime();
        if (!root.TryGetProperty("models", out var modelsElement) || modelsElement.ValueKind != JsonValueKind.Array)
            return [];

        var ranked = new List<(int Priority, int Order, CodexCatalogModelInfo Info)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var order = 0;
        foreach (var entry in modelsElement.EnumerateArray())
        {
            order++;
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var visibility = entry.TryGetProperty("visibility", out var visProp) && visProp.ValueKind == JsonValueKind.String
                ? visProp.GetString() : null;
            if (string.Equals(visibility, "hide", StringComparison.OrdinalIgnoreCase)) continue;
            var slug = entry.TryGetProperty("slug", out var slugProp) && slugProp.ValueKind == JsonValueKind.String
                ? slugProp.GetString()?.Trim() : null;
            if (!AiRequestPolicy.IsModelId(slug) || !seen.Add(slug!)) continue;

            var displayName = entry.TryGetProperty("display_name", out var dnProp) && dnProp.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(dnProp.GetString())
                    ? dnProp.GetString()!.Trim() : slug!;
            var priority = entry.TryGetProperty("priority", out var prioProp) && prioProp.ValueKind == JsonValueKind.Number &&
                prioProp.TryGetInt32(out var prioVal) ? prioVal : 1000 + order;
            var defaultEffort = entry.TryGetProperty("default_reasoning_level", out var defProp) && defProp.ValueKind == JsonValueKind.String &&
                ReasoningEffortPolicy.IsCapturedValue(defProp.GetString())
                    ? defProp.GetString()! : "low";

            var efforts = new List<string>();
            if (entry.TryGetProperty("supported_reasoning_levels", out var levelsProp) && levelsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var level in levelsProp.EnumerateArray())
                {
                    var effort = level.ValueKind == JsonValueKind.Object &&
                        level.TryGetProperty("effort", out var eProp) && eProp.ValueKind == JsonValueKind.String
                            ? eProp.GetString()?.Trim() : null;
                    if (!string.IsNullOrEmpty(effort) && ReasoningEffortPolicy.IsCapturedValue(effort) &&
                        !efforts.Contains(effort, StringComparer.Ordinal))
                        efforts.Add(effort);
                }
            }
            if (efforts.Count == 0) efforts.Add(defaultEffort);

            ranked.Add((priority, order, ReadModelInfo(entry, slug!, displayName, defaultEffort, efforts)));
        }

        return Array.AsReadOnly(ranked
            .OrderBy(item => item.Priority)
            .ThenBy(item => item.Order)
            .Select(item => item.Info)
            .ToArray());
    }

    internal static IReadOnlyList<CodexCatalogModelInfo> ParseAppServerModelListResult(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<CodexCatalogModelInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in data.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (entry.TryGetProperty("hidden", out var hiddenProp) && hiddenProp.ValueKind == JsonValueKind.True)
                continue;
            var id = (entry.TryGetProperty("model", out var mProp) && mProp.ValueKind == JsonValueKind.String ? mProp.GetString() : null)
                ?? (entry.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String ? idProp.GetString() : null);
            id = id?.Trim();
            if (!AiRequestPolicy.IsModelId(id) || !seen.Add(id!)) continue;

            var displayName = entry.TryGetProperty("displayName", out var dnProp) && dnProp.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(dnProp.GetString()) ? dnProp.GetString()!.Trim() : id!;
            var defaultEffort = entry.TryGetProperty("defaultReasoningEffort", out var defProp) && defProp.ValueKind == JsonValueKind.String &&
                ReasoningEffortPolicy.IsCapturedValue(defProp.GetString()) ? defProp.GetString()! : "low";

            var efforts = new List<string>();
            if (entry.TryGetProperty("supportedReasoningEfforts", out var levelsProp) && levelsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var level in levelsProp.EnumerateArray())
                {
                    var effort = level.ValueKind == JsonValueKind.Object &&
                        level.TryGetProperty("reasoningEffort", out var eProp) && eProp.ValueKind == JsonValueKind.String
                            ? eProp.GetString()?.Trim() : null;
                    if (!string.IsNullOrEmpty(effort) && ReasoningEffortPolicy.IsCapturedValue(effort) &&
                        !efforts.Contains(effort, StringComparer.Ordinal))
                        efforts.Add(effort);
                }
            }
            if (efforts.Count == 0) efforts.Add(defaultEffort);

            list.Add(ReadModelInfo(entry, id!, displayName, defaultEffort, efforts));
        }

        return Array.AsReadOnly(list.ToArray());
    }

    private static int BaselineWindow(string modelId) =>
        BaselineById.GetValueOrDefault(modelId)?.ContextWindow ?? FallbackContextWindow;

    internal static CodexCatalogModelInfo ApplyDiskWindowMetadata(CodexCatalogModelInfo live, CodexCatalogModelInfo disk)
    {
        if (!live.HasReportedContextWindow)
        {
            var window = live.MaximumContextWindow is { } maximum
                ? Math.Min(disk.ContextWindow, EffectiveWindow(maximum, disk.EffectiveContextWindowPercent))
                : disk.ContextWindow;
            return live with
            {
                ContextWindow = window,
                HasReportedContextWindow = disk.HasReportedContextWindow,
                MaximumContextWindow = live.MaximumContextWindow ?? disk.MaximumContextWindow,
                EffectiveContextWindowPercent = disk.EffectiveContextWindowPercent
            };
        }
        return live.MaximumContextWindow is null && live.ContextWindow == disk.ContextWindow &&
               live.EffectiveContextWindowPercent == disk.EffectiveContextWindowPercent
            ? live with { MaximumContextWindow = disk.MaximumContextWindow }
            : live;
    }

    private static CodexCatalogModelInfo ReadModelInfo(JsonElement entry, string id, string displayName,
        string defaultEffort, List<string> efforts)
    {
        var configured = ReadPositiveInt(entry, "context_window", "contextWindow");
        var maximum = ReadPositiveInt(entry, "max_context_window", "maxContextWindow");
        var percent = ReadPositiveInt(entry, "effective_context_window_percent", "effectiveContextWindowPercent");
        var effectivePercent = percent is { } reported && reported <= 100 ? reported : DefaultWindowPercent;
        var defaultWindow = configured is { } window
            ? EffectiveWindow(window, effectivePercent)
            : BaselineWindow(id);
        if (maximum is { } cap)
            defaultWindow = Math.Min(defaultWindow, EffectiveWindow(cap, effectivePercent));
        return new(id, displayName, defaultEffort, Array.AsReadOnly(efforts.ToArray()),
            defaultWindow, configured.HasValue, maximum, effectivePercent);
    }

    internal static int EffectiveWindow(int rawWindow, int effectivePercent) =>
        Math.Max(1, (int)((long)rawWindow * effectivePercent / 100));

    private static int? ReadPositiveInt(JsonElement entry, string snakeCase, string camelCase) =>
        (entry.TryGetProperty(snakeCase, out var property) || entry.TryGetProperty(camelCase, out property)) &&
        property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var value) && value > 0 ? value : null;

    private static string? ResolveCachePath()
    {
        // The child process deliberately does not inherit CODEX_HOME.
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(profile) ? null : Path.Combine(profile, ".codex", "models_cache.json");
    }

    private static void RefreshFromDiskLocked()
    {
        var now = Stopwatch.GetTimestamp();
        if (_lastDiskCheckTimestamp != 0 && Stopwatch.GetElapsedTime(_lastDiskCheckTimestamp, now) < DiskStatInterval)
            return;
        _lastDiskCheckTimestamp = now;

        var path = ResolveCachePath();
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (!File.Exists(path))
            {
                _fileModels = null;
                _cachedFetchedAtUtc = null;
                _cachedFilePath = null;
                _cachedFileLength = -1;
                return;
            }
            var info = new FileInfo(path);
            if (info.Length is < 2 or > MaximumCacheBytes) return;
            if (string.Equals(_cachedFilePath, path, StringComparison.OrdinalIgnoreCase) &&
                _cachedLastWriteUtc == info.LastWriteTimeUtc &&
                _cachedFileLength == info.Length)
                return;
            var bytes = File.ReadAllBytes(path);
            var parsed = ParseModelsCacheJson(bytes, out var fetchedAtUtc);
            _cachedFilePath = path;
            _cachedLastWriteUtc = info.LastWriteTimeUtc;
            _cachedFileLength = info.Length;
            _cachedFetchedAtUtc = fetchedAtUtc ?? new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
            if (parsed.Count > 0) _fileModels = parsed;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            // Keep prior cached list or baseline fallback if the cache file is mid-write by Codex CLI.
        }
    }
}

