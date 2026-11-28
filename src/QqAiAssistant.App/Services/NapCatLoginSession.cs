using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

public sealed record NapCatLoginProgress(string Message, BitmapSource? QrCode = null, bool ClearQrCode = false);
public sealed class NapCatLoginException(string message) : Exception(message);

/// <summary>Owns only this client's login tree. No group/message API, path approval or AI grant.</summary>
public sealed class NapCatLoginSession : IQqLoginSession
{
    private const string Root = @"D:\QQ-AI-Assistant";
    private const string Dependency = Root + @"\ThirdParty\NapCat\4.18.38";
    private const string Bundle = Dependency + @"\bundle";
    private const string Work = Dependency + @"\runtime";
    private const string Approval = Root + @"\Data\State\napcat-login-path-verified.json";
    private const string QqExe = @"D:\Program Files\Tencent\QQNT\QQ.exe";
    private const string QrPath = Work + @"\cache\qrcode.png";
    private const int MaximumJson = 16 * 1024;
    private const long MinimumFree = StoragePressurePolicy.InstallationMinimumBytes;
    private readonly VerifiedRuntimeLayout _runtime;
    private OwnedJob? _job;
    private FileStream? _loginLock;
    private string? _readyAccount;
    private bool _started;
    private bool _disposed;
    private bool _cleanupFailed;

    private NapCatLoginSession(VerifiedRuntimeLayout runtime) => _runtime = runtime;

    public bool HasCompletedLogin => !_disposed && _readyAccount is not null;

    /// <summary>Checks only this instance's retained process tree and authenticated readiness endpoints.</summary>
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
            using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
            using var client = new HttpClient(handler)
            {
                BaseAddress = new Uri("http://127.0.0.1:3000/"),
                Timeout = TimeSpan.FromSeconds(3)
            };
            return await GetReadyAccountAsync(client, token, cancellation) == expectedAccount;
        }
        catch (Exception exception) when (!cancellation.IsCancellationRequested && exception is
            IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception or ObjectDisposedException)
        {
            return false;
        }
        finally { token = string.Empty; }
    }

    public static Task<NapCatLoginSession> CreateAsync(CancellationToken cancellation = default) =>
        CreateAsync(null, cancellation);

    internal static async Task<NapCatLoginSession> CreateAsync(VerifiedRuntimeLayout? startupRuntime,
        CancellationToken cancellation)
    {
        try
        {
            return await Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                using var identity = WindowsIdentity.GetCurrent();
                if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new NapCatLoginException("请以普通用户身份打开助手。日常 QQ 登录不能使用管理员权限。");
                var runtime = startupRuntime ?? WindowsStorageProbe.Run();
                cancellation.ThrowIfCancellationRequested();

                ValidateApproval();
                ValidatePinnedFiles(cancellation);
                ValidateConfiguration();
                return new NapCatLoginSession(runtime);
            }, cancellation);
        }
        catch (NapCatLoginException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            throw new NapCatLoginException(StoragePreparationFailure.Describe(exception) + " 没有启动 QQ，可处理后重试。");
        }
    }

    public async Task LoginAsync(IProgress<NapCatLoginProgress> progress, CancellationToken cancellation,
        bool interactive = true)
    {
        cancellation.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started) throw new NapCatLoginException("本次登录已经启动，请关闭登录窗后重新连接。");
        _started = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(interactive ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(45));
        var token = string.Empty;
        try
        {
            progress.Report(new("正在检查本机 QQ 与登录环境…"));
            var temporary = Work + @"\tmp";
            AssertManagedPath(temporary, allowMissing: true);
            Directory.CreateDirectory(temporary);
            AssertManagedPath(temporary);
            var lockPath = temporary + @"\client-login.lock";
            AssertManagedPath(lockPath, allowMissing: true);
            _loginLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            AssertManagedPath(lockPath);
            if (_loginLock.Length != 0) throw new NapCatLoginException("本机登录锁文件异常；已保留文件，请检查后重试。");
            ValidateApproval();
            ValidateConfiguration();
            RefuseExistingBackend();
            if (new DriveInfo("D").AvailableFreeSpace < MinimumFree)
                throw new NapCatLoginException(StoragePreparationFailure.DescribeCapacity(new DriveInfo("D").AvailableFreeSpace) + " 未启动 QQ。");
            token = LocalOneBotCredentials.ReadToken(_runtime);
            ValidateOneBotConfiguration(token);
            var oldQr = File.Exists(QrPath) ? new FileInfo(QrPath).LastWriteTimeUtc.Ticks : 0L;
            var rememberedAccount = RememberedQqAccount.Load();
            var quickAccount = rememberedAccount is { Enabled: true } ? rememberedAccount.AccountId : null;
            if (!interactive && quickAccount is null)
                throw new NapCatLoginException("暂无可复用登录，请在设置中登录 QQ。");
            progress.Report(new(quickAccount is null ? "没有可复用的已验证登录，正在准备二维码…" :
                "正在尝试上次已验证的 QQ 登录；需要时会显示二维码。"));
            _job = OwnedJob.Start(CreateEnvironment(temporary), quickAccount);
            var started = _job.StartedUtc;
            using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
            using var client = new HttpClient(handler)
            {
                BaseAddress = new Uri("http://127.0.0.1:3000/"),
                Timeout = TimeSpan.FromSeconds(3)
            };
            long lastQr = 0;
            DateTimeOffset? qrShownAt = null;
            var qrHidden = false;
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (_job.ActiveProcesses == 0)
                    throw new NapCatLoginException("本次 QQ 登录进程已退出。请关闭登录窗后重试；没有操作其他 QQ。");
                var qr = interactive ? TryReadFreshQr(started, oldQr, ref lastQr) : null;
                if (qr is not null)
                {
                    qrShownAt = DateTimeOffset.UtcNow;
                    qrHidden = false;
                    progress.Report(new("如需登录，请用手机 QQ 扫码并亲自确认；正在等待确认或初始化。", qr));
                }
                else if (qrShownAt is { } shownAt && !qrHidden && NapCatLoginQrPolicy.ShouldHide(shownAt, DateTimeOffset.UtcNow))
                {
                    qrHidden = true;
                    progress.Report(new("旧二维码已隐藏；如手机提示过期，可点下方“重新获取二维码”。", ClearQrCode: true));
                }
                var account = await GetReadyAccountAsync(client, token, timeout.Token);
                if (account is not null)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    _readyAccount = account;
                    var remembered = RememberedQqAccount.TrySaveVerified(account);
                    progress.Report(new(remembered ? "QQ 已就绪。下次优先尝试已保存登录；返回主界面继续连接。" :
                        "QQ 已就绪；本次未能保存登录偏好。返回主界面继续连接。", ClearQrCode: true));
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            progress.Report(new("登录等待已满 5 分钟，本次二维码已清除。", ClearQrCode: true));
            await DisposeAsync();
            throw new NapCatLoginException("本次登录等待已满 5 分钟，已停止这次后台尝试。电脑收件接口尚未就绪；不能据此判断手机未确认。" +
                " 已保存登录保留，可重试；手机已确认不等于电脑收件接口已经就绪。");
        }
        catch
        {
            progress.Report(new("本次登录已停止，二维码已清除。", ClearQrCode: true));
            await DisposeAsync();
            throw;
        }
        finally { token = string.Empty; }
    }

    private static void ValidateApproval()
    {
        if (!File.Exists(Approval))
            throw new NapCatLoginException("QQ 登录路径尚未完成独立验收，当前不能启动日常登录。请先完成路径确认。");
        using var document = ReadJson(Approval, 8192);
        var approved = document.RootElement;
        if (!Flag(approved, "verified") || Text(approved, "napCatVersion") != "4.18.38" ||
            !approved.TryGetProperty("verifiedAtUtc", out var at) || !at.TryGetDateTimeOffset(out _) ||
            !IsPlainDDirectory(Text(approved, "qqDataPath")))
            throw new NapCatLoginException("QQ 登录路径验收记录缺失或不匹配，未启动 QQ。登录成功不能替代路径验收。");
    }

    private static void ValidatePinnedFiles(CancellationToken cancellation)
    {
        using var manifest = ReadJson(Dependency + @"\artifact.json", 1024 * 1024);
        var root = manifest.RootElement;
        if (Text(root, "Version") != "4.18.38" || !Text(root, "ArchiveSha256").Equals(
                "735f2e633247df3ffd6e8ee8b84d7039c315b2655f5807e5f0029f93d2c30016", StringComparison.OrdinalIgnoreCase) ||
            !root.TryGetProperty("Files", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() != 685)
            throw new InvalidDataException();
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in files.EnumerateArray())
        {
            cancellation.ThrowIfCancellationRequested();
            var relative = Text(entry, "Path");
            if (Path.IsPathRooted(relative) || relative.Contains(':') ||
                relative.Split(['\\', '/']).Any(part => part is "" or "." or "..") || !expected.Add(relative))
                throw new InvalidDataException();
            var path = Path.Combine(Bundle, relative);
            AssertManagedPath(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != entry.GetProperty("Bytes").GetInt64() || !Convert.ToHexString(SHA256.HashData(stream))
                    .Equals(Text(entry, "Sha256"), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        }
        if (!expected.Contains("napcat.mjs")) throw new InvalidDataException();
        var pending = new Stack<string>();
        pending.Push(Bundle);
        var count = 0;
        while (pending.TryPop(out var directory))
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                AssertManagedPath(path);
                if (Directory.Exists(path)) pending.Push(path);
                else if (!expected.Contains(Path.GetRelativePath(Bundle, path)) || ++count > 685) throw new InvalidDataException();
            }
        if (count != 685) throw new InvalidDataException();
        AssertPlainDPath(QqExe);
        var qqConfig = @"D:\Program Files\Tencent\QQNT\versions\config.json";
        AssertPlainDPath(qqConfig);
        using var qq = ReadJson(qqConfig, 8192, managed: false);
        if (Text(qq.RootElement, "curVersion") != "9.9.36-53644" || !File.Exists(QqExe)) throw new InvalidDataException();
    }

    private static void ValidateConfiguration()
    {
        foreach (var directory in new[] { Bundle, Work })
        {
            foreach (var name in new[] { "napcat-update.json", ".env" })
                if (Path.Exists(Path.Combine(directory, "config", name))) throw new InvalidDataException();
            if (Path.Exists(Path.Combine(directory, ".env"))) throw new InvalidDataException();
        }
        using var panel = ReadJson(Work + @"\config\webui.json", 8192);
        var p = panel.RootElement;
        if (!Flag(p, "disableWebUI") || Text(p, "host") != "127.0.0.1" ||
            p.GetProperty("port").GetInt32() != 6099 || Text(p, "autoLoginAccount").Length != 0 || Flag(p, "enableXForwardedFor"))
            throw new NapCatLoginException("本机管理面板必须保持禁用，且不能设置自动选择账号。请先恢复安全配置。");
        foreach (var path in Directory.EnumerateFiles(Work + @"\config", "*.json"))
        {
            var name = Path.GetFileName(path);
            if (name == "napcat.json" || System.Text.RegularExpressions.Regex.IsMatch(name, @"^napcat_[0-9]+\.json$"))
            {
                using var logging = ReadJson(path, 8192);
                if (Flag(logging.RootElement, "fileLog") || Flag(logging.RootElement, "consoleLog") || Flag(logging.RootElement, "autoTimeSync"))
                    throw new InvalidDataException();
            }
            if (name == "napcat_protocol.json" || System.Text.RegularExpressions.Regex.IsMatch(name, @"^napcat_protocol_[0-9]+\.json$"))
            {
                using var protocol = ReadJson(path, MaximumJson);
                if (Flag(protocol.RootElement, "enable")) throw new InvalidDataException();
            }
        }
        var plugins = Work + @"\plugins";
        if (Directory.Exists(plugins))
        {
            var pending = new Stack<string>();
            pending.Push(plugins);
            while (pending.TryPop(out var directory))
            {
                AssertManagedPath(directory);
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    AssertManagedPath(path);
                    if (Directory.Exists(path)) pending.Push(path);
                    else throw new NapCatLoginException("检测到额外 NapCat 插件。日常登录仅接受无插件配置；现有插件文件已保留。");
                }
            }
        }
    }

    private static void ValidateOneBotConfiguration(string token)
    {
        var paths = new[] { Work + @"\config\onebot11.json" }.Concat(
            Directory.EnumerateFiles(Work + @"\config", "onebot11_*.json"));
        foreach (var path in paths) ValidateOneBotFile(path, token);
    }

    private static void ValidateOneBotFile(string path, string token)
    {
        using var config = ReadJson(path, MaximumJson);
        var network = config.RootElement.GetProperty("network");
        foreach (var (property, port) in new[] { ("httpServers", 3000), ("websocketServers", 3001) })
        {
            var servers = network.GetProperty(property);
            if (servers.ValueKind != JsonValueKind.Array || servers.GetArrayLength() != 1) throw new InvalidDataException();
            var server = servers[0];
            if (!Flag(server, "enable") || Text(server, "host") != "127.0.0.1" || server.GetProperty("port").GetInt32() != port ||
                Text(server, "token") != token || Flag(server, "debug")) throw new InvalidDataException();
            if (property == "websocketServers" && !Flag(server, "reportSelfMessage"))
                throw new NapCatLoginException("后台收件尚未启用本人消息上报，请更新本机收件配置；没有发送或修改任何 QQ 消息。");
        }
        foreach (var property in new[] { "httpSseServers", "httpClients", "websocketClients", "plugins" })
            if (network.GetProperty(property).GetArrayLength() != 0) throw new InvalidDataException();
        if (Flag(config.RootElement, "enableLocalFile2Url") || Flag(config.RootElement, "parseMultMsg")) throw new InvalidDataException();
    }

    private static void RefuseExistingBackend()
    {
        foreach (var name in new[] { "QQ", "NapCatWinBootMain", "NapCat" })
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Length != 0)
                    throw new NapCatLoginException("检测到已运行的 QQ 或其他登录后端。请先手动关闭后重试；助手不会注入、结束或接管它。");
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port is 3000 or 3001 or 6099))
            throw new NapCatLoginException("本机登录端口已被其他程序占用。请先关闭对应后端再试；助手不会操作它。");
    }

    private static Dictionary<string, string> CreateEnvironment(string temporary)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var name = (string)entry.Key;
            if (name.StartsWith("NAPCAT_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("NODE_", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("ELECTRON_", StringComparison.OrdinalIgnoreCase)) continue;
            environment[name] = (string?)entry.Value ?? string.Empty;
        }
        foreach (var (name, value) in new[]
        {
            ("NAPCAT_PATCH_PACKAGE", Bundle + @"\qqnt.json"), ("NAPCAT_LOAD_PATH", Bundle + @"\loadNapCat.js"),
            ("NAPCAT_INJECT_PATH", Bundle + @"\NapCatWinBootHook.dll"), ("NAPCAT_LAUNCHER_PATH", Bundle + @"\NapCatWinBootMain.exe"),
            ("NAPCAT_MAIN_PATH", Bundle + @"\napcat.mjs"), ("NAPCAT_WORKDIR", Work), ("NAPCAT_DISABLE_MULTI_PROCESS", "1"),
            ("NAPCAT_DISABLE_PIPE", "1"), ("NAPCAT_DISABLE_BYPASS", "1"), ("NAPCAT_DISABLE_TIME_SYNC", "1"), ("TEMP", temporary), ("TMP", temporary)
        }) environment[name] = value;
        return environment;
    }

    private static BitmapSource? TryReadFreshQr(DateTime started, long oldQr, ref long lastQr)
    {
        try
        {
            if (!File.Exists(QrPath)) return null;
            AssertManagedPath(QrPath);
            var info = new FileInfo(QrPath);
            if (info.LastWriteTimeUtc < started || info.LastWriteTimeUtc.Ticks == oldQr || info.LastWriteTimeUtc.Ticks == lastQr) return null;
            using var stream = new FileStream(QrPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length is < 24 or > 1024 * 1024) return null;
            var bytes = new byte[checked((int)stream.Length)];
            try
            {
                stream.ReadExactly(bytes);
                if (!bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return null;
                var width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4));
                var height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4));
                if (width is < 32 or > 2048 || height is < 32 or > 2048) return null;
                using var image = new MemoryStream(bytes, writable: false);
                var decoder = new PngBitmapDecoder(image, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var frame = decoder.Frames[0];
                frame.Freeze();
                lastQr = info.LastWriteTimeUtc.Ticks;
                return frame;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or FileFormatException or NotSupportedException)
        {
            // QQ may be midway through its non-atomic PNG write; try next poll.
            return null;
        }
    }

    private static async Task<string?> GetReadyAccountAsync(HttpClient client, string token, CancellationToken cancellation)
    {
        try
        {
            using var info = await PostAsync(client, "get_login_info", token, cancellation);
            var login = SuccessfulData(info.RootElement);
            var account = login.GetProperty("user_id");
            var accountId = account.ValueKind == JsonValueKind.Number && account.TryGetInt64(out var number) && number > 0
                ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : account.ValueKind == JsonValueKind.String ? account.GetString() : null;
            if (!RememberedQqAccount.IsValidAccountId(accountId)) return null;
            using var status = await PostAsync(client, "get_status", token, cancellation);
            var data = SuccessfulData(status.RootElement);
            return Flag(data, "online") && Flag(data, "good") ? accountId : null;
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
        var requestCancellation = requestTimeout.Token;
        using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestCancellation);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumJson) throw new InvalidDataException();
        await using var stream = await response.Content.ReadAsStreamAsync(requestCancellation);
        var bytes = new byte[MaximumJson + 1];
        try
        {
            var length = 0;
            while (length < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(length), requestCancellation);
                if (read == 0) break;
                length += read;
            }
            if (length is <= 0 or > MaximumJson) throw new InvalidDataException();
            return ParseUnique(bytes.AsMemory(0, length));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static JsonElement SuccessfulData(JsonElement root)
    {
        if (Text(root, "status") != "ok" || root.GetProperty("retcode").GetInt32() != 0 ||
            root.GetProperty("data").ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        return root.GetProperty("data");
    }

    private static JsonDocument ReadJson(string path, int maximum, bool managed = true)
    {
        if (managed) AssertManagedPath(path);
        else AssertPlainDPath(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 || stream.Length > maximum) throw new InvalidDataException();
        var bytes = new byte[checked((int)stream.Length)];
        try { stream.ReadExactly(bytes); return ParseUnique(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static JsonDocument ParseUnique(ReadOnlyMemory<byte> bytes)
    {
        // Parse copies the input so zeroing the HTTP/config buffer cannot alter
        // a document that remains live in a caller.
        var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
        try { Check(document.RootElement); return document; }
        catch { document.Dispose(); throw; }
        static void Check(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name)) throw new InvalidDataException();
                    Check(property.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var value in element.EnumerateArray()) Check(value);
        }
    }

    private static bool Flag(JsonElement root, string name)
    {
        var value = root.GetProperty(name);
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new InvalidDataException();
        return value.GetBoolean();
    }
    private static string Text(JsonElement root, string name) => root.GetProperty(name).GetString() ?? throw new InvalidDataException();

    private static bool IsPlainDDirectory(string path)
    {
        try { AssertPlainDPath(path); return Directory.Exists(path); }
        catch (Exception) { return false; }
    }

    private static void AssertPlainDPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetPathRoot(path), @"D:\", StringComparison.OrdinalIgnoreCase) || !Path.Exists(path))
            throw new InvalidDataException();
        for (var current = new FileInfo(path).Directory; current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
    }

    private static void AssertManagedPath(string path, bool allowMissing = false)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Root + "\\", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        var current = Root;
        foreach (var part in Path.GetRelativePath(Root, full).Split('\\'))
        {
            current = Path.Combine(current, part);
            if (!Path.Exists(current)) { if (allowMissing) continue; throw new FileNotFoundException(); }
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 || !WindowsAcl.InspectManagedChild(current).IsAcceptable)
                throw new InvalidDataException();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            if (_cleanupFailed) throw new NapCatLoginException("本次登录清理未能确认，已停止重试。请手动检查 QQ；不会启动第二个后端。");
            return;
        }
        _disposed = true;
        try
        {
            try { if (_job is not null) await _job.StopAsync(); }
            finally
            {
                try { _job?.Dispose(); }
                finally
                {
                    _job = null;
                    try { _loginLock?.Dispose(); }
                    finally { _loginLock = null; }
                }
            }
        }
        catch
        {
            // LoginAsync also disposes on failure. A later owner must not mistake
            // that failed cleanup for a safe no-op and start a second backend.
            _cleanupFailed = true;
            throw;
        }
    }

    /// <summary>A suspended root enters a private kill-on-close job before it can create a child.</summary>
    internal sealed class OwnedJob : IDisposable
    {
        private readonly SafeFileHandle _job;
        private readonly Process _root;
        public DateTime StartedUtc { get; }
        private OwnedJob(SafeFileHandle job, Process root) { _job = job; _root = root; StartedUtc = root.StartTime.ToUniversalTime(); }
        public uint ActiveProcesses
        {
            get
            {
                var info = new Native.Accounting();
                if (!Native.QueryInformationJobObject(_job, 1, ref info, (uint)Marshal.SizeOf<Native.Accounting>(), out _)) throw new Win32Exception();
                return info.ActiveProcesses;
            }
        }

        public static OwnedJob Start(Dictionary<string, string> environment, string? quickAccount)
        {
            var executable = Bundle + @"\NapCatWinBootMain.exe";
            var command = new StringBuilder($"\"{executable}\" \"{QqExe}\" \"{Bundle}\\NapCatWinBootHook.dll\"");
            command.Append(RememberedQqAccount.BuildQuickLoginArguments(quickAccount));
            return StartProcess(executable, command.ToString(), Work, environment);
        }

        /// <summary>Starts one hidden process with NUL standard streams inside a fresh kill-on-close job.</summary>
        public static OwnedJob StartProcess(string executable, string commandLine, string workingDirectory,
            Dictionary<string, string> environment)
        {
            var job = Native.CreateJobObject(IntPtr.Zero, null);
            if (job.IsInvalid) { job.Dispose(); throw new Win32Exception(); }
            var limits = new Native.ExtendedLimits();
            limits.Basic.LimitFlags = 0x2000 | 0x8; // kill on last handle close; at most 128 owned processes
            limits.Basic.ActiveProcessLimit = 128;
            var process = new Native.ProcessInformation();
            Process? retained = null;
            var environmentPointer = IntPtr.Zero;
            try
            {
                if (!Native.SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<Native.ExtendedLimits>())) throw new Win32Exception();
                var attributes = new Native.SecurityAttributes { Length = Marshal.SizeOf<Native.SecurityAttributes>(), InheritHandle = 1 };
                using var input = Native.CreateFile("NUL", 0x80000000, 3, ref attributes, 3, 0, IntPtr.Zero);
                using var output = Native.CreateFile("NUL", 0x40000000, 3, ref attributes, 3, 0, IntPtr.Zero);
                if (input.IsInvalid || output.IsInvalid) throw new Win32Exception();
                var startup = new Native.StartupInfo
                {
                    Size = Marshal.SizeOf<Native.StartupInfo>(), Flags = 0x100 | 1, ShowWindow = 0,
                    StandardInput = input.DangerousGetHandle(), StandardOutput = output.DangerousGetHandle(), StandardError = output.DangerousGetHandle()
                };
                var block = string.Join('\0', environment.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase).Select(entry => entry.Key + "=" + entry.Value)) + "\0\0";
                environmentPointer = Marshal.StringToHGlobalUni(block);
                var command = new StringBuilder(commandLine);
                if (!Native.CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, true, 0x4 | 0x400 | 0x08000000,
                        environmentPointer, workingDirectory, ref startup, out process)) throw new Win32Exception();
                if (!Native.AssignProcessToJobObject(job, process.Process)) throw new Win32Exception();
                retained = Process.GetProcessById((int)process.ProcessId);
                _ = retained.Handle;
                var owned = new OwnedJob(job, retained);
                if (Native.ResumeThread(process.Thread) == uint.MaxValue) throw new Win32Exception();
                retained = null;
                return owned;
            }
            catch
            {
                if (process.Process != IntPtr.Zero) Native.TerminateProcess(process.Process, 1);
                retained?.Dispose();
                job.Dispose();
                throw;
            }
            finally
            {
                if (environmentPointer != IntPtr.Zero) Marshal.FreeHGlobal(environmentPointer);
                if (process.Thread != IntPtr.Zero) Native.CloseHandle(process.Thread);
                if (process.Process != IntPtr.Zero) Native.CloseHandle(process.Process);
            }
        }

        public async Task StopAsync()
        {
            if (ActiveProcesses == 0) return;
            if (!Native.TerminateJobObject(_job, 1)) throw new NapCatLoginException("本次登录进程清理未能确认，请手动检查 QQ；助手不会按名称结束其他进程。");
            var watch = Stopwatch.StartNew();
            while (ActiveProcesses != 0 && watch.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(50);
            if (ActiveProcesses != 0) throw new NapCatLoginException("本次登录进程仍在退出，请手动检查 QQ；助手不会接管其他进程。");
        }
        public void Dispose() { _job.Dispose(); _root.Dispose(); }
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct SecurityAttributes { internal int Length; internal IntPtr Descriptor; internal int InheritHandle; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct StartupInfo
        {
            internal int Size; internal string? Reserved; internal string? Desktop; internal string? Title;
            internal uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            internal short ShowWindow, Reserved2Size; internal IntPtr Reserved2, StandardInput, StandardOutput, StandardError;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct ProcessInformation { internal IntPtr Process, Thread; internal uint ProcessId, ThreadId; }
        [StructLayout(LayoutKind.Sequential)] internal struct BasicLimits
        {
            internal long PerProcessUserTimeLimit, PerJobUserTimeLimit; internal uint LimitFlags;
            internal UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; internal uint ActiveProcessLimit;
            internal UIntPtr Affinity; internal uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct IoCounters { internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
        [StructLayout(LayoutKind.Sequential)] internal struct ExtendedLimits
        {
            internal BasicLimits Basic; internal IoCounters Io;
            internal UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct Accounting
        {
            internal long TotalUserTime, TotalKernelTime, ThisPeriodUserTime, ThisPeriodKernelTime;
            internal uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits information, uint length);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass, ref Accounting information, uint length, out uint returned);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool TerminateJobObject(SafeFileHandle job, uint code);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern SafeFileHandle CreateFile(string name, uint access, uint share, ref SecurityAttributes security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation process);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool TerminateProcess(IntPtr process, uint code);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CloseHandle(IntPtr handle);
    }
}
