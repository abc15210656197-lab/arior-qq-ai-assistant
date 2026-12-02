using System.Diagnostics;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.App.Models;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession : IArchiveFullRecheckSession, IAutomaticReceptionSession, IHistoryCollectionSession,
    IInboxMessageContextSession, IInboxBatchMessageContextSession
{
    private CancellationTokenSource? _historyCancellation;
    private bool _allInboxRequested;
    private readonly Lock _inboxIntent = new();
    private long _receptionStopVersion;
    private ReceptionRunState? _receptionRun;
    private bool _receptionPotentialGap;
    private readonly SemaphoreSlim _catalogRefreshRequested = new(0, 1);
    private int _fullCatalogRefreshPending;
    private int _groupNameRefreshPending;
    // SnowLuma fetches the whole friend list from QQ servers on every get_friend_list; a signal
    // (unknown conversation) still refreshes sooner. Was 2 minutes (about 720 fetches a day).
    internal static readonly TimeSpan CatalogRefreshInterval = TimeSpan.FromMinutes(30);
    // The account check also reads cached group names without fetching the whole friend list.
    internal static readonly TimeSpan AccountCheckInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan GroupNameNetworkRefreshInterval = TimeSpan.FromSeconds(30);
    private DateTimeOffset _lastCatalogRefreshUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastGroupNameNetworkRefreshUtc;
    private IReadOnlyDictionary<string, string> _realtimeGroupNames = new Dictionary<string, string>(StringComparer.Ordinal);
    internal static readonly TimeSpan SourceBackoffDuration = QqRequestIntensityPolicy.Default.SourceBackoffDuration;
    private DateTimeOffset? _sourceBackoffUntil;
    private readonly UnknownConversationRefreshGate _unknownConversationRefreshGate = new();

    public void StopHistoryCollection() => _historyCancellation?.Cancel();

    public void StopAutomaticReception()
    {
        lock (_inboxIntent)
        {
            _receptionStopVersion++;
            _allInboxRequested = false;
            _receptionRun = null;
            _realtimeReceiving = false;
            _collectionCancellation?.Cancel();
            Publish(new(_client is not null, "自动收件已关闭；本地归档保留，手动补查不会重新开启。", "○ 自动收件关闭",
                ReceptionHealth: new(ReceptionHealthState.Paused)));
        }
    }

    private void ResumeInboxIfRequested(CancellationToken token)
    {
        lock (_inboxIntent)
            if (_allInboxRequested && !token.IsCancellationRequested) StartInboxCore(token);
    }
    private readonly Lock _catalogPublicationLock = new();
    private CatalogPublishCoalescer<IReadOnlyList<DesktopGroup>>? _catalogPublication;
    private Task _catalogRefreshTask = Task.CompletedTask;
    private readonly SemaphoreSlim _rangeReadinessOperation = new(1, 1);

    public event Action<IReadOnlyList<DesktopGroup>>? CatalogChanged;
    bool IConversationDesktopSession.PublishesConnectedCatalog => true;

    public IReadOnlyList<DesktopGroup> GetCachedConversations()
    {
        if (_archive.BoundAccountId is null)
            return _archive.GetGroups().Select(item => new DesktopGroup(item.GroupId, item.DisplayName)).ToArray();
        return _archive.GetConversations().Select(item => new DesktopGroup(item.Descriptor.Identity.ScopeKey,
            item.Descriptor.DisplayName, item.Descriptor, item.UnreadMessages, item.Messages, item.LastMessageUtc)
            { UnsummarizedMessages = item.UnsummarizedMessages }).ToArray();
    }

    /// <summary>
    /// Recent contacts add unlisted (stranger) sessions and the latest activity of
    /// listed groups/friends. Names and remarks from the authoritative lists win;
    /// without merging, a friend's activity was dropped and startup could not tell
    /// a never-used chat from one that received messages while the client was closed.
    /// </summary>
    internal static void MergeRecentContact(List<ConversationDescriptor> descriptors, ConversationRef identity,
        QqAiAssistant.OneBotGateway.OneBotRecentContact contact)
    {
        var index = descriptors.FindIndex(item => item.Identity.ScopeKey == identity.ScopeKey);
        if (index < 0)
        {
            descriptors.Add(new ConversationDescriptor(identity, contact.DisplayName, lastActivityUtc: contact.LastActivityUtc));
            return;
        }
        var known = descriptors[index];
        if (contact.LastActivityUtc is { } activity && (known.LastActivityUtc is null || activity > known.LastActivityUtc))
            descriptors[index] = new ConversationDescriptor(known.Identity, known.DisplayName, known.Remark, known.IsCurrent, activity);
    }

    private static async Task<IReadOnlyList<OneBotRecentContact>?> ReadOptionalRecentContactsAsync(
        IReadOnlyOneBotClient client, CancellationToken token)
    {
        try { return await client.GetRecentContactsAsync(200, token); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }
    }

    internal static List<ConversationDescriptor> MergeVerifiedCatalog(string account,
        IReadOnlyList<OneBotGroup> groups, IReadOnlyList<OneBotFriend> friends,
        IReadOnlyList<ConversationDescriptor> cached, IReadOnlyList<OneBotRecentContact> recent)
    {
        var descriptors = groups.Select(item => new ConversationDescriptor(
                new ConversationRef(account, ConversationKind.Group, item.GroupId), item.GroupName))
            .Concat(friends.Select(item => new ConversationDescriptor(
                new ConversationRef(account, ConversationKind.Private, item.UserId), item.Nickname, item.Remark))).ToList();
        var listed = descriptors.Select(item => item.Identity.ScopeKey).ToHashSet(StringComparer.Ordinal);
        foreach (var known in cached)
            if (known.IsCurrent && known.Identity.AccountId == account && known.Identity.Kind == ConversationKind.Private &&
                listed.Add(known.Identity.ScopeKey)) descriptors.Add(known);
        foreach (var contact in recent)
        {
            var identity = new ConversationRef(account, contact.Kind, contact.PeerId);
            // A recently visited group can already have been left. Only the verified group list confers membership.
            if (identity.Kind == ConversationKind.Private || listed.Contains(identity.ScopeKey))
                MergeRecentContact(descriptors, identity, contact);
        }
        return descriptors;
    }

    private void PublishCatalog(bool force = true)
    {
        // All callers, including former force callers, coalesce only display
        // snapshots. Source intake, durable writes and validations are unchanged.
        _ = force;
        if (!_disposed && !_lifetime.IsCancellationRequested) CatalogPublication().Request();
    }

    private CatalogPublishCoalescer<IReadOnlyList<DesktopGroup>> CatalogPublication()
    {
        lock (_catalogPublicationLock)
            return _catalogPublication ??= new(GetCachedConversations, _dispatch,
                catalog => { if (!_disposed) CatalogChanged?.Invoke(catalog); },
                () => Publish(new(_client is not null,
                    "通讯录显示刷新暂未完成；已保存消息不受影响，后续刷新会重试。", "○ 通讯录显示待刷新")),
                _lifetime.Token);
    }

    private Task DrainCatalogPublicationAsync()
    {
        lock (_catalogPublicationLock) return _catalogPublication?.Completion ?? Task.CompletedTask;
    }

    private void WakeCatalogRefresh()
    {
        try { _catalogRefreshRequested.Release(); }
        catch (SemaphoreFullException) { }
    }

    private void UpdateRealtimeGroupNames(IEnumerable<ConversationDescriptor> catalog)
    {
        var names = catalog.Where(item => item.Identity.Kind == ConversationKind.Group && item.IsCurrent)
            .ToDictionary(item => item.Identity.ScopeKey, item => item.DisplayName, StringComparer.Ordinal);
        Volatile.Write(ref _realtimeGroupNames, names);
    }

    public Task StartAllCollectionAsync(CancellationToken cancellationToken)
    {
        long stopVersion;
        lock (_inboxIntent) stopVersion = _receptionStopVersion;
        return HistoryBackgroundWork.RunAsync(() => StartAllCollectionCoreAsync(stopVersion, cancellationToken), cancellationToken);
    }

    private async Task StartAllCollectionCoreAsync(long stopVersion, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _operation.WaitAsync(cancellationToken);
        try
        {
            if (_client is null || _archive.BoundAccountId is null)
                throw new InvalidOperationException("Connect and verify QQ first.");
            lock (_inboxIntent)
            {
                if (stopVersion != _receptionStopVersion) return;
                if (_allInboxRequested && _receptionRun is { } run && !_realtimeTask.IsCompleted &&
                    _collectionCancellation?.IsCancellationRequested == false)
                {
                    var health = run.Health;
                    PublishReception(run, health, "自动收件任务已在运行。", health.State == ReceptionHealthState.Receiving
                        ? "● 全部会话收件中" : "○ 全部会话收件连接中");
                    return;
                }
                _collectionCancellation?.Cancel();
            }
            await DrainRealtimeAsync();
            cancellationToken.ThrowIfCancellationRequested();
            lock (_inboxIntent)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (stopVersion != _receptionStopVersion) return;
                _allInboxRequested = true;
                StartInboxCore(cancellationToken);
            }
        }
        finally { _operation.Release(); }
    }

    private void StartInboxCore(CancellationToken cancellationToken)
    {
        _collectionCancellation?.Dispose();
        _collectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var client = _client!;
        var accountId = _archive.BoundAccountId!;
        var conversations = _archive.GetConversationDescriptors().Where(item => item.IsCurrent)
            .ToDictionary(item => item.Identity.ScopeKey, StringComparer.Ordinal);
        if (conversations.Count == 0) throw new InvalidOperationException("The verified conversation catalog is empty.");
        UpdateRealtimeGroupNames(conversations.Values);
        var token = _collectionCancellation.Token;
        var run = _receptionRun = new ReceptionRunState(_unknownConversationRefreshGate, _receptionPotentialGap);
        PublishReception(run, run.Health, "正在连接全部会话的收件通道；尚未确认通道连接成功。" +
            (_receptionPotentialGap ? "此前已提示的收件缺口仍需手动补查，重新连接不等于补齐历史。" : string.Empty), "○ 收件通道连接中");
        _realtimeTask = Task.Run(async () =>
        {
            void Connected() => PublishReception(run, run.Connected(),
                "QQ 收件通道已连接，正在等待新消息；断线或新会话的早期消息仍可能需要手动补查。", "● 收件通道已连接");
            void UnknownConversation()
            {
                if (token.IsCancellationRequested || !run.ObserveUnknownConversation(DateTimeOffset.UtcNow)) return;
                PublishReception(run, run.Health,
                    "QQ 出现尚未核验的新会话，正在请求刷新通讯录。该会话的早期消息未归档，请在目录更新后手动补查；不会绕过身份校验。", "○ 新会话待核验 / 补查");
                // At most one queued request and one per 10 minutes across restarts (each fetches the friend list).
                // The existing catalog worker still verifies the logged-in account.
                Interlocked.Exchange(ref _fullCatalogRefreshPending, 1);
                WakeCatalogRefresh();
            }
            void GroupNameChanged()
            {
                if (token.IsCancellationRequested) return;
                if (Interlocked.Exchange(ref _groupNameRefreshPending, 1) == 0)
                    WakeCatalogRefresh();
            }
            void InvalidEvent(QqAiAssistant.OneBotGateway.OneBotGatewayException rejected)
            {
                if (token.IsCancellationRequested) return;
                PublishReception(run, run.RejectedInvalidMessage(),
                    "有 1 条实时消息未通过格式校验" + ConversationHistoryBackfill.ValidationDetail(rejected) +
                    "，未归档；收件通道保持连接，该时段可能有缺口，可稍后手动补查。", "● 全部会话收件中");
            }
            client.EventStreamConnected += Connected;
            client.UnknownConversationObserved += UnknownConversation;
            client.GroupNameChangeObserved += GroupNameChanged;
            client.InvalidEventRejected += InvalidEvent;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await foreach (var envelope in client.ReadConversationEventsAsync(accountId, conversations,
                            id => Volatile.Read(ref _realtimeGroupNames).GetValueOrDefault(id), token))
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                var report = ArchiveRealtimeMessage(accountId, envelope);
                                if (report.NewMessages > 0) HistoryRetries?.ObserveProgress(envelope.Message.GroupId);
                                // The kernel can page this conversation now: finish what it could not check before.
                                if (report.NewMessages > 0) ScheduleAnchorRecheck(envelope.Message.GroupId);
                            }
                            catch (MessageIdentityConflictException)
                            {
                                // Same native ID, different content (e.g. NapCat's 31-bit short-ID
                                // hash colliding inside one conversation). The archived original is
                                // kept and this message skipped; it is not a storage fault, so
                                // reception must not stop and blame the disk.
                                PublishReception(run, run.RejectedInvalidMessage(),
                                    "有 1 条实时消息与已归档的同编号消息内容不一致，已保留原文并跳过这条；收件通道保持连接，该时段可能有缺口。",
                                    "● 全部会话收件中");
                                continue;
                            }
                            catch (Exception)
                            {
                                _historyCancellation?.Cancel();
                                PublishReception(run, run.StorageFailed(),
                                    "QQ 归档写入或账号校验失败，已停止自动收件。请检查 D 盘后重新连接；开关偏好未改变，期间可能有缺口。", "○ 收件失败，已停止");
                                return;
                            }
                            PublishCatalog(force: false);
                            PublishReception(run, run.Received(DateTimeOffset.UtcNow),
                                "已收到并归档新消息；切换查询群或时间不会停止全部收件。", "● 全部会话收件中");
                        }
                        if (!token.IsCancellationRequested) throw new InvalidOperationException("The event source ended.");
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch (Exception)
                    {
                        if (token.IsCancellationRequested) break;
                        var health = run.Disconnected();
                        if (health.State == ReceptionHealthState.Paused)
                        {
                            PublishReception(run, health,
                                "QQ 自动收件五次重连仍未恢复，已暂停。请重新连接；已有消息和开关偏好保留，断线期间请补查。", "○ 收件已暂停");
                            break;
                        }
                        PublishReception(run, health,
                            $"QQ 收件通道断开，准备第 {health.RetryAttempt}/5 次重连；断线期间可能有缺口，请恢复后补查。", "○ 收件重连中");
                        try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, health.RetryAttempt * 3)), token); }
                        catch (OperationCanceledException) { break; }
                    }
                }
            }
            finally
            {
                client.EventStreamConnected -= Connected;
                client.UnknownConversationObserved -= UnknownConversation;
                client.GroupNameChangeObserved -= GroupNameChanged;
                client.InvalidEventRejected -= InvalidEvent;
            }
        }, token);
    }

    private void PublishReception(ReceptionRunState run, DesktopReceptionHealth health, string message, string collector,
        bool? connected = null)
    {
        lock (_inboxIntent)
        {
            // A stopped/superseded run cannot overwrite the next run's health.
            if (!ReferenceEquals(_receptionRun, run) || !_allInboxRequested || _disposed ||
                _collectionCancellation?.IsCancellationRequested != false) return;
            _realtimeReceiving = health.State == ReceptionHealthState.Receiving;
            _receptionPotentialGap |= health.HasPotentialGap;
            if (health.State is ReceptionHealthState.Failed or ReceptionHealthState.Paused) _allInboxRequested = false;
            Publish(new(connected ?? (_client is not null), message, collector, ReceptionHealth: health));
        }
    }

    public Task<long?> CountInboxWindowAsync(string scopeKey, string oldestShownMessageId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() => _archive.CountConversationMessagesFrom(scopeKey, oldestShownMessageId), cancellationToken);
    }

    public async Task<DesktopInboxPage> ReadInboxPageAsync(string scopeKey, string? olderCursor,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var imagePreviewPage = ImagePreviews.BeginPage(scopeKey);
        var read = await Task.Run(() =>
        {
            var sourcePage = _archive.GetConversationPage(scopeKey, olderCursor, 100);
            cancellationToken.ThrowIfCancellationRequested();
            var qualityNotice = InboxPageNotice(scopeKey, sourcePage, cancellationToken);
            // Local unread writes use the same protected gate, but never run on
            // the WPF dispatcher. Recheck foreground cancellation before writing.
            var marked = false;
            if (olderCursor is null && sourcePage.Messages.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // False when the conversation was already read up to this page: nothing was written.
                try { marked = _archive.MarkConversationRead(scopeKey, sourcePage.Messages.Max(item => item.ServerTimestampUtc)); }
                catch (Exception) { qualityNotice ??= "本地未读标记未能保存；原文仍可浏览。"; }
            }
            return (Page: sourcePage, QualityNotice: qualityNotice, Marked: marked);
        }, cancellationToken);
        var page = read.Page;
        cancellationToken.ThrowIfCancellationRequested();
        // This changes only encrypted local unread state, never a QQ receipt.
        // The catalog snapshot aggregates the whole archive under its lock; an older
        // page, an empty one or an already read conversation wrote nothing, so it has
        // no unread count to refresh (and the next click need not wait behind it).
        string? notice = null;
        if (read.Marked)
        {
            try { PublishCatalog(); }
            catch (Exception) { notice ??= "通讯录状态暂未刷新；本地原文仍可浏览。"; }
        }
        if (read.QualityNotice is not null)
            notice = notice is null ? read.QualityNotice : notice + " " + read.QualityNotice;
        ImagePreviews.RegisterPage(scopeKey, imagePreviewPage, page.Messages);
        return new(page.Messages, page.OlderCursor, notice);
    }

    public Task<DesktopInboxMessageContext?> ReadInboxMessageContextAsync(string? scopeKey, string messageId,
        CancellationToken cancellationToken) =>
        ReadInboxContextAsync(account => _archive.ReadConversationMessageContext(account, scopeKey, messageId), cancellationToken);

    public Task<DesktopInboxMessageContext?> ReadInboxBatchMessageContextAsync(string scopeKey,
        IReadOnlyList<string> messageIds, string? requestedAnchor, CancellationToken cancellationToken) =>
        ReadInboxContextAsync(account => _archive.ReadConversationMessageBatchContext(account, scopeKey, messageIds,
            requestedAnchor, cancellationToken), cancellationToken);

    private async Task<DesktopInboxMessageContext?> ReadInboxContextAsync(
        Func<string, ArchiveConversationMessageContext?> readContext, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var read = await Task.Run(() =>
        {
            if (_archive.BoundAccountId is not { } account) return null;
            var context = readContext(account);
            cancellationToken.ThrowIfCancellationRequested();
            if (context is null) return null;
            var notice = InboxPageNotice(context.ScopeKey, context.Page, cancellationToken);
            return new DesktopInboxMessageContext(context.ScopeKey,
                new(context.Page.Messages, context.Page.OlderCursor, notice))
            {
                ActivateImagePreviews = () => ImagePreviews.ReplacePage(context.ScopeKey, context.Page.Messages),
                AnchorMessageId = context.AnchorMessageId,
                BatchMessageIds = context.BatchMessageIds
            };
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return read;
    }

    private string? InboxPageNotice(string scopeKey, ArchiveConversationPage page, CancellationToken cancellationToken)
    {
        if (page.Messages.Count == 0) return null;
        try
        {
            var first = page.Messages.Min(item => item.ServerTimestampUtc);
            var last = page.Messages.Max(item => item.ServerTimestampUtc);
            var unavailable = _archive.GetMessagesWithUnavailableSourceContent(
                new QueryScope([scopeKey], first, last.AddTicks(1)), cancellationToken);
            var count = page.Messages.Count(item => unavailable.Contains(item.MessageId));
            return count == 0 ? null :
                $"本页 {count} 条为历史留存：后来来源内容不可用，最新状态未知；不是本次重新核验，不能确定是否撤回。";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return "本页来源内容可用状态暂未核实；显示的是本机历史归档，不保证当前仍有效。"; }
    }

    private async Task<ArchiveRangeReadiness> BackfillConversationsCoreAsync(IReadOnlyList<ConversationDescriptor> selected,
        DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken, bool returnFailureResult = false,
        HistoryPageBudget? budget = null, HistoryBackfillReadOptions? readOptions = null)
    {
        // After repeated QQ timeouts no further history is requested until the back-off ends
        // (an explicit retry clears it); the checkpoints stay resumable.
        if (_sourceBackoffUntil is { } backoff && DateTimeOffset.UtcNow < backoff)
            return new ArchiveRangeReadiness(false, selected.Select(item =>
                new ArchiveSyncIssue(item.Identity.ScopeKey, HistoryFailureCode.RateLimitDeferred)).ToArray());
        var retained = selected.Select(item => (Item: item, Cutoff: _archive.GetManuallyClearedBefore(item.Identity.ScopeKey))).ToArray();
        if (retained.Any(item => item.Cutoff > start))
        {
            var blocked = retained.Where(item => item.Cutoff > start)
                .Select(item => new ArchiveSyncIssue(item.Item.Identity.ScopeKey, HistoryFailureCode.Incomplete)).ToList();
            var warnings = new List<ArchiveSyncIssue>();
            foreach (var batch in retained.Where(item => item.Cutoff is null || item.Cutoff < end)
                         .GroupBy(item => item.Cutoff > start ? item.Cutoff!.Value : start))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var part = await BackfillConversationsAsync(batch.Select(item => item.Item).ToArray(), batch.Key, end,
                    cancellationToken, returnFailureResult, budget, readOptions).ConfigureAwait(false);
                blocked.AddRange(part.Issues); warnings.AddRange(part.Warnings);
            }
            Publish(new(_client is not null,
                "已跳过主动清理的消息时段；如需重新拉取，请在存储管理中重新允许补查这些会话。", "○ 保留本机清理选择"));
            return new ArchiveRangeReadiness(false, blocked.Distinct().ToArray()) { Warnings = warnings.Distinct().ToArray() };
        }
        using var timeline = BeginCoverageTimelineOperation(selected, start, end);
        var run = new ArchiveRefreshRunTracker(selected.Select(item => item.Identity.ScopeKey));
        var historyRunId = Guid.NewGuid();
        var history = new DesktopHistoryProgress(DesktopHistoryPhase.Starting);
        string? latestScopeKey = selected[0].Identity.ScopeKey;
        var retainedUnavailable = 0;
        PublishHistory(history);
        try
        {
            var client = _client ?? throw new OneBotGatewayException("QQ history is disconnected.", OneBotGatewayFailure.Transport);
            await VerifySourceAccountAsync(client, selected[0].Identity.AccountId, cancellationToken);
            var backfill = new ConversationHistoryBackfill(client, key =>
            {
                var checkpoint = _archive.GetHistoryCheckpoint(key, start, end);
                return checkpoint is null ? null : new ConversationBackfillCheckpoint(checkpoint.OlderCursor, checkpoint.Completed, checkpoint.Status);
            }, (key, checkpoint) => _archive.SaveHistoryCheckpoint(key, start, end,
                checkpoint.OlderCursor, checkpoint.Completed, checkpoint.Status), messages =>
            {
                var report = ArchiveHistoryMessages(messages);
                WakeQqAttachmentDownloads();
                retainedUnavailable = checked(retainedUnavailable + report.RetainedUnavailableObservations);
            }, update =>
            {
                latestScopeKey = update.ScopeKey;
                // This callback runs only after the completed checkpoint was committed.
                // Attempt-only coverage and realtime timestamps never create such receipts.
                if (update.RequestFinished)
                {
                    HistoryRetries?.ObserveProgress(update.ScopeKey);
                    _archive.RecordCoverage(update.ScopeKey, start, end,
                        ArchiveRangeReadinessPlanner.FinishedRequestKind,
                        ArchiveRangeReadinessPlanner.FinishedRequestStatus);
                }
                run.Observe(update);
                timeline.Observe(update.ScopeKey, update.ErrorCode, update.RequestFinished);
                history = new(DesktopHistoryPhase.Reading, update.Pages, update.Stored, ErrorCode: update.ErrorCode,
                    RetainedUnavailableObservations: retainedUnavailable, ConflictedMessages: update.Conflicts)
                {
                    HistoryRunId = historyRunId,
                    ConversationScopeKey = update.ScopeKey,
                    ProgressTimestamp = Stopwatch.GetTimestamp()
                };
                lock (_statusLock) _syncStates[update.ScopeKey] = new(update.ScopeKey, DateTimeOffset.UtcNow,
                    update.Status + (update.ErrorCode == HistoryFailureCode.None ? string.Empty : $" 错误码：{update.ErrorCode}"));
                PublishHistory(history);
                // The catalog snapshot aggregates every archived message under the
                // archive lock (~1 s on a large archive). Per page it kept the next
                // checkpoint write waiting; refresh it when a conversation ends.
                if (update.RequestFinished || update.ErrorCode is not (HistoryFailureCode.None or HistoryFailureCode.MessageIdentityConflict))
                    PublishCatalog(force: false);
            }, storeWithReport: StoreHistoryPageWithReport,
                sourceBackoff: () => _sourceBackoffUntil = DateTimeOffset.UtcNow + CurrentQqRequestIntensity.SourceBackoffDuration, budget: budget,
                readOptions: readOptions, readRetentionCutoff: _archive.GetManuallyClearedBefore,
                verifyPageAccount: (account, token) => VerifySourceAccountAsync(client, account, token));
            var result = await backfill.RunAsync(selected, start, end, cancellationToken);
            if (result.Paused) run.MarkUnvisitedIncomplete();
            var readiness = run.Snapshot();
            // A conversation finished in this run already has a Finished receipt for the
            // exact same window; an extra attempt row only grows the never-compacted
            // coverage table toward the timeline's bounded receipt limit.
            var unfinished = readiness.Issues.Select(issue => issue.ScopeKey).ToHashSet(StringComparer.Ordinal);
            foreach (var conversation in selected.Where(item => unfinished.Contains(item.Identity.ScopeKey)))
                _archive.RecordCoverage(conversation.Identity.ScopeKey, start, end, "napcat-conversation-backfill",
                    "逐页补查请求；只表示曾尝试，不保证来源保留完整历史。");
            PublishCatalog();
            // Source limits (no kernel anchor, QQ refusing an empty conversation) are not faults; a real
            // failure in the same run still decides the reported code.
            bool EmptyRejected(ArchiveSyncIssue issue) => issue.ErrorCode == HistoryFailureCode.SourceApiRejected &&
                _archive.GetSelectedGroupRangeSummary([issue.ScopeKey]).FirstMessageUtc is null;
            static bool Limited(HistoryFailureCode code) => code is HistoryFailureCode.SourceNoHistoryAnchor or HistoryFailureCode.RateLimitDeferred;
            var limitation = readiness.Issues.Count > 0 &&
                readiness.Issues.All(issue => Limited(issue.ErrorCode) || EmptyRejected(issue));
            var finalError = (limitation
                    ? readiness.Issues.FirstOrDefault(issue => issue.ErrorCode == HistoryFailureCode.RateLimitDeferred) ??
                        readiness.Issues.FirstOrDefault(issue => issue.ErrorCode == HistoryFailureCode.SourceNoHistoryAnchor)
                    : readiness.Issues.FirstOrDefault(issue => !Limited(issue.ErrorCode) &&
                        issue.ErrorCode != HistoryFailureCode.Incomplete) ??
                        readiness.Issues.FirstOrDefault(issue => !Limited(issue.ErrorCode)))?.ErrorCode ??
                readiness.Issues.FirstOrDefault()?.ErrorCode ??
                (result.Conflicts > 0 ? HistoryFailureCode.MessageIdentityConflict : HistoryFailureCode.None);
            history = new(result.Paused ? DesktopHistoryPhase.Paused : result.Failed != 0 ? DesktopHistoryPhase.Failed :
                DesktopHistoryPhase.Completed, result.Pages, result.Stored, result.Failed, finalError, retainedUnavailable,
                result.Conflicts) { EmptyConversationRejected = limitation && readiness.Issues.Any(issue => issue.ErrorCode == HistoryFailureCode.SourceApiRejected) };
            PublishHistory(history);
            timeline.Complete(readiness, EmptyRejected);
            NoteAnchorWaiting(selected, readiness, start, end);
            return readiness;
        }
        catch (OperationCanceledException)
        {
            timeline.Pause();
            PublishHistory(history with { Phase = DesktopHistoryPhase.Paused });
            PublishCatalog(); // Pages stored before the pause must show in counts and the inbox.
            throw;
        }
        catch (Exception exception)
        {
            if (exception is OneBotGatewayException source && IsAccountMismatch(source))
                DisconnectMismatchedAccount();
            history = history with { Phase = DesktopHistoryPhase.Failed, ErrorCode = HistoryFailureClassifier.Classify(exception) };
            timeline.Fail(history.ErrorCode);
            if (latestScopeKey is not null)
                lock (_statusLock) _syncStates[latestScopeKey] = new(latestScopeKey, DateTimeOffset.UtcNow, history.DisplayText);
            PublishHistory(history);
            PublishCatalog();
            run.FailLatest(latestScopeKey, history.ErrorCode);
            if (!returnFailureResult) throw;
            return run.Snapshot();
        }

        void PublishHistory(DesktopHistoryProgress update) => Publish(new(_client is not null, update.DisplayText,
            _allInboxRequested ? "● 全部会话收件任务运行中" : "○ 历史补查任务",
            update with
            {
                IsQuestionPreflight = readOptions?.IsQuestionPreflight == true,
                IsStartupBackfill = readOptions?.IsStartupBackfill == true
            }));

        HistoryPageStoreResult StoreHistoryPageWithReport(IReadOnlyList<SourceMessageEnvelope> messages)
        {
            return HistoryPageWriter.Store(messages, ArchiveHistoryMessages, _archive.RecordHistoryContentConflict,
                report =>
                {
                    WakeQqAttachmentDownloads();
                    retainedUnavailable = checked(retainedUnavailable + report.RetainedUnavailableObservations);
                    if (report.NewMessages > 0 && messages.Count != 0) HistoryRetries?.ObserveProgress(messages[0].Message.GroupId);
                }, cancellationToken);
        }
    }

    public Task<ArchiveRangeReadiness> RefreshArchiveRangeAsync(
        IReadOnlyList<DesktopCollectionChoice> conversations, DateTimeOffset startUtcInclusive,
        DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) =>
        RunManualArchiveRefreshAsync(conversations, startUtcInclusive, endUtcExclusive, cancellationToken, fullRecheck: false);

    public Task<ArchiveRangeReadiness> RecheckArchiveRangeAsync(
        IReadOnlyList<DesktopCollectionChoice> conversations, DateTimeOffset startUtcInclusive,
        DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) =>
        RunManualArchiveRefreshAsync(conversations, startUtcInclusive, endUtcExclusive, cancellationToken, fullRecheck: true);

    private Task<ArchiveRangeReadiness> RunManualArchiveRefreshAsync(
        IReadOnlyList<DesktopCollectionChoice> conversations, DateTimeOffset startUtcInclusive,
        DateTimeOffset endUtcExclusive, CancellationToken cancellationToken, bool fullRecheck)
    {
        ArgumentNullException.ThrowIfNull(conversations);
        var captured = conversations.ToArray();
        var readOptions = new HistoryBackfillReadOptions(startUtcInclusive, endUtcExclusive, StartFromNewest: fullRecheck);
        return HistoryBackgroundWork.RunAsync(() => RefreshArchiveRangeCoreAsync(captured, startUtcInclusive,
            endUtcExclusive, cancellationToken, manualRetry: true, readOptions: readOptions, onlyGaps: !fullRecheck), cancellationToken);
    }

    private async Task<ArchiveRangeReadiness> RefreshArchiveRangeCoreAsync(
        IReadOnlyList<DesktopCollectionChoice> conversations, DateTimeOffset startUtcInclusive,
        DateTimeOffset endUtcExclusive, CancellationToken cancellationToken, bool manualRetry = false,
        HistoryPageBudget? budget = null, HistoryBackfillReadOptions? readOptions = null, bool onlyGaps = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(conversations);
        var scope = new QueryScope(conversations.Select(item => item.GroupId), startUtcInclusive, endUtcExclusive);
        if (conversations.Any(item => item.Mode == GroupCollectionMode.None) ||
            scope.ConversationIds.Count != conversations.Count)
            throw new ArgumentException("Choose distinct enabled conversations.", nameof(conversations));
        await _rangeReadinessOperation.WaitAsync(cancellationToken);
        try
        {
            await _operation.WaitAsync(cancellationToken);
            try
            {
                if (_client is null && (!onlyGaps || _archive.BoundAccountId is null))
                    return new(false, conversations.Select(item => new ArchiveSyncIssue(item.GroupId,
                        HistoryFailureCode.SourceUnavailable)).ToArray());
                // Read directory rows without counting the archived messages.
                var selected = _archive.GetConversationDescriptors()
                    .Where(item => scope.ConversationIds.Contains(item.Identity.ScopeKey)).ToArray();
                if (selected.Length != conversations.Count)
                    return new(false, conversations.Select(item => new ArchiveSyncIssue(item.GroupId,
                        HistoryFailureCode.StateInvalid)).ToArray());
                if (manualRetry)
                {
                    // Every explicit refresh or retry also ends the back-off after repeated QQ timeouts.
                    _sourceBackoffUntil = null;
                    HistoryRetries?.Reset(selected.Select(item => item.Identity.ScopeKey).ToArray());
                }
                _historyCancellation?.Dispose();
                _historyCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
                if (onlyGaps)
                    return await FillArchiveGapsCoreAsync(selected, scope, _historyCancellation.Token);
                return await BackfillConversationsAsync(selected, startUtcInclusive, endUtcExclusive,
                    _historyCancellation.Token, returnFailureResult: true, budget: budget, readOptions: readOptions);
            }
            finally { _operation.Release(); }
        }
        finally { _rangeReadinessOperation.Release(); }
    }

    // Runs under the range and source-operation locks. The same token also stops future gaps on pause.
    private async Task<ArchiveRangeReadiness> FillArchiveGapsCoreAsync(
        IReadOnlyList<ConversationDescriptor> selected, QueryScope scope, CancellationToken token)
    {
        var readOptions = new HistoryBackfillReadOptions(scope.StartUtcInclusive, scope.EndUtcExclusive);
        var budget = HistoryPageBudget.WithoutPageLimit();
        var issues = new List<ArchiveSyncIssue>();
        var warnings = _archive.GetHistoryContentConflictCounts(scope)
            .Select(item => new ArchiveSyncIssue(item.Key, HistoryFailureCode.MessageIdentityConflict)).ToHashSet();
        var requested = false;
        foreach (var conversation in selected)
        {
            token.ThrowIfCancellationRequested();
            var key = conversation.Identity.ScopeKey;
            var start = scope.StartUtcInclusive;
            var end = scope.EndUtcExclusive;
            if (_archive.GetManuallyClearedBefore(key) is { } cutoff && cutoff > start) start = cutoff;
            if (start >= end) continue;
            var window = new QueryScope([key], start, end);
            var metadata = _archive.ReadCoverageTimeline(window, 1, token, includeMessageCounts: false);
            var checkpoints = _archive.GetResumableHistoryWindows(key, start, end, token);
            var gaps = StartupHistoryReusePolicy.PlanManualGapFill(window, metadata, checkpoints);
            if (gaps.Count == 0) continue;
            if (_client is null)
            {
                issues.Add(new(key, HistoryFailureCode.SourceUnavailable));
                continue;
            }

            foreach (var gap in gaps)
            {
                token.ThrowIfCancellationRequested();
                requested = true;
                var part = await BackfillConversationsAsync([conversation], gap.StartUtc, gap.EndUtc, token,
                    returnFailureResult: true, budget: budget, readOptions: readOptions);
                warnings.UnionWith(part.Warnings);
                issues.AddRange(part.Issues);
                if (!part.RequestsFinished && part.Issues.Count == 0)
                    issues.Add(new(key, HistoryFailureCode.Incomplete));
                if (part.Issues.Any(issue => issue.ErrorCode is HistoryFailureCode.MessageIdentityConflict or
                    HistoryFailureCode.StorageWriteDenied or HistoryFailureCode.StorageIo or HistoryFailureCode.AccessDenied or
                    HistoryFailureCode.InvalidData or HistoryFailureCode.StateInvalid or HistoryFailureCode.SourceIdentityMismatch))
                    return new(false, issues.Distinct().ToArray()) { Warnings = warnings.ToArray() };
            }
        }
        return new(issues.Count == 0, issues.Distinct().ToArray())
            { Warnings = warnings.ToArray(), AlreadyCovered = !requested && issues.Count == 0 };
    }

    public Task<ArchiveRangeReadiness> EnsureArchiveRangeAsync(
        IReadOnlyList<DesktopCollectionChoice> conversations, DateTimeOffset startUtcInclusive,
        DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversations);
        var captured = conversations.ToArray();
        return HistoryBackgroundWork.RunAsync(() => EnsureArchiveRangeCoreAsync(captured, startUtcInclusive,
            endUtcExclusive, cancellationToken), cancellationToken);
    }

    private async Task<ArchiveRangeReadiness> EnsureArchiveRangeCoreAsync(
        IReadOnlyList<DesktopCollectionChoice> conversations, DateTimeOffset startUtcInclusive,
        DateTimeOffset endUtcExclusive, CancellationToken cancellationToken, HistoryPageBudget? budget = null,
        HistoryBackfillReadOptions? readOptions = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(conversations);
        var scope = new QueryScope(conversations.Select(item => item.GroupId), startUtcInclusive, endUtcExclusive);
        if (conversations.Any(item => item.Mode == GroupCollectionMode.None) ||
            conversations.Select(item => item.GroupId).Distinct(StringComparer.Ordinal).Count() != conversations.Count)
            throw new ArgumentException("Choose distinct enabled conversations.", nameof(conversations));
        // Filling a small receipt gap must not discard other authorized messages
        // returned on the same source page. This does not widen source pagination.
        readOptions ??= new HistoryBackfillReadOptions(startUtcInclusive, endUtcExclusive);
        await _rangeReadinessOperation.WaitAsync(cancellationToken);
        try
        {
            var missing = ReadMissing(scope);
            if (missing.Count == 0) return new ArchiveRangeReadiness(true, [])
                { Warnings = BuildConflictWarnings(scope) };
            // No login UI or backend spawning at this boundary. A user can reconnect explicitly.
            if (_client is null)
                return new(false, missing.Select(item => new ArchiveSyncIssue(item.ScopeKey,
                    HistoryFailureCode.SourceUnavailable)).Distinct().ToArray());
            var issues = new List<ArchiveSyncIssue>();
            foreach (var gap in missing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (issues.Any(item => item.ScopeKey == gap.ScopeKey)) continue;
                var choice = conversations.Single(item => item.GroupId == gap.ScopeKey);
                ArchiveRangeReadiness? thisRun = null;
                try { thisRun = await SynchronizeCoreAsync([choice], gap.StartUtc, gap.EndUtc, cancellationToken, budget, readOptions); }
                catch (OperationCanceledException) { throw; }
                catch (Exception exception)
                {
                    var code = HistoryFailureClassifier.Classify(exception);
                    issues.Add(new(gap.ScopeKey, code));
                    // Identity/persistence errors must not cause subsequent automatic writes.
                    if (code is HistoryFailureCode.MessageIdentityConflict or HistoryFailureCode.StorageWriteDenied or
                        HistoryFailureCode.StorageIo or HistoryFailureCode.AccessDenied or HistoryFailureCode.InvalidData or
                        HistoryFailureCode.SourceIdentityMismatch)
                        break;
                }
                var completed = ReadMissing(new QueryScope([gap.ScopeKey], gap.StartUtc, gap.EndUtc)).Count == 0;
                if (!completed && issues.All(item => item.ScopeKey != gap.ScopeKey))
                {
                    // Read the typed status emitted by this run, not old UI text.
                    var issue = thisRun?.Issues.FirstOrDefault(item => item.ScopeKey == gap.ScopeKey);
                    issues.Add(issue is { ErrorCode: not HistoryFailureCode.None } ? issue : new(gap.ScopeKey, HistoryFailureCode.Incomplete));
                }
            }
            var outstanding = ReadMissing(scope);
            foreach (var gap in outstanding)
                if (issues.All(item => item.ScopeKey != gap.ScopeKey))
                    issues.Add(new(gap.ScopeKey, HistoryFailureCode.StateInvalid));
            return new(outstanding.Count == 0, issues) { Warnings = BuildConflictWarnings(scope) };
        }
        finally { _rangeReadinessOperation.Release(); }

        IReadOnlyList<ArchiveRequestedInterval> ReadMissing(QueryScope requested) =>
            StartupHistoryReusePolicy.Missing(requested, requested.EndUtcExclusive,
                _archive.ReadCoverageTimeline(requested, 1, cancellationToken), recheckConflicts: false);

        IReadOnlyList<ArchiveSyncIssue> BuildConflictWarnings(QueryScope requestedScope) =>
            _archive.GetHistoryContentConflictCounts(requestedScope)
                .Select(item => new ArchiveSyncIssue(item.Key, HistoryFailureCode.MessageIdentityConflict)).ToArray();
    }

    private static bool IsAccountMismatch(OneBotGatewayException error) =>
        error.Failure == OneBotGatewayFailure.IdentityMismatch && error.ValidationField == SourceValidationField.AccountId;

    internal static async Task VerifySourceAccountAsync(IReadOnlyOneBotClient client, string expected, CancellationToken token)
    {
        var login = await client.GetLoginInfoAsync(token);
        RequireSourceAccount(expected, login.UserId);
    }

    private static void RequireSourceAccount(string expected, string actual)
    {
        if (actual != expected)
            throw new OneBotGatewayException("QQ is using a different account.", OneBotGatewayFailure.IdentityMismatch,
                validationStage: SourceValidationStage.Envelope, validationField: SourceValidationField.AccountId);
    }

    // Called under _operation. Closing the client also disables later manual reads while reception is off.
    private void DisconnectMismatchedAccount()
    {
        var previous = _client;
        _attachmentDownloadClient = null;
        _client = null;
        lock (_inboxIntent)
        {
            _receptionStopVersion++;
            _receptionRun = null;
            _allInboxRequested = false;
            _realtimeReceiving = false;
            _receptionPotentialGap = true;
            _collectionCancellation?.Cancel();
        }
        previous?.Dispose();
        Publish(new(false, "QQ 当前账号与本机归档不一致，收件和补查已停止。请切回原账号并重新连接。",
            "○ QQ 账号不匹配", ReceptionHealth: new(ReceptionHealthState.Failed, HasPotentialGap: true)));
    }

    private async Task ObserveCatalogRefreshAsync()
    {
        var token = _lifetime.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await _catalogRefreshRequested.WaitAsync(AccountCheckInterval, token);
                if (!_allInboxRequested) continue;
                await _operation.WaitAsync(token);
                try
                {
                    if (!_allInboxRequested || _client is null || _archive.BoundAccountId is not { } account) continue;
                    await VerifySourceAccountAsync(_client, account, token);
                    var now = DateTimeOffset.UtcNow;
                    var fullRefresh = Interlocked.Exchange(ref _fullCatalogRefreshPending, 0) != 0 ||
                        now - _lastCatalogRefreshUtc >= CatalogRefreshInterval;
                    var freshGroupNames = now - _lastGroupNameNetworkRefreshUtc >= GroupNameNetworkRefreshInterval &&
                        Interlocked.Exchange(ref _groupNameRefreshPending, 0) != 0;
                    if (fullRefresh) _lastCatalogRefreshUtc = now;
                    if (freshGroupNames) _lastGroupNameNetworkRefreshUtc = now;
                    IReadOnlyList<OneBotGroup> groups;
                    try { groups = await _client.GetGroupsAsync(freshGroupNames, token); }
                    catch
                    {
                        if (freshGroupNames) Interlocked.Exchange(ref _groupNameRefreshPending, 1);
                        // A full refresh asked for by an unknown conversation must still happen after a failed fetch.
                        if (fullRefresh) Interlocked.Exchange(ref _fullCatalogRefreshPending, 1);
                        throw;
                    }
                    var cached = _archive.GetConversationDescriptors();
                    if (!fullRefresh && !groups.Select(item => item.GroupId).ToHashSet(StringComparer.Ordinal)
                        .SetEquals(cached.Where(item => item.IsCurrent && item.Identity.Kind == ConversationKind.Group)
                            .Select(item => item.Identity.PeerId)))
                    {
                        fullRefresh = true;
                        _lastCatalogRefreshUtc = now;
                    }
                    if (!fullRefresh)
                    {
                        var renamed = FindCurrentGroupNameChanges(groups, cached);
                        if (renamed.Length == 0) continue;
                        await VerifySourceAccountAsync(_client, account, token);
                        _archive.UpsertConversations(account, renamed);
                        UpdateRealtimeGroupNames(_archive.GetConversationDescriptors());
                        PublishCatalog();
                        continue;
                    }
                    IReadOnlyList<OneBotFriend> friends;
                    try { friends = await _client.GetFriendsAsync(token); }
                    catch { Interlocked.Exchange(ref _fullCatalogRefreshPending, 1); throw; }
                    var recent = await ReadOptionalRecentContactsAsync(_client, token);
                    if (recent is null && _kernel != QqKernel.SnowLuma)
                        Interlocked.Exchange(ref _fullCatalogRefreshPending, 1);
                    var descriptors = MergeVerifiedCatalog(account, groups, friends, cached, recent ?? []);
                    var before = cached.Where(item => item.IsCurrent).ToDictionary(item => item.Identity.ScopeKey, StringComparer.Ordinal);
                    var needsReconnect = before.Count != descriptors.Count || descriptors.Any(item =>
                        !before.TryGetValue(item.Identity.ScopeKey, out var previous) ||
                        item.Identity.Kind == ConversationKind.Private &&
                        (previous.DisplayName != item.DisplayName || previous.Remark != item.Remark));
                    if (!needsReconnect && FindCurrentGroupNameChanges(groups, cached).Length == 0) continue;
                    await VerifySourceAccountAsync(_client, account, token);
                    _archive.UpsertConversations(account, descriptors, complete: true);
                    UpdateRealtimeGroupNames(descriptors);
                    PublishCatalog();
                    if (needsReconnect && _allInboxRequested)
                    {
                        _collectionCancellation?.Cancel();
                        await DrainRealtimeAsync();
                        ResumeInboxIfRequested(_lifetime.Token);
                        Publish(new(true, "通讯录已自动刷新，新增群和好友已纳入收件；短暂重连期间历史仍可能有缺口。", "○ 全部会话收件重新连接中"));
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (OneBotGatewayException error) when (IsAccountMismatch(error))
                {
                    DisconnectMismatchedAccount();
                }
                catch (Exception)
                {
                    Publish(new(_client is not null, "通讯录自动刷新暂不可用；现有会话收件状态不变，可手动点“连接并自动收件”重试。", "○ 目录刷新待重试"));
                }
                finally { _operation.Release(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal static ConversationDescriptor[] FindCurrentGroupNameChanges(IReadOnlyList<OneBotGroup> groups,
        IReadOnlyList<ConversationDescriptor> cached)
    {
        var names = groups.ToDictionary(group => group.GroupId, group => group.GroupName, StringComparer.Ordinal);
        return cached.Where(item => item.IsCurrent && item.Identity.Kind == ConversationKind.Group &&
                names.TryGetValue(item.Identity.PeerId, out var name) && name != item.DisplayName)
            .Select(item => new ConversationDescriptor(item.Identity, names[item.Identity.PeerId], item.Remark,
                item.IsCurrent, item.LastActivityUtc)).ToArray();
    }
}
