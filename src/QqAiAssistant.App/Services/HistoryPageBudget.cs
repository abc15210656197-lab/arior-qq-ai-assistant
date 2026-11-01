namespace QqAiAssistant.App.Services;

/// <summary>
/// The request budget of one automatic history run (startup reconciliation), passed explicitly down
/// the backfill chain. Every request makes the kernel contact QQ servers. Each conversation always
/// gets its first request, so none is starved; further pages draw from a shared pool and are capped
/// per conversation across all of its gaps. Failed requests count too, and consecutive QQ
/// timeouts/transport failures across the whole run start a back-off.
/// </summary>
public sealed class HistoryPageBudget(int extraPages, int pagesPerConversation)
{
    internal const int StartupExtraPages = 40;
    internal const int StartupPagesPerConversation = 3;
    internal const int SourceFailuresBeforeBackoff = 3;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, int> _requests = new(StringComparer.Ordinal);
    private int _extraRemaining = extraPages;
    private int _consecutiveSourceFailures;
    private bool _backingOff;

    internal bool BackingOff { get { lock (_sync) return _backingOff; } }

    /// <summary>Reserves one request for the conversation, or refuses when its share is spent.</summary>
    internal bool TryTake(string scopeKey)
    {
        lock (_sync)
        {
            if (_backingOff) return false;
            var used = _requests.GetValueOrDefault(scopeKey);
            if (used >= pagesPerConversation) return false;
            if (used >= 1)
            {
                if (_extraRemaining <= 0) return false;
                _extraRemaining--;
            }
            _requests[scopeKey] = used + 1;
            return true;
        }
    }

    internal void ObserveSuccess() { lock (_sync) _consecutiveSourceFailures = 0; }

    /// <summary>True exactly when this failure starts the back-off.</summary>
    internal bool ObserveFailure(HistoryFailureCode code)
    {
        lock (_sync)
        {
            if (!IsSourceTransportFailure(code)) { _consecutiveSourceFailures = 0; return false; }
            if (++_consecutiveSourceFailures < SourceFailuresBeforeBackoff || _backingOff) return false;
            _backingOff = true;
            return true;
        }
    }

    // Timeouts and broken transport may mean QQ is throttling the account; a definite answer
    // (rejection, missing anchor) does not and resets the count.
    internal static bool IsSourceTransportFailure(HistoryFailureCode code) =>
        code is HistoryFailureCode.SourceTimeout or HistoryFailureCode.SourceTransport or HistoryFailureCode.SourceHttpRejected;
}
