using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Security;

/// <summary>
/// Stores only the user's explicitly supplied Aliyun key at a fixed managed path.
/// Current-user DPAPI is not a sandbox against other processes running as this user.
/// This class never reads a browser, environment variables or subscription credentials.
/// </summary>
public sealed class QwenProtectedCredentialStore(VerifiedRuntimeLayout runtime, bool tokenPlan = false)
{
    internal const string CredentialFileName = "qwen-api-key.dpapi";
    internal const string TokenPlanCredentialFileName = "qwen-token-plan-api-key.dpapi";
    private readonly VerifiedRuntimeLayout _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    private readonly Lock _sync = new();

    // The service exposes no account identifier for this connection. A replaced connection gets a new local revision.
    public string? ReadConnectionRevision(Uri? endpoint)
    {
        lock (_sync)
        {
            ValidatePath(KeyPath);
            var file = new FileInfo(KeyPath);
            if (!file.Exists || endpoint is not { IsAbsoluteUri: true }) return null;
            var version = file.LastWriteTimeUtc.Ticks.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
            var service = endpoint.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
            return Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(service + "|" + version)));
        }
    }

    public bool IsConfigured
    {
        get
        {
            lock (_sync)
            {
                try
                {
                    ValidatePath(KeyPath);
                    if (!File.Exists(KeyPath)) return false;
                    var length = new FileInfo(KeyPath).Length;
                    if (length is < 32 or > 4096) throw new CryptographicException();
                    // A key saved for the other Qwen plan by an earlier build is not usable here; report it as not
                    // configured so the user is asked for the right key, instead of "configured" and then failing.
                    return !HoldsOtherPlanKey();
                }
                catch { throw Error("credential_unavailable"); }
            }
        }
    }

    /// <summary>Missing configuration returns null; an existing unsafe/corrupt file fails closed.</summary>
    public string? ReadApiKey()
    {
        lock (_sync)
        {
            byte[]? plaintext = null;
            try
            {
                ValidatePath(KeyPath);
                if (!File.Exists(KeyPath)) return null;
                plaintext = ReadPlaintext();
                return Encoding.ASCII.GetString(plaintext);
            }
            catch { throw Error("credential_unavailable"); }
            finally { if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext); }
        }
    }

    /// <summary>
    /// Caller must obtain the user's local configuration consent before invoking this method.
    /// Saving does not authenticate the key or change any Aliyun quota/billing setting.
    /// </summary>
    public void SaveApiKey(string apiKey)
    {
        if (!(tokenPlan ? IsTokenPlanApiKey(apiKey) : IsWorkspaceApiKey(apiKey))) throw Error("invalid_key");
        lock (_sync)
        {
            byte[]? plaintext = null;
            byte[]? encrypted = null;
            var pending = Path.Combine(_runtime.State, ".qwen-key-" + Guid.NewGuid().ToString("N") + ".tmp");
            var pendingCreated = false;
            try
            {
                plaintext = Encoding.ASCII.GetBytes(apiKey);
                encrypted = WindowsProtectedSecret.Protect(plaintext);
                if (encrypted.Length is < 32 or > 4096) throw new CryptographicException();
                _runtime.WriteGate.Execute(StorageWriteKind.Database, 64 * 1024, () =>
                {
                    ValidatePath(KeyPath);
                    ValidatePath(pending);
                    using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 4096, FileOptions.WriteThrough))
                    {
                        pendingCreated = true;
                        output.Write(encrypted);
                        output.Flush(flushToDisk: true);
                    }
                    ValidatePath(pending);
                    ValidatePath(KeyPath);
                    if (File.Exists(KeyPath)) File.Replace(pending, KeyPath, destinationBackupFileName: null);
                    else File.Move(pending, KeyPath);
                    pendingCreated = false;
                    ValidatePath(KeyPath);
                    var readback = ReadPlaintext();
                    try
                    {
                        if (!CryptographicOperations.FixedTimeEquals(plaintext, readback)) throw new CryptographicException();
                    }
                    finally { CryptographicOperations.ZeroMemory(readback); }
                    return true;
                });
            }
            catch { throw Error("save_failed"); }
            finally
            {
                if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
                if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
                if (pendingCreated)
                {
                    // Only this invocation's exact GUID ciphertext temporary file is eligible.
                    try { ValidatePath(pending); if (File.Exists(pending)) File.Delete(pending); }
                    catch { /* Cleanup must not expose paths or mask the safe primary failure. */ }
                }
            }
        }
    }

    public static bool IsValidApiKey(string? apiKey) => apiKey is { Length: >= 16 and <= 512 } &&
        apiKey.All(character => character >= '!' && character <= '~');

    public static bool IsTokenPlanApiKey(string? apiKey) =>
        IsValidApiKey(apiKey) && apiKey!.StartsWith("sk-sp-", StringComparison.Ordinal);

    public static bool IsWorkspaceApiKey(string? apiKey) =>
        IsValidApiKey(apiKey) && !apiKey!.StartsWith("sk-sp-", StringComparison.Ordinal);

    private string KeyPath => Path.Combine(_runtime.State, tokenPlan ? TokenPlanCredentialFileName : CredentialFileName);

    private bool HoldsOtherPlanKey()
    {
        byte[]? encrypted = null;
        byte[]? plaintext = null;
        try
        {
            encrypted = File.ReadAllBytes(KeyPath);
            plaintext = WindowsProtectedSecret.Unprotect(encrypted);
            return plaintext.Length is >= 16 and <= 512 && plaintext.All(value => value >= (byte)'!' && value <= (byte)'~') &&
                plaintext.AsSpan().StartsWith("sk-sp-"u8) != tokenPlan;
        }
        finally
        {
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private byte[] ReadPlaintext()
    {
        ValidatePath(KeyPath);
        byte[]? encrypted = null;
        byte[]? plaintext = null;
        try
        {
            using var input = new FileStream(KeyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is < 32 or > 4096) throw new CryptographicException();
            encrypted = new byte[checked((int)input.Length)];
            input.ReadExactly(encrypted);
            plaintext = WindowsProtectedSecret.Unprotect(encrypted);
            if (plaintext.Length is < 16 or > 512 || plaintext.Any(value => value < (byte)'!' || value > (byte)'~') ||
                plaintext.AsSpan().StartsWith("sk-sp-"u8) != tokenPlan)
                throw new CryptographicException();
            var result = plaintext;
            plaintext = null;
            return result;
        }
        finally
        {
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private void ValidatePath(string path)
    {
        ManagedPathGuard.ValidateExistingPathChain(_runtime.Layout, path);
        for (var parent = new DirectoryInfo(_runtime.Root).Parent; parent is not null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException();
        if (!WindowsAcl.Inspect(_runtime.Root).IsAcceptable || !Directory.Exists(_runtime.State))
            throw new UnauthorizedAccessException();
        var current = _runtime.Root;
        foreach (var part in Path.GetRelativePath(_runtime.Root, path).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if (Path.Exists(current) && !WindowsAcl.InspectManagedChild(current).IsAcceptable)
                throw new UnauthorizedAccessException();
        }
    }

    private static QwenCredentialException Error(string code) => new(code, code switch
    {
        "invalid_key" => "千问 API Key 格式无效；没有保存，请仅在本机输入有效密钥。",
        "save_failed" => "千问 API Key 无法安全保存或核验；请检查 D 盘、当前 Windows 用户及本机权限。",
        _ => "千问 API Key 无法安全读取；请检查同一 Windows 用户及本机配置，没有读取其他凭据。"
    });
}

/// <summary>Closed codes and fixed wording only; never retains a secret, path or native exception.</summary>
public sealed class QwenCredentialException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
