using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services;

/// <summary>
/// SnowLuma can page a conversation only from a message it has stored. A window it could not check
/// (no paging anchor) is remembered and checked once, in the background, after that conversation's
/// next live message arrives, instead of waiting for the user to notice and retry.
/// </summary>
public sealed partial class LiveDesktopSession
{
    internal static readonly TimeSpan AnchorRecheckDelay = TimeSpan.FromSeconds(5);
    private const int MaximumAnchorWaiting = 2048;
    private readonly Lock _anchorLock = new();
    private readonly Dictionary<string, (DateTimeOffset StartUtc, DateTimeOffset EndUtc)> _anchorWaiting = new(StringComparer.Ordinal);
    private readonly HashSet<string> _anchorRechecking = new(StringComparer.Ordinal);

    /// <summary>Windows still waiting for a live message, for tests and status.</summary>
    internal IReadOnlyDictionary<string, (DateTimeOffset StartUtc, DateTimeOffset EndUtc)> AnchorWaitingWindows
    { get { lock (_anchorLock) return new Dictionary<string, (DateTimeOffset, DateTimeOffset)>(_anchorWaiting, StringComparer.Ordinal); } }

    internal Task AnchorRecheckTask { get; private set; } = Task.CompletedTask;

    private void NoteAnchorWaiting(IReadOnlyList<ConversationDescriptor> selected, ArchiveRangeReadiness readiness,
        DateTimeOffset start, DateTimeOffset end)
    {
        var noAnchor = readiness.Issues.Where(issue => issue.ErrorCode == HistoryFailureCode.SourceNoHistoryAnchor)
            .Select(issue => issue.ScopeKey).ToHashSet(StringComparer.Ordinal);
        var unfinished = readiness.Issues.Select(issue => issue.ScopeKey).ToHashSet(StringComparer.Ordinal);
        lock (_anchorLock)
        {
            foreach (var key in selected.Select(item => item.Identity.ScopeKey))
            {
                if (noAnchor.Contains(key))
                {
                    if (_anchorWaiting.TryGetValue(key, out var waiting))
                        _anchorWaiting[key] = (waiting.StartUtc < start ? waiting.StartUtc : start, waiting.EndUtc > end ? waiting.EndUtc : end);
                    else if (_anchorWaiting.Count < MaximumAnchorWaiting) _anchorWaiting[key] = (start, end);
                }
                // A window this run did check no longer waits (a later window may still be pending elsewhere).
                else if (!unfinished.Contains(key) && _anchorWaiting.TryGetValue(key, out var waiting) &&
                         waiting.StartUtc >= start && waiting.EndUtc <= end)
                    _anchorWaiting.Remove(key);
            }
        }
    }

    /// <summary>
    /// One window per conversation covering all of its stored no-anchor windows, so a single re-check after
    /// the next live message also finishes what earlier runs (before a restart) could not check.
    /// </summary>
    internal static IReadOnlyDictionary<string, (DateTimeOffset StartUtc, DateTimeOffset EndUtc)> MergeNoAnchorWindows(
        IEnumerable<QqAiAssistant.Platform.Windows.Storage.ArchiveTimelineReceipt> receipts) => receipts
        .Where(item => item.State == QqAiAssistant.Platform.Windows.Storage.ArchiveTimelineReceiptState.Paused &&
            item.Reason == QqAiAssistant.Platform.Windows.Storage.ArchiveTimelineReason.SourceNoHistoryAnchor && item.EndUtc > item.StartUtc)
        .GroupBy(item => item.ScopeKey, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => (group.Min(item => item.StartUtc), group.Max(item => item.EndUtc)), StringComparer.Ordinal);

    private bool _anchorSeeded;

    private void SeedAnchorWaitingOnce()
    {
        lock (_anchorLock) if (_anchorSeeded) return;
        try
        {
            if (_archive.BoundAccountId is null) return; // Try again after the account is known.
            var keys = _archive.GetConversationDescriptors().Where(item => item.IsCurrent).Select(item => item.Identity.ScopeKey).ToArray();
            var stored = keys.Length == 0 ? new Dictionary<string, (DateTimeOffset, DateTimeOffset)>() :
                MergeNoAnchorWindows(_archive.ListUnfinishedHistoryRequests(keys, DateTimeOffset.UtcNow.AddDays(-14), 500));
            lock (_anchorLock)
            {
                _anchorSeeded = true;
                foreach (var (key, window) in stored)
                {
                    if (_anchorWaiting.TryGetValue(key, out var waiting))
                        _anchorWaiting[key] = (waiting.StartUtc < window.StartUtc ? waiting.StartUtc : window.StartUtc,
                            waiting.EndUtc > window.EndUtc ? waiting.EndUtc : window.EndUtc);
                    else if (_anchorWaiting.Count < MaximumAnchorWaiting) _anchorWaiting[key] = window;
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
        { lock (_anchorLock) _anchorSeeded = true; /* Optional: only this session's own windows wait then. */ }
    }

    private void ScheduleAnchorRecheck(string scopeKey)
    {
        SeedAnchorWaitingOnce();
        (DateTimeOffset StartUtc, DateTimeOffset EndUtc) window;
        lock (_anchorLock)
        {
            if (_disposed || _anchorRechecking.Contains(scopeKey) || !_anchorWaiting.Remove(scopeKey, out window)) return;
            _anchorRechecking.Add(scopeKey);
        }
        AnchorRecheckTask = RunAnchorRecheckAsync(scopeKey, window);
    }

    private async Task RunAnchorRecheckAsync(string scopeKey, (DateTimeOffset StartUtc, DateTimeOffset EndUtc) window)
    {
        var requeue = true;
        try
        {
            // Let the kernel store the live message that becomes the anchor.
            await Task.Delay(AnchorRecheckDelay, _lifetime.Token).ConfigureAwait(false);
            await HistoryBackgroundWork.RunAsync(async () =>
            {
                // Never queue behind a running backfill: it may already cover this window, and the next
                // live message will try again if it did not.
                if (!await _operation.WaitAsync(0, _lifetime.Token).ConfigureAwait(false)) return;
                try
                {
                    if (_client is null || _archive.BoundAccountId is not { } account) return;
                    var conversation = _archive.GetConversationDescriptors().SingleOrDefault(item => item.IsCurrent &&
                        item.Identity.AccountId == account && item.Identity.ScopeKey == scopeKey);
                    if (conversation is null) { requeue = false; return; }
                    requeue = false; // The run records its own outcome (and waits again if still without an anchor).
                    await BackfillConversationsAsync([conversation], window.StartUtc, window.EndUtc, _lifetime.Token).ConfigureAwait(false);
                }
                finally { _operation.Release(); }
            }, _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { requeue = false; }
        catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException) { }
        finally
        {
            lock (_anchorLock)
            {
                _anchorRechecking.Remove(scopeKey);
                if (requeue && !_disposed && !_anchorWaiting.ContainsKey(scopeKey)) _anchorWaiting[scopeKey] = window;
            }
        }
    }
}
