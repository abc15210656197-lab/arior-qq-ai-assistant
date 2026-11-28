using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

/// <summary>
/// Runs the official SnowLuma package the user placed on D: (never copied or repackaged by the
/// assistant) and waits for the QQ account it hooks. SnowLuma does not start QQ; the user's QQ is
/// started when it is not running and is left running afterwards. Only SnowLuma is owned here.
/// </summary>
public sealed class SnowLumaLoginSession : IQqLoginSession
{
    private const string Root = @"D:\QQ-AI-Assistant";
    internal const string Version = "2.3.2";
    internal const string Package = Root + @"\ThirdParty\SnowLuma\" + Version;
    internal const string DataDirectory = Root + @"\Data\SnowLuma";
    private const string ConfigDirectory = DataDirectory + @"\config";
    internal const string ConsentPath = ConfigDirectory + @"\consent.json";
    private const string WebUiPasswordPath = Root + @"\Data\State\snowluma-webui-password.txt";
    internal const string WebUiAddress = "http://127.0.0.1:5099";
    private const string QqExe = @"D:\Program Files\Tencent\QQNT\QQ.exe";
    private const int MaximumJson = 16 * 1024;
    private const long MinimumFree = StoragePressurePolicy.InstallationMinimumBytes;

    // Official SnowLuma-v2.3.2-win-x64.zip (SHA256 fa5357e3…1ada3f, 43,041,136 bytes).
    private static readonly (string Path, long Bytes, string Sha256)[] PinnedFiles =
    [
        ("index.mjs", 12242853, "A2D21B068C68204C1FB4B34CADFAE943CB84E76058755DA64C31F0EBEDEB8450"),
        ("node.exe", 93915464, "D702DAA815EABBFF763C7D3808E235CF031CF2CA70211B56847BC72F51E240E5"),
        ("release.json", 237, "5F00ADE4A12696F8509C8B917B92EDB2D6AE8F3CC2C75CDDDEC5B58A9AA4F61F"),
        ("package.json", 602, "C3F34AA01F1CCDBD0BBAAD1FFB02642E7013BAE7423D4B39E62609C6C7D08F56"),
        (@"native\snowluma-win32-x64.dll", 465920, "F74CEDDFB451843A6DF6A94166FC41751CB3181362D27371474309C5E7F8F5AC"),
        (@"native\snowluma-win32-x64.node", 357888, "5933F089710C9DF16E4FB9F970F68855B21942DE4D5821AC5636C482AB9E7A79"),
        (@"native\websocket-win32-x64.node", 163328, "6E71A14B1D28A6259BC1FB52DEA2BDF13F100B326C04B14132F7A53B64FE9383"),
        (@"native\ffmpeg\ffmpegAddon.win32.x64.node", 6812160, "80A4DFBB170F093F4A64FE241B8583FB630C58219100CAD7A3CAD798F71864DB"),
        (@"native\sqlite\prebuilds\win32-x64\@appthreat+sqlite3.node", 2558464, "E8898FD92AEBBECDC946C14E2A9F9C481946DE3CBDE1EBC3C647C02892640598"),
    ];

    private readonly VerifiedRuntimeLayout _runtime;
    private NapCatLoginSession.OwnedJob? _job;
    private string? _readyAccount;
    private bool _started;
    private bool _disposed;
    private bool _cleanupFailed;

    private SnowLumaLoginSession(VerifiedRuntimeLayout runtime) => _runtime = runtime;

    public bool HasCompletedLogin => !_disposed && _readyAccount is not null;

    /// <summary>The user's own consent record, written by SnowLuma's web UI; never written by the assistant.</summary>
    public static bool HasRecordedConsent() => File.Exists(ConsentPath);

    public async Task<bool> IsReadyAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var job = _job;
        var expectedAccount = _readyAccount;
        if (_disposed || expectedAccount is null || job is null) return false;
        var token = string.Empty;
        try
        {
            if (job.ActiveProcesses == 0) return false;
            token = LocalOneBotCredentials.ReadToken(_runtime);
            using var client = CreateClient();
            return await GetReadyAccountAsync(client, token, cancellation) == expectedAccount;
        }
        catch (Exception exception) when (!cancellation.IsCancellationRequested && exception is
            IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception or ObjectDisposedException)
        {
            return false;
        }
        finally { token = string.Empty; }
    }

    public static Task<SnowLumaLoginSession> CreateAsync(CancellationToken cancellation = default) =>
        CreateAsync(null, cancellation);

    internal static async Task<SnowLumaLoginSession> CreateAsync(VerifiedRuntimeLayout? startupRuntime,
        CancellationToken cancellation)
    {
        try
        {
            return await Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                using var identity = WindowsIdentity.GetCurrent();
                if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new NapCatLoginException("请以普通用户身份打开助手。SnowLuma 与 QQ 需在同一普通权限下运行。");
                var runtime = startupRuntime ?? WindowsStorageProbe.Run();
                cancellation.ThrowIfCancellationRequested();
                ValidatePackage(cancellation);
                return new SnowLumaLoginSession(runtime);
            }, cancellation);
        }
        catch (NapCatLoginException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (FileNotFoundException)
        {
            throw new NapCatLoginException($"未找到 SnowLuma {Version} 官方包。请把官方发行包解压到 {Package}；没有启动 QQ。" +
                " 也可在设置中切回 NapCat。");
        }
        catch (InvalidDataException)
        {
            throw new NapCatLoginException($"{Package} 中的 SnowLuma 文件与官方 {Version} 发行包不一致，未运行。请重新解压官方包；没有启动 QQ。");
        }
        catch (Exception exception)
        {
            throw new NapCatLoginException(StoragePreparationFailure.Describe(exception) + " 没有启动 QQ，可处理后重试。");
        }
    }

    public async Task LoginAsync(IProgress<NapCatLoginProgress> progress, CancellationToken cancellation, bool interactive = true)
    {
        cancellation.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started) throw new NapCatLoginException("本次登录已经启动，请关闭登录窗后重新连接。");
        _started = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(interactive ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(90));
        var token = string.Empty;
        try
        {
            progress.Report(new("正在检查 SnowLuma 与本机 QQ…"));
            RefuseConflicts();
            if (new DriveInfo("D").AvailableFreeSpace < MinimumFree)
                throw new NapCatLoginException(StoragePreparationFailure.DescribeCapacity(new DriveInfo("D").AvailableFreeSpace) + " 未启动 SnowLuma。");
            var consentRecorded = HasRecordedConsent();
            if (!consentRecorded && !interactive)
                throw new NapCatLoginException("首次使用 SnowLuma 需要你在设置中连接 QQ，并在本机网页界面亲自同意 SnowLuma 协议。");
            token = LocalOneBotCredentials.ReadToken(_runtime);
            WriteConfiguration(token);
            _job = NapCatLoginSession.OwnedJob.StartProcess(Package + @"\node.exe",
                $"\"{Package}\\node.exe\" \"{Package}\\index.mjs\"", DataDirectory, CreateEnvironment(consentRecorded));
            progress.Report(new("SnowLuma 已启动；正在等待它接入本机 QQ。"));
            var qqStarted = EnsureQqRunning();
            using var client = CreateClient();
            var lastMessage = string.Empty;
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (_job.ActiveProcesses == 0)
                    throw new NapCatLoginException("SnowLuma 已退出。请检查官方包与本机 QQ 版本后重试；也可在设置中切回 NapCat。");
                consentRecorded = consentRecorded || HasRecordedConsent();
                var message = !consentRecorded
                    ? $"首次使用：请在浏览器打开 {WebUiAddress}，输入访问口令（保存在 {WebUiPasswordPath}），亲自阅读并同意 SnowLuma 协议。"
                    : qqStarted ? "已打开 QQ。请在 QQ 窗口登录（扫码或快速登录）；SnowLuma 会自动接入。"
                    : "请确认 QQ 已登录；SnowLuma 正在接入，通常需要几秒到半分钟。";
                if (message != lastMessage) { progress.Report(new(message)); lastMessage = message; }
                var account = consentRecorded ? await GetReadyAccountAsync(client, token, timeout.Token) : null;
                if (account is not null)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    _readyAccount = account;
                    var remembered = RememberedQqAccount.TrySaveVerified(account);
                    progress.Report(new(remembered ? "QQ 已就绪（SnowLuma）。下次打开会自动接入；返回主界面继续连接。" :
                        "QQ 已就绪（SnowLuma）；本次未能保存登录偏好。返回主界面继续连接。", ClearQrCode: true));
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            await DisposeAsync();
            throw new NapCatLoginException(interactive
                ? "等待 QQ 登录已满 5 分钟，已停止 SnowLuma。QQ 窗口保持打开，可登录后重试。"
                : "SnowLuma 未能在 90 秒内接入已登录的 QQ，已停止本次尝试。请确认 QQ 已登录后在设置中连接。");
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
        finally { token = string.Empty; }
    }

    private static void ValidatePackage(CancellationToken cancellation)
    {
        AssertManagedPath(Package);
        foreach (var (relative, bytes, sha256) in PinnedFiles)
        {
            cancellation.ThrowIfCancellationRequested();
            var path = Path.Combine(Package, relative);
            AssertManagedPath(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != bytes || !Convert.ToHexString(SHA256.HashData(stream)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
        }
        using var release = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Package, "release.json")));
        if (release.RootElement.GetProperty("version").GetString() != Version ||
            release.RootElement.GetProperty("target").GetString() != "win32-x64") throw new InvalidDataException();
    }

    /// <summary>NapCat and SnowLuma must not both hook QQ; any other listener on the fixed ports is foreign.</summary>
    private static void RefuseConflicts()
    {
        foreach (var name in new[] { "NapCatWinBootMain", "NapCat" })
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Length != 0)
                    throw new NapCatLoginException("检测到 NapCat 正在运行。SnowLuma 与 NapCat 不能同时接入 QQ，请先关闭它；助手不会结束它。");
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port is 3000 or 3001 or 5099))
            throw new NapCatLoginException("本机端口 3000/3001/5099 已被其他程序占用。请先关闭对应程序再试；助手不会操作它。");
    }

    /// <summary>
    /// Loopback-only adapters with the assistant's local OneBot token, the "#sl" status command off
    /// (it would reply inside QQ chats) and self messages reported. Per-account overlays are removed
    /// so this global file applies; SnowLuma regenerates them from it.
    /// </summary>
    private static void WriteConfiguration(string token)
    {
        AssertManagedPath(DataDirectory);
        Directory.CreateDirectory(ConfigDirectory);
        AssertManagedPath(ConfigDirectory);
        var onebot = new
        {
            networks = new
            {
                httpServers = new[] { new { name = "qqai-http", host = "127.0.0.1", port = 3000, path = "/", enableWebSocket = false,
                    accessToken = token, messageFormat = "array", reportSelfMessage = true } },
                httpClients = Array.Empty<object>(),
                wsServers = new[] { new { name = "qqai-ws", host = "127.0.0.1", port = 3001, path = "/", role = "Universal",
                    accessToken = token, messageFormat = "array", reportSelfMessage = true } },
                wsClients = Array.Empty<object>(),
            },
            statusCommand = new { enabled = false, swallow = false, cooldownSeconds = 5, trigger = "#sl" },
            historySync = new { enabled = true },
            notifications = new { channelIds = Array.Empty<string>() },
        };
        WriteAtomically(Path.Combine(ConfigDirectory, "onebot.json"), JsonSerializer.SerializeToUtf8Bytes(onebot));
        WriteAtomically(Path.Combine(ConfigDirectory, "runtime.json"),
            JsonSerializer.SerializeToUtf8Bytes(new { webuiPort = 5099, webuiHost = "127.0.0.1", hookAutoLoad = true }));
        foreach (var overlay in Directory.EnumerateFiles(ConfigDirectory, "onebot_*.json"))
        {
            AssertManagedPath(overlay);
            File.Delete(overlay);
        }
    }

    private static void WriteAtomically(string path, byte[] bytes)
    {
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { stream.Write(bytes); stream.Flush(true); }
            AssertManagedPath(pending);
            if (File.Exists(path)) { AssertManagedPath(path); File.Replace(pending, path, null); }
            else File.Move(pending, path);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (File.Exists(pending)) File.Delete(pending);
        }
    }

    private static Dictionary<string, string> CreateEnvironment(bool consentRecorded)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var name = (string)entry.Key;
            // Never inherit consent, kernel or Node overrides from the user's shell.
            if (name.StartsWith("SNOWLUMA_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("NODE_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("NAPCAT_", StringComparison.OrdinalIgnoreCase)) continue;
            environment[name] = (string?)entry.Value ?? string.Empty;
        }
        environment["SNOWLUMA_TELEMETRY"] = "0";
        environment["SNOWLUMA_UPDATE_CHECK"] = "0";
        environment["SNOWLUMA_HOOK_AUTOLOAD"] = "1";
        environment["SNOWLUMA_WEBUI_HOST"] = "127.0.0.1";
        environment["SNOWLUMA_WEBUI_PORT"] = "5099";
        if (!consentRecorded) environment["SNOWLUMA_WEBUI_BOOTSTRAP_PASSWORD"] = ReadOrCreateWebUiPassword();
        return environment;
    }

    /// <summary>Only for the first consent: the user opens the local web UI with this password.</summary>
    private static string ReadOrCreateWebUiPassword()
    {
        AssertManagedPath(Path.GetDirectoryName(WebUiPasswordPath)!);
        if (File.Exists(WebUiPasswordPath))
        {
            AssertManagedPath(WebUiPasswordPath);
            var existing = File.ReadAllText(WebUiPasswordPath, Encoding.ASCII).Trim();
            if (existing.Length is >= 16 and <= 128 && existing.All(character => character is > ' ' and <= '~')) return existing;
        }
        // Mixed classes satisfy SnowLuma's strength rule.
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', 'x').Replace('/', 'y') + "Aa1!";
        WriteAtomically(WebUiPasswordPath, Encoding.ASCII.GetBytes(password));
        return password;
    }

    /// <summary>Starts the user's own QQ when it is not running; it is not owned and stays open.</summary>
    private static bool EnsureQqRunning()
    {
        var running = Process.GetProcessesByName("QQ");
        try
        {
            if (running.Length != 0) return false;
        }
        finally { foreach (var process in running) process.Dispose(); }
        if (!File.Exists(QqExe)) throw new NapCatLoginException("未找到本机 QQ（D:\\Program Files\\Tencent\\QQNT\\QQ.exe），请先打开 QQ 后重试。");
        using var started = Process.Start(new ProcessStartInfo(QqExe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(QqExe)! });
        return true;
    }

    private static HttpClient CreateClient() => new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        BaseAddress = new Uri("http://127.0.0.1:3000/"),
        Timeout = TimeSpan.FromSeconds(3)
    };

    private static async Task<string?> GetReadyAccountAsync(HttpClient client, string token, CancellationToken cancellation)
    {
        try
        {
            using var info = await PostAsync(client, "get_login_info", token, cancellation);
            var account = SuccessfulData(info.RootElement).GetProperty("user_id");
            var accountId = account.ValueKind == JsonValueKind.Number && account.TryGetInt64(out var number) && number > 0
                ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : account.ValueKind == JsonValueKind.String ? account.GetString() : null;
            if (!RememberedQqAccount.IsValidAccountId(accountId)) return null;
            using var status = await PostAsync(client, "get_status", token, cancellation);
            var data = SuccessfulData(status.RootElement);
            return data.GetProperty("online").ValueKind == JsonValueKind.True && data.GetProperty("good").ValueKind == JsonValueKind.True
                ? accountId : null;
        }
        catch (Exception exception) when (!cancellation.IsCancellationRequested && exception is
            HttpRequestException or OperationCanceledException or JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException or IOException)
        {
            return null;
        }
    }

    private static async Task<JsonDocument> PostAsync(HttpClient client, string route, string token, CancellationToken cancellation)
    {
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        requestTimeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestTimeout.Token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumJson) throw new InvalidDataException();
        var bytes = await response.Content.ReadAsByteArrayAsync(requestTimeout.Token);
        try
        {
            if (bytes.Length is <= 0 or > MaximumJson) throw new InvalidDataException();
            return JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static JsonElement SuccessfulData(JsonElement root)
    {
        if (root.GetProperty("status").GetString() != "ok" || root.GetProperty("retcode").GetInt32() != 0 ||
            root.GetProperty("data").ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        return root.GetProperty("data");
    }

    private static void AssertManagedPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Root + "\\", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        var current = Root;
        foreach (var part in Path.GetRelativePath(Root, full).Split('\\'))
        {
            current = Path.Combine(current, part);
            if (!Path.Exists(current)) throw new FileNotFoundException();
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 || !WindowsAcl.InspectManagedChild(current).IsAcceptable)
                throw new InvalidDataException();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            if (_cleanupFailed) throw new NapCatLoginException("SnowLuma 清理未能确认，已停止重试。请手动检查后台进程；不会启动第二个内核。");
            return;
        }
        _disposed = true;
        try
        {
            try { if (_job is not null) await _job.StopAsync(); }
            finally
            {
                _job?.Dispose();
                _job = null;
            }
        }
        catch
        {
            _cleanupFailed = true;
            throw;
        }
    }
}
