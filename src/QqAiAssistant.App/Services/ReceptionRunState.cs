namespace QqAiAssistant.App.Services;

/// <summary>A single receiver's text-free state. It owns neither preferences nor account data.</summary>
internal sealed class ReceptionRunState(UnknownConversationRefreshGate? catalogGate = null, bool initialPotentialGap = false)
{
    private readonly Lock _sync = new();
    private DesktopReceptionHealth _health = new(ReceptionHealthState.Starting, HasPotentialGap: initialPotentialGap);
    private int _failures;
    private readonly UnknownConversationRefreshGate _catalogGate = catalogGate ?? new();
    public DesktopReceptionHealth Health { get { lock (_sync) return _health; } }

    public DesktopReceptionHealth Connected()
    {
        lock (_sync)
        {
            if (IsTerminal) return _health;
            return _health = _health with { State = ReceptionHealthState.Receiving };
        }
    }

    public DesktopReceptionHealth Received(DateTimeOffset receivedUtc)
    {
        lock (_sync)
        {
            if (IsTerminal) return _health;
            _failures = 0;
            return _health = _health with
                { State = ReceptionHealthState.Receiving, RetryAttempt = 0, LastReceiptUtc = receivedUtc };
        }
    }

    public DesktopReceptionHealth Disconnected()
    {
        lock (_sync)
        {
            if (IsTerminal) return _health;
            _failures++;
            return _health = _health with
            {
                State = _failures > 5 ? ReceptionHealthState.Paused : ReceptionHealthState.Reconnecting,
                RetryAttempt = Math.Min(_failures, 5), HasPotentialGap = true
            };
        }
    }

    public DesktopReceptionHealth StorageFailed()
    {
        lock (_sync) return _health = _health with { State = ReceptionHealthState.Failed, HasPotentialGap = true };
    }

    /// <summary>One message was rejected by validation while the channel stayed connected.</summary>
    public DesktopReceptionHealth RejectedInvalidMessage()
    {
        lock (_sync)
        {
            if (IsTerminal) return _health;
            return _health = _health with { HasPotentialGap = true };
        }
    }

    public bool ObserveUnknownConversation(DateTimeOffset observedUtc)
    {
        lock (_sync)
        {
            if (IsTerminal) return false;
            _health = _health with { HasPotentialGap = true };
            return _catalogGate.TryRequest(observedUtc);
        }
    }

    private bool IsTerminal => _health.State is ReceptionHealthState.Failed or ReceptionHealthState.Paused;
}

/// <summary>Shared across receiver restarts so unknown-event floods cannot force catalog polling.</summary>
internal sealed class UnknownConversationRefreshGate
{
    private readonly Lock _sync = new();
    private DateTimeOffset? _lastRequestUtc;
    public bool TryRequest(DateTimeOffset observedUtc)
    {
        lock (_sync)
        {
            // Each refresh fetches the friend list from QQ servers; strangers and temporary chats never
            // appear there, so a short interval only repeated useless requests.
            if (_lastRequestUtc is { } last && observedUtc - last < TimeSpan.FromMinutes(10)) return false;
            _lastRequestUtc = observedUtc;
            return true;
        }
    }
}
