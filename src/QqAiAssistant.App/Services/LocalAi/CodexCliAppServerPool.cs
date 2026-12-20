using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Runs Arior requests in ephemeral <c>codex app-server</c> threads. Only matching append-only sessions
/// reuse a live thread. Transport failures identify whether the turn may already have been submitted.
/// </summary>
internal sealed class CodexCliAppServerPool
{
    internal static readonly CodexCliAppServerPool Shared = new();

    private const int MaxSessionThreads = 4;
    private const string OrphanRegistryFileName = "codex-cache-threads.json";
    private static readonly TimeSpan BatchSessionTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ScopeSessionTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan IdleServerShutdownDelay = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CancelledStartGrace = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan TransportFailureCooldown = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CleanupRpcTimeout = TimeSpan.FromSeconds(2);
    private static readonly JsonDocumentOptions EventJsonOptions = new() { MaxDepth = 24 };

    private readonly string _orphanRegistryPath;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Lock _stateGate = new();
    private readonly IdlePoolState _idle = new(Stopwatch.GetTimestamp());
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pendingRpcs = new();
    private readonly ConcurrentDictionary<string, TurnSession> _activeTurns = new(StringComparer.Ordinal);
    private readonly Timer _idleSweepTimer;

    private Process? _process;
    private ChildProcessJob? _processJob;
    private DateTimeOffset? _accountResetUtc;
    private StreamWriter? _stdin;
    private string? _executablePath;
    private string? _workDirectory;
    private Task? _stdoutReaderTask;
    private Task? _stderrDrainTask;
    private long _nextRpcId;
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
            "-c", "thread_unload_delay_secs=0",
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
        Action<string>? onContinuationDispatch = null, Action? onBatchDispatch = null,
        Action<AiTokenUsage?>? onUsage = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsTemporarilyDisabled)
            throw new AppServerTransportException("App-server pool is in transport cooldown.");

        StartOperation();
        try
        {
            await EnsureConnectedAsync(executablePath, workDirectory, cancellationToken).ConfigureAwait(false);
            return await CompleteConnectedTurnAsync(workDirectory, turn, imagePaths, progress, cancellationToken,
                onContinuationDispatch, onBatchDispatch, onUsage).ConfigureAwait(false);
        }
        catch (AppServerTransportException)
        {
            MarkTransportCooldown();
            _ = ShutdownAsync();
            throw;
        }
        finally
        {
            FinishOperation();
        }
    }

    private async Task<AiCompletion> CompleteConnectedTurnAsync(string workDirectory,
        CodexCliAiClient.PreparedTurn turn, IReadOnlyList<string>? imagePaths,
        IProgress<AiStreamingProgress>? progress, CancellationToken cancellationToken,
        Action<string>? onContinuationDispatch, Action? onBatchDispatch, Action<AiTokenUsage?>? onUsage)
    {
        var process = _process ?? throw new AppServerTransportException("Codex app-server is not connected.");
        var lane = new ThreadLaneKey(turn.ModelId, turn.DetailedAnswer, turn.Context.ConfiguredWindow);
        var outputSchema = turn.OutputSchema is { JsonObjectOnly: false } spec ? spec.ParseSchemaElement() : (JsonElement?)null;
        var threadId = turn.AppendSessionKey is { Length: > 0 } sessionKey && !string.IsNullOrEmpty(turn.ContinuationPrompt)
            ? TryTakeSessionThread(sessionKey, lane, process) : null;
        var useContinuation = threadId is not null;
        threadId ??= await StartThreadAsync(process, workDirectory, lane, cancellationToken).ConfigureAwait(false);

        var session = new TurnSession(progress, awaitTurnId: useContinuation, caller: cancellationToken);
        if (!_activeTurns.TryAdd(threadId, session))
        {
            throw new AppServerTransportException("Duplicate active turn on pooled thread.");
        }

        string? turnId = null;
        var completed = false;
        var promptToSend = useContinuation ? turn.ContinuationPrompt! : turn.Prompt;
        void OnTurnWriteStarting()
        {
            onBatchDispatch?.Invoke();
            if (useContinuation) onContinuationDispatch?.Invoke(promptToSend);
            session.MarkTurnWriteStarted();
        }
        lock (_stateGate) session.SetAccountReset(_accountResetUtc);
        try
        {
            try
            {
                turnId = await StartTurnAsync(process, threadId, promptToSend, turn.Effort, imagePaths, outputSchema,
                    OnTurnWriteStarting, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (AppServerTransportException error) when (outputSchema is not null &&
                !cancellationToken.IsCancellationRequested &&
                session.TryResetAfterSchemaRejection(error))
            {
                // Invalid params rejected the start itself, before any turn was reported.
                turnId = await StartTurnAsync(process, threadId, promptToSend, turn.Effort, imagePaths, null,
                    OnTurnWriteStarting, cancellationToken)
                    .ConfigureAwait(false);
            }

            session.ConfirmTurn(turnId);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CodexCliAiClient.TurnTimeout);
            AiCompletion completion;
            try
            {
                completion = await session.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw CodexCliAiClient.Error("timeout");
            }

            cancellationToken.ThrowIfCancellationRequested();
            completed = true;
            return completion;
        }
        catch (AppServerTransportException error)
        {
            var failure = session.ClassifyTransportFailure(error);
            if (!ReferenceEquals(error, failure)) throw failure;
            throw;
        }
        finally
        {
            if (!completed && !session.HasTerminalEvent)
                await InterruptTurnBestEffortAsync(process, threadId, turnId ?? session.StartedTurnId).ConfigureAwait(false);
            _activeTurns.TryRemove(threadId, out _);
            onUsage?.Invoke(session.ReportedUsage);
            // Publish a reusable thread only after its previous turn has left the active registry.
            if (!completed || !turn.KeepSessionThreadAlive || turn.AppendSessionKey is not { Length: > 0 } parkKey ||
                !ParkSessionThread(parkKey, lane, threadId, process, cancellationToken))
                await UnsubscribeThreadBestEffortAsync(threadId, process).ConfigureAwait(false);
        }
    }

    internal async Task CloseSessionAsync(string? sessionKey)
    {
        if (string.IsNullOrWhiteSpace(sessionKey)) return;
        string? threadId;
        Process? process;
        lock (_stateGate)
        {
            threadId = _idle.RemoveSession(sessionKey);
            process = _process;
        }
        if (threadId is not null)
            await UnsubscribeThreadBestEffortAsync(threadId, process).ConfigureAwait(false);
    }

    internal async Task CloseAllSessionsAsync()
    {
        string[] toRelease;
        Process? process;
        lock (_stateGate)
        {
            toRelease = _idle.DrainSessions();
            process = _process;
        }
        foreach (var threadId in toRelease)
            await UnsubscribeThreadBestEffortAsync(threadId, process).ConfigureAwait(false);
    }

    internal async Task<string?> TryReadAccountStampAsync(string executablePath, string workDirectory, CancellationToken token)
    {
        if (IsTemporarilyDisabled) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(RpcTimeout);
        StartOperation();
        try
        {
            await EnsureConnectedAsync(executablePath, workDirectory, timeout.Token).ConfigureAwait(false);
            var result = await SendRpcAsync("account/read", new { refreshToken = false }, timeout.Token).ConfigureAwait(false);
            return AccountStamp(result);
        }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
        finally { FinishOperation(); }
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
        StartOperation();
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
        finally { FinishOperation(); }
    }

    private void StartOperation()
    {
        lock (_stateGate) _idle.StartOperation();
    }

    private void FinishOperation()
    {
        lock (_stateGate) _idle.FinishOperation(Stopwatch.GetTimestamp());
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
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsRunningFor(executablePath, workDirectory)) return;
            await ShutdownLockedAsync().ConfigureAwait(false);

            var start = CodexCliAiClient.CreateProcessInfo(executablePath, workDirectory, BuildAppServerArguments());
            var process = new Process { StartInfo = start };
            ChildProcessJob? processJob = null;
            try
            {
                if (!process.Start()) throw new AppServerTransportException("Failed to start codex app-server.");
                processJob = ChildProcessJob.TryAttach(process);
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            {
                processJob?.Dispose();
                process.Dispose();
                MarkTransportCooldown();
                throw new AppServerTransportException("Failed to start codex app-server.", error);
            }

            lock (_stateGate)
            {
                _accountResetUtc = null;
                _process = process;
                _processJob = processJob;
                _stdin = process.StandardInput;
                _executablePath = executablePath;
                _workDirectory = workDirectory;
            }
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

            // Only earlier releases recorded persistent thread IDs for cleanup.
            await SweepOrphanedThreadsLockedAsync().ConfigureAwait(false);
        }
        finally { _lifecycleGate.Release(); }
    }

    private bool IsRunningFor(string executablePath, string workDirectory)
    {
        var process = _process;
        return process is not null && !process.HasExited && _stdin is not null &&
            string.Equals(_executablePath, executablePath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_workDirectory, workDirectory, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> StartThreadAsync(Process process, string workDirectory, ThreadLaneKey lane,
        CancellationToken cancellationToken)
    {
        var parameters = BuildThreadStartParameters(workDirectory, lane.ModelId, lane.DetailedAnswer,
            lane.ConfiguredContextWindow);
        using var rpcTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        rpcTimeout.CancelAfter(RpcTimeout);
        JsonElement result;
        try
        {
            result = await SendRpcAsync("thread/start", parameters, rpcTimeout.Token, expectedProcess: process).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AppServerTransportException("Codex app-server thread/start RPC timed out.", error);
        }
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("thread", out var thread) ||
            OptionalText(thread, "id") is not { Length: > 0 } threadId)
            throw new AppServerTransportException("thread/start returned no thread.id.");

        if (!IsConfirmedEphemeralThread(thread))
        {
            // A server that ignored the requested flag must never receive the prompt on this thread.
            await DeleteLegacyThreadBestEffortAsync(threadId, CleanupRpcTimeout, process).ConfigureAwait(false);
            throw new AppServerTransportException("Codex app-server did not confirm an ephemeral thread.");
        }
        return threadId;
    }

    internal static bool IsConfirmedEphemeralThread(JsonElement thread) =>
        thread.ValueKind == JsonValueKind.Object &&
        thread.TryGetProperty("ephemeral", out var ephemeral) && ephemeral.ValueKind == JsonValueKind.True &&
        thread.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.Null;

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
            ["ephemeral"] = true,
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

    private async Task<string> StartTurnAsync(Process process, string threadId, string prompt, string effort,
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

        using var rpcTimeout = new CancellationTokenSource(RpcTimeout);
        JsonElement result;
        try
        {
            result = await SendRpcAsync("turn/start", parameters, rpcTimeout.Token, onWriteStarting, process,
                turnStartCaller: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AppServerTransportException("Codex app-server turn/start RPC timed out.", error);
        }

        return ReadStartedTurnId(result, cancellationToken);
    }

    internal static string ReadStartedTurnId(JsonElement result, CancellationToken cancellationToken)
    {
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("turn", out var turn) &&
            turn.ValueKind == JsonValueKind.Object &&
            turn.TryGetProperty("id", out var idElement) &&
            idElement.ValueKind == JsonValueKind.String && idElement.GetString() is { Length: > 0 } turnId &&
            !string.IsNullOrWhiteSpace(turnId))
            return turnId;
        cancellationToken.ThrowIfCancellationRequested();
        throw new AppServerTransportException("turn/start returned no turn.id.");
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

    private async Task InterruptTurnBestEffortAsync(Process process, string threadId, string? turnId)
    {
        if (string.IsNullOrWhiteSpace(turnId)) return;
        try
        {
            using var timeout = new CancellationTokenSource(CleanupRpcTimeout);
            await SendRpcAsync("turn/interrupt", new { threadId, turnId }, timeout.Token, expectedProcess: process)
                .ConfigureAwait(false);
        }
        catch { }
    }

    private async Task UnsubscribeThreadBestEffortAsync(string threadId, Process? process)
    {
        if (process is null) return;
        try
        {
            // Only the released thread becomes eligible for immediate unload on this private server.
            using var timeout = new CancellationTokenSource(CleanupRpcTimeout);
            await SendRpcAsync("thread/unsubscribe", new { threadId }, timeout.Token, expectedProcess: process)
                .ConfigureAwait(false);
        }
        catch { }
    }

    private string? TryTakeSessionThread(string sessionKey, ThreadLaneKey lane, Process process)
    {
        string? staleToRelease;
        string? matched;
        lock (_stateGate)
        {
            if (!ReferenceEquals(_process, process)) return null;
            matched = _idle.TakeSession(sessionKey, lane, Stopwatch.GetTimestamp(), out staleToRelease);
        }
        if (staleToRelease is not null)
            _ = UnsubscribeThreadBestEffortAsync(staleToRelease, process);
        return matched;
    }

    private bool ParkSessionThread(string sessionKey, ThreadLaneKey lane, string threadId, Process process,
        CancellationToken cancellationToken)
    {
        List<string> evicted;
        lock (_stateGate)
        {
            if (cancellationToken.IsCancellationRequested || !ReferenceEquals(_process, process) || _stdin is null)
                return false;
            evicted = _idle.ParkSession(sessionKey, lane, threadId, Stopwatch.GetTimestamp());
        }
        foreach (var removedId in evicted)
            _ = UnsubscribeThreadBestEffortAsync(removedId, process);
        return true;
    }

    private async Task SweepIdleAsync()
    {
        if (Interlocked.Exchange(ref _sweepRunning, 1) != 0) return;
        try
        {
            List<string> expired;
            bool shouldStopServer;
            Process? process;
            lock (_stateGate)
            {
                var now = Stopwatch.GetTimestamp();
                expired = _idle.RemoveExpiredSessions(now);
                shouldStopServer = ShouldStopIdleServer(now);
                process = _process;
            }

            foreach (var staleId in expired)
                await UnsubscribeThreadBestEffortAsync(staleId, process).ConfigureAwait(false);

            if (shouldStopServer)
            {
                await _lifecycleGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    bool stillIdle;
                    lock (_stateGate) stillIdle = ShouldStopIdleServer(Stopwatch.GetTimestamp());
                    if (stillIdle)
                        await ShutdownLockedAsync().ConfigureAwait(false);
                }
                finally { _lifecycleGate.Release(); }
            }
        }
        catch { }
        finally { Interlocked.Exchange(ref _sweepRunning, 0); }
    }

    private bool ShouldStopIdleServer(long now) =>
        _process is not null && _pendingRpcs.IsEmpty && _idle.CanStopServer(now);

    private async Task<JsonElement> SendRpcAsync(string method, object parameters, CancellationToken cancellationToken,
        Action? onWriteStarting = null, Process? expectedProcess = null, CancellationToken? turnStartCaller = null)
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
            using var writeCancellation = turnStartCaller is { } caller
                ? CancellationTokenSource.CreateLinkedTokenSource(caller, cancellationToken) : null;
            await WriteLineAsync(payload, writeCancellation?.Token ?? cancellationToken, onWriteStarting, expectedProcess)
                .ConfigureAwait(false);
            if (turnStartCaller is { } startCaller)
                return await WaitForWrittenTurnStartAsync(pending.Task, startCaller, cancellationToken).ConfigureAwait(false);

            using var registration = cancellationToken.Register(
                static state => ((TaskCompletionSource<JsonElement>)state!).TrySetCanceled(), pending);
            return await pending.Task.ConfigureAwait(false);
        }
        finally
        {
            _pendingRpcs.TryRemove(id, out _);
        }
    }

    internal static async Task<JsonElement> WaitForWrittenTurnStartAsync(Task<JsonElement> pending,
        CancellationToken caller, CancellationToken rpcDeadline)
    {
        // Only a flushed turn/start gets a short chance to identify the turn for cleanup.
        // The write gate is free and the original RPC deadline still applies.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(rpcDeadline);
        using var registration = caller.Register(static state =>
            ((CancellationTokenSource)state!).CancelAfter(CancelledStartGrace), limit);
        try { return await pending.WaitAsync(limit.Token).ConfigureAwait(false); }
        catch (Exception error) when (caller.IsCancellationRequested &&
            error is OperationCanceledException or AppServerTransportException or LocalAiException)
        {
            throw new OperationCanceledException(caller);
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

    private async Task WriteLineAsync(string jsonLine, CancellationToken cancellationToken,
        Action? onWriteStarting = null, Process? expectedProcess = null)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            StreamWriter stdin;
            lock (_stateGate)
            {
                if (expectedProcess is not null && !ReferenceEquals(_process, expectedProcess))
                    throw new AppServerTransportException("Codex app-server process has changed.");
                stdin = _stdin ?? throw new AppServerTransportException("Codex app-server stdin is not open.");
            }
            await WriteRpcLineAsync(stdin, jsonLine, cancellationToken, onWriteStarting).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }
    }

    internal static async Task WriteRpcLineAsync(StreamWriter stdin, string jsonLine, CancellationToken cancellationToken,
        Action? onWriteStarting)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Scope checks can throw InvalidOperationException. Only a failed pipe write should disable the pool.
        onWriteStarting?.Invoke();
        try
        {
            await stdin.WriteLineAsync(jsonLine.AsMemory(), cancellationToken).ConfigureAwait(false);
            await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new AppServerTransportException("Failed to write to codex app-server.", error);
        }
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
            lock (_stateGate)
            {
                if (ReferenceEquals(_process, process))
                {
                    _idle.ClearSessions();
                    _stdin = null;
                    _executablePath = null;
                    _workDirectory = null;
                }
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
        Process? process;
        ChildProcessJob? processJob;
        StreamWriter? stdin;
        lock (_stateGate)
        {
            _idle.ClearSessions();
            process = _process;
            processJob = _processJob;
            stdin = _stdin;
            _process = null;
            _processJob = null;
            _stdin = null;
            _executablePath = null;
            _workDirectory = null;
        }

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
            finally
            {
                try { processJob?.Dispose(); } catch { }
                process.Dispose();
            }
        }
        else
        {
            try { processJob?.Dispose(); } catch { }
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
        if (persisted.Length == 0) return;

        foreach (var threadId in persisted)
            await DeleteLegacyThreadBestEffortAsync(threadId, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        SaveOrphanRegistry(_orphanRegistryPath, []);
    }

    private async Task DeleteLegacyThreadBestEffortAsync(string threadId, TimeSpan timeout, Process? process = null)
    {
        try
        {
            using var deadline = new CancellationTokenSource(timeout);
            await SendRpcAsync("thread/delete", new { threadId }, deadline.Token, expectedProcess: process).ConfigureAwait(false);
        }
        catch { }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            var process = _process;
            var processJob = _processJob;
            var stdin = _stdin;
            try { stdin?.Dispose(); } catch { }
            if (process is { HasExited: false })
            {
                if (!process.WaitForExit(500))
                    try { process.Kill(entireProcessTree: true); } catch { }
            }
            try { processJob?.Dispose(); } catch { }
        }
        catch { }
    }

    private void MarkTransportCooldown()
    {
        lock (_stateGate)
            _transportDisabledUntilTimestamp = Stopwatch.GetTimestamp() +
                (long)(TransportFailureCooldown.TotalSeconds * Stopwatch.Frequency);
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

    internal readonly record struct ThreadLaneKey(string ModelId, bool DetailedAnswer, int? ConfiguredContextWindow);

    // All accesses from the pool hold _stateGate. Checked-out threads are never stored here.
    internal sealed class IdlePoolState(long lastActivityTimestamp)
    {
        private readonly Dictionary<string, ParkedSession> _sessions = new(StringComparer.Ordinal);
        private long _lastActivityTimestamp = lastActivityTimestamp;
        private int _inFlightCount;

        internal void StartOperation() => _inFlightCount++;

        internal void FinishOperation(long now)
        {
            _inFlightCount--;
            _lastActivityTimestamp = now;
        }

        internal bool CanStopServer(long now) => _inFlightCount == 0 && _sessions.Count == 0 &&
            Stopwatch.GetElapsedTime(_lastActivityTimestamp, now) >= IdleServerShutdownDelay;

        internal string? TakeSession(string key, ThreadLaneKey lane, long now, out string? staleThreadId)
        {
            staleThreadId = null;
            if (!_sessions.Remove(key, out var session)) return null;
            if (session.Lane == lane && !IsExpired(key, session, now)) return session.ThreadId;
            staleThreadId = session.ThreadId;
            return null;
        }

        internal List<string> ParkSession(string key, ThreadLaneKey lane, string threadId, long now)
        {
            var previous = RemoveSession(key);
            var toRelease = RemoveExpiredSessions(now);
            if (previous is not null && previous != threadId)
                toRelease.Add(previous);
            _sessions[key] = new ParkedSession(threadId, lane, now);
            if (_sessions.Count > MaxSessionThreads)
            {
                // Keep the interactive scope warm when short-lived review batches fill the pool.
                // When every peer is a scope, the existing capacity bound still applies.
                var oldest = _sessions.Where(entry => entry.Key != key).MinBy(entry =>
                    (IsScope(entry.Key), entry.Value.LastUsedTimestamp));
                _sessions.Remove(oldest.Key);
                toRelease.Add(oldest.Value.ThreadId);
            }
            return toRelease;
        }

        internal string? RemoveSession(string key) => _sessions.Remove(key, out var session) ? session.ThreadId : null;

        internal string[] DrainSessions()
        {
            var threads = _sessions.Values.Select(entry => entry.ThreadId).ToArray();
            ClearSessions();
            return threads;
        }

        internal void ClearSessions() => _sessions.Clear();

        internal List<string> RemoveExpiredSessions(long now)
        {
            var expiredThreads = new List<string>();
            foreach (var entry in _sessions.Where(pair => IsExpired(pair.Key, pair.Value, now)).ToArray())
            {
                _sessions.Remove(entry.Key);
                expiredThreads.Add(entry.Value.ThreadId);
            }
            return expiredThreads;
        }

        private static bool IsExpired(string key, ParkedSession session, long now)
        {
            var idle = Stopwatch.GetElapsedTime(session.LastUsedTimestamp, now);
            return IsScope(key) ? idle >= ScopeSessionTtl :
                key.StartsWith("batch:", StringComparison.Ordinal) && idle >= BatchSessionTtl;
        }

        private static bool IsScope(string key) => key.StartsWith("scope:", StringComparison.Ordinal);

        private readonly record struct ParkedSession(string ThreadId, ThreadLaneKey Lane, long LastUsedTimestamp);
    }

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
    internal sealed class TurnSession(IProgress<AiStreamingProgress>? progress, bool awaitTurnId = false,
        CancellationToken caller = default)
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
        private bool _hasTerminalEvent;
        private string? _turnId;
        private readonly bool _reusedThread = awaitTurnId;
        private Queue<(string Method, JsonElement Parameters)>? _earlyEvents = awaitTurnId ? new() : null;
        private AppServerTransportException? _earlyTransportFailure;

        internal string? StartedTurnId { get { lock (_gate) return _turnId; } }
        internal bool HasTerminalEvent { get { lock (_gate) return _hasTerminalEvent; } }
        internal AiTokenUsage? ReportedUsage { get { lock (_gate) return _invalidUsage ? null : _usage; } }

        // The stdout reader can receive notifications before the turn/start continuation runs.
        // For a reused thread, wait for the RPC's turn ID before publishing any text or usage.
        internal void ConfirmTurn(string turnId)
        {
            lock (_gate) _turnId = turnId;
            while (true)
            {
                (string Method, JsonElement Parameters) next;
                lock (_gate)
                {
                    if (_settled || _earlyEvents is null || !_earlyEvents.TryDequeue(out next))
                    {
                        _earlyEvents = null;
                        if (!_settled && _earlyTransportFailure is { } failure)
                        {
                            _settled = true;
                            _completion.TrySetException(failure);
                        }
                        break;
                    }
                }
                ProcessNotification(next.Method, next.Parameters, 0, replay: true);
            }
            caller.ThrowIfCancellationRequested();
        }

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
                    Usage = _invalidUsage ? null : _usage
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
                // EOF can follow a complete response before the turn/start continuation runs.
                // Preserve wire order even if the last buffered event is currently being replayed.
                if (_earlyEvents is not null && error is AppServerTransportException transportFailure)
                {
                    _earlyTransportFailure ??= transportFailure;
                    return;
                }
                _settled = true;
            }
            _completion.TrySetException(error);
        }

        public void HandleNotification(string method, JsonElement parameters, int rawChars = 0) =>
            ProcessNotification(method, parameters, rawChars, replay: false);

        private void ProcessNotification(string method, JsonElement parameters, int rawChars, bool replay)
        {
            AiStreamingProgress? progressUpdate = null;
            AiCompletion? completedResult = null;
            Exception? failure = null;

            lock (_gate)
            {
                if (_settled || (!replay && _earlyTransportFailure is not null)) return;
                var eventTurnId = OptionalText(parameters, "turnId");
                if (method is "turn/started" or "turn/completed" && parameters.TryGetProperty("turn", out var envelope))
                    eventTurnId = OptionalText(envelope, "id") ?? eventTurnId;
                if (_reusedThread && caller.IsCancellationRequested && string.IsNullOrWhiteSpace(eventTurnId)) return;
                if (_turnId is not null && eventTurnId is not null && eventTurnId != _turnId) return;
                if (!replay) _receivedEventChars += Math.Max(1, rawChars);
                if (_receivedEventChars > CodexCliAiClient.MaximumEventStreamCharacters ||
                    (!replay && _earlyEvents is { Count: >= 512 }))
                {
                    _settled = true;
                    failure = CodexCliAiClient.Error("response_too_large");
                }
                else if (!replay && _earlyEvents is not null)
                {
                    _earlyEvents.Enqueue((method, parameters.Clone()));
                    return;
                }
                else
                {
                    try
                    {
                        switch (method)
                        {
                            case "turn/started":
                                _turnId ??= eventTurnId;
                                break;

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
                                _hasTerminalEvent = true;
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

            if (progressUpdate is not null && !caller.IsCancellationRequested)
            {
                // A synchronous scope or cancellation check belongs to this turn, even on the shared stdout reader.
                try { progress?.Report(progressUpdate); }
                catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
                {
                    Fail(error);
                }
            }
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
