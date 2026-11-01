namespace QqAiAssistant.App.Services;

public enum LoginAttemptPhase
{
    Preparing,
    Waiting,
    Refreshing,
    RetryableFailure,
    Succeeded,
    Cancelled,
    CleanupFailed
}

public sealed record LoginAttemptState(long Generation, LoginAttemptPhase Phase, Exception? Error = null);

/// <summary>A failed cleanup must not be mistaken for an ordinary cancelled login.</summary>
public sealed class LoginAttemptCleanupException(Exception innerException)
    : Exception("The previous owned login attempt could not be safely released.", innerException);

/// <summary>
/// Serializes explicit login retries. It never creates another session until the
/// previous session has been released, and transfers only the committed successful
/// session to its caller. It does not read credentials or implement authentication.
/// </summary>
public sealed class RefreshableLoginCoordinator<TSession> where TSession : class, IAsyncDisposable
{
    private readonly Lock _sync = new();
    private readonly Func<CancellationToken, Task<TSession>> _createSession;
    private readonly Func<TSession, long, CancellationToken, Task> _login;
    private LoginAttemptState _state = new(0, LoginAttemptPhase.Preparing);
    private TaskCompletionSource<bool> _refresh = NewSignal();
    private Action<LoginAttemptState>? _report;
    private CancellationToken _lifetime;
    private CancellationTokenSource? _attemptCancellation;
    private bool _started;
    private bool _terminal;
    private bool _attemptRunning;
    private bool _refreshRequested;
    private long _generation;

    public RefreshableLoginCoordinator(Func<CancellationToken, Task<TSession>> createSession,
        Func<TSession, long, CancellationToken, Task> login)
    {
        _createSession = createSession ?? throw new ArgumentNullException(nameof(createSession));
        _login = login ?? throw new ArgumentNullException(nameof(login));
    }

    public LoginAttemptState CurrentState { get { lock (_sync) return _state; } }

    /// <summary>Use this immediately before displaying queued per-attempt progress.</summary>
    public bool IsCurrentAttempt(long generation)
    {
        lock (_sync)
            return !_terminal && !_lifetime.IsCancellationRequested && _attemptRunning &&
                !_refreshRequested && generation == _generation && _state.Phase == LoginAttemptPhase.Waiting;
    }

    /// <summary>
    /// Requests one manual retry. Accepting the request immediately invalidates old
    /// progress, including when the old login ignores cancellation and succeeds late.
    /// </summary>
    public bool TryRequestRefresh()
    {
        CancellationTokenSource? cancellation;
        TaskCompletionSource<bool> pulse;
        LoginAttemptState state;
        lock (_sync)
        {
            if (!_started || _terminal || _lifetime.IsCancellationRequested || _refreshRequested ||
                _state.Phase is not (LoginAttemptPhase.Waiting or LoginAttemptPhase.RetryableFailure)) return false;
            _refreshRequested = true;
            state = _state = new(_generation, LoginAttemptPhase.Refreshing);
            cancellation = _attemptCancellation;
            pulse = _refresh;
        }
        // Do not run arbitrary token callbacks while holding the coordinator lock.
        // The attempt may finish/dispose its token between the capture and Cancel.
        try { cancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { /* The token is cancelled even if a consumer callback threw. */ }
        finally
        {
            pulse.TrySetResult(true);
            Report(state);
        }
        return true;
    }

    public async Task<TSession> RunAsync(Action<LoginAttemptState> report, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(report);
        lock (_sync)
        {
            if (_started) throw new InvalidOperationException("A login coordinator can only be run once.");
            _started = true;
            _report = report;
            _lifetime = cancellation;
        }
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                using var attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                long generation;
                LoginAttemptState state;
                lock (_sync)
                {
                    cancellation.ThrowIfCancellationRequested();
                    generation = ++_generation;
                    _refreshRequested = false;
                    _refresh = NewSignal();
                    _attemptCancellation = attemptCancellation;
                    _attemptRunning = false;
                    state = _state = new(generation, LoginAttemptPhase.Preparing);
                }
                Report(state);
                TSession? session = null;
                Exception? failure = null;
                try
                {
                    try
                    {
                        session = await _createSession(attemptCancellation.Token).ConfigureAwait(false)
                            ?? throw new InvalidOperationException("A login attempt did not create a session.");
                        attemptCancellation.Token.ThrowIfCancellationRequested();
                        lock (_sync)
                        {
                            attemptCancellation.Token.ThrowIfCancellationRequested();
                            _attemptRunning = true;
                            state = _state = new(generation, LoginAttemptPhase.Waiting);
                        }
                        Report(state);
                        attemptCancellation.Token.ThrowIfCancellationRequested();
                        await _login(session, generation, attemptCancellation.Token).ConfigureAwait(false);
                        var committed = false;
                        lock (_sync)
                        {
                            _attemptRunning = false;
                            // Success and refresh have one serialization point. Once
                            // committed, the session belongs to the caller, not a retry.
                            if (!_refreshRequested && !cancellation.IsCancellationRequested &&
                                !attemptCancellation.IsCancellationRequested)
                            {
                                _terminal = true;
                                state = _state = new(generation, LoginAttemptPhase.Succeeded);
                                committed = true;
                            }
                        }
                        if (committed)
                        {
                            Report(state);
                            return session;
                        }
                    }
                    catch (Exception exception) { failure = exception; }
                    lock (_sync) _attemptRunning = false;
                    if (session is not null)
                    {
                        try { await session.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception exception)
                        {
                            var cleanupFailure = new LoginAttemptCleanupException(exception);
                            lock (_sync)
                            {
                                _terminal = true;
                                state = _state = new(generation, LoginAttemptPhase.CleanupFailed, cleanupFailure);
                            }
                            Report(state);
                            throw cleanupFailure;
                        }
                    }
                }
                finally
                {
                    lock (_sync)
                    {
                        _attemptRunning = false;
                        if (ReferenceEquals(_attemptCancellation, attemptCancellation)) _attemptCancellation = null;
                    }
                }
                cancellation.ThrowIfCancellationRequested();
                Task? waitForRefresh = null;
                lock (_sync)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!_refreshRequested)
                    {
                        state = _state = new(generation, LoginAttemptPhase.RetryableFailure,
                            failure ?? new InvalidOperationException("The login attempt did not complete."));
                        waitForRefresh = _refresh.Task;
                    }
                }
                if (waitForRefresh is not null)
                {
                    Report(state);
                    await waitForRefresh.WaitAsync(cancellation).ConfigureAwait(false);
                }
                // The next loop is reached only after an explicit accepted request.
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            LoginAttemptState state;
            lock (_sync)
            {
                _terminal = true;
                _attemptRunning = false;
                state = _state = new(_generation, LoginAttemptPhase.Cancelled);
            }
            Report(state);
            throw;
        }
    }

    private void Report(LoginAttemptState state)
    {
        // Status delivery is advisory. A closing UI or failed dispatcher cannot
        // change ownership or leave an owned attempt running without a caller.
        try { _report?.Invoke(state); }
        catch (Exception) { }
    }

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
