namespace QqAiAssistant.App.Presentation;

/// <summary>Records intent immediately and cancels splash waits and prompts only.</summary>
internal sealed class StartupSkipRequest : IDisposable
{
    private readonly CancellationTokenSource _foreground = new();
    internal bool IsRequested => _foreground.IsCancellationRequested;
    internal CancellationToken ForegroundCancellation => _foreground.Token;
    internal bool Request()
    {
        if (IsRequested) return false;
        _foreground.Cancel();
        return true;
    }
    public void Dispose() => _foreground.Dispose();
}
