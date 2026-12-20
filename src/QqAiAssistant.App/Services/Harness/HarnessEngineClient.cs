using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QqAiAssistant.App.Services.Harness;

public sealed record HarnessEngineOptions(string ExecutablePath, string ExecutableSha256,
    string ProfileDirectory, string ConfigurationJson, IReadOnlyList<string> AllowedModels, string Password);
public sealed record HarnessEngineProgress(string Stage, string Text, string? ToolName = null);
public sealed record HarnessEngineAnswer(string Text, string FinishReason);

/// <summary>Owns exactly one isolated private OpenCode process. Credentials and decrypted checkpoints stay in memory.</summary>
public sealed class HarnessEngineClient : IHarnessEngineClient
{
    private readonly HarnessEngineOptions _options;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _start = new(1, 1);
    private readonly SemaphoreSlim _prompts = new(1, 1);
    private Process? _process;
    private HarnessOwnedProcess? _ownedProcess;
    private Task? _stderrDrain;
    private int _disposed;
    public HarnessEngineClient(HarnessEngineOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (options.Password.Length < 32 || options.ExecutableSha256.Length != 64 ||
            !options.ExecutableSha256.All(char.IsAsciiHexDigit) || options.AllowedModels.Count is < 1 or > 256)
            throw new ArgumentException("Invalid private engine options.");
        _http = new(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        })
        { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + options.Password)));
    }

    public async Task StartAsync(ReadOnlyMemory<byte> restoredCheckpoint = default, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _start.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_process is { HasExited: false }) return;
            if (restoredCheckpoint.Length > 128 * 1024 * 1024) throw Failure("checkpoint_size");
            CliProxyRuntimePolicy.AssertManagedPath(_options.ExecutablePath);
            CliProxyRuntimePolicy.AssertManagedPath(_options.ProfileDirectory);
            await VerifyExecutableAsync(_options.ExecutablePath, _options.ExecutableSha256, token).ConfigureAwait(false);
            var profile = _options.ProfileDirectory;
            foreach (var name in new[] { "work", "temp", "config", "data", "cache", "state", "home" })
            {
                var directory = Path.Combine(profile, name);
                CliProxyRuntimePolicy.AssertManagedPath(directory);
            }
            var info = new ProcessStartInfo(_options.ExecutablePath)
            {
                WorkingDirectory = Path.Combine(profile, "work"), UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            info.Environment.Clear();
            foreach (var name in new[] { "SystemRoot", "WINDIR", "SystemDrive", "COMSPEC" })
                if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
            info.Environment["PATH"] = Path.GetDirectoryName(_options.ExecutablePath)!;
            foreach (var name in new[] { "TEMP", "TMP", "BUN_TMPDIR" }) info.Environment[name] = Path.Combine(profile, "temp");
            info.Environment["USERPROFILE"] = Path.Combine(profile, "home");
            info.Environment["HOMEDRIVE"] = "D:";
            info.Environment["HOMEPATH"] = Path.Combine(profile, "home")[2..];
            foreach (var name in new[] { "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME" }) info.Environment[name] = Path.Combine(profile, "config");
            info.Environment["XDG_DATA_HOME"] = Path.Combine(profile, "data");
            info.Environment["XDG_STATE_HOME"] = Path.Combine(profile, "state");
            foreach (var name in new[] { "XDG_CACHE_HOME", "BUN_INSTALL_CACHE_DIR", "npm_config_cache" }) info.Environment[name] = Path.Combine(profile, "cache");
            info.Environment["QQAI_PRIVATE_MODE"] = "1";
            info.Environment["QQAI_PRIVATE_RESTORE_STDIN"] = "1";
            info.Environment["QQAI_PRIVATE_PORT"] = "0";
            info.Environment["QQAI_PRIVATE_MODELS"] = JsonSerializer.Serialize(_options.AllowedModels);
            info.Environment["OPENCODE_SERVER_PASSWORD"] = _options.Password;
            info.Environment["OPENCODE_CONFIG_CONTENT"] = _options.ConfigurationJson;
            info.Environment["OPENCODE_DB"] = ":memory:";
            info.Environment["OPENCODE_DISABLE_PROJECT_CONFIG"] = "1";
            info.Environment["OPENCODE_DISABLE_MODELS_FETCH"] = "1";
            info.Environment["OPENCODE_DISABLE_AUTOUPDATE"] = "1";
            var owned = HarnessOwnedProcess.Start(info);
            var process = owned.Process;
            _ownedProcess = owned;
            _process = process;
            _stderrDrain = DrainErrorsAsync(owned.StandardError);
            try
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
                startup.CancelAfter(TimeSpan.FromSeconds(45));
                await owned.StandardInput.BaseStream.WriteAsync(restoredCheckpoint, startup.Token).ConfigureAwait(false);
                owned.StandardInput.Close();
                var ready = await new BoundedLineReader(owned.StandardOutput).ReadAsync(4096, startup.Token).ConfigureAwait(false);
                using var json = JsonDocument.Parse(ready ?? throw Failure("engine_start"));
                var root = json.RootElement;
                if (root.GetProperty("type").GetString() != "qqai.ready" || root.GetProperty("hostname").GetString() != "127.0.0.1" ||
                    !root.GetProperty("port").TryGetInt32(out var port) || port is < 1 or > 65535) throw Failure("engine_start");
                _http.BaseAddress = new Uri($"http://127.0.0.1:{port}/");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { StopOwnedProcess(); throw; }
            catch { StopOwnedProcess(); throw Failure("engine_start"); }
        }
        finally { _start.Release(); }
    }

    internal static async Task VerifyExecutableAsync(string path, string expectedSha256, CancellationToken token)
    {
        await using var executable = new FileStream(path, new FileStreamOptions
        {
            Access = FileAccess.Read,
            Share = FileShare.Read,
            Mode = FileMode.Open,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });
        if (!Convert.ToHexString(await SHA256.HashDataAsync(executable, token).ConfigureAwait(false))
            .Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw Failure("engine_integrity");
    }

    public async Task<string> CreateSessionAsync(string title, CancellationToken token = default)
    {
        using var result = await JsonAsync(HttpMethod.Post, "session", new { title }, token).ConfigureAwait(false);
        var id = result.RootElement.GetProperty("id").GetString();
        return IsId(id) ? id! : throw Failure("engine_response");
    }

    public async Task<HarnessEngineAnswer> PromptAsync(string sessionId, string messageId, string provider, string model,
        IReadOnlyList<object> parts, string instructions, string? variant = null,
        IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default)
    {
        RequireId(sessionId); RequireId(messageId);
        await _prompts.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var previous = await ReadMessagesAsync(sessionId, token).ConfigureAwait(false);
            var previousIds = MessageIds(previous.RootElement);
            using var eventsRequest = new HttpRequestMessage(HttpMethod.Get, "event");
            using var eventResponse = await _http.SendAsync(eventsRequest, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!eventResponse.IsSuccessStatusCode) throw Failure("engine_events");
            await using var stream = await eventResponse.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var events = new StreamReader(stream, new UTF8Encoding(false, true));
            using (await JsonAsync(HttpMethod.Post, "session/" + sessionId + "/prompt_async", new
            {
                messageID = messageId, model = new { providerID = provider, modelID = model }, agent = "qqai",
                variant, system = instructions, parts
            }, token).ConfigureAwait(false)) { }
            progress?.Report(new("waiting", "正在读取材料并等待模型"));
            using var polling = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var wake = new SemaphoreSlim(0, 1);
            var eventTask = PumpEventsAsync(new BoundedLineReader(events), sessionId, progress, wake, polling.Token);
            var completed = false;
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (_process is null || _process.HasExited) throw Failure("engine_exited");
                    if (eventTask.IsFaulted) await eventTask.ConfigureAwait(false);
                    using var response = await JsonAsync(HttpMethod.Get, "session/" + sessionId + "/message", null, token).ConfigureAwait(false);
                    using var status = await JsonAsync(HttpMethod.Get, "session/status", null, token).ConfigureAwait(false);
                    if (!IsBusy(status.RootElement, sessionId) && ReadCompleted(response.RootElement, previousIds) is { } answer)
                    {
                        completed = true;
                        return answer;
                    }
                    // Events wake the poll immediately. Keep a fallback for early or missing events.
                    var nextPoll = wake.WaitAsync(TimeSpan.FromSeconds(1), polling.Token);
                    var ready = await Task.WhenAny(nextPoll, eventTask).ConfigureAwait(false);
                    await ready.ConfigureAwait(false);
                }
            }
            finally
            {
                polling.Cancel();
                try { await eventTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception) when (completed) { /* Event stream closing after a completed answer must not overwrite it. */ }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            using var abort = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await AbortAsync(sessionId, abort.Token).ConfigureAwait(false); }
            catch { StopOwnedProcess(); }
            throw;
        }
        finally { _prompts.Release(); }
    }

    public async Task AbortAsync(string sessionId, CancellationToken token = default)
    { RequireId(sessionId); using var response = await JsonAsync(HttpMethod.Post, "session/" + sessionId + "/abort", new { }, token).ConfigureAwait(false); }

    public async Task SummarizeAsync(string sessionId, string provider, string model, CancellationToken token = default)
    { RequireId(sessionId); using var response = await JsonAsync(HttpMethod.Post, "session/" + sessionId + "/summarize", new { providerID = provider, modelID = model, auto = false }, token).ConfigureAwait(false); }

    public async Task AdmitAsync(string sessionId, string messageId, string provider, string model,
        IReadOnlyList<object> parts, string instructions, string? variant = null, CancellationToken token = default)
    {
        RequireId(sessionId); RequireId(messageId);
        using var response = await JsonAsync(HttpMethod.Post, "session/" + sessionId + "/message", new
        {
            messageID = messageId, model = new { providerID = provider, modelID = model }, agent = "qqai",
            variant, system = instructions, noReply = true, parts
        }, token).ConfigureAwait(false);
        if (!response.RootElement.TryGetProperty("info", out var info) || info.GetProperty("id").GetString() != messageId)
            throw Failure("engine_response");
    }

    public async Task<HarnessEngineAnswer> CompactAsync(string sessionId, string originMessageId, string provider,
        string model, IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default)
    {
        RequireId(sessionId); RequireId(originMessageId);
        await _prompts.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var previous = await ReadMessagesAsync(sessionId, token).ConfigureAwait(false);
            var previousIds = MessageIds(previous.RootElement);
            progress?.Report(new("compacting", "正在压缩较早的对话记忆"));
            using (await JsonAsync(HttpMethod.Post, "session/" + sessionId + "/summarize", new
            { providerID = provider, modelID = model, auto = false }, token, originMessageId).ConfigureAwait(false)) { }
            using var result = await ReadMessagesAsync(sessionId, token).ConfigureAwait(false);
            return ReadCompleted(result.RootElement, previousIds, summaryOnly: true) ?? throw Failure("engine_memory");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            using var abort = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await AbortAsync(sessionId, abort.Token).ConfigureAwait(false); } catch { StopOwnedProcess(); }
            throw;
        }
        finally { _prompts.Release(); }
    }

    public Task<JsonDocument> ReadMessagesAsync(string sessionId, CancellationToken token = default)
    { RequireId(sessionId); return JsonAsync(HttpMethod.Get, "session/" + sessionId + "/message", null, token); }

    public async Task<byte[]> CheckpointAsync(CancellationToken token = default)
    {
        using var response = await _http.GetAsync("qqai/private/checkpoint", HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw Failure("engine_checkpoint");
        return await ReadBoundedAsync(response.Content, 128 * 1024 * 1024, token).ConfigureAwait(false);
    }

    private async Task<JsonDocument> JsonAsync(HttpMethod method, string path, object? payload, CancellationToken token,
        string? originMessageId = null)
    {
        if (_http.BaseAddress is null || _process is null || _process.HasExited) throw Failure("engine_not_ready");
        using var request = new HttpRequestMessage(method, path);
        if (originMessageId is not null) request.Headers.Add("x-qqai-user-message-id", originMessageId);
        if (payload is not null) request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload));
        if (request.Content is not null) request.Content.Headers.ContentType = new("application/json");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw Failure("engine_request");
        var bytes = await ReadBoundedAsync(response.Content, 32 * 1024 * 1024, token).ConfigureAwait(false);
        return JsonDocument.Parse(bytes.Length == 0 ? "null"u8.ToArray() : bytes);
    }

    internal static HarnessEngineAnswer? ReadCompleted(JsonElement messages, IReadOnlySet<string> previousIds,
        bool summaryOnly = false)
    {
        if (messages.ValueKind != JsonValueKind.Array) throw Failure("engine_response");
        foreach (var item in messages.EnumerateArray().Reverse())
        {
            if (!item.TryGetProperty("info", out var info) || info.GetProperty("role").GetString() != "assistant" ||
                previousIds.Contains(info.GetProperty("id").GetString() ?? string.Empty)) continue;
            var summary = info.TryGetProperty("summary", out var isSummary) && isSummary.ValueKind == JsonValueKind.True;
            if (summary != summaryOnly) continue;
            if (info.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null) throw Failure("engine_model");
            if (CompletedFinish(info) is not { } finish) continue;
            var text = string.Concat(item.GetProperty("parts").EnumerateArray().Where(part =>
                part.GetProperty("type").GetString() == "text" && (!part.TryGetProperty("synthetic", out var synthetic) || !synthetic.GetBoolean()))
                .Select(part => part.GetProperty("text").GetString()));
            if (text.Length > LocalAi.LocalAiClient.MaximumResponseBytes) throw Failure("engine_response_size");
            return new(text, finish);
        }
        return null;
    }

    private static HashSet<string> MessageIds(JsonElement messages) => messages.ValueKind == JsonValueKind.Array
        ? messages.EnumerateArray().Select(item => item.GetProperty("info").GetProperty("id").GetString() ?? string.Empty).ToHashSet(StringComparer.Ordinal)
        : throw Failure("engine_response");
    private static bool IsBusy(JsonElement statuses, string sessionId) => statuses.ValueKind == JsonValueKind.Object &&
        statuses.TryGetProperty(sessionId, out var status) && status.TryGetProperty("type", out var type) && type.GetString() is "busy" or "retry";

    private static string? CompletedFinish(JsonElement info) =>
        info.TryGetProperty("finish", out var finish) && finish.ValueKind == JsonValueKind.String &&
        finish.GetString() is { } reason and not ("tool-calls" or "unknown") &&
        info.TryGetProperty("time", out var time) && time.TryGetProperty("completed", out _)
            ? reason : null;

    internal static async Task PumpEventsAsync(BoundedLineReader reader, string sessionId,
        IProgress<HarnessEngineProgress>? progress, SemaphoreSlim wake, CancellationToken token)
    {
        var text = new StringBuilder();
        var partTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        var summaries = new HashSet<string>(StringComparer.Ordinal);
        string? activeTextMessage = null;
        long total = 0;
        while (true)
        {
            var line = await reader.ReadAsync(4 * 1024 * 1024, token).ConfigureAwait(false);
            if (line is null) throw Failure("engine_events_closed");
            total += line.Length;
            if (total > 32 * 1024 * 1024) throw Failure("engine_response_size");
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            using var json = JsonDocument.Parse(line[5..]);
            var root = json.RootElement;
            if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object) root = payload;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String || !root.TryGetProperty("properties", out var properties) ||
                properties.ValueKind != JsonValueKind.Object) continue;
            var eventType = type.GetString();
            if (eventType == "message.updated" && properties.TryGetProperty("info", out var messageInfo) &&
                messageInfo.ValueKind == JsonValueKind.Object &&
                TryReadString(messageInfo, "sessionID") == sessionId)
            {
                if (messageInfo.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.True &&
                    TryReadString(messageInfo, "id") is { } summaryId)
                    summaries.Add(summaryId);
                if (TryReadString(messageInfo, "role") == "assistant" &&
                    CompletedFinish(messageInfo) is not null && wake.CurrentCount == 0)
                    wake.Release();
            }
            if (eventType is "session.idle" or "session.status" &&
                TryReadString(properties, "sessionID") == sessionId &&
                (eventType == "session.idle" || properties.TryGetProperty("status", out var status) &&
                    status.ValueKind == JsonValueKind.Object && TryReadString(status, "type") == "idle") &&
                wake.CurrentCount == 0)
                wake.Release();
            if (eventType == "message.part.updated" && properties.TryGetProperty("part", out var knownPart) &&
                knownPart.ValueKind == JsonValueKind.Object &&
                TryReadString(knownPart, "sessionID") == sessionId &&
                TryReadString(knownPart, "id") is { } knownPartId &&
                TryReadString(knownPart, "type") is { } knownPartType)
                partTypes[knownPartId] = knownPartType;
            if (eventType == "session.error" && TryReadString(properties, "sessionID") == sessionId) throw Failure("engine_model");
            if (eventType == "message.part.delta" && TryReadString(properties, "sessionID") == sessionId &&
                TryReadString(properties, "field") == "text" &&
                partTypes.GetValueOrDefault(TryReadString(properties, "partID") ?? string.Empty) == "text" &&
                !summaries.Contains(TryReadString(properties, "messageID") ?? string.Empty))
            {
                var current = TryReadString(properties, "messageID");
                if (activeTextMessage != current) { text.Clear(); activeTextMessage = current; }
                text.Append(TryReadString(properties, "delta"));
                if (text.Length > LocalAi.LocalAiClient.MaximumResponseBytes) throw Failure("engine_response_size");
                progress?.Report(new("streaming", text.ToString()));
            }
            else if (eventType == "message.part.updated" && properties.TryGetProperty("part", out var part) &&
                part.ValueKind == JsonValueKind.Object &&
                TryReadString(part, "sessionID") == sessionId && TryReadString(part, "type") == "tool")
            {
                var tool = TryReadString(part, "tool");
                progress?.Report(new("tool", tool switch
                {
                    HarnessLocalAiClient.WebSearchTool => "正在搜索公开网页",
                    HarnessLocalAiClient.WebReadTool => "正在读取公开网页",
                    _ => "正在查阅所选材料"
                }, tool));
            }
        }
    }

    private static string? TryReadString(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal sealed class BoundedLineReader(StreamReader reader)
    {
        private readonly char[] _buffer = new char[4096];
        private int _start;
        private int _end;

        public async Task<string?> ReadAsync(int maximumCharacters, CancellationToken token)
        {
            StringBuilder? result = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (_start == _end)
                {
                    _end = await reader.ReadAsync(_buffer.AsMemory(), token).ConfigureAwait(false);
                    _start = 0;
                    if (_end == 0) return result?.ToString();
                }
                var newline = _buffer.AsSpan(_start, _end - _start).IndexOf('\n');
                var count = newline < 0 ? _end - _start : newline;
                if ((result?.Length ?? 0) + count > maximumCharacters) throw Failure("engine_response_size");
                if (newline >= 0 && result is null)
                {
                    var line = new string(_buffer, _start, count);
                    _start += count + 1;
                    return line.TrimEnd('\r');
                }

                result ??= new StringBuilder();
                result.Append(_buffer, _start, count);
                _start += count;
                if (newline >= 0)
                {
                    _start++;
                    return result.ToString().TrimEnd('\r');
                }
            }
        }
    }
    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maximum, CancellationToken token)
    {
        if (content.Headers.ContentLength > maximum) throw Failure("engine_response_size");
        await using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream(); var buffer = new byte[65536];
        while (await input.ReadAsync(buffer, token).ConfigureAwait(false) is var read && read != 0)
        { if (output.Length + read > maximum) throw Failure("engine_response_size"); await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false); }
        return output.ToArray();
    }
    private static async Task DrainErrorsAsync(StreamReader reader)
    { var buffer = new char[4096]; try { while (await reader.ReadAsync(buffer).ConfigureAwait(false) != 0) { } } catch (IOException) { } }
    private static bool IsId(string? id) => id is { Length: >= 1 and <= 128 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static void RequireId(string id) { if (!IsId(id)) throw new ArgumentException("Invalid engine identity."); }
    private static LocalAi.LocalAiException Failure(string code) => new(code, code == "engine_integrity" ? "完整引擎文件校验未通过，请修复安装后重试。" :
        "完整引擎未能完成本次操作；没有把部分输出当作完成回答，可恢复草稿后重试。");
    private void StopOwnedProcess() => _ownedProcess?.Stop();
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var acquiredStart = false;
        try { acquiredStart = await _start.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch { }
        try
        {
            StopOwnedProcess();
            if (_process is { } process) { try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (TimeoutException) { } }
            if (_stderrDrain is not null) try { await _stderrDrain.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (TimeoutException) { }
            _http.Dispose();
            _ownedProcess?.Dispose();
            _ownedProcess = null;
            _process = null;
        }
        finally
        {
            if (acquiredStart) _start.Release();
        }
    }
}
