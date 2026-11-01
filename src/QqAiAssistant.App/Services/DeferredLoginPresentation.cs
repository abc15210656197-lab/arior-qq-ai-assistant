namespace QqAiAssistant.App.Services;

/// <summary>Presentation only; never treats a QR or a stage as successful authentication.</summary>
internal sealed class DeferredLoginPresentation
{
    private long _generation;
    private bool _finished;
    public bool HasBeenShown { get; private set; }

    public void ObserveAttempt(LoginAttemptState state)
    {
        if (!_finished && state.Generation >= _generation) _generation = state.Generation;
    }

    public bool TryPresentQr(long generation, bool isCurrentAttempt)
    {
        if (_finished || HasBeenShown || !isCurrentAttempt || generation != _generation) return false;
        HasBeenShown = true;
        return true;
    }

    public bool ShouldReportHiddenFailure(LoginAttemptState state) =>
        !_finished && !HasBeenShown && state.Generation == _generation &&
        state.Phase is LoginAttemptPhase.RetryableFailure or LoginAttemptPhase.CleanupFailed;

    public void Finish() => _finished = true;
}
