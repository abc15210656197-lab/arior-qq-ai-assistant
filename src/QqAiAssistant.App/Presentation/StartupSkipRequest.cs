namespace QqAiAssistant.App.Presentation;

/// <summary>Records intent immediately; only online preparation observes this token.</summary>
internal sealed class StartupSkipRequest : IDisposable
{
    private readonly CancellationTokenSource _online = new();
    internal bool IsRequested => _online.IsCancellationRequested;
    internal CancellationToken OnlineCancellation => _online.Token;
    internal bool Request()
    {
        if (IsRequested) return false;
        _online.Cancel();
        return true;
    }
    public void Dispose() => _online.Dispose();
}
