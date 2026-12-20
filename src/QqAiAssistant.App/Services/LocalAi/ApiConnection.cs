using System.IO;
using System.Text.Json;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>The user's OpenAI-compatible API connection: base address, image support and last chosen model.</summary>
public sealed record ApiConnectionSettings(Uri BaseUri, bool SupportsImages, string? Model = null);

public sealed record ApiConnectionPreset(string Name, string? BaseUrl)
{
    public override string ToString() => Name;
}

/// <summary>
/// The process-wide API connection. The key itself stays in the DPAPI store; only the address, the image switch
/// and the chosen model are kept here. Qwen's own thinking fields are sent only to Aliyun Bailian qwen models.
/// </summary>
public static class ApiConnection
{
    private const string SettingsPath = @"D:\QQ-AI-Assistant\Data\State\api-connection.json";
    private static readonly Lock Sync = new();
    private static ApiConnectionSettings? _current;
    private static IReadOnlyList<string> _models = [];

    public const string BailianBaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1";
    public static IReadOnlyList<ApiConnectionPreset> Presets { get; } =
    [
        new("阿里云百炼", BailianBaseUrl),
        new("DeepSeek", "https://api.deepseek.com/v1"),
        new("OpenAI", "https://api.openai.com/v1"),
        new("自定义", null)
    ];

    public static ApiConnectionSettings? Current { get { lock (Sync) return _current; } }
    public static IReadOnlyList<string> Models { get { lock (Sync) return _models; } }

    public static void Set(ApiConnectionSettings? settings)
    {
        lock (Sync)
        {
            if (_current?.BaseUri != settings?.BaseUri) _models = [];
            _current = settings;
        }
    }

    internal static void SetModels(IReadOnlyList<string> models) { lock (Sync) _models = models.ToArray(); }

    public static bool SupportsImages => Current?.SupportsImages == true;

    /// <summary>True for Aliyun Bailian (DashScope), whose qwen models take explicit thinking budgets.</summary>
    public static bool IsBailian => Current?.BaseUri.Host is { } host &&
        (host.Equals("aliyuncs.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".aliyuncs.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>Bailian qwen3.8 models keep their tuned thinking budgets, output allowance and 1M window.</summary>
    public static bool IsQwenTuned(string? model) => IsBailian && model is QwenAiDefaults.ModelId or QwenAiDefaults.FlashModelId;

    /// <summary>A model id the API connection may be asked for: any well-formed id outside the Codex CLI catalog.</summary>
    public static bool IsApiModel(string? model) => AiRequestPolicy.IsModelId(model) &&
        !CodexCliAiClient.IsSupportedModelId(model);

    public static Uri ChatCompletionsEndpoint => new(RequireCurrent().BaseUri, "chat/completions");
    public static Uri ModelsEndpoint => new(RequireCurrent().BaseUri, "models");

    private static ApiConnectionSettings RequireCurrent() => Current ??
        throw new LocalAiException("credential_unavailable", "API 连接尚未设置接口地址和 Key。");

    /// <summary>HTTPS, or plain HTTP only for a model served on this computer; no credentials, query or fragment.</summary>
    public static bool TryParseBaseUrl(string? text, out Uri uri)
    {
        uri = null!;
        var value = text?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(value) || value.Length > 300 || !Uri.TryCreate(value + "/", UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttps && !(parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback)) return false;
        if (parsed.UserInfo.Length != 0 || parsed.Query.Length != 0 || parsed.Fragment.Length != 0) return false;
        uri = parsed;
        return true;
    }

    /// <summary>Reads the saved connection; a saved key from before generic connections becomes a Bailian connection.</summary>
    internal static ApiConnectionSettings? Load(bool legacyKeyConfigured)
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                CliProxyRuntimePolicy.AssertManagedPath(SettingsPath);
                var bytes = File.ReadAllBytes(SettingsPath);
                if (bytes.Length is < 2 or > 4096) return null;
                using var json = JsonDocument.Parse(bytes);
                var root = json.RootElement;
                if (root.GetProperty("schema").GetString() != "arior-api-connection/v1" ||
                    !TryParseBaseUrl(root.GetProperty("baseUrl").GetString(), out var uri)) return null;
                var model = root.TryGetProperty("model", out var saved) && saved.ValueKind == JsonValueKind.String &&
                    IsApiModel(saved.GetString()) ? saved.GetString() : null;
                return new(uri, root.GetProperty("supportsImages").GetBoolean(), model);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException) { return null; }
        // The key saved by earlier builds belongs to this user's own Bailian workspace endpoint.
        return legacyKeyConfigured && TryParseBaseUrl(QwenAiDefaults.LegacyWorkspaceEndpoint, out var legacy)
            ? new(legacy, SupportsImages: true, QwenAiDefaults.ModelId) : null;
    }

    internal static void Save(ApiConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var directory = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(directory);
        CliProxyRuntimePolicy.AssertManagedPath(directory);
        if (File.Exists(SettingsPath)) CliProxyRuntimePolicy.AssertManagedPath(SettingsPath);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "arior-api-connection/v1",
            baseUrl = settings.BaseUri.AbsoluteUri.TrimEnd('/'),
            supportsImages = settings.SupportsImages,
            model = settings.Model
        });
        var pending = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            CliProxyRuntimePolicy.AssertManagedPath(pending);
            if (File.Exists(SettingsPath)) File.Replace(pending, SettingsPath, destinationBackupFileName: null);
            else File.Move(pending, SettingsPath);
        }
        finally
        {
            if (File.Exists(pending))
                try { File.Delete(pending); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
