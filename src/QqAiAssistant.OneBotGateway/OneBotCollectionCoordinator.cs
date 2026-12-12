using System.Collections.ObjectModel;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.OneBotGateway;

/// <summary>
/// Bounded, read-only collection using a captured group whitelist. Callers cancel and
/// restart realtime collection when modes or groups change. Archive failures never retry.
/// </summary>
public sealed class OneBotCollectionCoordinator
{
    private readonly IReadOnlyOneBotClient _client;
    private readonly IOneBotArchiveSink _sink;
    private readonly Action<OneBotCollectionUpdate>? _onUpdate;
    private readonly OneBotCollectionOptions _options;
    private readonly TimeProvider _timeProvider;
    private int _realtimeRunning;
    private int _historyRunning;

    public OneBotCollectionCoordinator(
        IReadOnlyOneBotClient client,
        IOneBotArchiveSink sink,
        Action<OneBotCollectionUpdate>? onUpdate = null,
        OneBotCollectionOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _onUpdate = onUpdate;
        _options = options ?? new OneBotCollectionOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task RunRealtimeAsync(
        IReadOnlyDictionary<string, string> selectedGroups,
        CancellationToken cancellationToken = default)
    {
        var groups = CaptureGroups(selectedGroups);
        if (Interlocked.CompareExchange(ref _realtimeRunning, 1, 0) != 0)
            throw new InvalidOperationException("Realtime collection is already running.");
        var stored = 0;
        try
        {
            for (var attempt = 0; attempt <= _options.MaximumReconnects; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Publish(OneBotCollectionActivity.Realtime, OneBotCollectionState.WaitingForEvents,
                    groups.Keys, "正在连接或等待所选群的新消息；尚不能据此确认消息完整。", attempt, messagesStored: stored);
                await using var enumerator = _client.ReadGroupEventsAsync(groups, cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync();
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (OneBotGatewayException)
                    {
                        break;
                    }
                    if (!hasNext) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    var envelope = enumerator.Current;
                    ValidateEnvelope(envelope, groups, MessageSourceType.NapCatRealtime);
                    await StoreAsync(Array.AsReadOnly(new[] { envelope }), cancellationToken);
                    stored++;
                    Publish(OneBotCollectionActivity.Realtime, OneBotCollectionState.Receiving,
                        new[] { envelope.Message.GroupId }, "已收录一条新消息；连续在线仍不等于已验证完整。", attempt,
                        messagesStored: stored);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (attempt == _options.MaximumReconnects)
                {
                    Publish(OneBotCollectionActivity.Realtime, OneBotCollectionState.Failed,
                        groups.Keys, "连接已停止并达到重试上限；此后可能存在消息缺口，请手动重新连接。", attempt,
                        messagesStored: stored);
                    return;
                }
                Publish(OneBotCollectionActivity.Realtime, OneBotCollectionState.RetryWaiting,
                    groups.Keys, "已检测到连接断开或超时，可能存在消息缺口；正在有限次数重连。", attempt + 1,
                    messagesStored: stored);
                var delayMilliseconds = Math.Min(_options.MaximumReconnectDelay.TotalMilliseconds,
                    _options.InitialReconnectDelay.TotalMilliseconds * Math.Pow(2, attempt));
                await Task.Delay(TimeSpan.FromMilliseconds(delayMilliseconds), _timeProvider, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Publish(OneBotCollectionActivity.Realtime, OneBotCollectionState.Paused,
                groups.Keys, "持续采集已暂停；暂停期间的消息可能无法补齐。", messagesStored: stored);
            throw;
        }
        catch (OneBotCollectionException)
        {
            Publish(OneBotCollectionActivity.Realtime, OneBotCollectionState.Failed,
                groups.Keys, "采集因安全写入或数据校验失败而停止，未自动重试。", messagesStored: stored);
            throw;
        }
        finally { Volatile.Write(ref _realtimeRunning, 0); }
    }

    public async Task<IReadOnlyList<OneBotHistoryCollectionResult>> BackfillAsync(
        IReadOnlyDictionary<string, string> selectedGroups,
        DateTimeOffset startUtcInclusive,
        DateTimeOffset endUtcExclusive,
        CancellationToken cancellationToken = default)
    {
        var groups = CaptureGroups(selectedGroups);
        if (startUtcInclusive == default || endUtcExclusive <= startUtcInclusive)
            throw new ArgumentException("History requires a positive half-open time range.");
        var start = startUtcInclusive.ToUniversalTime();
        var end = endUtcExclusive.ToUniversalTime();
        if (Interlocked.CompareExchange(ref _historyRunning, 1, 0) != 0)
            throw new InvalidOperationException("History collection is already running.");
        try
        {
            var results = new List<OneBotHistoryCollectionResult>();
            foreach (var group in groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Publish(OneBotCollectionActivity.History, OneBotCollectionState.Started,
                    new[] { group.Key }, "正在尽力补查指定时间；QQ 可用历史不保证完整。");
                results.Add(await BackfillGroupAsync(group.Key, group.Value, groups, start, end, cancellationToken));
            }
            return results.AsReadOnly();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Publish(OneBotCollectionActivity.History, OneBotCollectionState.Paused,
                groups.Keys, "历史补查已取消；已经写入的消息保留，未宣称目标时间完整。");
            throw;
        }
        catch (OneBotCollectionException)
        {
            Publish(OneBotCollectionActivity.History, OneBotCollectionState.Failed,
                groups.Keys, "补查因安全写入或数据校验失败而停止，未自动重试。");
            throw;
        }
        finally { Volatile.Write(ref _historyRunning, 0); }
    }

    private async Task<OneBotHistoryCollectionResult> BackfillGroupAsync(
        string groupId, string groupName, IReadOnlyDictionary<string, string> groups,
        DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var stored = 0;
        var pages = 0;
        DateTimeOffset? oldest = null;
        DateTimeOffset? newest = null;
        for (var pageNumber = 1; pageNumber <= _options.MaximumHistoryPages; pageNumber++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OneBotHistoryPage page;
            try
            {
                page = await _client.GetGroupHistoryPageAsync(groupId, groupName, cursor,
                    _options.HistoryPageSize, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OneBotGatewayException)
            {
                return Finish("本群补查请求失败；此前写入的数据可用，但目标时间可能有缺口。", failed: true);
            }
            pages = pageNumber;
            if (page.Messages.Count > _options.HistoryPageSize)
                throw new OneBotCollectionException(OneBotCollectionFailure.InvalidEnvelope);
            if (page.Messages.Count == 0)
                return Finish("QQ 当前未提供更多历史；无法确认目标时间完整。");
            var accepted = new List<SourceMessageEnvelope>();
            var added = 0;
            foreach (var envelope in page.Messages)
            {
                ValidateEnvelope(envelope, groups, MessageSourceType.NapCatBackfill);
                if (envelope.Message.GroupId != groupId)
                    throw new OneBotCollectionException(OneBotCollectionFailure.InvalidEnvelope);
                var timestamp = envelope.Message.ServerTimestampUtc;
                oldest = oldest is null || timestamp < oldest ? timestamp : oldest;
                newest = newest is null || timestamp > newest ? timestamp : newest;
                if (ids.Add(envelope.Message.MessageId)) added++;
                // Repeated observations still reach the archive: it owns safe
                // identity/content conflict checks and observation deduplication.
                if (timestamp >= start && timestamp < end) accepted.Add(envelope);
            }
            if (accepted.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await StoreAsync(accepted.AsReadOnly(), cancellationToken);
                stored += accepted.Count;
            }
            Publish(OneBotCollectionActivity.History, OneBotCollectionState.Progress,
                new[] { groupId }, "本页可用消息已处理；返回边界不能证明中间没有缺口。", pagesRead: pages,
                messagesStored: stored);
            cursor = page.OlderCursor;
            // An inclusive boundary can span pages with the same QQ timestamp.
            if (oldest < start)
                return Finish("已到指定起始时间；QQ 返回的历史仍可能存在缺口。", reachedStart: true);
            if (added == 0 || cursor is null || !cursors.Add(cursor))
                return Finish("历史游标未前进，已停止补查；已写入消息可继续查询。");
        }
        return Finish("已达到本次补查页数上限；目标时间可能尚未全部加载。", pageLimit: true);

        OneBotHistoryCollectionResult Finish(string reason, bool reachedStart = false, bool pageLimit = false, bool failed = false)
        {
            Publish(OneBotCollectionActivity.History,
                failed ? OneBotCollectionState.Failed : OneBotCollectionState.Finished,
                new[] { groupId }, reason, pagesRead: pages, messagesStored: stored);
            return new OneBotHistoryCollectionResult(groupId, start, end, pages, stored, reachedStart, pageLimit,
                reason, oldest, newest, cursor, failed);
        }
    }

    private async ValueTask StoreAsync(IReadOnlyList<SourceMessageEnvelope> messages, CancellationToken cancellationToken)
    {
        try { await _sink.StoreAsync(messages, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { throw new OneBotCollectionException(OneBotCollectionFailure.StorageFailure); }
    }

    private void Publish(OneBotCollectionActivity activity, OneBotCollectionState state,
        IEnumerable<string> groups, string detail, int attempt = 0, int pagesRead = 0, int messagesStored = 0)
    {
        if (_onUpdate is null) return;
        try
        {
            _onUpdate(new OneBotCollectionUpdate(activity, state, Array.AsReadOnly(groups.ToArray()),
                _timeProvider.GetUtcNow(), detail, attempt, pagesRead, messagesStored));
        }
        catch (Exception) { throw new OneBotCollectionException(OneBotCollectionFailure.ObserverFailure); }
    }

    private static IReadOnlyDictionary<string, string> CaptureGroups(IReadOnlyDictionary<string, string> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);
        if (groups.Count is < 1 or > ConversationLimits.MaximumSelected) throw new ArgumentException("Select a bounded non-empty group set before collection.", nameof(groups));
        var snapshot = groups.ToDictionary(
            pair => JsonFields.RequireDigits(pair.Key), pair => JsonFields.DisplayName(pair.Value), StringComparer.Ordinal);
        if (snapshot.Count is < 1 or > ConversationLimits.MaximumSelected)
            throw new ArgumentException("Select a bounded non-empty group set before collection.", nameof(groups));
        return new ReadOnlyDictionary<string, string>(snapshot);
    }

    // Realtime vs backfill must match; either pinned kernel may supply it.
    private static bool SameIntake(MessageSourceType actual, MessageSourceType expected) =>
        SourceNativeIdentity.IsOneBot(actual) && SourceNativeIdentity.IsBackfill(actual) == SourceNativeIdentity.IsBackfill(expected);

    private static void ValidateEnvelope(SourceMessageEnvelope envelope,
        IReadOnlyDictionary<string, string> groups, MessageSourceType expectedSource)
    {
        if (envelope is null || !groups.ContainsKey(envelope.Message.GroupId) ||
            !SameIntake(envelope.Observation.SourceType, expectedSource) ||
            envelope.Message.Identity.Kind != MessageIdentityKind.StableNative ||
            envelope.Observation.SourceTimestamp.UtcInstant != envelope.Message.ServerTimestampUtc ||
            envelope.Observation.ObservedAtUtc < envelope.Message.FirstObservedAtUtc ||
            envelope.Observation.ObservedAtUtc > envelope.Message.LastObservedAtUtc)
            throw new OneBotCollectionException(OneBotCollectionFailure.InvalidEnvelope);
    }
}
