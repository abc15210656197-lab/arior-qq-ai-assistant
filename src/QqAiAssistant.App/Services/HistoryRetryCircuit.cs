using System.IO;
using System.Text.Json;

namespace QqAiAssistant.App.Services;

/// <summary>Account-bound retry metadata only; never a coverage receipt or permission to read another conversation.</summary>
public sealed class HistoryRetryCircuit
{
    public const string StateKey = "history-auto-retry-circuit-v1";
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaximumPersistedCooldown = TimeSpan.FromMinutes(60);
    private const int MaximumEntries = 2048;
    private readonly Lock _sync = new();
    private readonly string _account;
    private readonly Action<string> _save;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private TimeSpan _cooldown;

    public HistoryRetryCircuit(string account, Func<string?> read, Action<string> save, TimeProvider? clock = null,
        TimeSpan? cooldown = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account); _account = account; _save = save; _clock = clock ?? TimeProvider.System;
        _cooldown = ValidateCooldown(cooldown ?? Cooldown);
        try
        {
            var text = read(); if (text is null || text.Length > 512 * 1024) return;
            var state = JsonSerializer.Deserialize<State>(text, new JsonSerializerOptions { MaxDepth = 8 });
            if (state?.Version != 1 || state.Account != account || state.Entries is null || state.Entries.Length > MaximumEntries) return;
            foreach (var item in state.Entries)
                if (ValidKey(item.ScopeKey) && item.Failures is >= 1 and <= 100 && Retryable(item.Code) &&
                    item.LastFailureUtc <= _clock.GetUtcNow().AddMinutes(1) && item.RetryAfterUtc <= item.LastFailureUtc + MaximumPersistedCooldown)
                    _entries.TryAdd(item.ScopeKey, item);
        }
        catch { /* A damaged optional retry ledger cannot create success or expand source authorization. */ }
    }

    public TimeSpan CurrentCooldown { get { lock (_sync) return _cooldown; } }

    /// <summary>Updates cooldown for future failures and shortens any active cooldown that exceeds the new limit.</summary>
    public void SetCooldown(TimeSpan cooldown)
    {
        var validated = ValidateCooldown(cooldown);
        lock (_sync)
        {
            _cooldown = validated;
            var maxRetryAfter = _clock.GetUtcNow() + validated;
            var changed = false;
            foreach (var key in _entries.Keys.ToArray())
            {
                var entry = _entries[key];
                if (entry.RetryAfterUtc > maxRetryAfter)
                {
                    _entries[key] = entry with { RetryAfterUtc = maxRetryAfter };
                    changed = true;
                }
            }
            if (changed) Persist();
        }
    }

    public ArchiveSyncIssue? CoolingIssue(string scopeKey)
    {
        lock (_sync) return _entries.TryGetValue(scopeKey, out var item) && item.RetryAfterUtc > _clock.GetUtcNow()
            ? new(scopeKey, item.Code, IsCoolingDown: true) : null;
    }

    public void ObserveFailure(string scopeKey, HistoryFailureCode code)
    {
        if (!ValidKey(scopeKey) || !Retryable(code)) return;
        lock (_sync)
        {
            var now = _clock.GetUtcNow(); _entries.TryGetValue(scopeKey, out var old);
            var failures = old is null ? 1 : Math.Min(100, old.Failures + 1);
            var stableRepetition = old?.Code == code && code is HistoryFailureCode.SourceApiRejected or HistoryFailureCode.CursorRepeated;
            var cooling = failures >= 3 || stableRepetition || code == HistoryFailureCode.SourceUnsupported;
            if (_entries.Count >= MaximumEntries && old is null)
                _entries.Remove(_entries.Values.MinBy(item => item.LastFailureUtc)!.ScopeKey);
            _entries[scopeKey] = new(scopeKey, failures, code, now, cooling ? now + _cooldown : now);
            Persist();
        }
    }

    private static TimeSpan ValidateCooldown(TimeSpan value) =>
        value >= TimeSpan.FromSeconds(1) && value <= MaximumPersistedCooldown
            ? value : throw new ArgumentOutOfRangeException(nameof(value));

    public void ObserveProgress(string scopeKey) => Reset([scopeKey]);
    public async Task<ArchiveRangeReadiness> RunAsync(IReadOnlyList<string> scopeKeys,
        Func<IReadOnlyList<string>, CancellationToken, Task<ArchiveRangeReadiness>> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var blocked = scopeKeys.Select(CoolingIssue).Where(item => item is not null).Cast<ArchiveSyncIssue>().ToArray();
        var blockedKeys = blocked.Select(item => item.ScopeKey).ToHashSet(StringComparer.Ordinal);
        var allowed = scopeKeys.Where(key => !blockedKeys.Contains(key)).ToArray();
        if (allowed.Length == 0) return new(false, blocked);
        var result = await operation(allowed, token).ConfigureAwait(false); token.ThrowIfCancellationRequested();
        if (result.Issues.Any(issue => !allowed.Contains(issue.ScopeKey, StringComparer.Ordinal)))
            throw new InvalidDataException("History retry result crossed the captured conversation set.");
        foreach (var issue in result.Issues) ObserveFailure(issue.ScopeKey, issue.ErrorCode);
        if (result.RequestsFinished) foreach (var key in allowed) ObserveProgress(key);
        return blocked.Length == 0 ? result : result with { RequestsFinished = false, Issues = result.Issues.Concat(blocked).ToArray() };
    }
    public void Reset(IReadOnlyList<string> scopeKeys)
    {
        lock (_sync)
        {
            var changed = false; foreach (var key in scopeKeys) changed |= _entries.Remove(key);
            if (changed) Persist();
        }
    }
    private void Persist()
    {
        try { _save(JsonSerializer.Serialize(new State(1, _account, _entries.Values.OrderBy(item => item.ScopeKey, StringComparer.Ordinal).ToArray()))); }
        catch { /* The in-memory cooldown still prevents repeated requests while optional storage is paused. */ }
    }
    private static bool ValidKey(string? key) => key is { Length: >= 1 and <= 256 } && !key.Any(char.IsControl);
    private static bool Retryable(HistoryFailureCode code) => code is HistoryFailureCode.SourceApiRejected or
        HistoryFailureCode.SourceHttpRejected or HistoryFailureCode.SourceTimeout or HistoryFailureCode.SourceTransport or
        HistoryFailureCode.SourceUnavailable or HistoryFailureCode.SourceUnsupported or HistoryFailureCode.CursorRepeated or
        HistoryFailureCode.CursorMissing or HistoryFailureCode.SourceInvalidJson or HistoryFailureCode.SourceInvalidShape or
        HistoryFailureCode.SourcePayloadTooLarge or HistoryFailureCode.SourceInvalidMessage or HistoryFailureCode.SourceIdentityMismatch;
    private sealed record State(int Version, string Account, Entry[] Entries);
    private sealed record Entry(string ScopeKey, int Failures, HistoryFailureCode Code, DateTimeOffset LastFailureUtc, DateTimeOffset RetryAfterUtc);
}
