using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Reuses warm <c>codex app-server</c> threads per <c>(model, verbosity)</c> lane so OpenAI server-side
/// prefix prompt caching stays active across turns, while calling <c>thread/revert</c> immediately after every
/// completed turn (zero cross-turn history leakage) and <c>thread/delete</c> on idle/error/exit (zero lingering
/// rollout files on disk). Transport failures identify whether the turn may already have been submitted.
/// </summary>
internal sealed class CodexCliAppServerPool
{
    internal static readonly CodexCliAppServerPool Shared = new();

    private const int MaxIdleThreadsPerLane = 3;
    private const int MaxTotalIdleThreads = 6;
    private const int MaxSessionThreads = 4;
    private const string OrphanRegistryFileName = "codex-cache-threads.json";
    private static readonly TimeSpan WarmThreadTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan IdleServerShutdownDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TransportFailureCooldown = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan InterruptTimeout = TimeSpan.FromSeconds(2);
    private static readonly JsonDocumentOptions EventJsonOptions = new() { MaxDepth = 24 };

    private readonly string _orphanRegistryPath;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Lock _stateGate = new();
    private readonly Dictionary<ThreadLaneKey, Stack<PooledThread>> _idleLanes = new();
    private readonly Dictionary<string, PooledSessionThread> _sessionThreads = new(StringComparer.Ordinal);
    private readonly HashSet<string> _trackedThreadIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pendingRpcs = new();
    private readonly ConcurrentDictionary<string, TurnSession> _activeTurns = new(StringComparer.Ordinal);
    private readonly Timer _idleSweepTimer;

    private Process? _process;
    private DateTimeOffset? _accountResetUtc;
    private StreamWriter? _stdin;
    private string? _executablePath;
    private string? _workDirectory;
    private Task? _stdoutReaderTask;
    private Task? _stderrDrainTask;
    private long _nextRpcId;
    private int _inFlightCount;
    private long _lastActivityTimestamp = Stopwatch.GetTimestamp();
    private long _transportDisabledUntilTimestamp;
    private int _sweepRunning;

    internal CodexCliAppServerPool(string? orphanRegistryPath = null, bool registerProcessExit = true)
    {
        _orphanRegistryPath = orphanRegistryPath ?? Path.Combine(CodexCliAiClient.ManagedTemp, OrphanRegistryFileName);
        _idleSweepTimer = new Timer(_ => _ = SweepIdleAsync(), null, SweepInterval, SweepInterval);
        if (registerProcessExit)
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    internal static string[] BuildAppServerArguments()
    {
        var arguments = new List<string>
        {
            "app-server", "--stdio",
            "-c", "model_provider=\"openai\"",
            "-c", "forced_login_method=\"chatgpt\"",
            "-c", "web_search=\"disabled\"",
            "-c", "mcp_servers={}",
            "-c", "history.persistence=\"none\"",
            "-c", "project_doc_max_bytes=0",
            "-c", "shell_environment_policy.inherit=\"none\"",
            "-c", "suppress_unstable_features_warning=true",
            "-c", "skills.include_instructions=false",
            "-c", "skills.bundled.enabled=false",
            "-c", "approval_policy=\"never\"",
            "-c", "sandbox_mode=\"read-only\"",
            "--enable", "skip_host_skill_discovery"
        };
        foreach (var feature in CodexCliAiClient.DisabledFeatures)
        {
            arguments.Add("--disable");
            arguments.Add(feature);
        }
        return arguments.ToArray();
    }

    internal bool IsTemporarilyDisabled
    {
        get
        {
            lock (_stateGate)
                return _transportDisabledUntilTimestamp != 0 &&
                    Stopwatch.GetTimestamp() < _transportDisabledUntilTimestamp;
        }
    }

    internal async Task<AiCompletion> CompleteTurnAsync(string executablePath, string workDirectory,
        CodexCliAiClient.PreparedTurn turn, IReadOnlyList<string>? imagePaths,
        IProgress<AiStreamingProgress>? progress, CancellationToken cancellationToken,
        Action<string>? onContinuationDispatch = null, Action? onBatchDispatch = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsTemporarilyDisabled)
            throw new AppServerTransportException("App-server pool is in transport cooldown.");

        await EnsureConnectedAsync(executablePath, workDirectory, cancellationToken).ConfigureAwait(false);

        var lane = new ThreadLaneKey(turn.ModelId, turn.DetailedAnswer, turn.Context.ConfiguredWindow);
        var useContinuation = false;
        string? threadId = null;
        if (turn.AppendSessionKey is { Length: > 0 } sessionKey && !string.IsNullOrEmpty(turn.ContinuationPrompt))
        {
            threadId = TryTakeSessionThread(sessionKey, lane);
            useContinuation = threadId is not null;
        }
        var createdFresh = false;
        if (threadId is null)
        {
            threadId = TryPopWarmThread(lane);
            if (threadId is null)
            {
                threadId = await StartThreadAsync(workDirectory, lane, cancellationToken)
                    .ConfigureAwait(false);
                createdFresh = true;
            }
        }

        var session = new TurnSession(progress);
        if (!_activeTurns.TryAdd(threadId, session))
        {
            await DeleteThreadBestEffortAsync(threadId).ConfigureAwait(false);
            throw new AppServerTransportException("Duplicate active turn on pooled thread.");
        }

        string? turnId = null;
        var keepThread = false;
        var promptToSend = useContinuation ? turn.ContinuationPrompt! : turn.Prompt;
        var outputSchema = turn.OutputSchema is { JsonObjectOnly: false } spec ? spec.ParseSchemaElement() : (JsonElement?)null;
        void OnTurnWriteStarting()
        {
            session.MarkTurnWriteStarted();
            onBatchDispatch?.Invoke();
            if (useContinuation) onContinuationDispatch?.Invoke(promptToSend);
        }
        lock (_stateGate)
        {
            session.SetAccountReset(_accountResetUtc);
            _inFlightCount++;
            _lastActivityTimestamp = Stopwatch.GetTimestamp();
        }
        try
        {
            try
            {
                turnId = await StartTurnAsync(threadId, promptToSend, turn.Effort, imagePaths, outputSchema,
                    OnTurnWriteStarting, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (AppServerTransportException error) when (outputSchema is not null &&
                !cancellationToken.IsCancellationRequested &&
                session.TryResetAfterSchemaRejection(error))
            {
                // Invalid params rejected the start itself, before any turn was reported.
                turnId = await StartTurnAsync(threadId, promptToSend, turn.Effort, imagePaths, null,
                    OnTurnWriteStarting, cancellationToken)
                    .ConfigureAwait(false);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CodexCliAiClient.TurnTimeout);
            AiCompletion completion;
            try
            {
                completion = await session.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                await InterruptTurnBestEffortAsync(threadId, turnId).ConfigureAwait(false);
                throw CodexCliAiClient.Error("timeout");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await InterruptTurnBestEffortAsync(threadId, turnId).ConfigureAwait(false);
                throw;
            }

            if (turn.AppendSessionKey is { Length: > 0 } parkKey && turn.KeepSessionThreadAlive)
            {
                // Append-Only session: keep the live thread intact so QuoteRepair, EvidenceReview, or
                // same-scope follow-ups append directly onto the cached prefix without re-sending evidence.
                keepThread = true;
                ParkSessionThread(parkKey, lane, threadId);
            }
            else if (!string.IsNullOrWhiteSpace(turnId) &&
                await TryRevertThreadAsync(threadId, turnId).ConfigureAwait(false))
            {
                // Standalone / completed batch: strip turn history before returning the warm thread so the next
                // unrelated turn starts cleanly while preserving the base thread prompt_cache_key.
                keepThread = true;
                ReturnWarmThread(lane, threadId);
            }

            return completion;
        }
        catch (AppServerTransportException error)
        {
            var failure = session.ClassifyTransportFailure(error);
            if (!createdFresh) await DeleteThreadBestEffortAsync(threadId).ConfigureAwait(false);
            MarkTransportCooldown();
            _ = ShutdownAsync();
            if (!ReferenceEquals(error, failure)) throw failure;
            throw;
        }
        finally
        {
            _activeTurns.TryRemove(threadId, out _);
            if (!keepThread)
                await DeleteThreadBestEffortAsync(threadId).ConfigureAwait(false);
            lock (_stateGate)
            {
                _inFlightCount = Math.Max(0, _inFlightCount - 1);
                _lastActivityTimestamp = Stopwatch.GetTimestamp();
            }
        }
    }

    internal async Task CloseSessionAsync(string? sessionKey)
    {
        if (string.IsNullOrWhiteSpace(sessionKey)) return;
        string? threadId = null;
        lock (_stateGate)
        {
            if (_sessionThreads.Remove(sessionKey, out var entry))
                threadId = entry.ThreadId;
        }
        if (threadId is not null)
            await DeleteThreadBestEffortAsync(threadId).ConfigureAwait(false);
    }

    internal async Task CloseAllSessionsAsync()
    {
        string[] toDelete;
        lock (_stateGate)
        {
            toDelete = _sessionThreads.Values.Select(entry => entry.ThreadId).ToArray();
            _sessionThreads.Clear();
        }
        foreach (var threadId in toDelete)
            await DeleteThreadBestEffortAsync(threadId).ConfigureAwait(false);
    }

    internal async Task<string?> TryReadAccountStampAsync(string executablePath, string workDirectory, CancellationToken token)
    {
        if (IsTemporarilyDisabled) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(RpcTimeout);
        try
        {
            await EnsureConnectedAsync(executablePath, workDirectory, timeout.Token).ConfigureAwait(false);
            var result = await SendRpcAsync("account/read", new { refreshToken = false }, timeout.Token).ConfigureAwait(false);
            return AccountStamp(result);
        }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }

    internal static string? AccountStamp(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("account", out var account) ||
            account.ValueKind != JsonValueKind.Object || !account.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.String || type.GetString() != "chatgpt" ||
            !account.TryGetProperty("email", out var field) || field.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(field.GetString())) return null;
        var normalized = field.GetString()!.Trim().ToUpperInvariant();
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    internal async Task<IReadOnlyList<CodexCatalogModelInfo>?> TryListModelsAsync(string executablePath,
        string workDirectory, CancellationToken cancellationToken)
    {
        if (IsTemporarilyDisabled) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await EnsureConnectedAsync(executablePath, workDirectory, timeout.Token).ConfigureAwait(false);
            var result = await SendRpcAsync("model/list", new { }, timeout.Token).ConfigureAwait(false);
            var parsed = CodexCliModelCatalog.ParseAppServerModelListResult(result);
            return parsed.Count > 0 ? parsed : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal async Task ShutdownAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await ShutdownLockedAsync().ConfigureAwait(false);
        }
        finally { _lifecycleGate.Release(); }
    }

    private async Task EnsureConnectedAsync(string executablePath, string workDirectory, CancellationToken cancellationToken)
    {
        if (IsRunningFor(executablePath, workDirectory)) return;

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsRunningFor(executablePath, workDirectory)) return;
            await ShutdownLockedAsync().ConfigureAwait(false);

            var start = CodexCliAiClient.CreateProcessInfo(executablePath, workDirectory, BuildAppServerArguments());
            var process = new Process { StartInfo = start };
            try
            {
                if (!process.Start()) throw new AppServerTransportException("Failed to start codex app-server.");
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            {
                process.Dispose();
                MarkTransportCooldown();
                throw new AppServerTransportException("Failed to start codex app-server.", error);
            }

            lock (_stateGate) _accountResetUtc = null;
            _process = process;
            _stdin = process.StandardInput;
            _executablePath = executablePath;
            _workDirectory = workDirectory;
            _stderrDrainTask = DrainStderrAsync(process.StandardError);
            _stdoutReaderTask = ReadStdoutLoopAsync(process, process.StandardOutput);

            try
            {
                using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                handshakeTimeout.CancelAfter(CodexCliAiClient.ProbeTimeout);
                await SendRpcAsync("initialize", new
                {
                    clientInfo = new { name = "arior", title = "Arior", version = "1.0" },
                    capabilities = new { experimentalApi = true }
                }, handshakeTimeout.Token).ConfigureAwait(false);
                await SendNotificationAsync("initialized", new { }, handshakeTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await ShutdownLockedAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception error)
            {
                await ShutdownLockedAsync().ConfigureAwait(false);
                MarkTransportCooldown();
                throw new AppServerTransportException("Codex app-server handshake failed.", error);
            }

            // Best-effort cleanup of any thread IDs left on disk by an earlier hard-killed process.
            await SweepOrphanedThreadsLockedAsync().ConfigureAwait(false);
        }
        finally { _lifecycleGate.Release(); }
    }

    private bool IsRunningFor(string executablePath, string workDirectory)
    {
        var process = _process;
        return process is not null && !process.HasExited &&
            string.Equals(_executablePath, executablePath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_workDirectory, workDirectory, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> StartThreadAsync(string workDirectory, ThreadLaneKey lane,
        CancellationToken cancellationToken)
    {
        var parameters = BuildThreadStartParameters(workDirectory, lane.ModelId, lane.DetailedAnswer,
            lane.ConfiguredContextWindow);
        using var rpcTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        rpcTimeout.CancelAfter(RpcTimeout);
        JsonElement result;
        try
        {
            result = await SendRpcAsync("thread/start", parameters, rpcTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AppServerTransportException("Codex app-server thread/start RPC timed out.", error);
        }
        if (!result.TryGetProperty("thread", out var thread) ||
            !thread.TryGetProperty("id", out var idElement) ||
            idElement.ValueKind != JsonValueKind.String ||
            idElement.GetString() is not { Length: > 0 } threadId)
            throw new AppServerTransportException("thread/start returned no thread.id.");

        RegisterTrackedThread(threadId);
        return threadId;
    }

    internal static Dictionary<string, object?> BuildThreadStartParameters(string workDirectory, string modelId,
        bool detailedAnswer, int? configuredContextWindow)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["model"] = modelId,
            ["modelProvider"] = "openai",
            ["cwd"] = workDirectory,
            ["approvalPolicy"] = "never",
            ["sandbox"] = "read-only",
            ["ephemeral"] = false,
            ["historyMode"] = "paginated",
            ["allowProviderModelFallback"] = false
        };
        if (detailedAnswer || configuredContextWindow is > 0)
        {
            var config = new Dictionary<string, object>();
            if (detailedAnswer) config["model_verbosity"] = "high";
            if (configuredContextWindow is > 0) config["model_context_window"] = configuredContextWindow.Value;
            parameters["config"] = config;
        }
        return parameters;
    }

    private async Task<string?> StartTurnAsync(string threadId, string prompt, string effort,
        IReadOnlyList<string>? imagePaths, JsonElement? outputSchema, Action onWriteStarting,
        CancellationToken cancellationToken)
    {
        var input = new List<object>(1 + (imagePaths?.Count ?? 0))
        {
            new { type = "text", text = prompt }
        };
        if (imagePaths is { Count: > 0 })
            foreach (var path in imagePaths)
                input.Add(new { type = "localImage", path });

        var parameters = new Dictionary<string, object?>
        {
            ["threadId"] = threadId,
            ["effort"] = effort,
            ["input"] = input
        };
        if (outputSchema is { } schema)
            parameters["outputSchema"] = schema;

        using var rpcTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        rpcTimeout.CancelAfter(RpcTimeout);
        JsonElement result;
        try
        {
            result = await SendRpcAsync("turn/start", parameters, rpcTimeout.Token, onWriteStarting).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AppServerTransportException("Codex app-server turn/start RPC timed out.", error);
        }

        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("turn", out var turn) &&
            turn.ValueKind == JsonValueKind.Object &&
            turn.TryGetProperty("id", out var idElement) &&
            idElement.ValueKind == JsonValueKind.String)
            return idElement.GetString();
        return null;
    }

    internal static bool IsOutputSchemaRejection(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        return message.Contains("outputSchema", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("output_schema", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("json_schema", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("response_format", StringComparison.OrdinalIgnoreCase) ||
            (message.Contains("schema", StringComparison.OrdinalIgnoreCase) &&
                (message.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("unknown", StringComparison.OrdinalIgnoreCase)));
    }

    private async Task<bool> TryRevertThreadAsync(string threadId, string beforeTurnId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(RpcTimeout);
            await SendRpcAsync("thread/revert", new { threadId, beforeTurnId }, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task InterruptTurnBestEffortAsync(string threadId, string? turnId)
    {
        if (string.IsNullOrWhiteSpace(turnId)) return;
        try
        {
            using var timeout = new CancellationTokenSource(InterruptTimeout);
            await SendRpcAsync("turn/interrupt", new { threadId, turnId }, timeout.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task DeleteThreadBestEffortAsync(string threadId)
    {
        try
        {
            if (_process is { HasExited: false })
            {
                using var timeout = new CancellationTokenSource(RpcTimeout);
                await SendRpcAsync("thread/delete", new { threadId }, timeout.Token).ConfigureAwait(false);
                UnregisterTrackedThread(threadId);
                return;
            }
        }
        catch { }
        // Keep the threadId in the orphan registry if deletion did not complete so the next startup deletes it.
    }

    private static bool IsExpiredBatchSession(string sessionKey, PooledSessionThread entry, long now) =>
        sessionKey.StartsWith("batch:", StringComparison.Ordinal) &&
        Stopwatch.GetElapsedTime(entry.LastUsedTimestamp, now) >= WarmThreadTtl;

    private string? TryTakeSessionThread(string sessionKey, ThreadLaneKey lane)
    {
        string? staleToDelete = null;
        string? matched = null;
        lock (_stateGate)
        {
            if (_sessionThreads.Remove(sessionKey, out var entry))
            {
                if (entry.Lane == lane && !IsExpiredBatchSession(sessionKey, entry, Stopwatch.GetTimestamp()))
                    matched = entry.ThreadId;
                else
                    staleToDelete = entry.ThreadId;
            }
        }
        if (staleToDelete is not null)
            _ = DeleteThreadBestEffortAsync(staleToDelete);
        return matched;
    }

    private void ParkSessionThread(string sessionKey, ThreadLaneKey lane, string threadId)
    {
        var evicted = new List<string>();
        var now = Stopwatch.GetTimestamp();
        lock (_stateGate)
        {
            if (_sessionThreads.TryGetValue(sessionKey, out var previous) &&
                !string.Equals(previous.ThreadId, threadId, StringComparison.Ordinal))
                evicted.Add(previous.ThreadId);
            _sessionThreads[sessionKey] = new PooledSessionThread(threadId, lane, now);
            while (_sessionThreads.Count > MaxSessionThreads)
            {
                string? oldestKey = null;
                long oldestTs = long.MaxValue;
                foreach (var (key, entry) in _sessionThreads)
                {
                    if (key == sessionKey) continue;
                    if (entry.LastUsedTimestamp < oldestTs)
                    {
                        oldestTs = entry.LastUsedTimestamp;
                        oldestKey = key;
                    }
                }
                if (oldestKey is null) break;
                evicted.Add(_sessionThreads[oldestKey].ThreadId);
                _sessionThreads.Remove(oldestKey);
            }
        }
        foreach (var removedId in evicted)
            _ = DeleteThreadBestEffortAsync(removedId);
    }

    private string? TryPopWarmThread(ThreadLaneKey lane)
    {
        var expired = new List<string>();
        string? chosen = null;
        var now = Stopwatch.GetTimestamp();
        lock (_stateGate)
        {
            if (_idleLanes.TryGetValue(lane, out var stack))
            {
                while (stack.Count > 0)
                {
                    var candidate = stack.Pop();
                    if (Stopwatch.GetElapsedTime(candidate.LastUsedTimestamp, now) < WarmThreadTtl)
                    {
                        chosen = candidate.ThreadId;
                        break;
                    }
                    expired.Add(candidate.ThreadId);
                }
                if (stack.Count == 0) _idleLanes.Remove(lane);
            }
        }
        foreach (var staleId in expired)
            _ = DeleteThreadBestEffortAsync(staleId);
        return chosen;
    }

    private void ReturnWarmThread(ThreadLaneKey lane, string threadId)
    {
        var evicted = new List<string>();
        var now = Stopwatch.GetTimestamp();
        lock (_stateGate)
        {
            if (!_idleLanes.TryGetValue(lane, out var stack))
            {
                stack = new Stack<PooledThread>();
                _idleLanes[lane] = stack;
            }
            stack.Push(new PooledThread(threadId, now));
            TrimStackTail(stack, MaxIdleThreadsPerLane, evicted);
            while (CountTotalIdleLocked() > MaxTotalIdleThreads)
            {
                if (!TryEvictOldestIdleLocked(evicted)) break;
            }
        }
        foreach (var removedId in evicted)
            _ = DeleteThreadBestEffortAsync(removedId);
    }

    private static void TrimStackTail(Stack<PooledThread> stack, int maxCount, List<string> evicted)
    {
        if (stack.Count <= maxCount) return;
        // Stack enumerates LIFO (newest first); keep the newest maxCount items in the same LIFO order.
        var ordered = stack.ToArray();
        stack.Clear();
        for (var index = maxCount - 1; index >= 0; index--)
            stack.Push(ordered[index]);
        for (var index = maxCount; index < ordered.Length; index++)
            evicted.Add(ordered[index].ThreadId);
    }

    private int CountTotalIdleLocked()
    {
        var total = 0;
        foreach (var stack in _idleLanes.Values) total += stack.Count;
        return total;
    }

    private bool TryEvictOldestIdleLocked(List<string> evicted)
    {
        ThreadLaneKey? oldestLane = null;
        long oldestTimestamp = long.MaxValue;
        foreach (var (lane, stack) in _idleLanes)
        {
            if (stack.Count == 0) continue;
            var items = stack.ToArray();
            var tail = items[^1];
            if (tail.LastUsedTimestamp < oldestTimestamp)
            {
                oldestTimestamp = tail.LastUsedTimestamp;
                oldestLane = lane;
            }
        }
        if (oldestLane is not { } key) return false;
        var target = _idleLanes[key];
        var ordered = target.ToArray();
        evicted.Add(ordered[^1].ThreadId);
        target.Clear();
        for (var index = ordered.Length - 2; index >= 0; index--)
            target.Push(ordered[index]);
        if (target.Count == 0) _idleLanes.Remove(key);
        return true;
    }

    private async Task SweepIdleAsync()
    {
        if (Interlocked.Exchange(ref _sweepRunning, 1) != 0) return;
        try
        {
            var expired = new List<string>();
            var shouldStopServer = false;
            var now = Stopwatch.GetTimestamp();
            lock (_stateGate)
            {
                foreach (var key in _idleLanes.Keys.ToArray())
                {
                    var stack = _idleLanes[key];
                    var kept = new List<PooledThread>(stack.Count);
                    foreach (var entry in stack)
                    {
                        if (Stopwatch.GetElapsedTime(entry.LastUsedTimestamp, now) >= WarmThreadTtl)
                            expired.Add(entry.ThreadId);
                        else
                            kept.Add(entry);
                    }
                    stack.Clear();
                    for (var index = kept.Count - 1; index >= 0; index--)
                        stack.Push(kept[index]);
                    if (stack.Count == 0) _idleLanes.Remove(key);
                }

                // Batch threads can briefly outlive the answer so a manual review can reuse
                // the originals. Let that cache expire even when the button is never clicked.
                foreach (var entry in _sessionThreads.Where(pair => IsExpiredBatchSession(pair.Key, pair.Value, now)).ToArray())
                {
                    _sessionThreads.Remove(entry.Key);
                    expired.Add(entry.Value.ThreadId);
                }
                shouldStopServer = _process is { HasExited: false } &&
                    _inFlightCount == 0 &&
                    CountTotalIdleLocked() == 0 &&
                    _sessionThreads.Count == 0 &&
                    Stopwatch.GetElapsedTime(_lastActivityTimestamp, now) >= IdleServerShutdownDelay;
            }

            foreach (var staleId in expired)
                await DeleteThreadBestEffortAsync(staleId).ConfigureAwait(false);

            if (shouldStopServer)
            {
                await _lifecycleGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    bool stillIdle;
                    lock (_stateGate)
                        stillIdle = _inFlightCount == 0 && CountTotalIdleLocked() == 0 && _sessionThreads.Count == 0;
                    if (stillIdle)
                        await ShutdownLockedAsync().ConfigureAwait(false);
                }
                finally { _lifecycleGate.Release(); }
            }
        }
        catch { }
        finally { Interlocked.Exchange(ref _sweepRunning, 0); }
    }

    private async Task<JsonElement> SendRpcAsync(string method, object parameters, CancellationToken cancellationToken,
        Action? onWriteStarting = null)
    {
        var id = Interlocked.Increment(ref _nextRpcId);
        var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpcs[id] = pending;
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id,
                method,
                @params = parameters
            });
            await WriteLineAsync(payload, cancellationToken, onWriteStarting).ConfigureAwait(false);

            using var registration = cancellationToken.Register(
                static state => ((TaskCompletionSource<JsonElement>)state!).TrySetCanceled(), pending);
            return await pending.Task.ConfigureAwait(false);
        }
        finally
        {
            _pendingRpcs.TryRemove(id, out _);
        }
    }

    private Task SendNotificationAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method,
            @params = parameters
        });
        return WriteLineAsync(payload, cancellationToken);
    }

    private async Task WriteLineAsync(string jsonLine, CancellationToken cancellationToken, Action? onWriteStarting = null)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stdin = _stdin ?? throw new AppServerTransportException("Codex app-server stdin is not open.");
            cancellationToken.ThrowIfCancellationRequested();
            // A failed write or flush can already have delivered the request to app-server.
            onWriteStarting?.Invoke();
            await stdin.WriteLineAsync(jsonLine.AsMemory(), cancellationToken).ConfigureAwait(false);
            await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new AppServerTransportException("Failed to write to codex app-server.", error);
        }
        finally { _writeGate.Release(); }
    }

    private async Task ReadStdoutLoopAsync(Process process, StreamReader reader)
    {
        var line = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0)
            {
                for (var index = 0; index < read; index++)
                {
                    var ch = buffer[index];
                    if (ch == '\n')
                    {
                        DispatchRawLine(line.ToString());
                        line.Clear();
                    }
                    else
                    {
                        if (line.Length >= CodexCliAiClient.MaximumEventCharacters)
                            throw new AppServerTransportException("App-server emitted an oversized JSON-RPC line.");
                        line.Append(ch);
                    }
                }
            }
            if (line.Length > 0) DispatchRawLine(line.ToString());
        }
        catch (Exception error)
        {
            FailAllInFlight(new AppServerTransportException("Codex app-server stdout stream failed.", error));
        }
        finally
        {
            FailAllInFlight(new AppServerTransportException("Codex app-server exited unexpectedly."));
            // Drop in-memory idle pool references; keep tracked IDs on disk so the next connection deletes them.
            lock (_stateGate)
            {
                _idleLanes.Clear();
                _sessionThreads.Clear();
            }
            if (ReferenceEquals(_process, process))
            {
                _stdin = null;
                _executablePath = null;
                _workDirectory = null;
            }
        }
    }

    private void DispatchRawLine(string rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine)) return;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(rawLine, EventJsonOptions);
        }
        catch (JsonException)
        {
            return;
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            var hasId = root.TryGetProperty("id", out var idElement);
            var hasMethod = root.TryGetProperty("method", out var methodElement) &&
                methodElement.ValueKind == JsonValueKind.String;

            if (hasId && hasMethod)
            {
                HandleServerRequest(idElement.Clone(), methodElement.GetString()!, root);
                return;
            }
            if (hasId)
            {
                HandleRpcResponse(idElement, root);
                return;
            }
            if (hasMethod)
            {
                HandleNotification(methodElement.GetString()!, root, rawLine.Length);
            }
        }
    }

    private void HandleRpcResponse(JsonElement idElement, JsonElement root)
    {
        if (idElement.ValueKind != JsonValueKind.Number || !idElement.TryGetInt64(out var id)) return;
        if (!_pendingRpcs.TryRemove(id, out var pending)) return;

        if (root.TryGetProperty("error", out var errorElement) && errorElement.ValueKind == JsonValueKind.Object)
        {
            var message = OptionalText(errorElement, "message");
            var classified = ProviderQuotaDetails.CliError(errorElement, null, terminal: true);
            if (classified.Code is "authentication_failed" or "input_too_large" or "provider_rate_limited" or "provider_unavailable")
            {
                lock (_stateGate)
                {
                    if (classified.IsAccountQuota && classified.RetryAtUtc is null && _accountResetUtc > DateTimeOffset.UtcNow)
                        classified = new ProviderQuotaDetails(true, _accountResetUtc).Apply(classified);
                }
                pending.TrySetException(classified);
                return;
            }
            var errorCode = errorElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number &&
                code.TryGetInt32(out var parsedCode) ? parsedCode : (int?)null;
            pending.TrySetException(new AppServerTransportException(
                string.IsNullOrWhiteSpace(message) ? "JSON-RPC error from codex app-server." : message)
            {
                RpcErrorCode = errorCode
            });
            return;
        }

        if (root.TryGetProperty("result", out var resultElement))
            pending.TrySetResult(resultElement.Clone());
        else
            pending.TrySetResult(default);
    }

    private void HandleServerRequest(JsonElement idClone, string method, JsonElement root)
    {
        // Arior disables all host tools/approvals; reject any unexpected server-initiated request immediately so the
        // app-server never blocks, and abort any matching turn with unsupported_response.
        _ = SendRpcErrorReplyBestEffortAsync(idClone, -32601, "Method not supported.");
        if (root.TryGetProperty("params", out var parameters) &&
            OptionalText(parameters, "threadId") is { Length: > 0 } threadId &&
            _activeTurns.TryGetValue(threadId, out var session))
        {
            session.Fail(CodexCliAiClient.Error("unsupported_response"));
        }
    }

    private async Task SendRpcErrorReplyBestEffortAsync(JsonElement id, int code, string message)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id,
                error = new { code, message }
            });
            await WriteLineAsync(payload, CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
    }

    private void HandleNotification(string method, JsonElement root, int rawChars)
    {
        if (!root.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object) return;
        if (method == "account/rateLimits/updated" && parameters.TryGetProperty("rateLimits", out var limits) &&
            ProviderQuotaDetails.TryReadCodexAccountWindow(limits, DateTimeOffset.UtcNow, out var reset))
        {
            SetAccountReset(reset);
            return;
        }
        if (method == "account/updated")
        {
            SetAccountReset(null);
            return;
        }
        var threadId = OptionalText(parameters, "threadId");
        if (string.IsNullOrEmpty(threadId)) return;
        if (!_activeTurns.TryGetValue(threadId, out var session)) return;
        session.HandleNotification(method, parameters, rawChars);
    }

    private void SetAccountReset(DateTimeOffset? reset)
    {
        lock (_stateGate)
        {
            _accountResetUtc = reset;
            foreach (var active in _activeTurns.Values) active.SetAccountReset(reset);
        }
    }

    private void FailAllInFlight(Exception error)
    {
        foreach (var entry in _pendingRpcs)
            if (_pendingRpcs.TryRemove(entry.Key, out var pending))
                pending.TrySetException(error);
        foreach (var entry in _activeTurns)
            entry.Value.Fail(error);
    }

    private async Task ShutdownLockedAsync()
    {
        var idleToDelete = new List<string>();
        lock (_stateGate)
        {
            foreach (var stack in _idleLanes.Values)
                while (stack.Count > 0)
                    idleToDelete.Add(stack.Pop().ThreadId);
            _idleLanes.Clear();
            foreach (var entry in _sessionThreads.Values)
                idleToDelete.Add(entry.ThreadId);
            _sessionThreads.Clear();
        }

        if (_process is { HasExited: false })
        {
            foreach (var threadId in idleToDelete)
                await DeleteThreadBestEffortAsync(threadId).ConfigureAwait(false);
        }

        var process = _process;
        var stdin = _stdin;
        _process = null;
        _stdin = null;
        _executablePath = null;
        _workDirectory = null;

        if (stdin is not null)
        {
            try { stdin.Dispose(); } catch { }
        }
        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException) { }
            finally { process.Dispose(); }
        }
        if (_stdoutReaderTask is { } stdoutTask)
            try { await stdoutTask.ConfigureAwait(false); } catch { }
        if (_stderrDrainTask is { } stderrTask)
            try { await stderrTask.ConfigureAwait(false); } catch { }
        _stdoutReaderTask = null;
        _stderrDrainTask = null;
    }

    private async Task SweepOrphanedThreadsLockedAsync()
    {
        var persisted = LoadOrphanRegistry(_orphanRegistryPath);
        string[] toDelete;
        lock (_stateGate)
        {
            foreach (var id in persisted) _trackedThreadIds.Add(id);
            toDelete = _trackedThreadIds.ToArray();
        }
        if (toDelete.Length == 0) return;

        foreach (var threadId in toDelete)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await SendRpcAsync("thread/delete", new { threadId }, timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                // Thread may already have been deleted earlier; drop it from the registry once attempted on a live server.
            }
            UnregisterTrackedThread(threadId);
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            var process = _process;
            var stdin = _stdin;
            string[] ids;
            lock (_stateGate)
            {
                ids = _trackedThreadIds.ToArray();
                _idleLanes.Clear();
            }
            if (process is { HasExited: false } && stdin is not null && ids.Length > 0)
            {
                try
                {
                    foreach (var threadId in ids)
                    {
                        var id = Interlocked.Increment(ref _nextRpcId);
                        var payload = JsonSerializer.Serialize(new
                        {
                            jsonrpc = "2.0",
                            id,
                            method = "thread/delete",
                            @params = new { threadId }
                        });
                        stdin.WriteLine(payload);
                    }
                    stdin.Flush();
                    // Brief bounded pause so app-server processes the queued deletes before stdin closes.
                    Thread.Sleep(Math.Min(600, ids.Length * 120));
                    lock (_stateGate) _trackedThreadIds.Clear();
                    SaveOrphanRegistry(_orphanRegistryPath, []);
                }
                catch { }
            }
            try { stdin?.Dispose(); } catch { }
            if (process is { HasExited: false })
            {
                if (!process.WaitForExit(500))
                    try { process.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch { }
    }

    private void MarkTransportCooldown()
    {
        lock (_stateGate)
            _transportDisabledUntilTimestamp = Stopwatch.GetTimestamp() +
                (long)(TransportFailureCooldown.TotalSeconds * Stopwatch.Frequency);
    }

    private void RegisterTrackedThread(string threadId)
    {
        string[] snapshot;
        lock (_stateGate)
        {
            if (!_trackedThreadIds.Add(threadId)) return;
            snapshot = _trackedThreadIds.ToArray();
        }
        SaveOrphanRegistry(_orphanRegistryPath, snapshot);
    }

    private void UnregisterTrackedThread(string threadId)
    {
        string[] snapshot;
        lock (_stateGate)
        {
            if (!_trackedThreadIds.Remove(threadId)) return;
            snapshot = _trackedThreadIds.ToArray();
        }
        SaveOrphanRegistry(_orphanRegistryPath, snapshot);
    }

    internal static string[] LoadOrphanRegistry(string path)
    {
        try
        {
            if (!File.Exists(path)) return [];
            var json = File.ReadAllText(path, CodexCliAiClient.Utf8);
            var ids = JsonSerializer.Deserialize<string[]>(json);
            return ids is { Length: > 0 }
                ? ids.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray()
                : [];
        }
        catch { return []; }
    }

    internal static void SaveOrphanRegistry(string path, IReadOnlyCollection<string> threadIds)
    {
        try
        {
            var isManaged = path.StartsWith(CliProxyRuntimePolicy.Root, StringComparison.OrdinalIgnoreCase);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
                if (isManaged) CliProxyRuntimePolicy.AssertManagedPath(directory);
            }
            if (threadIds.Count == 0)
            {
                if (File.Exists(path))
                {
                    if (isManaged) CliProxyRuntimePolicy.AssertManagedPath(path);
                    File.Delete(path);
                }
                return;
            }
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(threadIds), CodexCliAiClient.Utf8);
            if (isManaged) CliProxyRuntimePolicy.AssertManagedPath(temp);
            File.Move(temp, path, overwrite: true);
            if (isManaged) CliProxyRuntimePolicy.AssertManagedPath(path);
        }
        catch { }
    }

    private static async Task DrainStderrAsync(TextReader reader)
    {
        var buffer = new char[4096];
        try
        {
            while (await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) != 0) { }
        }
        catch { }
    }

    private static string? OptionalText(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private readonly record struct ThreadLaneKey(string ModelId, bool DetailedAnswer, int? ConfiguredContextWindow);

    private readonly record struct PooledThread(string ThreadId, long LastUsedTimestamp);

    private readonly record struct PooledSessionThread(string ThreadId, ThreadLaneKey Lane, long LastUsedTimestamp);

    internal sealed class AppServerTransportException(string message, Exception? inner = null)
        : Exception(message, inner)
    {
        internal int? RpcErrorCode { get; init; }
        internal bool TurnMayHaveBeenSubmitted { get; init; }
        internal AiTokenUsage? Usage { get; init; }
    }

    /// <summary>
    /// Stateful per-turn notification validator and accumulator for <c>codex app-server</c> v2 JSON-RPC events.
    /// Enforces the exact same tool/item security policy, token usage parsing, and error classification as
    /// <see cref="CodexCliAiClient"/>'s <c>exec --json</c> parser.
    /// </summary>
    internal sealed class TurnSession(IProgress<AiStreamingProgress>? progress)
    {
        private readonly Lock _gate = new();
        private readonly TaskCompletionSource<AiCompletion> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly StringBuilder _streamingDraft = new();
        private string? _activeAgentItemId;
        private string? _finalText;
        private LocalAiException? _streamError;
        private DateTimeOffset? _accountReset;
        private AiTokenUsage? _usage;
        private bool _invalidUsage;
        private long _receivedEventChars;
        private bool _turnWriteStarted;
        private bool _settled;

        public Task<AiCompletion> WaitAsync(CancellationToken cancellationToken) =>
            _completion.Task.WaitAsync(cancellationToken);

        internal void MarkTurnWriteStarted()
        {
            lock (_gate) _turnWriteStarted = true;
        }

        internal bool TryResetAfterSchemaRejection(AppServerTransportException error)
        {
            lock (_gate)
            {
                if (error.RpcErrorCode != -32602 || !IsOutputSchemaRejection(error.Message) ||
                    _settled || _receivedEventChars != 0)
                    return false;
                _turnWriteStarted = false;
                return true;
            }
        }

        internal AppServerTransportException ClassifyTransportFailure(AppServerTransportException error)
        {
            lock (_gate)
            {
                if (!_turnWriteStarted && _receivedEventChars == 0) return error;
                return new AppServerTransportException(error.Message, error)
                {
                    TurnMayHaveBeenSubmitted = true,
                    Usage = _usage
                };
            }
        }

        public void SetAccountReset(DateTimeOffset? reset)
        {
            lock (_gate) _accountReset = reset;
        }

        public void Fail(Exception error)
        {
            lock (_gate)
            {
                if (_settled) return;
                _settled = true;
            }
            _completion.TrySetException(error);
        }

        public void HandleNotification(string method, JsonElement parameters, int rawChars = 0)
        {
            AiStreamingProgress? progressUpdate = null;
            AiCompletion? completedResult = null;
            Exception? failure = null;

            lock (_gate)
            {
                if (_settled) return;
                _receivedEventChars += Math.Max(1, rawChars);
                if (_receivedEventChars > CodexCliAiClient.MaximumEventStreamCharacters)
                {
                    _settled = true;
                    failure = CodexCliAiClient.Error("response_too_large");
                }
                else
                {
                    try
                    {
                        switch (method)
                        {
                            case "item/commandExecution/outputDelta":
                            case "item/commandExecution/terminalInteraction":
                            case "item/fileChange/outputDelta":
                            case "item/fileChange/patchUpdated":
                            case "item/mcpToolCall/progress":
                                _settled = true;
                                failure = CodexCliAiClient.Error("unsupported_response");
                                break;

                            case "item/agentMessage/delta":
                                var delta = OptionalText(parameters, "delta");
                                if (!string.IsNullOrEmpty(delta))
                                {
                                    var itemId = OptionalText(parameters, "itemId");
                                    if (itemId is not null && !string.Equals(_activeAgentItemId, itemId, StringComparison.Ordinal))
                                    {
                                        _activeAgentItemId = itemId;
                                        _streamingDraft.Clear();
                                    }
                                    _streamingDraft.Append(delta);
                                    if (_streamingDraft.Length * 4L > LocalAiClient.MaximumResponseBytes &&
                                        CodexCliAiClient.Utf8.GetByteCount(_streamingDraft.ToString()) > LocalAiClient.MaximumResponseBytes)
                                    {
                                        _settled = true;
                                        failure = CodexCliAiClient.Error("response_too_large");
                                    }
                                    else if (progress is not null)
                                    {
                                        var draft = _streamingDraft.ToString();
                                        progressUpdate = new AiStreamingProgress(draft.Length, draft);
                                    }
                                }
                                break;

                            case "item/reasoning/summaryTextDelta":
                            case "item/reasoning/textDelta":
                                if (progress is ModelActivityHub.IMonitorStreamingProgress)
                                {
                                    var rDelta = OptionalText(parameters, "delta");
                                    if (!string.IsNullOrEmpty(rDelta))
                                        progressUpdate = new AiStreamingProgress(0, string.Empty)
                                        {
                                            Stage = "模型正在思考",
                                            ReasoningDelta = rDelta,
                                            IsMonitorOnly = true
                                        };
                                }
                                break;

                            case "item/started":
                            case "item/completed":
                                if (!parameters.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
                                {
                                    _settled = true;
                                    failure = CodexCliAiClient.Error("invalid_response");
                                    break;
                                }
                                var itemType = OptionalText(item, "type");
                                if (!IsAllowedItemType(itemType))
                                {
                                    _settled = true;
                                    failure = CodexCliAiClient.Error("unsupported_response");
                                    break;
                                }
                                if (method == "item/started" && string.Equals(itemType, "reasoning", StringComparison.Ordinal) &&
                                    progress is ModelActivityHub.IMonitorStreamingProgress)
                                {
                                    progressUpdate = new AiStreamingProgress(0, string.Empty)
                                    {
                                        Stage = "模型正在思考",
                                        IsMonitorOnly = true
                                    };
                                }
                                if (method == "item/completed" && IsAgentMessageType(itemType))
                                {
                                    _finalText = OptionalText(item, "text");
                                    _activeAgentItemId = null;
                                    _streamingDraft.Clear();
                                }
                                break;

                            case "thread/tokenUsage/updated":
                                if (TryReadTokenUsage(parameters, out var parsedUsage))
                                    _usage = parsedUsage;
                                else
                                    _invalidUsage = true;
                                break;

                            case "error":
                                var errorNode = parameters.TryGetProperty("error", out var errObj) ? errObj : parameters;
                                _streamError = ProviderQuotaDetails.CliError(errorNode, _streamError, terminal: false);
                                break;

                            case "turn/completed":
                                (completedResult, failure) = CompleteTurnLocked(parameters);
                                _settled = true;
                                break;
                        }
                    }
                    catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
                    {
                        _settled = true;
                        failure = CodexCliAiClient.Error("invalid_response");
                    }
                }
            }

            if (progressUpdate is not null) progress?.Report(progressUpdate);
            if (failure is not null) _completion.TrySetException(failure);
            else if (completedResult is not null) _completion.TrySetResult(completedResult);
        }

        private (AiCompletion? Result, Exception? Failure) CompleteTurnLocked(JsonElement parameters)
        {
            if (!parameters.TryGetProperty("turn", out var turn) || turn.ValueKind != JsonValueKind.Object)
                return (null, CodexCliAiClient.Error("invalid_response"));

            var status = OptionalText(turn, "status");
            if (string.Equals(status, "failed", StringComparison.Ordinal))
            {
                turn.TryGetProperty("error", out var failureObj);
                var failure = ProviderQuotaDetails.CliError(failureObj, _streamError, terminal: true);
                if (failure.IsAccountQuota && failure.RetryAtUtc is null && _accountReset > DateTimeOffset.UtcNow)
                    failure = new ProviderQuotaDetails(true, _accountReset).Apply(failure);
                return (null, failure);
            }
            if (string.Equals(status, "interrupted", StringComparison.Ordinal))
                return (null, new OperationCanceledException("Codex turn was interrupted."));
            if (!string.Equals(status, "completed", StringComparison.Ordinal))
                return (null, CodexCliAiClient.Error("invalid_response"));

            // Validate any items attached directly to turn.items and recover final text if no separate item/completed fired.
            if (turn.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                string? fallbackText = null;
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        return (null, CodexCliAiClient.Error("invalid_response"));
                    var itemType = OptionalText(item, "type");
                    if (!IsAllowedItemType(itemType))
                        return (null, CodexCliAiClient.Error("unsupported_response"));
                    if (IsAgentMessageType(itemType))
                        fallbackText = OptionalText(item, "text");
                }
                if (string.IsNullOrWhiteSpace(_finalText) && !string.IsNullOrWhiteSpace(fallbackText))
                    _finalText = fallbackText;
            }

            if (string.IsNullOrWhiteSpace(_finalText))
                return (null, CodexCliAiClient.Error("empty_response"));
            if (CodexCliAiClient.Utf8.GetByteCount(_finalText) > LocalAiClient.MaximumResponseBytes)
                return (null, CodexCliAiClient.Error("response_too_large"));

            return (new AiCompletion(_finalText, AiCompletionStatus.Completed, "stop")
            {
                Usage = _invalidUsage ? null : _usage,
                HasInvalidTokenUsage = _invalidUsage
            }, null);
        }

        private static bool IsAllowedItemType(string? itemType) =>
            itemType is "agentMessage" or "agent_message" or "reasoning" or "userMessage" or "user_message";

        private static bool IsAgentMessageType(string? itemType) =>
            itemType is "agentMessage" or "agent_message";

        private static bool TryReadTokenUsage(JsonElement parameters, out AiTokenUsage? usage)
        {
            usage = null;
            if (!AiTokenUsage.Single(parameters, "tokenUsage", out var tokenUsage) || tokenUsage.ValueKind != JsonValueKind.Object)
                return false;
            if (!AiTokenUsage.Single(tokenUsage, "last", out var last) || last.ValueKind != JsonValueKind.Object)
                return false;
            if (!AiTokenUsage.Count(last, "inputTokens", out var input) || !AiTokenUsage.Count(last, "outputTokens", out var output) ||
                (last.TryGetProperty("totalTokens", out _) &&
                    (!AiTokenUsage.Count(last, "totalTokens", out var total) || total != input + output)))
                return false;
            var cached = AiTokenUsage.Count(last, "cachedInputTokens", out var reported) && reported <= input
                ? (long?)reported
                : null;
            usage = new AiTokenUsage(input, output, input + output)
            {
                CachedInputTokens = cached,
                CachedInputReportedRequests = cached.HasValue ? 1 : 0
            };
            return true;
        }
    }
}
