using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.SourceProbe;

/// <summary>
/// Reads only the fixed local panel's authentication and login-state endpoints.
/// It does not start NapCat, refresh a QR code, log in to QQ, inspect messages,
/// approve a data path, or grant collection/AI access. Secrets never leave the
/// internal HTTP exchange; all emitted fields are explicit safe projections.
/// </summary>
internal static class LoginPhaseDiagnostic
{
    private const string ConfigRelativePath = @"ThirdParty\NapCat\4.18.38\runtime\config\webui.json";
    private const int MaximumConfigBytes = 8 * 1024;
    private const int MaximumResponseBytes = 16 * 1024;
    private static readonly Uri PanelBase = new("http://127.0.0.1:6099/");
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16
    };

    [SupportedOSPlatform("windows10.0.19041")]
    public static async Task<LoginPhaseDiagnosticResult> RunAsync()
    {
        string configPath;
        try
        {
            // Unlike Run(), this preflight never creates startup probe files
            // and does not require installation/write capacity to inspect state.
            var root = Path.TrimEndingDirectorySeparator(FixedRuntimeLayout.ProductionRoot);
            configPath = Path.Combine(root, ConfigRelativePath);
            var directory = Path.GetDirectoryName(configPath)!;
            var report = await Task.Run(() => WindowsStorageProbe.ValidateReadOnlyManagedPath(directory));
            if (!report.RootPath.Equals(root, StringComparison.OrdinalIgnoreCase))
                return Failure(LoginPhaseDiagnosticStatus.RuntimeValidationFailed);
            ValidateExactConfigPath(root, configPath);
            if (!WindowsAcl.InspectManagedChild(configPath).IsAcceptable)
                return Failure(LoginPhaseDiagnosticStatus.RuntimeValidationFailed);
        }
        catch (Exception)
        {
            return Failure(LoginPhaseDiagnosticStatus.RuntimeValidationFailed);
        }

        var token = string.Empty;
        try
        {
            using var file = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            ValidateExactConfigPath(FixedRuntimeLayout.ProductionRoot, configPath);
            if (file.Length is <= 0 or > MaximumConfigBytes)
                return Failure(LoginPhaseDiagnosticStatus.InvalidConfiguration);
            var bytes = new byte[checked((int)file.Length)];
            try
            {
                file.ReadExactly(bytes);
                using var document = JsonDocument.Parse(bytes, DocumentOptions);
                var config = document.RootElement;
                if (!HasUniqueProperties(config) || config.ValueKind != JsonValueKind.Object ||
                    !TryString(config, "host", out var host) || host != "127.0.0.1" ||
                    !config.TryGetProperty("port", out var port) || !port.TryGetInt32(out var portNumber) || portNumber != 6099 ||
                    !TryBoolean(config, "disableWebUI", out var disabled) ||
                    !TryString(config, "autoLoginAccount", out var quickAccount) || quickAccount.Length != 0 ||
                    !TryString(config, "token", out token) || !IsPinnedToken(token))
                    return Failure(LoginPhaseDiagnosticStatus.InvalidConfiguration);
                if (disabled)
                    return Failure(LoginPhaseDiagnosticStatus.PanelDisabled);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception)
        {
            return Failure(LoginPhaseDiagnosticStatus.InvalidConfiguration);
        }

        try
        {
            using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { BaseAddress = PanelBase, Timeout = TimeSpan.FromSeconds(5) };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var hashBytes = Encoding.UTF8.GetBytes(token + ".napcat");
            string hash;
            try { hash = Convert.ToHexString(SHA256.HashData(hashBytes)).ToLowerInvariant(); }
            finally { CryptographicOperations.ZeroMemory(hashBytes); }

            using var authentication = await PostAsync(client, "api/auth/login", JsonSerializer.Serialize(new { hash }), null, timeout.Token);
            if (!TrySuccessData(authentication.Document.RootElement, out var authData) ||
                !TryString(authData, "Credential", out var credential) || !IsBoundedCredential(credential))
                return Failure(LoginPhaseDiagnosticStatus.AuthenticationFailed);

            using var status = await PostAsync(client, "api/QQLogin/CheckLoginStatus", "{}", credential, timeout.Token);
            return ProjectStatus(status.Document.RootElement);
        }
        catch (InvalidDiagnosticResponseException)
        {
            return Failure(LoginPhaseDiagnosticStatus.InvalidResponse);
        }
        catch (Exception)
        {
            // Never expose HttpClient/native/filesystem exceptions, response
            // bodies, credentials, QR URLs, or provider login-error strings.
            return Failure(LoginPhaseDiagnosticStatus.EndpointUnavailable);
        }
    }

    /// <summary>Pure, fail-closed projection for synthetic JSON regression tests.</summary>
    internal static LoginPhaseDiagnosticResult ProjectStatus(JsonElement response)
    {
        try
        {
            if (!TrySuccessData(response, out var data) ||
                !TryBoolean(data, "isLogin", out var isLogin) ||
                !TryBoolean(data, "isOffline", out var isOffline) ||
                !TryBoolean(data, "qrLoginAccepted", out var qrAccepted) ||
                !TryBoolean(data, "coreReady", out var coreReady) ||
                !TryString(data, "loginPhase", out var phase) ||
                !TryString(data, "loginError", out var error) ||
                !TryString(data, "qrcodeurl", out var qr))
                return Failure(LoginPhaseDiagnosticStatus.InvalidResponse);

            var safePhase = phase switch
            {
                "waiting_qrcode" or "generating_qrcode" or "qrcode_scanned" or
                "initializing" or "ready" or "offline" or "reconnecting" => phase,
                _ => "unknown"
            };
            if (safePhase == "unknown" || isLogin != coreReady || (isOffline && isLogin))
                return Failure(LoginPhaseDiagnosticStatus.InvalidResponse);
            return new(LoginPhaseDiagnosticStatus.StatusReceived, safePhase, isLogin,
                isOffline, qrAccepted, coreReady, error.Length != 0, qr.Length != 0);
        }
        catch (Exception)
        {
            return Failure(LoginPhaseDiagnosticStatus.InvalidResponse);
        }
    }

    private static LoginPhaseDiagnosticResult Failure(LoginPhaseDiagnosticStatus status) =>
        new(status, "unknown", false, false, false, false, false, false);

    private static void ValidateExactConfigPath(string root, string candidate)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        candidate = Path.GetFullPath(candidate);
        var expected = Path.Combine(root, ConfigRelativePath);
        if (!root.Equals(FixedRuntimeLayout.ProductionRoot, StringComparison.OrdinalIgnoreCase) ||
            !candidate.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDiagnosticResponseException();
        var current = root;
        CheckPath(current);
        foreach (var part in ConfigRelativePath.Split('\\'))
        {
            current = Path.Combine(current, part);
            CheckPath(current);
        }
    }

    private static void CheckPath(string path)
    {
        if (!Path.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDiagnosticResponseException();
    }

    private static bool IsPinnedToken(string token) => token.Length == 64 &&
        token.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F' or >= 'a' and <= 'f');

    private static bool IsBoundedCredential(string credential)
    {
        if (credential.Length is < 4 or > 8192 || credential.Length % 4 != 0)
            return false;
        var decoded = new byte[credential.Length];
        try { return Convert.TryFromBase64String(credential, decoded, out _); }
        finally { CryptographicOperations.ZeroMemory(decoded); }
    }

    private static bool TrySuccessData(JsonElement root, out JsonElement data)
    {
        data = default;
        return HasUniqueProperties(root) && root.ValueKind == JsonValueKind.Object &&
               root.TryGetProperty("code", out var code) && code.TryGetInt32(out var number) && number == 0 &&
               root.TryGetProperty("data", out data) && data.ValueKind == JsonValueKind.Object;
    }

    private static bool TryBoolean(JsonElement data, string property, out bool value)
    {
        value = false;
        if (!data.TryGetProperty(property, out var element) || element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        value = element.GetBoolean();
        return true;
    }

    private static bool TryString(JsonElement data, string property, out string value)
    {
        value = string.Empty;
        if (!data.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.String)
            return false;
        value = element.GetString()!;
        return true;
    }

    private static bool HasUniqueProperties(JsonElement element)
    {
        var nodes = 0;
        return Visit(element, 0, ref nodes);

        static bool Visit(JsonElement item, int depth, ref int nodes)
        {
            if (depth > 16 || ++nodes > 4096)
                return false;
            if (item.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in item.EnumerateObject())
                    if (!names.Add(property.Name) || !Visit(property.Value, depth + 1, ref nodes))
                        return false;
            }
            else if (item.ValueKind == JsonValueKind.Array)
                foreach (var value in item.EnumerateArray())
                    if (!Visit(value, depth + 1, ref nodes))
                        return false;
            return true;
        }
    }

    private static async Task<BoundedJsonResponse> PostAsync(HttpClient client, string path,
        string body, string? credential, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (credential is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumResponseBytes)
            throw new InvalidDiagnosticResponseException();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        var buffer = new byte[MaximumResponseBytes + 1];
        var transferred = false;
        try
        {
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(length), cancellation);
                if (read == 0) break;
                length += read;
            }
            if (length is <= 0 or > MaximumResponseBytes)
                throw new InvalidDiagnosticResponseException();
            var document = JsonDocument.Parse(buffer.AsMemory(0, length), DocumentOptions);
            transferred = true;
            return new BoundedJsonResponse(document, buffer);
        }
        catch (JsonException) { throw new InvalidDiagnosticResponseException(); }
        finally { if (!transferred) CryptographicOperations.ZeroMemory(buffer); }
    }

    private sealed class InvalidDiagnosticResponseException : Exception { }

    private sealed class BoundedJsonResponse(JsonDocument document, byte[] buffer) : IDisposable
    {
        public JsonDocument Document { get; } = document;
        public void Dispose()
        {
            Document.Dispose();
            CryptographicOperations.ZeroMemory(buffer);
        }
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<LoginPhaseDiagnosticStatus>))]
internal enum LoginPhaseDiagnosticStatus
{
    RuntimeValidationFailed,
    InvalidConfiguration,
    PanelDisabled,
    EndpointUnavailable,
    AuthenticationFailed,
    InvalidResponse,
    StatusReceived
}

internal sealed record LoginPhaseDiagnosticResult(
    [property: JsonPropertyName("status")] LoginPhaseDiagnosticStatus Status,
    [property: JsonPropertyName("loginPhase")] string LoginPhase,
    [property: JsonPropertyName("isLogin")] bool IsLogin,
    [property: JsonPropertyName("isOffline")] bool IsOffline,
    [property: JsonPropertyName("qrLoginAccepted")] bool QrLoginAccepted,
    [property: JsonPropertyName("coreReady")] bool CoreReady,
    [property: JsonPropertyName("hasError")] bool HasError,
    [property: JsonPropertyName("hasQr")] bool HasQr)
{
    [JsonPropertyName("mode")]
    public string Mode => "local-login-phase-diagnostic";
    [JsonPropertyName("loginPathAccepted")]
    public bool LoginPathAccepted => false;
    [JsonPropertyName("productionReady")]
    public bool ProductionReady => false;
    [JsonPropertyName("meaning")]
    public string Meaning => "provider-state-only-not-path-acceptance-or-collection-authorization";
}
