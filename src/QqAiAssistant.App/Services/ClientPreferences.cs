using System.IO;
using System.Text.Json;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App.Services;

/// <summary>Non-secret local preferences for the desktop client.</summary>
public sealed class ClientPreferences
{
    public const string DefaultDisplayName = "Brad";
    internal const int DefaultGroupMemoryParallelism = 3;
    internal const int MaximumGroupMemoryParallelism = 6;
    private const int MaximumPreferenceBytes = 16 * 1024;
    private const string RuntimeRoot = @"D:\QQ-AI-Assistant";
    private const string DefaultStateDirectory = RuntimeRoot + @"\Data\State";
    private readonly string _stateDirectory;
    private readonly string _pathName;
    private readonly Lock _saveGate = new();
    public ClientPreferences() : this(DefaultStateDirectory) { }

    private ClientPreferences(string stateDirectory)
    {
        _stateDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDirectory));
        if (!_stateDirectory.StartsWith(RuntimeRoot + "\\", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentOutOfRangeException(nameof(stateDirectory));
        _pathName = Path.Combine(_stateDirectory, "client-preferences.json");
    }

    public bool AutoReceiveEnabled { get; private set; } = true;
    public string DisplayName { get; private set; } = DefaultDisplayName;
    public bool ShowTimetable { get; private set; } = true;
    public QuestionMaterialDefaults QuestionDefaults { get; private set; } = new();
    internal bool QuestionAfterMaterials { get; private set; }
    internal bool StopOnDuplicateFullReadQuotes { get; private set; }
    internal int GroupMemoryParallelism { get; private set; } = DefaultGroupMemoryParallelism;
    internal string GlobalAiProvider { get; private set; } = MainWindowViewModel.CodexProvider;
    internal int QqRequestIntensity { get; private set; } = QqRequestIntensityPolicy.DefaultLevel;
    public AiRoleModelSetting ChatRoutingModel { get; private set; } = AiRoleModelSetting.DefaultFastRole;
    public AiRoleModelSetting ChatAcademicImportModel { get; private set; } = AiRoleModelSetting.DefaultFastRole;
    public string? PreferredCodexModel { get; private set; }
    public TimeRangePreference? LastTimeRange { get; private set; }
    public bool PublicWebEnabled { get; private set; } = true;

    public static bool ParseAutoReceive(ReadOnlyMemory<byte> bytes) => Parse(bytes).AutoReceive;

    internal static (bool AutoReceive, string DisplayName) Parse(ReadOnlyMemory<byte> bytes)
    {
        var state = ParseState(bytes);
        return (state.AutoReceive, state.DisplayName);
    }

    internal static (bool AutoReceive, string DisplayName, bool ShowTimetable) ParseState(ReadOnlyMemory<byte> bytes)
    {
        using var json = ParsePreferenceDocument(bytes);
        return ParseState(json.RootElement);
    }

    private static JsonDocument ParsePreferenceDocument(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaximumPreferenceBytes) throw new InvalidDataException();
        return JsonDocument.Parse(bytes);
    }

    private static (bool AutoReceive, string DisplayName, bool ShowTimetable) ParseState(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            root.EnumerateObject().Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != root.EnumerateObject().Count() ||
            root.GetProperty("schema").GetString() != "qq-ai-client-preferences/v1") throw new InvalidDataException();
        var autoReceive = root.GetProperty("autoReceive");
        if (autoReceive.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new InvalidDataException();
        var name = root.TryGetProperty("displayName", out var saved) && saved.ValueKind == JsonValueKind.String
            ? NormalizeDisplayName(saved.GetString()) : null;
        var showTimetable = true;
        if (root.TryGetProperty("showTimetable", out var timetable))
        {
            if (timetable.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new InvalidDataException();
            showTimetable = timetable.GetBoolean();
        }
        return (autoReceive.GetBoolean(), name ?? DefaultDisplayName, showTimetable);
    }

    /// <summary>Preserves material preferences from older files while reading only the retained fields.</summary>
    internal static QuestionMaterialDefaults ParseQuestionDefaults(ReadOnlyMemory<byte> bytes)
    {
        using var json = ParsePreferenceDocument(bytes);
        _ = ParseState(json.RootElement);
        return ParseQuestionDefaults(json.RootElement);
    }

    private static QuestionMaterialDefaults ParseQuestionDefaults(JsonElement root)
    {
        if (!root.TryGetProperty("questionDefaults", out var saved)) return new();
        if (saved.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        bool Read(string name, bool fallback) => !saved.TryGetProperty(name, out var value) ? fallback :
            value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw new InvalidDataException();
        var defaults = new QuestionMaterialDefaults();
        return new(Read("officialImages", defaults.OfficialImages), Read("officialFiles", defaults.OfficialFiles),
            Read("otherImages", defaults.OtherImages), Read("otherFiles", defaults.OtherFiles),
            Read("officialSave", defaults.OfficialSave), Read("otherSave", defaults.OtherSave));
    }

    internal static string? NormalizeDisplayName(string? value)
    {
        var name = value?.Trim();
        return name is { Length: >= 1 and <= 40 } && !name.Any(char.IsControl) ? name : null;
    }

    internal static int ParseGroupMemoryParallelism(ReadOnlyMemory<byte> bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        return ParseGroupMemoryParallelism(json.RootElement);
    }

    private static int ParseGroupMemoryParallelism(JsonElement root)
    {
        return root.TryGetProperty("groupMemoryParallelism", out var saved) &&
            saved.ValueKind == JsonValueKind.Number && saved.TryGetInt32(out var count) &&
            count is >= 1 and <= MaximumGroupMemoryParallelism ? count : DefaultGroupMemoryParallelism;
    }

    internal static string ParseGlobalAiProvider(ReadOnlyMemory<byte> bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        return ParseGlobalAiProvider(json.RootElement);
    }

    private static string ParseGlobalAiProvider(JsonElement root)
    {
        return root.TryGetProperty("globalAiProvider", out var saved) &&
            saved.ValueKind == JsonValueKind.String && saved.GetString() == "qwen"
            ? MainWindowViewModel.QwenProvider : MainWindowViewModel.CodexProvider;
    }

    internal static int ParseQqRequestIntensity(ReadOnlyMemory<byte> bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        return ParseQqRequestIntensity(json.RootElement);
    }

    private static int ParseQqRequestIntensity(JsonElement root)
    {
        return root.TryGetProperty("qqRequestIntensity", out var saved) &&
            saved.ValueKind == JsonValueKind.Number && saved.TryGetInt32(out var level) &&
            level is >= QqRequestIntensityPolicy.MinimumLevel and <= QqRequestIntensityPolicy.MaximumLevel
            ? level : QqRequestIntensityPolicy.DefaultLevel;
    }

    internal static AiRoleModelSetting ParseChatRoleModel(ReadOnlyMemory<byte> bytes, string propertyName)
    {
        using var json = JsonDocument.Parse(bytes);
        return ParseChatRoleModel(json.RootElement, propertyName);
    }

    private static AiRoleModelSetting ParseChatRoleModel(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var saved) || saved.ValueKind != JsonValueKind.Object)
            return AiRoleModelSetting.DefaultFastRole;
        var provider = saved.TryGetProperty("provider", out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() : null;
        var modelId = saved.TryGetProperty("modelId", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString() : null;
        var effort = saved.TryGetProperty("reasoningEffort", out var e) && e.ValueKind == JsonValueKind.String
            ? e.GetString() : null;
        return AiRoleModelSetting.Normalize(provider, modelId, effort);
    }

    internal static string? ParsePreferredCodexModel(ReadOnlyMemory<byte> bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        return ParsePreferredCodexModel(json.RootElement);
    }

    private static string? ParsePreferredCodexModel(JsonElement root)
    {
        if (!root.TryGetProperty("preferredCodexModel", out var saved) || saved.ValueKind != JsonValueKind.String)
            return null;
        var model = saved.GetString()?.Trim();
        return Services.LocalAi.AiRequestPolicy.IsModelId(model) ? model : null;
    }

    internal static bool ParsePublicWebEnabled(ReadOnlyMemory<byte> bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        return ParsePublicWebEnabled(json.RootElement);
    }

    private static bool ParsePublicWebEnabled(JsonElement root)
    {
        if (!root.TryGetProperty("publicWebEnabled", out var saved) ||
            saved.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return true;
        return saved.GetBoolean();
    }

    internal static TimeRangePreference? ParseLastTimeRange(ReadOnlyMemory<byte> bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        return ParseLastTimeRange(json.RootElement);
    }

    private static TimeRangePreference? ParseLastTimeRange(JsonElement root)
    {
        if (!root.TryGetProperty("lastTimeRange", out var saved) || saved.ValueKind != JsonValueKind.Object)
            return null;
        var mode = saved.TryGetProperty("mode", out var modeProp) && modeProp.ValueKind == JsonValueKind.String
            ? modeProp.GetString() : null;
        var preset = saved.TryGetProperty("preset", out var presetProp) && presetProp.ValueKind == JsonValueKind.String
            ? presetProp.GetString() : null;
        double? lookback = saved.TryGetProperty("lookbackMinutes", out var lookbackProp) &&
            lookbackProp.ValueKind == JsonValueKind.Number && lookbackProp.TryGetDouble(out var minutes)
            ? minutes : null;
        DateTimeOffset? startUtc = saved.TryGetProperty("startUtc", out var startProp) && startProp.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(startProp.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsedStart)
            ? parsedStart.ToUniversalTime() : null;
        DateTimeOffset? endUtc = saved.TryGetProperty("endUtc", out var endProp) && endProp.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(endProp.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsedEnd)
            ? parsedEnd.ToUniversalTime() : null;
        var followNow = !saved.TryGetProperty("followNow", out var followProp) ||
            followProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || followProp.GetBoolean();
        return TimeRangePreference.TryNormalize(mode, preset, lookback, startUtc, endUtc, followNow);
    }

    public static ClientPreferences Load() => LoadFromDirectory(DefaultStateDirectory);

    internal static ClientPreferences LoadFromDirectory(string stateDirectory)
    {
        var preferences = new ClientPreferences(stateDirectory);
        try
        {
            preferences.Check(preferences._stateDirectory);
            if (Path.Exists(preferences._pathName))
            {
                preferences.Check(preferences._pathName);
                using var stream = new FileStream(preferences._pathName, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length is < 1 or > MaximumPreferenceBytes) throw new InvalidDataException();
                var bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                using var document = ParsePreferenceDocument(bytes);
                var root = document.RootElement;
                (preferences.AutoReceiveEnabled, preferences.DisplayName, preferences.ShowTimetable) = ParseState(root);
                preferences.QuestionDefaults = ParseQuestionDefaults(root);
                preferences.QuestionAfterMaterials = ParseQuestionAfterMaterials(root);
                preferences.StopOnDuplicateFullReadQuotes = ParseStopOnDuplicateFullReadQuotes(root);
                preferences.GroupMemoryParallelism = ParseGroupMemoryParallelism(root);
                preferences.GlobalAiProvider = ParseGlobalAiProvider(root);
                preferences.QqRequestIntensity = ParseQqRequestIntensity(root);
                preferences.ChatRoutingModel = ParseChatRoleModel(root, "chatRoutingModel");
                preferences.ChatAcademicImportModel = ParseChatRoleModel(root, "chatAcademicImportModel");
                preferences.PreferredCodexModel = ParsePreferredCodexModel(root);
                preferences.LastTimeRange = ParseLastTimeRange(root);
                preferences.PublicWebEnabled = ParsePublicWebEnabled(root);
            }
        }
        catch { preferences.AutoReceiveEnabled = false; }
        return preferences;
    }

    public void SaveAutoReceive(bool enabled) => Save(autoReceive: enabled);

    public void SaveDisplayName(string displayName)
        => Save(name: NormalizeDisplayName(displayName) ?? throw new ArgumentException("Invalid display name.", nameof(displayName)));

    public void SaveShowTimetable(bool showTimetable) => Save(timetable: showTimetable);

    public void SaveQuestionDefaults(QuestionMaterialDefaults defaults) =>
        Save(questionDefaults: defaults ?? throw new ArgumentNullException(nameof(defaults)));

    private static bool ParseQuestionAfterMaterials(JsonElement root) =>
        root.TryGetProperty("questionAfterMaterials", out var value) && value.ValueKind == JsonValueKind.True;

    internal void SaveQuestionAfterMaterials(bool after)
        => Save(questionAfterMaterials: after);

    private static bool ParseStopOnDuplicateFullReadQuotes(JsonElement root) =>
        root.TryGetProperty("stopOnDuplicateFullReadQuotes", out var value) && value.ValueKind == JsonValueKind.True;

    internal void SaveStopOnDuplicateFullReadQuotes(bool stop)
        => Save(stopOnDuplicateFullReadQuotes: stop);

    internal void SaveGroupMemoryParallelism(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, MaximumGroupMemoryParallelism);
        Save(groupMemoryParallelism: count);
    }

    internal void SaveGlobalAiProvider(string provider)
    {
        if (provider is not (MainWindowViewModel.CodexProvider or MainWindowViewModel.QwenProvider))
            throw new ArgumentOutOfRangeException(nameof(provider));
        Save(globalAiProvider: provider);
    }

    internal void SaveQqRequestIntensity(int level)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(level, QqRequestIntensityPolicy.MinimumLevel);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, QqRequestIntensityPolicy.MaximumLevel);
        Save(qqRequestIntensity: level);
    }

    internal void SaveChatRoleModels(AiRoleModelSetting routing, AiRoleModelSetting academicImport)
    {
        ArgumentNullException.ThrowIfNull(routing);
        ArgumentNullException.ThrowIfNull(academicImport);
        Save(
            chatRoutingModel: AiRoleModelSetting.Normalize(routing.Provider, routing.ModelId, routing.ReasoningEffort),
            chatAcademicImportModel: AiRoleModelSetting.Normalize(academicImport.Provider, academicImport.ModelId, academicImport.ReasoningEffort));
    }

    internal void SavePreferredCodexModel(string modelId)
    {
        var trimmed = modelId?.Trim();
        if (!Services.LocalAi.AiRequestPolicy.IsModelId(trimmed))
            throw new ArgumentException("Invalid Codex model ID.", nameof(modelId));
        if (string.Equals(PreferredCodexModel, trimmed, StringComparison.Ordinal)) return;
        Save(preferredCodexModel: trimmed, updatePreferredCodexModel: true);
    }

    internal void SaveLastTimeRange(TimeRangePreference timeRange)
    {
        ArgumentNullException.ThrowIfNull(timeRange);
        var normalized = TimeRangePreference.TryNormalize(timeRange.Mode, timeRange.Preset, timeRange.LookbackMinutes,
            timeRange.StartUtc, timeRange.EndUtc, timeRange.FollowNow)
            ?? throw new ArgumentException("Invalid time range preference.", nameof(timeRange));
        if (Equals(LastTimeRange, normalized)) return;
        Save(lastTimeRange: normalized, updateLastTimeRange: true);
    }

    internal void SavePublicWebEnabled(bool enabled)
    {
        if (PublicWebEnabled == enabled) return;
        Save(publicWebEnabled: enabled);
    }

    private void Save(bool? autoReceive = null, string? name = null, bool? timetable = null, QuestionMaterialDefaults? questionDefaults = null,
        int? groupMemoryParallelism = null, string? globalAiProvider = null, int? qqRequestIntensity = null,
        AiRoleModelSetting? chatRoutingModel = null, AiRoleModelSetting? chatAcademicImportModel = null,
        string? preferredCodexModel = null, bool updatePreferredCodexModel = false,
        TimeRangePreference? lastTimeRange = null, bool updateLastTimeRange = false,
        bool? publicWebEnabled = null, bool? questionAfterMaterials = null, bool? stopOnDuplicateFullReadQuotes = null)
    {
        lock (_saveGate)
        {
            var enabled = autoReceive ?? AutoReceiveEnabled;
            var displayName = name ?? DisplayName;
            var showTimetable = timetable ?? ShowTimetable;
            var material = questionDefaults ?? QuestionDefaults;
            var questionAfter = questionAfterMaterials ?? QuestionAfterMaterials;
            var stopOnDuplicates = stopOnDuplicateFullReadQuotes ?? StopOnDuplicateFullReadQuotes;
            var parallelism = groupMemoryParallelism ?? GroupMemoryParallelism;
            var provider = globalAiProvider ?? GlobalAiProvider;
            var intensity = qqRequestIntensity ?? QqRequestIntensity;
            var routing = chatRoutingModel ?? ChatRoutingModel;
            var academicImport = chatAcademicImportModel ?? ChatAcademicImportModel;
            var codexModel = updatePreferredCodexModel ? preferredCodexModel : PreferredCodexModel;
            var timeRange = updateLastTimeRange ? lastTimeRange : LastTimeRange;
            var publicWeb = publicWebEnabled ?? PublicWebEnabled;
            Check(_stateDirectory);
            if (File.Exists(_pathName)) Check(_pathName);
            var pending = System.IO.Path.Combine(_stateDirectory, ".client-preferences-" + Guid.NewGuid().ToString("N") + ".tmp");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = "qq-ai-client-preferences/v1",
                autoReceive = enabled,
                displayName,
                showTimetable,
                groupMemoryParallelism = parallelism,
                globalAiProvider = provider == MainWindowViewModel.QwenProvider ? "qwen" : "codex",
                qqRequestIntensity = intensity,
                chatRoutingModel = new { provider = routing.Provider, modelId = routing.ModelId, reasoningEffort = routing.ReasoningEffort },
                chatAcademicImportModel = new { provider = academicImport.Provider, modelId = academicImport.ModelId, reasoningEffort = academicImport.ReasoningEffort },
                preferredCodexModel = codexModel,
                publicWebEnabled = publicWeb,
                questionAfterMaterials = questionAfter,
                stopOnDuplicateFullReadQuotes = stopOnDuplicates,
                lastTimeRange = timeRange is null ? null : new
                {
                    mode = timeRange.Mode,
                    preset = timeRange.Preset,
                    lookbackMinutes = timeRange.LookbackMinutes,
                    startUtc = timeRange.StartUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    endUtc = timeRange.EndUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    followNow = timeRange.FollowNow
                },
                questionDefaults = new
                {
                    officialImages = material.OfficialImages,
                    officialFiles = material.OfficialFiles,
                    otherImages = material.OtherImages,
                    otherFiles = material.OtherFiles,
                    officialSave = material.OfficialSave,
                    otherSave = material.OtherSave
                }
            });
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { stream.Write(bytes); stream.Flush(true); }
            Check(pending);
            if (File.Exists(_pathName)) File.Replace(pending, _pathName, null);
            else File.Move(pending, _pathName);
            Check(_pathName);
            using (var readback = new FileStream(_pathName, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (readback.Length is < 1 or > MaximumPreferenceBytes) throw new InvalidDataException();
                var saved = new byte[(int)readback.Length];
                readback.ReadExactly(saved);
                using var document = ParsePreferenceDocument(saved);
                var root = document.RootElement;
                if (ParseState(root) != (enabled, displayName, showTimetable) || ParseQuestionDefaults(root) != material ||
                    ParseGroupMemoryParallelism(root) != parallelism || ParseGlobalAiProvider(root) != provider ||
                    ParseQqRequestIntensity(root) != intensity ||
                    ParseChatRoleModel(root, "chatRoutingModel") != routing ||
                    ParseChatRoleModel(root, "chatAcademicImportModel") != academicImport ||
                    ParsePreferredCodexModel(root) != codexModel ||
                    !Equals(ParseLastTimeRange(root), timeRange) ||
                    ParsePublicWebEnabled(root) != publicWeb || ParseQuestionAfterMaterials(root) != questionAfter ||
                    ParseStopOnDuplicateFullReadQuotes(root) != stopOnDuplicates)
                    throw new IOException("Preference readback failed.");
            }
            AutoReceiveEnabled = enabled;
            DisplayName = displayName;
            ShowTimetable = showTimetable;
            QuestionDefaults = material;
            QuestionAfterMaterials = questionAfter;
            StopOnDuplicateFullReadQuotes = stopOnDuplicates;
            GroupMemoryParallelism = parallelism;
            GlobalAiProvider = provider;
            QqRequestIntensity = intensity;
            ChatRoutingModel = routing;
            ChatAcademicImportModel = academicImport;
            PreferredCodexModel = codexModel;
            LastTimeRange = timeRange;
            PublicWebEnabled = publicWeb;
        }
    }

    private void Check(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        if ((full != _stateDirectory && !full.StartsWith(_stateDirectory + "\\", StringComparison.OrdinalIgnoreCase)) ||
            !WindowsAcl.Inspect(RuntimeRoot).IsAcceptable || (File.GetAttributes(RuntimeRoot) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException();
        var current = RuntimeRoot;
        foreach (var part in System.IO.Path.GetRelativePath(RuntimeRoot, full).Split('\\'))
        {
            current = System.IO.Path.Combine(current, part);
            if (!Path.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 ||
                !WindowsAcl.InspectManagedChild(current).IsAcceptable) throw new InvalidDataException();
        }
    }
}

/// <summary>Legacy image and file preferences preserved on save for older clients.</summary>
public sealed record QuestionMaterialDefaults(bool OfficialImages = true, bool OfficialFiles = true,
    bool OtherImages = false, bool OtherFiles = false, bool OfficialSave = true, bool OtherSave = false);

/// <summary>
/// Per-role model and reasoning assignment (e.g., chat semantic routing or chat schedule card import),
/// supporting independent provider selection (follow global, Codex subscription, or API Key) for multi-model workflows.
/// </summary>
public sealed record AiRoleModelSetting(string Provider, string? ModelId, string? ReasoningEffort)
{
    public const string FollowProvider = "follow";
    public const string CodexProviderKey = "codex";
    public const string ApiProviderKey = "api";

    public static AiRoleModelSetting DefaultFastRole { get; } =
        new(FollowProvider, Services.LocalAi.LocalAiDefaults.PreferredModelId, "none");

    internal static AiRoleModelSetting Normalize(string? provider, string? modelId, string? reasoningEffort)
    {
        var normalizedProvider = provider is CodexProviderKey or ApiProviderKey ? provider : FollowProvider;
        var trimmedModel = string.IsNullOrWhiteSpace(modelId) ? null : modelId.Trim();
        if (trimmedModel is not null && !Services.LocalAi.AiRequestPolicy.IsModelId(trimmedModel))
            trimmedModel = null;
        var normalizedEffort = Services.LocalAi.ReasoningEffortPolicy.IsCapturedValue(reasoningEffort)
            ? reasoningEffort : null;
        return new(normalizedProvider, trimmedModel, normalizedEffort);
    }
}

/// <summary>
/// Persisted position of the chat time-range slider so reopening the app restores the user's exact lookback or fixed range.
/// </summary>
public sealed record TimeRangePreference(
    string Mode,
    string? Preset = null,
    double? LookbackMinutes = null,
    DateTimeOffset? StartUtc = null,
    DateTimeOffset? EndUtc = null,
    bool FollowNow = true)
{
    public const string PresetMode = "preset";
    public const string RelativeMode = "relative";
    public const string FixedMode = "fixed";
    private const double MaximumLookbackMinutes = 3650d * 1440d;

    internal static TimeRangePreference? TryNormalize(string? mode, string? preset, double? lookbackMinutes,
        DateTimeOffset? startUtc, DateTimeOffset? endUtc, bool followNow)
    {
        if (string.Equals(mode, PresetMode, StringComparison.Ordinal))
        {
            if (preset is not ("今天" or "近 3 天" or "近 7 天")) return null;
            return new TimeRangePreference(PresetMode, Preset: preset, FollowNow: followNow);
        }
        if (string.Equals(mode, RelativeMode, StringComparison.Ordinal))
        {
            if (lookbackMinutes is not { } minutes || !double.IsFinite(minutes) || minutes < 1 || minutes > MaximumLookbackMinutes)
                return null;
            return new TimeRangePreference(RelativeMode, LookbackMinutes: Math.Round(minutes), FollowNow: true);
        }
        if (string.Equals(mode, FixedMode, StringComparison.Ordinal))
        {
            if (startUtc is not { } s || endUtc is not { } e || e <= s || (e - s).TotalDays > 3650)
                return null;
            return new TimeRangePreference(FixedMode, StartUtc: s.ToUniversalTime(), EndUtc: e.ToUniversalTime(), FollowNow: false);
        }
        return null;
    }
}
