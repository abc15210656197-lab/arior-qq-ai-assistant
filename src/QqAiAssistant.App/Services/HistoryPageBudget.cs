namespace QqAiAssistant.App.Services;

/// <summary>
/// Tracks QQ requests and consecutive transport failures across a history run and its gaps.
/// Startup reconciliation also shares a limited pool of requests between conversations.
/// </summary>
public sealed class HistoryPageBudget
{
    internal const int StartupExtraPages = 40;
    internal const int StartupPagesPerConversation = 3;
    internal const int SourceFailuresBeforeBackoff = 3;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, int> _requests = new(StringComparer.Ordinal);
    private readonly int? _pagesPerConversation;
    private int _extraRemaining;
    private int _remaining;
    private int _consecutiveSourceFailures;
    private bool _backingOff;

    public HistoryPageBudget(int extraPages, int pagesPerConversation, int maximumPages = int.MaxValue)
    {
        _pagesPerConversation = pagesPerConversation;
        _extraRemaining = extraPages;
        _remaining = maximumPages;
    }

    private HistoryPageBudget() { }

    internal static HistoryPageBudget WithoutPageLimit() => new();

    internal bool BackingOff { get { lock (_sync) return _backingOff; } }

    /// <summary>Reserves one request for the conversation, or refuses when its share is spent.</summary>
    internal bool TryTake(string scopeKey)
    {
        lock (_sync)
        {
            if (_backingOff) return false;
            if (_pagesPerConversation is not { } pagesPerConversation) return true;
            if (_remaining <= 0) return false;
            var used = _requests.GetValueOrDefault(scopeKey);
            if (used >= pagesPerConversation) return false;
            if (used >= 1)
            {
                if (_extraRemaining <= 0) return false;
                _extraRemaining--;
            }
            _requests[scopeKey] = used + 1;
            _remaining--;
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
