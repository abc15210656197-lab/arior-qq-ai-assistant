using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App.Services;

public sealed class CliProxyRuntimeException(string message) : Exception(message);

/// <summary>Owns only processes started by this instance, never an existing proxy or ordinary QQ.</summary>
public sealed class CliProxyRuntime : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private Process? _server;
    private ChildProcessJob? _serverJob;
    private Task? _serverOutput;
    private Task? _serverError;
    private bool _disposed;

    public async Task EnsureRunningAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _gate.WaitAsync(linked.Token);
        try
        {
            await ValidateInstallationAsync(linked.Token);
            var listeners = InspectProxyListeners();
            if (_server is { HasExited: false } existing)
            {
                if (listeners.Count == 1 && listeners[0].ProcessId == existing.Id && listeners[0].Address.Equals(IPAddress.Loopback))
                    return;
                if (listeners.Any(listener => listener.ProcessId != existing.Id)) throw OccupiedPort();
                throw new CliProxyRuntimeException("本次AI代理仍在运行，但未提供预期的本机监听。请关闭助手后重试。");
            }
            if (listeners.Count != 0) throw OccupiedPort();
            await StopServerAsync();
            (_server, _serverJob) = StartProcess(forLogin: false);
            _serverOutput = DiscardAsync(_server.StandardOutput, _lifetime.Token);
            _serverError = DiscardAsync(_server.StandardError, _lifetime.Token);
            var watch = Stopwatch.StartNew();
            try
            {
                while (watch.Elapsed < TimeSpan.FromSeconds(12))
                {
                    linked.Token.ThrowIfCancellationRequested();
                    if (_server.HasExited) throw new CliProxyRuntimeException("本次AI代理启动后退出；请检查固定版本与本机配置。");
                    listeners = InspectProxyListeners();
                    if (listeners.Any(listener => listener.ProcessId != _server.Id)) throw OccupiedPort();
                    if (listeners.Count == 1 && listeners[0].Address.Equals(IPAddress.Loopback)) return;
                    if (listeners.Count > 0) throw new CliProxyRuntimeException("AI代理未按要求仅监听127.0.0.1；本次进程已停止。");
                    await Task.Delay(100, linked.Token);
                }
                throw new CliProxyRuntimeException("本次AI代理未能及时启动；没有接管其他进程。");
            }
            catch { await StopServerAsync(); throw; }
        }
        catch (OperationCanceledException) { throw new OperationCanceledException(cancellationToken); }
        catch (CliProxyRuntimeException) { throw; }
        catch (Exception) { throw new CliProxyRuntimeException("本机AI代理准备失败；请检查D盘固定安装、文件完整性与目录权限。"); }
        finally { _gate.Release(); }
    }

    public async Task<bool> LoginAsync(IProgress<string> progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        await _gate.WaitAsync(timeout.Token);
        Process? login = null;
        ChildProcessJob? loginJob = null;
        Task? output = null;
        Task? errors = null;
        try
        {
            progress.Report("正在验证D盘代理安装；不会读取或复制Codex已有登录文件。");
            await ValidateInstallationAsync(timeout.Token);
            var listeners = InspectProxyListeners();
            if (listeners.Any(listener => _server is null || _server.HasExited || listener.ProcessId != _server.Id))
                throw OccupiedPort();
            await StopServerAsync();
            progress.Report("请亲自打开OpenAI官方设备授权页并输入本窗口代码；助手不会代为批准授权。");
            (login, loginJob) = StartProcess(forLogin: true);
            var succeeded = 0;
            void Observe(string line)
            {
                var safe = CliProxyRuntimePolicy.ParseLoginLine(line);
                if (safe == CliProxyRuntimePolicy.LoginSuccessMessage) Interlocked.Exchange(ref succeeded, 1);
                if (safe is not null) progress.Report(safe);
            }
            output = PumpLoginAsync(login.StandardOutput, Observe, timeout.Token);
            errors = PumpLoginAsync(login.StandardError, Observe, timeout.Token);
            var exited = login.WaitForExitAsync(timeout.Token);
            var pending = new List<Task> { output, errors, exited };
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending);
                pending.Remove(completed);
                await completed;
            }
            timeout.Token.ThrowIfCancellationRequested();
            if (login.ExitCode != 0 || Volatile.Read(ref succeeded) == 0 || !HasSingleAuthenticationFile())
                throw new CliProxyRuntimeException("本次订阅授权未确认成功。已有文件已保留，可关闭窗口后重新尝试。");
            progress.Report("订阅授权已完成。之后将使用所选模型及现有套餐额度，不配置付费API回退。");
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        {
            throw new CliProxyRuntimeException("设备授权等待已满15分钟，本次登录进程已停止。请关闭窗口后重试。");
        }
        catch (OperationCanceledException) { throw new OperationCanceledException(cancellationToken); }
        catch (CliProxyRuntimeException) { throw; }
        catch (Exception) { throw new CliProxyRuntimeException("本次设备授权未完成；请检查本机代理配置和网络后重试。没有复制其他登录凭据。"); }
        finally
        {
            try
            {
                await timeout.CancelAsync();
                if (login is not null) { await StopOwnedProcessAsync(login); loginJob?.Dispose(); login.Dispose(); }
                else loginJob?.Dispose();
                if (output is not null && errors is not null)
                    try { await Task.WhenAll(output, errors); } catch (Exception) { }
            }
            finally { _gate.Release(); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _lifetime.CancelAsync();
        await _gate.WaitAsync();
        try { await StopServerAsync(); }
        finally { _gate.Release(); _lifetime.Dispose(); }
    }

    private static async Task ValidateInstallationAsync(CancellationToken cancellationToken)
    {
        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var identity = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new CliProxyRuntimeException("请以普通Windows用户身份运行学业助手及订阅授权，不使用管理员权限。");
            CliProxyRuntimePolicy.AssertManagedPath(CliProxyRuntimePolicy.StateMetadata);
            using var metadata = ReadJson(CliProxyRuntimePolicy.StateMetadata, 16384);
            var expectedHash = CliProxyRuntimePolicy.ValidateMetadata(metadata.RootElement);
            CliProxyRuntimePolicy.AssertManagedPath(CliProxyRuntimePolicy.ConfigPath);
            using (var config = new FileStream(CliProxyRuntimePolicy.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (config.Length is < 1 or > 64 * 1024 ||
                    !Convert.ToHexString(SHA256.HashData(config)).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
            }
            CliProxyRuntimePolicy.AssertManagedPath(CliProxyRuntimePolicy.ArtifactPath);
            using var artifact = ReadJson(CliProxyRuntimePolicy.ArtifactPath, 128 * 1024);
            var files = CliProxyRuntimePolicy.ValidateArtifact(artifact.RootElement);
            var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = Path.Combine(CliProxyRuntimePolicy.Bundle, entry.RelativePath);
                CliProxyRuntimePolicy.AssertManagedPath(path);
                using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (source.Length != entry.Bytes || !Convert.ToHexString(SHA256.HashData(source)).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
                expected.Add(Path.GetFullPath(path));
            }
            var pending = new Stack<string>();
            pending.Push(CliProxyRuntimePolicy.Bundle);
            var actualFiles = 0;
            while (pending.TryPop(out var directory))
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    CliProxyRuntimePolicy.AssertManagedPath(path);
                    if (Directory.Exists(path)) pending.Push(path);
                    else if (!expected.Contains(Path.GetFullPath(path)) || ++actualFiles > expected.Count) throw new InvalidDataException();
                }
            if (actualFiles != expected.Count) throw new InvalidDataException();
            foreach (var path in new[] { CliProxyRuntimePolicy.Runtime, CliProxyRuntimePolicy.AuthenticationDirectory, CliProxyRuntimePolicy.TemporaryDirectory })
                CliProxyRuntimePolicy.AssertManagedPath(path);
            ValidateAuthenticationDirectory(requireExactlyOne: false);
            if (Path.Exists(Path.Combine(CliProxyRuntimePolicy.Runtime, ".env")) ||
                Path.Exists(Path.Combine(CliProxyRuntimePolicy.Bundle, ".env"))) throw new InvalidDataException();
        }, cancellationToken);
    }

    private static JsonDocument ReadJson(string path, int maximumBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 || stream.Length > maximumBytes) throw new InvalidDataException();
        var buffer = new byte[checked((int)stream.Length)];
        try { stream.ReadExactly(buffer); return JsonDocument.Parse((ReadOnlyMemory<byte>)buffer, new JsonDocumentOptions { MaxDepth = 12 }); }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static (Process Process, ChildProcessJob? Job) StartProcess(bool forLogin)
    {
        var start = new ProcessStartInfo(CliProxyRuntimePolicy.BinaryPath)
        {
            WorkingDirectory = CliProxyRuntimePolicy.Runtime,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--config");
        start.ArgumentList.Add(CliProxyRuntimePolicy.ConfigPath);
        start.ArgumentList.Add(forLogin ? "--codex-device-login" : "--local-model");
        if (forLogin) start.ArgumentList.Add("--no-browser");
        var inherited = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            inherited[(string)entry.Key] = (string?)entry.Value ?? string.Empty;
        start.Environment.Clear();
        foreach (var pair in CliProxyRuntimePolicy.BuildChildEnvironment(inherited)) start.Environment[pair.Key] = pair.Value;
        var process = new Process { StartInfo = start };
        ChildProcessJob? job = null;
        try
        {
            if (!process.Start()) throw new InvalidOperationException();
            _ = process.Handle; // Retain this exact process object/handle, not a future PID lookup.
            job = ChildProcessJob.TryAttach(process);
            process.StandardInput.Close();
            return (process, job);
        }
        catch
        {
            try { if (process.Id > 0 && !process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception) { }
            job?.Dispose();
            process.Dispose();
            throw;
        }
    }

    private static async Task DiscardAsync(StreamReader source, CancellationToken cancellationToken)
    {
        try
        {
            var buffer = new char[1024];
            while (await source.ReadAsync(buffer.AsMemory(), cancellationToken) != 0) { }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    private static async Task PumpLoginAsync(StreamReader source, Action<string> observe, CancellationToken cancellationToken)
    {
        var buffer = new char[512];
        var line = new StringBuilder();
        var total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0) break;
            total += read;
            if (total > 64 * 1024) throw new CliProxyRuntimeException("本次登录输出异常，已停止接收；原始输出未保存。");
            for (var index = 0; index < read; index++)
            {
                var character = buffer[index];
                if (character is '\r' or '\n')
                {
                    if (line.Length > 0) { observe(line.ToString()); line.Clear(); }
                }
                else if (line.Length < 4096) line.Append(character);
                else throw new CliProxyRuntimeException("本次登录输出异常，已停止接收；原始输出未保存。");
            }
        }
        if (line.Length > 0) observe(line.ToString());
    }

    private static bool HasSingleAuthenticationFile()
        => ValidateAuthenticationDirectory(requireExactlyOne: true);

    private static bool ValidateAuthenticationDirectory(bool requireExactlyOne)
    {
        CliProxyRuntimePolicy.AssertManagedPath(CliProxyRuntimePolicy.AuthenticationDirectory);
        var paths = Directory.EnumerateFileSystemEntries(CliProxyRuntimePolicy.AuthenticationDirectory).Take(3).ToArray();
        if (paths.Length > 2) throw new InvalidDataException();
        var entries = new List<CliProxyAuthenticationFile>();
        foreach (var path in paths)
        {
            CliProxyRuntimePolicy.AssertManagedPath(path);
            if (!File.Exists(path)) throw new InvalidDataException();
            entries.Add(new CliProxyAuthenticationFile(Path.GetFileName(path), new FileInfo(path).Length));
        }
        return CliProxyRuntimePolicy.ValidateAuthenticationFiles(entries, requireExactlyOne);
    }

    private async Task StopServerAsync()
    {
        var server = _server;
        var serverJob = _serverJob;
        if (server is null)
        {
            serverJob?.Dispose();
            _serverJob = null;
            return;
        }
        _server = null;
        _serverJob = null;
        try
        {
            await StopOwnedProcessAsync(server);
            if (_serverOutput is not null) await _serverOutput;
            if (_serverError is not null) await _serverError;
        }
        finally { serverJob?.Dispose(); server.Dispose(); _serverOutput = null; _serverError = null; }
    }

    private static async Task StopOwnedProcessAsync(Process process)
    {
        if (process.HasExited) return;
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { return; }
        catch (Exception) { throw new CliProxyRuntimeException("本次代理进程清理未能确认；请手动检查。助手不会按名称结束其他进程。"); }
        using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await process.WaitForExitAsync(stopTimeout.Token); }
        catch (OperationCanceledException) { throw new CliProxyRuntimeException("本次代理进程仍在退出；请手动检查。助手不会按名称结束其他进程。"); }
    }

    private static CliProxyRuntimeException OccupiedPort() =>
        new("本机8317端口已被其他实例占用。请先手动关闭它；助手不会结束、接管或向其发送凭据。");

    private sealed record ProxyListener(IPAddress Address, int ProcessId);
    private static List<ProxyListener> InspectProxyListeners()
    {
        var listeners = new List<ProxyListener>();
        ReadTable(2, 24, 4, 8, 20);
        ReadTable(23, 56, 0, 20, 52);
        return listeners;

        void ReadTable(int family, int rowBytes, int addressOffset, int portOffset, int ownerOffset)
        {
            var bytes = 0;
            var initial = GetExtendedTcpTable(0, ref bytes, false, family, 3, 0); // OWNER_PID_LISTENER
            if (initial is not 0 and not 122 || bytes is < 4 or > 16 * 1024 * 1024) throw new InvalidDataException();
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (bytes is < 4 or > 16 * 1024 * 1024) throw new InvalidDataException();
                var memory = Marshal.AllocHGlobal(bytes);
                try
                {
                    var status = GetExtendedTcpTable(memory, ref bytes, false, family, 3, 0);
                    if (status == 122) continue; // ERROR_INSUFFICIENT_BUFFER: table grew concurrently; retry with updated size.
                    if (status != 0) throw new InvalidDataException();
                    var count = Marshal.ReadInt32(memory);
                    if (count < 0 || (long)count * rowBytes + 4 > bytes) throw new InvalidDataException();
                    for (var index = 0; index < count; index++)
                    {
                        var row = memory + 4 + index * rowBytes;
                        var port = (Marshal.ReadByte(row, portOffset) << 8) | Marshal.ReadByte(row, portOffset + 1);
                        if (port != 8317) continue;
                        var address = new byte[family == 2 ? 4 : 16];
                        Marshal.Copy(row + addressOffset, address, 0, address.Length);
                        listeners.Add(new ProxyListener(new IPAddress(address), Marshal.ReadInt32(row, ownerOffset)));
                    }
                    return;
                }
                finally { Marshal.FreeHGlobal(memory); }
            }
            throw new InvalidDataException();
        }
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(nint table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order,
        int addressFamily, int tableClass, uint reserved);
}

public sealed record CliProxyArtifactFile(string RelativePath, long Bytes, string Sha256);
public sealed record CliProxyAuthenticationFile(string Name, long Bytes);

/// <summary>Pure format/environment policies are independently testable without opening real configuration or credentials.</summary>
public static class CliProxyRuntimePolicy
{
    public const string Root = @"D:\QQ-AI-Assistant";
    public const string Dependency = Root + @"\ThirdParty\CLIProxyAPI\8.0.33";
    public const string Bundle = Dependency + @"\bundle";
    public const string Runtime = Dependency + @"\runtime";
    public const string BinaryPath = Bundle + @"\cli-proxy-api.exe";
    public const string ConfigPath = Runtime + @"\config.yaml";
    public const string AuthenticationDirectory = Runtime + @"\auth";
    public const string TemporaryDirectory = Runtime + @"\tmp";
    public const string ArtifactPath = Dependency + @"\artifact.json";
    public const string StateMetadata = Root + @"\Data\State\cliproxy-runtime.json";
    public const string DeviceAuthorizationUrl = "https://auth.openai.com/codex/device";
    public const string LoginSuccessMessage = "设备授权已由OpenAI确认，正在核对本机授权文件。";
    private const string ArchiveSha256 = "6A1E04025710F01C528B88C4AE26EA1A332AABC27C7387AE3527107B9096F8A5";

    public static bool ValidateAuthenticationFiles(IReadOnlyList<CliProxyAuthenticationFile> entries, bool requireExactlyOne)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0) return !requireExactlyOne;
        if (entries.Count > 2) throw new InvalidDataException();
        foreach (var entry in entries)
            if (entry is null || string.IsNullOrWhiteSpace(entry.Name) || entry.Name.Length > 255 ||
                entry.Name.Any(char.IsControl) || entry.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                entry.Name != Path.GetFileName(entry.Name)) throw new InvalidDataException();
        var credentials = entries.Where(entry => entry.Name.StartsWith("codex-", StringComparison.OrdinalIgnoreCase) &&
            entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (credentials.Length != 1 || credentials[0].Name.Length <= "codex-.json".Length ||
            credentials[0].Bytes is < 1 or > 1024 * 1024) throw new InvalidDataException();
        // Pinned v8 Windows storage retains an empty <complete-auth-name>.lock.
        // It is not another credential, and must not be removed or generically ignored.
        foreach (var entry in entries.Where(entry => !ReferenceEquals(entry, credentials[0])))
            if (!entry.Name.Equals(credentials[0].Name + ".lock", StringComparison.OrdinalIgnoreCase) || entry.Bytes != 0)
                throw new InvalidDataException();
        return true;
    }

    public static string ValidateMetadata(JsonElement metadata)
    {
        ValidateUniqueJson(metadata);
        if (Text(metadata, "schema") != "qq-ai-cliproxy-runtime/v1" || Text(metadata, "version") != "8.0.33" ||
            Text(metadata, "binaryPath") != BinaryPath || Text(metadata, "configPath") != ConfigPath ||
            Text(metadata, "authDirectory") != AuthenticationDirectory || Text(metadata, "localApiUrl") != "http://127.0.0.1:8317/v1")
            throw new InvalidDataException("Invalid fixed proxy metadata.");
        var hash = Text(metadata, "configSha256");
        if (!IsSha256(hash)) throw new InvalidDataException("Invalid proxy configuration fingerprint.");
        return hash;
    }

    public static IReadOnlyList<CliProxyArtifactFile> ValidateArtifact(JsonElement artifact)
    {
        ValidateUniqueJson(artifact);
        if (Text(artifact, "Schema") != "qq-ai-cliproxy-artifact/v1" || Text(artifact, "Version") != "8.0.33" ||
            !Text(artifact, "ArchiveSha256").Equals(ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid pinned proxy artifact.");
        var files = artifact.GetProperty("Files");
        if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() is < 1 or > 64) throw new InvalidDataException();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<CliProxyArtifactFile>();
        long total = 0;
        foreach (var item in files.EnumerateArray())
        {
            var path = Text(item, "Path");
            var size = item.GetProperty("Bytes").GetInt64();
            var hash = Text(item, "Sha256");
            if (path.Length > 256 || Path.IsPathRooted(path) || path.Contains(':') ||
                path.Split(['\\', '/']).Any(part => part is "" or "." or "..") || !names.Add(path.Replace('/', '\\')) ||
                size < 0 || size > 150L * 1024 * 1024 || !IsSha256(hash)) throw new InvalidDataException();
            total = checked(total + size);
            if (total > 150L * 1024 * 1024) throw new InvalidDataException();
            result.Add(new CliProxyArtifactFile(path, size, hash));
        }
        if (result.Count(item => item.RelativePath.Equals("cli-proxy-api.exe", StringComparison.OrdinalIgnoreCase)) != 1)
            throw new InvalidDataException();
        return result.AsReadOnly();
    }

    public static IReadOnlyDictionary<string, string> BuildChildEnvironment(IReadOnlyDictionary<string, string> inherited)
    {
        ArgumentNullException.ThrowIfNull(inherited);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in inherited)
        {
            var name = pair.Key;
            if (name.Equals("MANAGEMENT_PASSWORD", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("GITHUB_TOKEN", StringComparison.OrdinalIgnoreCase) ||
                new[] { "PGSTORE_", "GITSTORE_", "OBJECTSTORE_", "S3_", "AWS_", "CLI_PROXY_", "CLIPROXY_", "OPENAI_", "ANTHROPIC_",
                    "AZURE_OPENAI_", "GEMINI_", "GOOGLE_API_", "GOOGLE_GEMINI_", "CODEX_", "CLAUDE_", "QWEN_", "IFLOW_",
                    "DEEPSEEK_", "COPILOT_", "KIMI_", "ZHIPU_", "DEVIN_" }
                    .Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;
            result[name] = pair.Value;
        }
        result["WRITABLE_PATH"] = Runtime;
        result["TEMP"] = TemporaryDirectory;
        result["TMP"] = TemporaryDirectory;
        return result;
    }

    public static string? ParseLoginLine(string line)
    {
        if (line.Length > 4096) return null;
        var plain = Regex.Replace(line, "\\x1B\\[[0-?]*[ -/]*[@-~]", string.Empty, RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(50));
        if (plain.Contains("Codex device authentication successful!", StringComparison.Ordinal)) return LoginSuccessMessage;
        var code = Regex.Match(plain, @"(?<![A-Z0-9])[A-Z0-9]{4,8}-[A-Z0-9]{4,8}(?![A-Z0-9])", RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(50));
        if (code.Success && (plain.Contains("code", StringComparison.OrdinalIgnoreCase) || plain.Trim() == code.Value))
            return "设备代码：" + code.Value;
        if (plain.Contains(DeviceAuthorizationUrl, StringComparison.Ordinal)) return "请打开官方设备授权页：" + DeviceAuthorizationUrl;
        return null;
    }

    public static void AssertManagedPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Root + "\\", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetPathRoot(full), @"D:\", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        if (!Directory.Exists(Root) || (File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0 || !WindowsAcl.Inspect(Root).IsAcceptable)
            throw new InvalidDataException();
        for (var parent = new DirectoryInfo(Root).Parent; parent is not null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
        var current = Root;
        foreach (var part in Path.GetRelativePath(Root, full).Split('\\'))
        {
            current = Path.Combine(current, part);
            if (!Path.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 ||
                !WindowsAcl.InspectManagedChild(current).IsAcceptable) throw new InvalidDataException();
        }
    }

    private static bool IsSha256(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
    private static string Text(JsonElement element, string name) => element.GetProperty(name).GetString() ?? throw new InvalidDataException();
    private static void ValidateUniqueJson(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException();
                ValidateUniqueJson(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) ValidateUniqueJson(child);
    }
}
