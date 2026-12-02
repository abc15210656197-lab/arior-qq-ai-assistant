using System.IO;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController : IAcademicDrawerSource, IAsyncDisposable
{
    private readonly LiveDesktopSession _session;
    private readonly ILocalAiClient _client;
    private readonly AcademicNoticeExtractor _extractor;
    private readonly AcademicNoticeMaterialReader _materialReader = AcademicNoticeMaterialReader.Create();
    private readonly Func<AcademicSource, Task> _showEvidence;
    private readonly Func<string?> _profileDisplayName;
    private readonly Func<string?>? _readWorkspaceMemory;
    private readonly Func<AcademicGroupBackgroundModelSelection>? _captureBackgroundModel;
    private readonly Func<AcademicGroupBackgroundModelSelection?>? _captureProviderOverride;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _backgroundWorkersReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _worker;
    private volatile AcademicWorkflowStore? _store;
    private string? _account;
    private AcademicDrawerGroup[] _groups = [];
    private CancellationTokenSource? _running;
    private string? _notice;
    private (string? Text, bool Unavailable) _workspaceMemory;
    private bool _busy;
    private bool _resummaryBlocked;
    private bool _refreshRequested;
    private bool _flushQuietRequested;
    private long _refreshRequestVersion;
    private bool _disposed;
    private volatile bool _modelPrepared;
    private string? _preparedSummaryModel;
    private DateTimeOffset _officialNextSummaryUtc;
    private bool _officialSummaryCycleActive;
    private DateTimeOffset? _quietWindowWakeUtc;
    private int _quietWindowWaitingCount;
    private int _quietWindowMinutes;
    private IReadOnlyList<AcademicQuietWaitingGroup> _quietWaitingGroups = [];
    private IReadOnlyList<AcademicProcessingLiveMessage> _quietWaitingMessages = [];
    private string[] _quietWaitingMessageIds = [];
    private string? _activeRunGroupName;
    private string? _activeRunStage;
    private DateTimeOffset? _activeRunStartedUtc;
    private IReadOnlyList<AcademicProcessingLiveMessage> _activeRunMessages = [];
    private int _activeRunMessageTotalCount;
    private IReadOnlySet<string> _ignoredReadingGroups = new HashSet<string>(StringComparer.Ordinal);
    // An unexpected failure leaves the same notices due. If it happens after the model has
    // already replied (for example a refused archive write), retrying every cycle would resend
    // them to the model without end, so consecutive failures hold the worker for a growing pause.
    private int _failureStreak;
    private int _modelOutageStreak;
    private DateTimeOffset _retryAfterUtc;

    public AcademicWorkflowController(LiveDesktopSession session, ILocalAiClient client,
        Func<AcademicSource, Task> showEvidence, Func<string?>? profileDisplayName = null,
        Func<string?>? readWorkspaceMemory = null,
        Func<AcademicGroupBackgroundModelSelection>? captureBackgroundModel = null,
        Func<int>? groupMemoryParallelism = null,
        Func<AcademicGroupBackgroundModelSelection?>? captureProviderOverride = null,
        bool deferBackgroundWorkers = false)
    {
        _session = session;
        _client = client;
        _extractor = new(client, _materialReader, reviewSchedules: true);
        _showEvidence = showEvidence;
        _profileDisplayName = profileDisplayName ?? (() => null);
        _readWorkspaceMemory = readWorkspaceMemory;
        _captureBackgroundModel = captureBackgroundModel;
        _captureProviderOverride = captureProviderOverride;
        _groupMemoryParallelism = groupMemoryParallelism ?? (() => ClientPreferences.DefaultGroupMemoryParallelism);
        _session.CanTrackAcademicMessage = CanTrackMessage;
        _session.CanTrackAcademicHistoryMessage = CanTrackHistoryMessage;
        _session.ReadsAcademicImages = ReadsImages;
        _session.AcademicMessageArchived += OnMessageArchived;
        if (!deferBackgroundWorkers) _backgroundWorkersReady.TrySetResult();
        _worker = Task.Run(WorkAsync);
        _communityWorker = Task.Run(WorkCommunityAsync);
        _learningWorker = Task.Run(WorkLearningAsync);
    }

    public void StartBackgroundWorkers() => _backgroundWorkersReady.TrySetResult();

    public event Action? Changed;

    public void SetContext(string? account, IReadOnlyList<AcademicDrawerGroup> groups,
        IReadOnlyList<AcademicDrawerGroup>? communityGroups = null, IReadOnlyList<AcademicDrawerGroup>? backgroundGroups = null,
        IReadOnlyList<AcademicReadingCandidate>? readingCandidates = null, IReadOnlySet<string>? ignoredReadingGroups = null)
    {
        lock (_gate)
        {
            if (_disposed) return;
            communityGroups ??= [];
            backgroundGroups ??= groups.Concat(communityGroups).DistinctBy(group => group.Id).ToArray();
            readingCandidates ??= groups.Select(group => new AcademicReadingCandidate(group, "academic", true, false))
                .Concat(communityGroups.Select(group => new AcademicReadingCandidate(group, "unclassified", false, true))).ToArray();
            ignoredReadingGroups ??= new HashSet<string>(StringComparer.Ordinal);
            var ignoredChanged = !_ignoredReadingGroups.SetEquals(ignoredReadingGroups);
            if (account == _account && _readingCandidates.SequenceEqual(readingCandidates) &&
                _backgroundGroups.SequenceEqual(backgroundGroups) && !ignoredChanged &&
                (account is null || _store is not null)) return;
            if (account != _account || !_backgroundGroups.SequenceEqual(backgroundGroups))
            {
                _groupBackgroundRun?.Cancel();
                _backgroundGroups = backgroundGroups.ToArray();
                _groupBackgroundStatus = null;
                _groupBackgroundActivity = null;
                _groupBackgroundFailures.Clear();
            }
            ClearFailureHold();
            var accountChanged = account != _account;
            if (accountChanged)
            {
                _running?.Cancel();
                _store = null;
                _account = account;
                _readingRulesContext = Guid.NewGuid().ToString("N");
                _notice = null;
                _workspaceMemory = ReadWorkspaceMemory(_readWorkspaceMemory);
                _resummaryBlocked = false;
                _refreshRequested = false;
                _flushQuietRequested = false;
                _refreshRequestVersion++;
                _officialNextSummaryUtc = default;
                _officialSummaryCycleActive = false;
            }
            _readingCandidates = readingCandidates.ToArray();
            _ignoredReadingGroups = ignoredReadingGroups.ToHashSet(StringComparer.Ordinal);
            _readingRules = AcademicReadingRule.Defaults();
            if (account is not null && _store is null)
            {
                try
                {
                    var store = _session.OpenAcademicWorkflow(account);
                    store.SelectProviderRecipient(_useQwenProvider, _authorizeExistingProviderScope);
                    _store = store;
                }
                catch { _notice = "学业数据暂时无法打开，请检查本机归档。"; }
            }
            _readingRules = _store?.ReadReadingRules() ?? _readingRules;
            ApplyReadingScope(ResolveReadingScope(_readingRules), accountChanged || ignoredChanged);
            Signal();
        }
        Changed?.Invoke();
        LearningChanged?.Invoke();
    }

    public AcademicDrawerSnapshot GetSnapshot() => ReadSnapshot(includeGroupMemories: true);

    public AcademicDrawerSnapshot GetScheduleSnapshot() => ReadSnapshot(includeGroupMemories: false);

    private AcademicDrawerSnapshot ReadSnapshot(bool includeGroupMemories)
    {
        lock (_gate)
        {
            var availableGroups = _groups.Concat(_communityGroups).Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
            var workflow = _store?.Snapshot(availableGroupIds: availableGroups);
            var scopeChanged = workflow?.EnabledAtUtc is not null &&
                !workflow.GroupIds.Where(group => !_ignoredReadingGroups.Contains(group))
                    .ToHashSet(StringComparer.Ordinal).SetEquals(_groups.Select(item => item.Id));
            var status = _notice ?? (workflow is null ? "连接 QQ 后即可开启学业助手。" :
                workflow.EnabledAtUtc is null ? "确认读取范围后，从近七天的本机消息开始整理。" :
                workflow.RequiresProviderAuthorization ? $"确认 {EffectiveProviderLabel} 的读取范围后继续整理。" :
                !workflow.Enabled ? "后台处理已暂停，已保存的学业事项可继续查看。" :
                _busy ? "正在整理学业通知…" :
                workflow.Failed > 0 ? $"有 {workflow.Failed:N0} 条通知多次处理未完成，可手动重试。" :
                _quietWindowWaitingCount > 0 && _quietWindowMinutes > 0 ?
                    $"已收到 {_quietWindowWaitingCount:N0} 条新消息，等待群静默 {_quietWindowMinutes} 分钟后打包整理（可点刷新立即整理）。" :
                workflow.Pending > 0 ? $"还有 {workflow.Pending:N0} 条通知待处理。" :
                !availableGroups.Overlaps(workflow.GroupIds.Concat(workflow.CommunityGroupIds)) ?
                    "当前没有已授权且可读取的学业群。" :
                "已开启，等待规则组内的新消息。");
            AcademicProfile? profile = null;
            IReadOnlyDictionary<string, string>? unrelated = null;
            if (_store is { } store && workflow is not null)
            {
                try
                {
                    profile = PersonalMemoryPolicy.ForRelevance(_workspaceMemory.Text);
                    unrelated = ClassifyVisibleItems(store, workflow, profile, availableGroups);
                }
                catch (System.IO.InvalidDataException)
                {
                    profile = null;
                    status = "本机学业档案暂时无法读取。学业事项仍可查看。";
                }
            }
            if (_workspaceMemory.Unavailable && workflow is { Enabled: true, RequiresProviderAuthorization: false })
                status = "暂时无法读取记忆文档，待整理通知已保留。请检查文档格式和权限，恢复后会继续整理。";
            var visibleBackgroundGroups = VisibleBackgroundGroups();
            var archive = workflow is { Enabled: true, RequiresProviderAuthorization: false }
                ? _store?.ReadArchiveRefreshProgress(workflow.AuthorizationVersion) : null;
            string? archiveStatus = null;
            if (archive is not null)
            {
                var eligibleOfficial = ScopeIds(_groups);
                var unavailable = workflow!.GroupIds.Count(group =>
                    !eligibleOfficial.Contains(group) && !_ignoredReadingGroups.Contains(group));
                archiveStatus = unavailable > 0
                    ? $"本地补扫待继续 · {unavailable} 个已授权群暂不可读取"
                    : $"本地补扫未完成 · 扫到 {(archive.AfterSentAtUtc ?? archive.StartUtc).ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm}" +
                        $" / {archive.ThroughUtc.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm}";
            }
            var communityActivity = _communityRun is not null
                ? string.Join(" · ", new[] { _communityActiveGroup, _communityActiveStage, _communityStatus }
                    .Where(part => !string.IsNullOrWhiteSpace(part)))
                : _communityStatus;
            if (!_workspaceMemory.Unavailable && workflow is { Enabled: true, RequiresProviderAuthorization: false })
            {
                if (_busy)
                    status = string.Join(" · ", new[] { _activeRunGroupName, _activeRunStage ?? "正在整理学业通知…", archiveStatus }
                        .Where(part => !string.IsNullOrWhiteSpace(part)));
                else if (archiveStatus is not null)
                    status = archiveStatus;
            }
            if (workflow is { Enabled: true, ServiceRetryAtUtc: { } serviceRetry })
            {
                var beijing = serviceRetry.ToOffset(TimeSpan.FromHours(8));
                var nowBeijing = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
                var stamp = beijing.Year != nowBeijing.Year
                    ? beijing.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                    : beijing.ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                status = $"供应商回报额度或频次受限，后台整理暂停至 {stamp} 后再试（以上游提示为准）。新消息继续收取。";
                ModelActivityHub.Current?.ObserveProviderCooldown(serviceRetry, status);
            }
            var canScheduleQuietWindow = workflow is { Enabled: true } &&
                !(workflow.ServiceRetryAtUtc is { } holdUntil && holdUntil > DateTimeOffset.UtcNow);
            var snapshot = new AcademicDrawerSnapshot(workflow, _groups, status, _store is not null && availableGroups.Count > 0,
                workflow is { Enabled: false, EnabledAtUtc: not null } &&
                    workflow.GroupIds.Count + workflow.CommunityGroupIds.Count > 0, workflow?.PreviewFailures ?? 0, scopeChanged,
                _resummaryBlocked)
            {
                Profile = profile,
                UnrelatedItems = unrelated,
                ReadingRules = _store?.ReadReadingRules() ?? AcademicReadingRule.Defaults(),
                ReadingScopesByRule = ReadingScopes(workflow),
                ReadingRulesContext = _store is null ? null : _readingRulesContext,
                EligibleCommunityGroups = _communityGroups,
                CommunityEnabled = workflow?.CommunityGroupIds.Count > 0,
                CommunityRetryPending = _communityFailures > 0,
                CommunityScopeChanged = workflow?.CommunityGroupIds.Count > 0 &&
                    !workflow.CommunityGroupIds.Where(group => !_ignoredReadingGroups.Contains(group))
                        .ToHashSet(StringComparer.Ordinal).SetEquals(_communityGroups.Select(group => group.Id)),
                CommunityStatusText = communityActivity,
                AllVisibleGroups = _backgroundGroups,
                IsBuildingGroupBackgrounds = _groupBackgroundRun is not null,
                GroupBackgroundStatus = _groupBackgroundStatus,
                KnowledgeStatus = _knowledgeStatus,
                GroupBackgroundActivity = _groupBackgroundActivity,
                Clarifications = _store?.ReadClarifications(visibleBackgroundGroups) ?? [],
                ProcessingLedger = _store?.ReadProcessingLedger(availableGroups) ?? [],
                OpenFragments = _store?.ReadOpenFragments(null, DateTimeOffset.UtcNow, availableGroups) ?? [],
                ProcessingLiveState = new AcademicProcessingLiveState(
                    IsActive: _busy || _communityRun is not null || _itemRecheckRun is not null,
                    ActiveGroupName: _busy ? _activeRunGroupName : _communityRun is not null ? _communityActiveGroup : _itemRecheckRun is not null ? (_recheckActiveGroup ?? "单条重核") : null,
                    ActiveStage: _busy ? _activeRunStage ?? "正在整理学业通知…" : _communityRun is not null
                        ? string.Join(" · ", new[] { _communityActiveStage, _communityStatus ?? "正在准备定时整理…" }
                            .Where(part => !string.IsNullOrWhiteSpace(part)))
                        : _itemRecheckRun is not null ? (_recheckActiveStage ?? "正在回查同群原文…") : null,
                    ActiveStartedAtUtc: _busy ? _activeRunStartedUtc : _communityRun is not null ? _communityActiveStartedUtc : _itemRecheckRun is not null ? _recheckActiveStartedUtc : null,
                    PendingCount: workflow?.Pending ?? 0,
                    QuietWaitingGroups: canScheduleQuietWindow ? _quietWaitingGroups : [])
                {
                    ArchiveStatus = archiveStatus,
                    ActiveMessages = _busy ? _activeRunMessages
                        : _communityRun is not null ? _communityActiveMessages
                        : _itemRecheckRun is not null ? _recheckActiveMessages
                        : [],
                    ActiveMessageTotalCount = _busy ? _activeRunMessageTotalCount
                        : _communityRun is not null ? _communityActiveMessageTotalCount
                        : _itemRecheckRun is not null ? _recheckActiveMessages.Count
                        : 0,
                    QuietWaitingMessages = canScheduleQuietWindow ? _quietWaitingMessages : [],
                    QueuedMessageIds = _store?.ReadQueuedMessageIds(availableGroups) ?? []
                },
                IsRefreshing = _busy || _communityRun is not null || _itemRecheckRun is not null || _refreshRequested || _communityRefreshRequested
            };
            if (!includeGroupMemories || _store is null) return snapshot;
            return snapshot with
            {
                GroupBackgrounds = _store.ReadGroupBackgrounds(visibleBackgroundGroups),
                GroupBackgroundNotes = _store.ReadGroupBackgroundNotes(visibleBackgroundGroups),
                GroupMemoryRevisions = _store.ReadGroupMemoryRevisions(visibleBackgroundGroups),
                GroupMemoryEntries = _store.ReadGroupMemoryEntries(visibleBackgroundGroups),
                KnowledgeCards = _store.ReadKnowledgeCards(visibleBackgroundGroups),
                KnowledgeMigratedGroups = _store.ReadKnowledgeMigratedGroups(visibleBackgroundGroups),
                GroupBackgroundOutcomes = _store.ReadGroupBackgroundOutcomes(visibleBackgroundGroups)
                    .Select(outcome => _groupBackgroundFailures.TryGetValue(outcome.GroupId, out var failure)
                        ? outcome with { Failure = failure } : outcome).ToArray()
            };
        }
    }

    public Task EnableAsync(IReadOnlyList<string> groupIds) => ChangeAsync(store =>
    {
        if (groupIds.Count == 0 || !groupIds.ToHashSet(StringComparer.Ordinal).SetEquals(_groups.Select(item => item.Id)))
            throw new InvalidOperationException("通知群范围已变化，请重新确认授权。");
        store.Enable(groupIds.ToArray(), DateTimeOffset.UtcNow);
    }, cancelCurrent: true);

    public Task SetPausedAsync(bool paused) => ChangeAsync(store =>
    {
        if (paused)
        {
            store.Disable();
            _quietWaitingGroups = [];
            _quietWaitingMessages = [];
            _quietWindowWaitingCount = 0;
            _quietWindowWakeUtc = default;
        }
        else
        {
            var snapshot = store.Snapshot(includeTimetableItems: false);
            if (snapshot.RequiresProviderAuthorization)
                throw new InvalidOperationException($"请先确认 {EffectiveProviderLabel} 的读取授权。");
            store.ResumeReading(DateTimeOffset.UtcNow);
        }
    }, cancelCurrent: true);

    public Task RetryAsync() => ChangeAsync(store =>
    {
        _modelPrepared = false;
        _resummaryBlocked = false;
        ClearFailureHold();
        _officialNextSummaryUtc = default;
        var now = DateTimeOffset.UtcNow;
        if (store.QueueAllFailedCommunityRetries(now) > 0) SignalCommunity();
        store.RetryPending(now);
    });

    public Task RefreshAsync() => ChangeAsync(store =>
    {
        var snapshot = store.Snapshot(includeTimetableItems: false);
        if (!snapshot.Enabled || snapshot.RequiresProviderAuthorization)
            throw new InvalidOperationException("请先开启已授权范围的学业整理。");
        var now = DateTimeOffset.UtcNow;
        _modelPrepared = false;
        _resummaryBlocked = false;
        _officialNextSummaryUtc = default;
        _officialSummaryCycleActive = false;
        ClearFailureHold();
        store.StartArchiveRefresh(snapshot.AuthorizationVersion, now);
        store.StartResummary(snapshot.AuthorizationVersion, force: true);
        _refreshRequestVersion++;
        _refreshRequested = true;
        _flushQuietRequested = false;
        _communityRefreshRequested = snapshot.CommunityGroupIds.Count != 0;
        if (_communityRefreshRequested) SignalCommunity();
    }, cancelCurrent: true);

    public Task FlushQuietWindowAsync() => ChangeAsync(store =>
    {
        var snapshot = store.Snapshot(includeTimetableItems: false);
        if (!snapshot.Enabled || snapshot.RequiresProviderAuthorization)
            throw new InvalidOperationException("请先开启已授权范围的学业整理。");
        _officialNextSummaryUtc = default;
        _quietWindowWakeUtc = null;
        _flushQuietRequested = true;
        ClearFailureHold();
    });

    public Task ClearPendingQueueAsync() => ChangeAsync(store =>
    {
        _refreshRequested = false;
        _flushQuietRequested = false;
        _communityRefreshRequested = false;
        _officialNextSummaryUtc = default;
        _officialSummaryCycleActive = false;
        _quietWindowWakeUtc = null;
        _quietWindowWaitingCount = 0;
        _quietWaitingGroups = [];
        _quietWaitingMessages = [];
        _quietWaitingMessageIds = [];
        ClearFailureHold();
        store.ClearPendingQueue();
    }, cancelCurrent: true);
    public Task ImportPreviewAsync() => ChangeAsync(store => store.ConfirmPreview());
    internal Task ImportTimetableAsync(string termId, string termName, string sourceUrl,
        IReadOnlyCollection<AcademicCourseOccurrence> occurrences, DateTimeOffset importedAtUtc, string? expectedAccount = null) =>
        ChangeAsync(store =>
        {
            if (expectedAccount is not null && _account != expectedAccount)
                throw new InvalidOperationException("QQ 账号已变化，请重新导入课表。");
            store.ReplaceTimetable(termId, termName, sourceUrl, occurrences, importedAtUtc);
        });
    public Task SetCompletedAsync(string itemId, bool completed) =>
        ChangeAsync(store => store.RecordUserChange(completed ? "标记已完成" : "取消已完成", () => store.SetCompleted(itemId, completed)));
    public Task SetItemDispositionAsync(string itemId, AcademicItemDisposition disposition) => ChangeAsync(store =>
    {
        var availableGroups = _groups.Concat(_communityGroups).Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        var item = store.ReadVisibleDispositionItem(itemId, availableGroups);
        string? unrelatedReason = null;
        if (item.GetDisposition() != item.GetDisposition(autoUnrelated: true))
        {
            try
            {
                // Automatic routing may depend on corroborating items. An explicit folder already determines the origin.
                var workflow = store.Snapshot(availableGroupIds: availableGroups);
                var profile = PersonalMemoryPolicy.ForRelevance(_workspaceMemory.Text);
                unrelatedReason = ClassifyVisibleItems(store, workflow, profile, availableGroups, itemId).GetValueOrDefault(itemId);
            }
            catch (InvalidDataException) { /* The drawer also falls back to the recorded disposition. */ }
        }
        var label = disposition switch
        {
            AcademicItemDisposition.Read => "移至已读",
            AcademicItemDisposition.Held => "移入挂起",
            AcademicItemDisposition.Pending => "移回待确认",
            AcademicItemDisposition.Unrelated => "标为与我无关",
            _ => "移动事项"
        };
        store.RecordUserChange(label, () => store.SetItemDisposition(itemId, disposition, unrelatedReason));
    });

    private IReadOnlyDictionary<string, string> ClassifyVisibleItems(AcademicWorkflowStore store,
        AcademicWorkflowSnapshot workflow, AcademicProfile profile, IReadOnlySet<string> availableGroups, string? onlyItemId = null) =>
        AcademicNoticeRelevance.Classify(workflow, profile, store.ReadProfileKeptItemIds(), _workspaceMemory.Text,
            workflow.CommunityGroupIds.ToHashSet(StringComparer.Ordinal), store.ReadActiveRelevanceRules(availableGroups), onlyItemId);

    public Task RestoreReadItemAsync(string itemId) => ChangeAsync(store =>
    {
        var availableGroups = _groups.Concat(_communityGroups).Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        var item = store.ReadVisibleDispositionItem(itemId, availableGroups);
        AcademicCandidate? recovered = null;
        if (_account is { } account && item is { Disposition: null, Status: AcademicItemStatus.Dismissed,
            Value: { Change: AcademicChange.Create, Date: null, DateOptions: null, UnrepresentableRange: null } })
        {
            var workflow = store.Snapshot(includeTimetableItems: false, availableGroupIds: availableGroups);
            var allowed = _groups.Where(group => workflow.GroupIds.Contains(group.Id, StringComparer.Ordinal))
                .ToDictionary(group => group.Id, group => group.Name, StringComparer.Ordinal);
            recovered = RecoverStoredSchedule(account, allowed, item, _lifetime.Token);
        }
        store.RecordUserChange("恢复已读事项", () => store.RestoreReadItem(itemId, recovered));
    });

    public Task PlaceHeldItemAsync(string itemId, DateOnly date, TimeOnly? time) => ChangeAsync(store =>
    {
        RequireVisibleDispositionItem(GetSnapshot(), itemId);
        store.RecordUserChange("排入周历", () => store.PlaceHeldItem(itemId, date, time));
    });

    public Task RescheduleWeekItemAsync(string itemId, DateOnly date, TimeOnly? time) => ChangeAsync(store =>
    {
        RequireVisibleDispositionItem(GetSnapshot(), itemId);
        store.RecordUserChange("调整周历时间", () => store.RescheduleWeekItem(itemId, date, time));
    });

    public Task DeleteWeekItemAsync(string itemId) => ChangeAsync(store =>
    {
        RequireVisibleDispositionItem(GetSnapshot(), itemId);
        store.RecordUserChange("删除周历事项", () => store.DeleteWeekItem(itemId));
    });

    private static void RequireVisibleDispositionItem(AcademicDrawerSnapshot snapshot, string itemId)
    {
        if (snapshot.Workflow?.Items.Any(item => item.Id == itemId && item.Timetable is null) != true)
            throw new InvalidOperationException("这条事项已变化，请刷新后再操作。");
    }

    public Task ResolveReviewAsync(string itemId, bool accept) => ChangeAsync(store =>
    {
        store.RecordUserChange(accept ? "确认接受事项" : "忽略待确认事项", () =>
        {
            if (accept) store.Approve(itemId);
            else store.Dismiss(itemId);
        });
    });

    public Task DismissReviewBeforeAsync(DateTimeOffset cutoffExclusiveUtc)
    {
        var count = 0;
        return ChangeAsync(store =>
        {
            var visibleGroups = _groups.Concat(_communityGroups).Select(group => group.Id)
                .ToHashSet(StringComparer.Ordinal);
            var unrelatedIds = GetSnapshot().UnrelatedItems?.Keys.ToHashSet(StringComparer.Ordinal);
            store.RecordUserChange("批量忽略旧待确认", () =>
                count = store.DismissReviewsBefore(cutoffExclusiveUtc, visibleGroups, unrelatedIds));
        }, cancelCurrent: true, completionNotice: () => count == 0
            ? "没有符合发送时间条件的待确认事项。"
            : $"已忽略 {count} 项旧待确认事项；昨天和今天的消息、已采用事项及课表保留。");
    }

    internal IReadOnlyList<AcademicFeedbackEntry> ReadFeedback()
    {
        lock (_gate) return _disposed ? [] : _store?.ReadFeedback() ?? [];
    }

    internal Task ClearFeedbackAsync() => ChangeAsync(store => store.ClearFeedback(), cancelCurrent: true);

    public Task SaveAsync(AcademicDrawerDraft draft) => ChangeAsync(store =>
    {
        store.RecordUserChange(draft.Id is null ? "新增事项" : "编辑事项", () =>
            store.SaveManual(draft.Id, new(draft.Title, draft.Kind, "", draft.Course, draft.Date, draft.Time,
                draft.Location, Details: draft.Details, EndTime: draft.EndTime)));
    });

    public Task SaveProfileAsync(AcademicProfile profile) => Task.FromException(
        new InvalidOperationException("个人资料已合并到整体记忆，请在记忆管理中编辑并保存。"));

    public Task MarkItemUnrelatedAsync(string itemId) =>
        ChangeAsync(store => store.RecordUserChange("标为与我无关", () => store.MarkItemUnrelated(itemId)));

    public Task DeleteUnrelatedItemAsync(string itemId) => ChangeAsync(store =>
    {
        var snapshot = GetSnapshot();
        var item = snapshot.Workflow?.Items.FirstOrDefault(entry => entry.Id == itemId);
        if (item?.GetDisposition(snapshot.UnrelatedItems?.ContainsKey(itemId) == true) != AcademicItemDisposition.Unrelated)
            throw new InvalidOperationException("此事项已不在与我无关中，请刷新后再试。");
        store.RecordUserChange("删除与我无关事项", () => store.DeleteUnrelatedItem(itemId));
    });

    public async Task<string?> UndoAsync()
    {
        string? undone = null;
        await ChangeAsync(store => undone = store.Undo(),
            completionNotice: () => undone is null ? "" : $"已撤回：{undone}").ConfigureAwait(false);
        return undone;
    }

    public async Task<string?> RedoAsync()
    {
        string? redone = null;
        await ChangeAsync(store => redone = store.Redo(),
            completionNotice: () => redone is null ? "" : $"已重做：{redone}").ConfigureAwait(false);
        return redone;
    }

    public Task KeepItemAsync(string itemId) => ChangeAsync(store =>
        store.KeepProfileItem(itemId, GetSnapshot().UnrelatedItems?.GetValueOrDefault(itemId)?.StartsWith(
            AcademicNoticeRelevance.LearnedReasonPrefix, StringComparison.Ordinal) == true));

    internal Task ImportProfileAsync(AcademicProfile staged, string expectedAccount) => ChangeAsync(store =>
    {
        if (_account != expectedAccount) throw new InvalidOperationException("QQ 账号已变化，请重新导入学业档案。");
        if (store.HasSavedProfile()) return;
        var current = store.ReadProfile(_profileDisplayName());
        var supplied = staged.Courses.Select(course => AcademicProfileDiscoveryService.CourseKey(course.Name)).ToHashSet(StringComparer.Ordinal);
        store.SaveProfile(staged with
        {
            DisplayName = staged.DisplayName ?? current.DisplayName,
            University = staged.University ?? current.University,
            Courses = [.. staged.Courses, .. current.Courses.Where(course =>
                !supplied.Contains(AcademicProfileDiscoveryService.CourseKey(course.Name)))]
        });
    });

    public async Task<AcademicProfileDiscovery?> DiscoverProfileAsync()
    {
        AcademicWorkflowStore? store;
        string? account;
        lock (_gate)
        {
            if (_disposed) return null;
            store = _store;
            account = _account;
        }
        if (store is null || account is null) return null;
        var token = _lifetime.Token;
        var displayName = _profileDisplayName();
        var result = await Task.Run(() => _session.DiscoverAcademicProfile(account, store.ReadProfile(displayName),
            store.Snapshot().Timetables, displayName, token), token);
        lock (_gate) return _disposed || !ReferenceEquals(store, _store) ? null : result;
    }

    public Task OpenEvidenceAsync(AcademicSource source)
    {
        lock (_gate)
            if (_disposed || _account is null) return Task.CompletedTask;
        return _showEvidence(source);
    }

    private Task ChangeAsync(Action<AcademicWorkflowStore> change, bool cancelCurrent = false,
        Func<string>? completionNotice = null)
    {
        // Capture the account at the call site without making the dispatcher wait for a background reader.
        var expected = _store;
        return Task.Run(() =>
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (expected is null || !ReferenceEquals(expected, _store))
                    throw new InvalidOperationException("本机 QQ 归档已变化，请重新操作。");
                if (cancelCurrent)
                {
                    _itemRecheckRun?.Cancel();
                    ResetLearningRun();
                    _running?.Cancel();
                    ResetCommunityRun();
                    ClearFailureHold();
                }
                change(expected);
                _notice = completionNotice?.Invoke();
                Signal();
            }
            Changed?.Invoke();
        });
    }

    private bool CanTrackMessage(string account, string groupId)
    {
        lock (_gate)
            return !_disposed && account == _account && _groups.Any(group => group.Id == groupId) &&
                _store?.IsEnabledFor(groupId) == true;
    }

    private bool CanTrackHistoryMessage(string account, string groupId, DateTimeOffset sentAtUtc)
    {
        lock (_gate)
            return !_disposed && account == _account && _groups.Any(group => group.Id == groupId) &&
                _store?.CanReceiveHistoryMessage(groupId, sentAtUtc, DateTimeOffset.UtcNow) == true;
    }

    private void OnMessageArchived()
    {
        lock (_gate)
            if (!_disposed) Signal();
    }

    internal void NotifyWorkspaceMemoryChanged()
    {
        var memory = ReadWorkspaceMemory(_readWorkspaceMemory);
        lock (_gate)
        {
            if (_disposed) return;
            _workspaceMemory = memory;
            ResetLearningRun();
            _running?.Cancel();
            _itemRecheckRun?.Cancel();
            ResetCommunityRun();
            Signal();
        }
        Changed?.Invoke();
        LearningChanged?.Invoke();
    }

    private (string? Text, bool Unavailable) CaptureWorkspaceMemory(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var memory = ReadWorkspaceMemory(_readWorkspaceMemory);
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_workspaceMemory == memory) return memory;
            _workspaceMemory = memory;
        }
        Changed?.Invoke();
        return memory;
    }

    internal static (string? Text, bool Unavailable) ReadWorkspaceMemory(Func<string?>? read)
    {
        try
        {
            return (WorkspaceMemoryPrompt.Capture(read?.Invoke(), code => new LocalAiException(code, "学业记忆文档无效。")), false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or System.Security.SecurityException or LocalAiException)
        {
            return (null, true);
        }
    }

    private void Signal()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
        SignalLearning();
    }

    private async Task WorkAsync()
    {
        var stop = _lifetime.Token;
        try
        {
            await _backgroundWorkersReady.Task.WaitAsync(stop).ConfigureAwait(false);
            while (!stop.IsCancellationRequested)
            {
                bool more;
                long refreshVersion;
                lock (_gate) refreshVersion = _refreshRequestVersion;
                try
                {
                    bool held;
                    lock (_gate) held = DateTimeOffset.UtcNow < _retryAfterUtc;
                    if (held) more = false;
                    else
                    {
                        more = await ProcessAsync(stop);
                        lock (_gate) _failureStreak = 0;
                    }
                }
                catch (OperationCanceledException) { more = false; }
                catch (AcademicPreviewVolumeException)
                {
                    SetNotice($"近七天的本机记录超过 {AcademicWorkflowStore.MaximumPreviewSources:N0} 条，预览暂未生成。可缩小授权群范围后重试。");
                    more = false;
                }
                catch
                {
                    lock (_gate)
                    {
                        if (refreshVersion == _refreshRequestVersion)
                        {
                            _retryAfterUtc = DateTimeOffset.UtcNow + FailurePause(++_failureStreak);
                            _refreshRequested = false;
                        }
                    }
                    SetNotice("学业数据暂未处理，可在学业页重试。");
                    more = false;
                }
                if (!more)
                {
                    bool changed;
                    TimeSpan wait = TimeSpan.FromSeconds(15);
                    lock (_gate)
                    {
                        changed = refreshVersion == _refreshRequestVersion && _refreshRequested;
                        if (changed) _refreshRequested = false;
                        if (_quietWindowWakeUtc is { } wakeAt)
                        {
                            var remaining = wakeAt - DateTimeOffset.UtcNow;
                            if (remaining <= TimeSpan.Zero) wait = TimeSpan.FromMilliseconds(200);
                            else if (remaining < wait) wait = remaining + TimeSpan.FromMilliseconds(150);
                        }
                    }
                    if (changed) Changed?.Invoke();
                    await _wake.WaitAsync(wait, stop);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    /// <summary>Pause after the given number of consecutive unexpected failures: 30 s, doubling, at most 15 minutes.</summary>
    internal static TimeSpan FailurePause(int consecutiveFailures) =>
        TimeSpan.FromSeconds(Math.Min(900, 15 << Math.Clamp(consecutiveFailures, 1, 6)));

    /// <summary>
    /// Pause before repeating work that just failed: <paramref name="first"/> after one failure, doubling
    /// with each further consecutive failure, at most <paramref name="maximum"/>. A fixed pause would
    /// resend the same material to the model at that rate for as long as the failure lasts.
    /// </summary>
    internal static TimeSpan GrowingPause(TimeSpan first, TimeSpan maximum, int consecutiveFailures)
    {
        var ticks = first.Ticks << (Math.Clamp(consecutiveFailures, 1, 16) - 1);
        return ticks < maximum.Ticks ? TimeSpan.FromTicks(ticks) : maximum;
    }

    // Callers hold _gate. A manual retry or a changed account or group scope starts afresh.
    private void ClearFailureHold()
    {
        _failureStreak = 0;
        _modelOutageStreak = 0;
        _retryAfterUtc = default;
    }

    /// <summary>
    /// Failures of the model service itself, not of the notices sent to it. A per-request timeout is not
    /// included: one unusually long notice can cause it, and its bounded attempts must still run out.
    /// </summary>
    internal static bool IsModelOutage(string code) => code is "rate_limited" or "provider_rate_limited" or
        "provider_unavailable" or "provider_transport_failed" or "connection_failed" or "cli_unavailable";

    /// <summary>Pause after consecutive model outages: 5 minutes, doubling, at most 1 hour.</summary>
    internal static TimeSpan ModelOutagePause(int consecutiveOutages) =>
        GrowingPause(TimeSpan.FromMinutes(5), TimeSpan.FromHours(1), consecutiveOutages);


    private AcademicCandidate RecoverStoredSchedule(string account, Dictionary<string, string> allowed,
        AcademicItem item, CancellationToken token, AcademicCandidate? previous = null)
    {
        AcademicCandidate? recovered = null;
        var contentSources = item.ContentSources();
        foreach (var source in contentSources)
        {
            token.ThrowIfCancellationRequested();
            if (source.IsCommunity || !allowed.ContainsKey(source.GroupId)) continue;
            var text = AcademicNoticeContextSelector.PlainText(_session.ReadAcademicSource(account, source));
            if (text.Length == 0 && contentSources.Count == 1) text = item.Value.Evidence;
            if (!text.Contains(item.Value.Evidence, StringComparison.Ordinal)) continue;
            var candidate = AcademicNoticeExtractor.RecoverGroundedSchedule(item.Value, new(source, text), previous);
            if (candidate == item.Value) continue;
            if (recovered is not null && ((candidate.Date, candidate.Time, candidate.EndTime, candidate.Title, candidate.DisplayTitle) !=
                (recovered.Date, recovered.Time, recovered.EndTime, recovered.Title, recovered.DisplayTitle) ||
                candidate.ScheduleWording != recovered.ScheduleWording || candidate.UnrepresentableRange != recovered.UnrepresentableRange ||
                !candidate.DateOptions.GetValueOrDefault().AsSpan().SequenceEqual(recovered.DateOptions.GetValueOrDefault().AsSpan())))
                return item.Value;
            recovered ??= candidate;
        }
        return recovered ?? item.Value;
    }

    private sealed class OfficialDispatchDeferredException : Exception { }

    private async Task<bool> ProcessAsync(CancellationToken stop)
    {
        AcademicWorkflowStore store;
        AcademicWorkflowSnapshot snapshot;
        string account;
        Dictionary<string, string> allowed;
        CancellationTokenSource operation;
        IReadOnlySet<string> ignoredReadingGroups;
        AcademicGroupBackgroundModelSelection? selectedProvider;
        lock (_gate)
        {
            if (_groupBackgroundRun is not null || _itemRecheckRun is not null || _store is not { } current || _account is not { } currentAccount ||
                current.Snapshot(includeTimetableItems: false) is not { Enabled: true, EnabledAtUtc: not null, RequiresProviderAuthorization: false } state)
                return false;
            store = current;
            account = currentAccount;
            snapshot = state;
            selectedProvider = CaptureProviderOverride();
            ignoredReadingGroups = _ignoredReadingGroups;
            var authorized = state.GroupIds.ToHashSet(StringComparer.Ordinal);
            allowed = _groups.Where(group => authorized.Contains(group.Id) && !ignoredReadingGroups.Contains(group.Id))
                .ToDictionary(group => group.Id, group => group.Name, StringComparer.Ordinal);
            operation = _running = CancellationTokenSource.CreateLinkedTokenSource(stop);
        }
        var token = operation.Token;
        AcademicJob[] attempted = [];
        try
        {
            // Read on the worker once. Every model call in this batch uses this exact snapshot.
            var memory = CaptureWorkspaceMemory(token);
            var repairGroups = allowed.Keys.Order(StringComparer.Ordinal).ToArray();
            if (repairGroups.Length > 0 && store.GetScheduleRepairItems(repairGroups) is { } legacyItems)
            {
                var repairs = new List<(AcademicItem Original, AcademicCandidate Value)>();
                foreach (var item in legacyItems)
                {
                    var previous = item.TargetItemId is { } id ? snapshot.Items.FirstOrDefault(saved => saved.Id == id &&
                        saved.Sources.Any(old => !old.IsCommunity && item.Sources.Any(source =>
                            source.GroupId == old.GroupId && source.SentAtUtc > old.SentAtUtc)))?.Value : null;
                    var recovered = RecoverStoredSchedule(account, allowed, item, token, previous);
                    if (recovered != item.Value) repairs.Add((item, recovered));
                }
                bool changed;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    changed = store.ApplyScheduleRepairs(repairGroups, repairs);
                }
                if (changed) Changed?.Invoke();
            }
            if (allowed.Count > 0 && !memory.Unavailable)
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    store.EnsureArchiveReconciliation(snapshot.AuthorizationVersion, DateTimeOffset.UtcNow, ignoredReadingGroups);
                    store.StartResummary(snapshot.AuthorizationVersion);
                }

            var receiptCapacity = Math.Min(24, AcademicWorkflowStore.MaximumPendingJobs - snapshot.Pending);
            if (receiptCapacity > 0) ReceiveRealtimeJobs(account, store, allowed, receiptCapacity, token);
            var archiveRefreshPending = ReceiveArchiveRefreshPage(account, store, allowed, snapshot.AuthorizationVersion, ignoredReadingGroups, token);
            if (store.ReadAcademicServiceHoldUtc(DateTimeOffset.UtcNow) is not null)
            {
                await RefreshServiceIdentityAsync(store, token);
                if (store.ReadAcademicServiceHoldUtc(DateTimeOffset.UtcNow) is not null) return archiveRefreshPending;
            }
            var learningSettings = store.ReadLearningSnapshot().Settings;
            var quietMinutes = learningSettings.OfficialGroupQuietWindowMinutes;
            // The organizing interval applies when the quiet window is off, or on top of it when the advanced option
            // asks for both.
            var intervalApplies = quietMinutes == 0 || learningSettings.Advanced.OfficialCadence == AcademicOfficialCadence.Both;
            var maxAgeMinutes = learningSettings.OfficialGroupMaxAgeMinutes;
            bool bypassQuiet;
            bool wasRefreshRequested;
            bool wasFlushQuietRequested;
            lock (_gate)
            {
                wasRefreshRequested = _refreshRequested;
                wasFlushQuietRequested = _flushQuietRequested;
                bypassQuiet = wasRefreshRequested || wasFlushQuietRequested || archiveRefreshPending;
            }
            var jobs = store.GetDueJobsWithQuietWindow(DateTimeOffset.UtcNow, AcademicNoticeExtractor.MaximumBatchSize,
                allowed.Keys.ToHashSet(StringComparer.Ordinal), TimeSpan.FromMinutes(quietMinutes),
                TimeSpan.FromMinutes(maxAgeMinutes), bypassQuiet,
                out var nextQuietWake, out var quietWaiting, out var waitingGroups, out var waitingJobs);
            var waitingIds = waitingJobs.Take(AcademicProcessingLedgerBuilder.MaximumLivePreviewMessages)
                .Select(job => job.Source.MessageId).ToArray();
            IReadOnlyList<AcademicProcessingLiveMessage>? nextQuietMessages = null;
            bool needQuietMessageRefresh;
            lock (_gate) needQuietMessageRefresh = !_quietWaitingMessageIds.SequenceEqual(waitingIds, StringComparer.Ordinal);
            if (needQuietMessageRefresh)
                nextQuietMessages = waitingJobs.Count == 0 ? [] : BuildQuietWaitingMessages(account, waitingJobs, token);
            var quietStatusChanged = false;
            lock (_gate)
            {
                if (_quietWindowWakeUtc != nextQuietWake || _quietWindowWaitingCount != quietWaiting ||
                    _quietWindowMinutes != quietMinutes || !_quietWaitingGroups.SequenceEqual(waitingGroups) ||
                    nextQuietMessages is not null)
                {
                    _quietWindowWakeUtc = nextQuietWake;
                    _quietWindowWaitingCount = quietWaiting;
                    _quietWindowMinutes = quietMinutes;
                    _quietWaitingGroups = waitingGroups;
                    if (nextQuietMessages is not null)
                    {
                        _quietWaitingMessages = nextQuietMessages;
                        _quietWaitingMessageIds = waitingIds;
                    }
                    quietStatusChanged = true;
                }
            }
            if (quietStatusChanged) Changed?.Invoke();
            if (allowed.Count > 0 && !snapshot.PreviewSeeded && jobs.All(job => job.IsPreview))
            {
                var initial = _session.ReadAcademicPreviewSources(account, allowed, snapshot.EnabledAtUtc!.Value, token);
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    store.SeedPreview(initial, snapshot.AuthorizationVersion);
                }
                SetNotice(null, true);
                return true;
            }
            if (jobs.Count == 0)
            {
                var clearedFlush = false;
                lock (_gate)
                {
                    clearedFlush = _flushQuietRequested;
                    _flushQuietRequested = false;
                    if (_officialSummaryCycleActive && !archiveRefreshPending)
                    {
                        _officialSummaryCycleActive = false;
                        // The cycle-wide cooldown applies only when per-group quiet-window debouncing is off, so the
                        // two timers never stack on top of each other unless the advanced option asks for both.
                        if (intervalApplies)
                            _officialNextSummaryUtc = DateTimeOffset.UtcNow.AddMinutes(
                                store.ReadLearningSnapshot().Settings.OfficialSummaryDelayMinutes);
                    }
                }
                if (archiveRefreshPending) return true;
                var more = !memory.Unavailable && await ResummarizeAsync(store, account, allowed, snapshot, token, memory.Text, selectedProvider);
                if (!more)
                {
                    var notify = clearedFlush;
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        if (_refreshRequested)
                        {
                            _refreshRequested = false;
                            notify = true;
                            var current = store.Snapshot(includeTimetableItems: false);
                            if (!_resummaryBlocked && !memory.Unavailable)
                            {
                                var summaryGroups = allowed.Keys.Concat(_communityGroups.Where(group =>
                                        current.CommunityGroupIds.Contains(group.Id, StringComparer.Ordinal)).Select(group => group.Id))
                                    .ToHashSet(StringComparer.Ordinal);
                                var result = store.GetResummaryBatch(summaryGroups,
                                    snapshot.AuthorizationVersion, 1);
                                if (store.ReadArchiveRefreshProgress(snapshot.AuthorizationVersion) is not null)
                                    _notice = "本机归档补扫尚未完成，部分批次已保存。";
                                else if (result.Pending > 0)
                                    _notice ??= $"仍有 {result.Pending:N0} 项待重新整理，可重试刷新。";
                                else _notice = current.Pending > 0
                                    ? $"本轮刷新结束，仍有 {current.Pending:N0} 条通知等待重试。"
                                    : $"刷新完成，重新整理 {result.Updated + result.Skipped:N0} 项，更新 {result.Updated:N0} 项。" +
                                        (result.Rejected > 0 ? $" {result.Rejected:N0} 项输出未通过核验，已保留原内容。" : "");
                            }
                        }
                    }
                    if (notify) Changed?.Invoke();
                }
                return more;
            }
            var first = jobs[0];
            // Retrying separately lets a malformed or unusually dense notice
            // fail independently of the other notices in its original batch.
            var batch = first.Attempts > 0 || first.ManualRetryGranted ? [first] : jobs.Where(job =>
                job.Attempts == 0 && !job.ManualRetryGranted && job.Source.GroupId == first.Source.GroupId && job.IsPreview == first.IsPreview).ToArray();
            if (!first.IsPreview)
            {
                lock (_gate)
                {
                    if (intervalApplies && !_refreshRequested && !_flushQuietRequested && !_officialSummaryCycleActive &&
                        DateTimeOffset.UtcNow < _officialNextSummaryUtc) return false;
                    _officialSummaryCycleActive = true;
                }
            }
            var notices = new List<AcademicNotice>();
            var anchors = new List<CanonicalMessage?>();
            var selected = new List<AcademicJob>();
            var characters = 0;
            const int maximumAnchorCharacters = AcademicNoticeExtractor.MaximumBatchCharacters / 2;
            foreach (var job in batch)
            {
                token.ThrowIfCancellationRequested();
                var message = _session.ReadAcademicSource(account, job.Source);
                var text = AcademicNoticeContextSelector.PlainText(message);
                if (selected.Count != 0 && text.Length + characters > maximumAnchorCharacters) break;
                selected.Add(job);
                anchors.Add(message);
                var reading = ReadingOptionsFor(job.Source);
                notices.Add(new(job.Source, text, message?.SenderDisplayName)
                {
                    RepairFeedback = job.RetryFeedback,
                    LinkedUrls = AcademicNoticeMaterialReader.ArchivedUrls(message),
                    ReadsWebLinks = reading.ReadWebLinks,
                    MediaReferences = AcademicNoticeContextSelector.MediaOf(message, job.Source)
                });
                characters += text.Length;
            }
            if (CaptureExactDuplicateCatalog(store, first.IsPreview, token) is { } catalog)
            {
                var started = DateTimeOffset.UtcNow;
                var eligibleIds = selected.Where(job => !job.ReplacesEarlierResults)
                    .Select(job => job.Source.MessageId).ToHashSet(StringComparer.Ordinal);
                var matches = await FindExactDuplicatesAsync(account, catalog,
                    notices.Where(notice => eligibleIds.Contains(notice.Source.MessageId)).ToArray(), token);
                IReadOnlyList<AcademicExactDuplicateMatch> accepted;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(store, _store)) return false;
                    accepted = store.ApplyOfficialExactDuplicates(catalog, matches, selected, DateTimeOffset.UtcNow);
                    RecordExactDuplicateRuns(store, AcademicProcessingRunMode.Official, accepted, started);
                }
                if (accepted.Count > 0)
                {
                    var handledIds = accepted.Select(match => match.Notice.Source.MessageId).ToHashSet(StringComparer.Ordinal);
                    for (var index = selected.Count - 1; index >= 0; index--)
                    {
                        if (!handledIds.Contains(selected[index].Source.MessageId)) continue;
                        characters -= notices[index].Text.Length;
                        selected.RemoveAt(index);
                        notices.RemoveAt(index);
                        anchors.RemoveAt(index);
                    }
                    _session.MarkConversationsSummarized(account,
                        accepted.Select(match => (match.Notice.Source.GroupId, match.Notice.Source.SentAtUtc)));
                    SetNotice(null, true);
                    if (selected.Count == 0) return true;
                }
            }
            if (memory.Unavailable) return false;
            var model = SummaryModel(store.ReadLearningSnapshot().Settings, selectedProvider);
            if (!await PrepareModelAsync(model, token)) return false;
            IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> extracted;
            string? dispatchedAccount = null;
            var batchStartedUtc = DateTimeOffset.UtcNow;
            var batchGroupId = first.Source.GroupId;
            var batchGroupName = first.Source.GroupName;
            var triggerReason = first.ManualRetryGranted ? "手动重试一次" : first.Attempts > 0 ? "失败重试"
                : selected.Any(job => job.ReplacesEarlierResults) ? "手动重跑批次"
                : wasFlushQuietRequested ? "手动立即整理"
                : wasRefreshRequested ? "全面刷新"
                : quietMinutes > 0 ? "新消息静默封批"
                : "新消息到达";
            SetBusy(true, batchGroupName, $"准备本批 {notices.Count} 条通知的上下文和附件…", batchStartedUtc, notices);
            try
            {
                token.ThrowIfCancellationRequested();
                await AttachContextAsync(account, snapshot.EnabledAtUtc!.Value, notices, anchors, selected.Select(job => job.IsPreview).ToArray(),
                    AcademicNoticeExtractor.MaximumBatchCharacters - Math.Min(characters, maximumAnchorCharacters), token).ConfigureAwait(false);
                await AttachMediaAsync(account, snapshot.EnabledAtUtc!.Value.AddDays(-7), notices, token);
                // Commit one image-budget batch at a time. Later batches have not been sent and keep their full budget.
                var firstImageBatch = AcademicNoticeMediaReader.SplitByImageBudget(notices).FirstOrDefault();
                if (firstImageBatch is not null && firstImageBatch.Count < notices.Count)
                {
                    var retainedIds = firstImageBatch.Select(notice => notice.Source.MessageId).ToHashSet(StringComparer.Ordinal);
                    notices.RemoveAll(notice => !retainedIds.Contains(notice.Source.MessageId));
                    selected.RemoveAll(job => !retainedIds.Contains(job.Source.MessageId));
                }
                // Fragments left on earlier messages of this group, so a new message can complete one.
                var openFragments = store.ReadOpenFragments(batchGroupId, DateTimeOffset.UtcNow);
                if (openFragments.Count > 0)
                    for (var index = 0; index < notices.Count; index++)
                        notices[index] = notices[index] with { OpenFragments = openFragments };
                var dynamicMemory = BuildNoticeMemory(store, notices);
                var verification = VerificationOptionsFor(first.Source);
                using var checks = UseChecksOf(model, first.Source);
                SetBusy(true, batchGroupName, $"模型正在提炼并核对本批 {notices.Count} 条通知", batchStartedUtc, notices);
                bool sent = false;
                extracted = await ExtractWithContextExpansionAsync(account, store, notices, part => BackgroundLocalAiClient.OnDispatchAsync(model.Client, () =>
                {
                    if (!sent)
                    {
                        token.ThrowIfCancellationRequested();
                        dispatchedAccount = store.CaptureAcademicAccount();
                        attempted = store.BeginOfficialAttempts(selected, DateTimeOffset.UtcNow);
                        if (attempted.Length == 0) throw new OfficialDispatchDeferredException();
                        selected = attempted.ToList();
                        sent = true;
                    }
                }, () => part is [var longNotice] && longNotice.Text.Length > maximumAnchorCharacters
                        ? ExtractLongNoticeAsync(longNotice, token, memory.Text, null, dynamicMemory, model,
                            verification.VerifyWithProgram, verification.VerifyWithAi, useQueueForRepair: true)
                        : model.Extractor.ExtractAsync(part, token, memory.Text, null, dynamicMemory,
                            model.ModelId, model.ReasoningEffort, acceptPartialResults: true,
                            verifyWithProgram: verification.VerifyWithProgram, verifyWithAi: verification.VerifyWithAi, useQueueForRepair: true)), token);
            }
            catch (OfficialDispatchDeferredException) { return false; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (LocalAiException error) when (error.IsAccountQuota || IsModelOutage(error.Code) ||
                error.Code is "authentication_failed" or "credential_unavailable" or "model_not_listed")
            {
                _modelPrepared = false;
                var waitingForAccount = await ObserveServiceQuotaAsync(store, error, token, dispatchedAccount);
                var now = DateTimeOffset.UtcNow;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    var retryAt = error.RetryAtUtc ?? now + ModelOutagePause(++_modelOutageStreak);
                    store.FinishOfficialAttempts(selected, now, waitingForAccount ? null : retryAt, waitingForAccount: waitingForAccount);
                }
                RecordBatchFailureSafe(store, AcademicProcessingRunMode.Official, batchStartedUtc, batchGroupId,
                    batchGroupName, model.ModelId, notices, error, triggerReason, model.ReasoningEffort);
                SetNotice("服务暂未完成本批通知，已保存处理进度。", true);
                return true;
            }
            catch (Exception error)
            {
                if (error is LocalAiException) _modelPrepared = false;
                RecordBatchFailureSafe(store, AcademicProcessingRunMode.Official, batchStartedUtc, batchGroupId, batchGroupName, model.ModelId, notices, error, triggerReason, model.ReasoningEffort);
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    var feedback = AcademicNoticeExtractor.RejectionReason(error) is { } rule
                        ? AcademicNoticeExtractor.RepairFeedbackFor(rule) : null;
                    store.FinishOfficialAttempts(selected, DateTimeOffset.UtcNow, retryFeedback: feedback);
                }
                var failed = store.Snapshot(includeTimetableItems: false).Failed;
                SetNotice(failed > 0
                    ? $"有 {failed:N0} 条通知多次处理未完成，可手动重试。"
                    : "所选模型暂未完成本批通知，记录已保留，会自动重试。", true);
                return true;
            }
            finally { SetBusy(false); }
            lock (_gate) _modelOutageStreak = 0;
            var modelItems = notices
                .Select(notice => (Id: notice.Source.MessageId,
                    Items: (IReadOnlyList<AcademicItem>)(notice.ExistingItems ?? [])
                        .Concat(notice.CatalogSavedItems)
                        .DistinctBy(item => item.Id, StringComparer.Ordinal)
                        .ToArray()))
                .Where(entry => entry.Items.Count > 0)
                .ToDictionary(entry => entry.Id, entry => entry.Items, StringComparer.Ordinal);
            // Notices whose answers failed verification even after the repair re-read were not read: they go back to
            // the queue like a failed batch, while the verified answers of the rest are applied.
            var failedNotices = AcademicExtractionResult.FailedNotices(extracted);
            if (failedNotices.Count > 0)
            {
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var job in selected.Where(job => failedNotices.ContainsKey(job.Source.MessageId)))
                        store.FinishOfficialAttempts([job], DateTimeOffset.UtcNow, retryFeedback:
                            AcademicNoticeExtractor.RepairFeedbackFor(failedNotices[job.Source.MessageId]));
                }
            }
            Apply(store, selected.Where(job => !failedNotices.ContainsKey(job.Source.MessageId))
                    .Select(job => (job, extracted[job.Source.MessageId])).ToArray(),
                token, modelItems, notices.Where(notice => !failedNotices.ContainsKey(notice.Source.MessageId)).ToArray(),
                extracted, batchStartedUtc, model.ModelId, ledgerNotices: notices, triggerReason: triggerReason, reasoningEffort: model.ReasoningEffort);
            SaveFragments(store, extracted, selected.Where(job => !job.IsPreview).Select(job => job.Source).ToArray(), token);
            return true;
        }
        finally
        {
            store.FinishOfficialAttempts(attempted, DateTimeOffset.UtcNow);
            lock (_gate)
            {
                if (ReferenceEquals(_running, operation)) _running = null;
                operation.Dispose();
            }
        }
    }

    private async Task AttachContextAsync(string account, DateTimeOffset enabledAtUtc, List<AcademicNotice> notices,
        IReadOnlyList<CanonicalMessage?> anchors, IReadOnlyList<bool> preview, int budget, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var start = enabledAtUtc.AddDays(-7);
        var shareRecoveries = new Dictionary<string, CanonicalMessage>(StringComparer.Ordinal);
        for (var index = 0; index < notices.Count && budget > 0; index++)
        {
            token.ThrowIfCancellationRequested();
            if (anchors[index] is not { } anchor || string.IsNullOrWhiteSpace(notices[index].Text)) continue;
            var end = preview[index] ? enabledAtUtc : now;
            if (anchor.ServerTimestampUtc < start || anchor.ServerTimestampUtc >= end) continue;
            var reading = ReadingOptionsFor(notices[index].Source);
            var window = reading.Window;
            var candidates = _session.ReadAcademicContextCandidates(account, anchor, start, end, token, window);
            // A backlog batch can already contain an exact reply outside the
            // short neighbor window. Its canonical reference still binds it.
            var repliesInBatch = anchors.OfType<CanonicalMessage>().Where(message =>
                message.GroupId == anchor.GroupId && message.ServerTimestampUtc >= start && message.ServerTimestampUtc < end &&
                LiveDesktopSession.AcademicReplyIds(message).Contains(anchor.MessageId, StringComparer.Ordinal));
            candidates = candidates.Concat(repliesInBatch).ToArray();
            if (reading.ReadWebLinks)
            {
                var shares = await _session.RecoverAcademicContextSharesAsync(account, anchor, notices[index].Source.GroupName,
                    candidates, start, end, token, shareRecoveries).ConfigureAwait(false);
                if (!ReferenceEquals(anchor, shares.Anchor))
                {
                    anchor = shares.Anchor;
                    notices[index] = notices[index] with { LinkedUrls = AcademicNoticeMaterialReader.ArchivedUrls(anchor) };
                }
                candidates = shares.Candidates;
            }
            var share = budget / (notices.Count - index);
            var context = _session.SelectAcademicContext(account, anchor, notices[index].Source.GroupName,
                candidates, start, end, share, token, window);
            // Image- or file-only neighbors bound to the notice have no text to select; their media may still be read.
            if (reading.ReadImages || reading.ReadFiles)
            {
                var carriers = AcademicNoticeContextSelector.MediaCarriers(anchor, candidates, window)
                    .Where(message => message.ServerTimestampUtc >= start && message.ServerTimestampUtc < end)
                    .SelectMany(message => AcademicNoticeContextSelector.MediaOf(message, LiveDesktopSession.ToAcademicSource(
                        new(message.MessageId, message.GroupId, message.ServerTimestampUtc, message.SenderId),
                        notices[index].Source.GroupName)));
                notices[index] = notices[index] with { MediaReferences = notices[index].MediaReferences.Concat(carriers).ToArray() };
            }
            if (context.Count == 0) continue;
            notices[index] = notices[index] with { Context = context };
            budget -= context.Sum(notice => notice.Text.Length);
        }
    }

    private async Task<bool> PrepareModelAsync(AcademicSummaryModel model, CancellationToken token)
    {
        AcademicWorkflowStore? requestedStore;
        lock (_gate) requestedStore = _store;
        if (requestedStore is not null) await RefreshServiceIdentityAsync(requestedStore, token);
        if (requestedStore?.ReadAcademicServiceHoldUtc(DateTimeOffset.UtcNow) is not null) return false;
        if (_modelPrepared && _preparedSummaryModel == model.ModelId) return true;
        var dispatchedAccount = requestedStore?.CaptureAcademicAccount();
        try
        {
            var models = await model.Client.GetModelsAsync(token);
            var prepared = models.Any(candidate => candidate.Id == model.ModelId);
            _preparedSummaryModel = prepared ? model.ModelId : null;
            _modelPrepared = prepared;
            if (!prepared)
                SetNotice($"当前 {model.ProviderLabel} 尚未提供 {model.ModelId}，待处理通知已保存在本机。");
            return prepared;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (LocalAiException error) when (error.IsAccountQuota && error.RetryAtUtc.HasValue)
        {
            if (requestedStore is not null) await ObserveServiceQuotaAsync(requestedStore, error, token, dispatchedAccount);
            SetNotice($"{model.ProviderLabel} 的额度暂不可用，已保留待处理通知。");
            return false;
        }
        catch
        {
            SetNotice($"暂时连不上 {model.ProviderLabel}。待处理通知已保存在本机，请检查模型连接设置。");
            return false;
        }
    }

    private void ReceiveRealtimeJobs(string account, AcademicWorkflowStore store,
        IReadOnlyDictionary<string, string> allowed, int capacity, CancellationToken token)
    {
        // A group missing from the current directory cannot be acknowledged as processed.
        // Filter before applying the receipt limit so its retained rows do not starve other groups.
        var receipts = _session.ReadAcademicRealtimeReceipts(account, capacity, allowed.Keys.ToArray());
        if (receipts.Count == 0) return;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            store.EnqueueBatch(receipts.Where(receipt => allowed.ContainsKey(receipt.GroupId))
                .Select(receipt => LiveDesktopSession.ToAcademicSource(receipt, allowed[receipt.GroupId])).ToArray(),
                respectPreviewBoundary: true, receivedAtUtc: DateTimeOffset.UtcNow);
            // Queue inserts are idempotent by canonical ID if shutdown occurs
            // after the queue commit and before this receipt acknowledgement.
            _session.CompleteAcademicRealtimeReceipts(account, receipts.Select(receipt => receipt.MessageId).ToArray());
        }
        Changed?.Invoke();
    }

    private bool ReceiveArchiveRefreshPage(string account, AcademicWorkflowStore store,
        IReadOnlyDictionary<string, string> allowed, long authorizationVersion, IReadOnlySet<string> ignoredGroups,
        CancellationToken token)
    {
        var refresh = store.ReadArchiveRefresh(authorizationVersion, allowed.Keys.ToHashSet(StringComparer.Ordinal), ignoredGroups);
        if (refresh is null) return false;
        var capacity = Math.Min(256, AcademicWorkflowStore.MaximumPendingJobs - store.Snapshot(false).Pending);
        if (capacity <= 0) return false;
        var sources = _session.ReadAcademicRefreshPage(account, allowed, refresh, capacity + 1, token);
        var complete = sources.Count <= capacity;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            store.ApplyArchiveRefreshPage(refresh, sources.Take(capacity).ToArray(), complete, DateTimeOffset.UtcNow);
        }
        return !complete;
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractLongNoticeAsync(
        AcademicNotice notice, CancellationToken token, string? workspaceMemory, string? workspaceFeedback,
        string? dynamicContextMemory, AcademicSummaryModel model, bool verifyWithProgram = true, bool? verifyWithAi = null, bool useQueueForRepair = false)
    {
        var results = new List<AcademicCandidate>();
        var questions = new List<AcademicClarificationProposal>();
        var resolutions = new List<AcademicClarificationResolution>();
        var knowledge = new List<AcademicKnowledgeProposal>();
        AcademicRequestComposition? composition = null;
        AcademicRunTokenUsage? usage = null;
        var reviewRequests = 0;
        const int chunkLength = AcademicNoticeExtractor.MaximumBatchCharacters / 2;
        for (var start = 0; start < notice.Text.Length;)
        {
            var length = Math.Min(chunkLength, notice.Text.Length - start);
            if (start + length < notice.Text.Length && char.IsHighSurrogate(notice.Text[start + length - 1])) length--;
            var parts = await model.Extractor.ExtractAsync([notice with { Text = notice.Text.Substring(start, length) }], token,
                workspaceMemory, workspaceFeedback, dynamicContextMemory, model.ModelId, model.ReasoningEffort,
                verifyWithProgram: verifyWithProgram, verifyWithAi: verifyWithAi, useQueueForRepair: useQueueForRepair);
            results.AddRange(parts[notice.Source.MessageId].Select(candidate => candidate.ReviewReason is not null
                ? candidate : candidate.RequireReview("原通知过长，已分段整理，请核对其他段落是否有补充条件。")));
            questions.AddRange(AcademicExtractionResult.Questions(parts));
            resolutions.AddRange(AcademicExtractionResult.Resolutions(parts));
            knowledge.AddRange(AcademicExtractionResult.ProposedKnowledge(parts));
            composition = AcademicRequestComposition.Sum(composition, AcademicExtractionResult.InputComposition(parts));
            usage = AcademicRunTokenUsage.Sum(usage, AcademicExtractionResult.Usage(parts));
            reviewRequests += AcademicExtractionResult.TotalReviewRequests(parts);
            start += length;
        }
        var result = new AcademicExtractionResult
        {
            [notice.Source.MessageId] = results.Distinct().ToArray(), Composition = composition, TokenUsage = usage,
            ReviewRequestCount = reviewRequests
        };
        result.Clarifications.AddRange(questions);
        result.ClarificationResolutions.AddRange(resolutions);
        result.Knowledge.AddRange(knowledge);
        return result;
    }

    private void Apply(AcademicWorkflowStore store,
        IReadOnlyList<(AcademicJob Job, IReadOnlyList<AcademicCandidate> Candidates)> results, CancellationToken token,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicItem>> modelItems,
        IReadOnlyList<AcademicNotice> learningNotices,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> extractionResult,
        DateTimeOffset batchStartedUtc = default, string? modelId = null,
        IReadOnlyList<AcademicNotice>? ledgerNotices = null,
        string? triggerReason = null, string? reasoningEffort = null)
    {
        // The ledger lists every notice of the batch, including those held back for retry.
        ledgerNotices ??= learningNotices;
        string? summarizedAccount;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            summarizedAccount = ReferenceEquals(store, _store) ? _account : null;
            var now = DateTimeOffset.UtcNow;
            var acceptedSources = store.ApplyBatch(results, now,
                modelContextItems: modelItems, learningNotices: learningNotices);
            SaveClarificationResults(store, extractionResult, acceptedSources);
            if (ledgerNotices.Count > 0)
            {
                var first = ledgerNotices[0].Source;
                var ruleTexts = store.ReadManualRejectRules().ToDictionary(r => r.Id, r => r.Text, StringComparer.Ordinal);
                var run = AcademicProcessingLedgerBuilder.BuildSucceeded(
                    AcademicProcessingRunMode.Official,
                    batchStartedUtc == default ? now : batchStartedUtc,
                    now,
                    first.GroupId,
                    first.GroupName,
                    modelId,
                    ledgerNotices,
                    extractionResult,
                    ruleTexts,
                    triggerReason,
                    reasoningEffort);
                try { store.RecordProcessingRun(run); } catch { /* Ledger must never fail extraction commit. */ }
            }
            SignalLearning();
        }
        // These notices have now been read by the model (or settled as outside the scope).
        if (summarizedAccount is not null && results.Count > 0)
            _session.MarkConversationsSummarized(summarizedAccount,
                results.Select(result => (result.Job.Source.GroupId, result.Job.Source.SentAtUtc)));
        SetNotice(null, true);
    }

    /// <summary>
    /// Records an external summary run (such as a chat full-read summary) into the encrypted processing ledger.
    /// Diagnostic only: any storage error is swallowed so the caller's completed answer is never disrupted.
    /// </summary>
    internal void RecordExternalLedgerRun(AcademicProcessingRunRecord run)
    {
        if (run is null) return;
        var recorded = false;
        try
        {
            lock (_gate)
            {
                if (_disposed || _store is not { } store) return;
                store.RecordProcessingRun(run);
                recorded = true;
            }
        }
        catch { /* Best-effort diagnostic ledger. */ }
        if (recorded) Changed?.Invoke();
    }

    /// <summary>
    /// Keeps the fragments the model left on messages of this batch and closes those it completed. Fragments are a
    /// convenience: a storage error here must not undo the batch that was already applied.
    /// </summary>
    private void SaveFragments(AcademicWorkflowStore store, IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> extracted,
        IReadOnlyList<AcademicSource> sources, CancellationToken token)
    {
        var left = AcademicExtractionResult.LeftFragments(extracted);
        var completed = AcademicExtractionResult.CompletedFragments(extracted);
        if (left.Count == 0 && completed.Count == 0) return;
        var bySource = sources.ToDictionary(source => source.MessageId, StringComparer.Ordinal);
        try
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(store, _store)) return;
                store.CloseFragments(completed.Values.SelectMany(ids => ids));
                store.RecordFragments(left.Where(pair => bySource.ContainsKey(pair.Key))
                    .Select(pair => (bySource[pair.Key], pair.Value.Quote, pair.Value.Missing)).ToArray(), DateTimeOffset.UtcNow);
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException) { }
    }

    public Task CloseFragmentAsync(string fragmentId) =>
        ChangeAsync(store => store.RecordUserChange("清掉存疑碎片", () => store.CloseFragments([fragmentId])));

    private void RecordBatchFailureSafe(AcademicWorkflowStore store, AcademicProcessingRunMode mode,
        DateTimeOffset startedAtUtc, string groupId, string groupName, string? modelId,
        IReadOnlyList<AcademicNotice> notices, Exception error,
        string? triggerReason = null, string? reasoningEffort = null)
    {
        if (notices.Count == 0) return;
        try
        {
            var run = AcademicProcessingLedgerBuilder.BuildFailed(mode, startedAtUtc, DateTimeOffset.UtcNow,
                groupId, groupName, modelId, notices, error, triggerReason, reasoningEffort);
            lock (_gate)
            {
                if (ReferenceEquals(store, _store)) store.RecordProcessingRun(run);
            }
        }
        catch { /* Best-effort diagnostic ledger. */ }
    }

    public Task ClearProcessingLedgerAsync() => ChangeAsync(store => store.ClearProcessingLedger());

    public Task RetryLedgerRunAsync(string runId) => RetryLedgerRunAsync(runId, null);

    /// <summary>
    /// Reads a ledger batch again. <paramref name="replaceEarlierResults"/> says whether what the earlier reading
    /// produced and the user has not acted on is replaced; without it, the advanced option decides (asking each time
    /// is the drawer's part, so here it adds only).
    /// </summary>
    public Task RetryLedgerRunAsync(string runId, bool? replaceEarlierResults) => ChangeAsync(store =>
    {
        var replace = replaceEarlierResults ?? store.AdvancedOptions.BatchRerun == AcademicBatchRerun.ReplaceUntouched;
        var run = store.FindProcessingRun(runId)
            ?? throw new InvalidOperationException("这条整理流水已不存在，请刷新。");
        if (run.Entries.Length == 0)
            throw new InvalidOperationException("这条流水没有可重试的原消息。");
        if (run.Mode == AcademicProcessingRunMode.Official)
        {
            var messages = run.Entries.Select(e => (e.MessageId, e.SentAtUtc)).ToArray();
            var queued = store.ReenqueueOfficialMessagesForRetry(run.GroupId, run.GroupName, messages, DateTimeOffset.UtcNow, replace,
                failedRun: run.Status != AcademicProcessingRunStatus.Succeeded || run.Entries.Any(entry => entry.Outcome == AcademicProcessingEntryOutcome.Failed));
            if (queued == 0) return;
            _officialNextSummaryUtc = default;
            _quietWindowWakeUtc = null;
            _flushQuietRequested = true;
            ClearFailureHold();
            return;
        }
        if (run.Mode == AcademicProcessingRunMode.Community)
        {
            var snapshot = store.Snapshot(includeTimetableItems: false);
            if (!snapshot.Enabled || snapshot.RequiresProviderAuthorization ||
                !snapshot.CommunityGroupIds.Contains(run.GroupId, StringComparer.Ordinal) ||
                !_communityGroups.Any(group => group.Id == run.GroupId))
                throw new InvalidOperationException("该群当前未在已授权的定时整理范围内，无法直接重跑。");
            var messages = run.Entries.Where(e => !string.IsNullOrWhiteSpace(e.MessageId) && e.SentAtUtc != default)
                .DistinctBy(e => e.MessageId, StringComparer.Ordinal)
                .Select(e => (e.MessageId, e.SentAtUtc)).ToArray();
            if (messages.Length == 0) throw new InvalidOperationException("没有可重新整理的原消息。");
            store.QueueCommunityManualRetry(run.GroupId, run.GroupName, messages, DateTimeOffset.UtcNow, replace);
            SignalCommunity();
            return;
        }
        throw new InvalidOperationException("仅支持重新整理 QQ 群批次（立即读取或定时整理）。");
    }, completionNotice: () => "已安排重新整理该批次消息。");

    internal IReadOnlyList<AcademicItem> ReadMentionableItems() =>
        ReadMentionableItemsWithFolders(classifyUnrelated: false).Select(entry => entry.Item).ToArray();

    internal IReadOnlyList<(AcademicItem Item, AcademicItemDisposition Folder)> ReadMentionableItemsWithFolders(
        bool classifyUnrelated = true)
    {
        lock (_gate)
        {
            if (_disposed || _store is not { } store) return [];
            var availableGroups = _groups.Concat(_communityGroups).Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
            var workflow = store.Snapshot(includeTimetableItems: false, availableGroupIds: availableGroups);
            var unrelated = classifyUnrelated
                ? ClassifyVisibleItems(store, workflow, PersonalMemoryPolicy.ForRelevance(_workspaceMemory.Text), availableGroups)
                : null;
            return workflow.Items
                .Select((item, index) => (Item: item, Index: index))
                .Where(entry => !entry.Item.RemovedFromUnrelated && entry.Item.Timetable is null &&
                    entry.Item.Status is not (AcademicItemStatus.Cancelled or AcademicItemStatus.Preview))
                .OrderByDescending(entry => MentionRecencyUtc(entry.Item))
                .ThenByDescending(entry => entry.Index)
                .Select(entry => (entry.Item, entry.Item.GetDisposition(unrelated?.ContainsKey(entry.Item.Id) == true)))
                .ToArray();
        }
    }

    internal static DateTimeOffset MentionRecencyUtc(AcademicItem item)
    {
        var best = DateTimeOffset.MinValue;
        foreach (var source in item.Sources)
            if (source.SentAtUtc > best) best = source.SentAtUtc;
        if (item.PreviousValues is { Count: > 0 })
            foreach (var rev in item.PreviousValues)
                if (rev.ChangedAtUtc > best) best = rev.ChangedAtUtc;
        if (best != DateTimeOffset.MinValue) return best;
        if (item.Value.Date is { } date)
        {
            var time = item.Value.Time ?? new TimeOnly(23, 59);
            return new DateTimeOffset(date.ToDateTime(time), TimeSpan.FromHours(8)).ToUniversalTime();
        }
        return DateTimeOffset.MinValue;
    }

    internal async Task<AcademicItem> ApplyChatImportProposalAsync(AcademicChatImportProposal proposal,
        AcademicItemDisposition targetDisposition, string? modelId = null,
        string? rawModelOutput = null, string? contextSummary = null)
    {
        AcademicItem? saved = null;
        await ChangeAsync(store =>
        {
            saved = store.ApplyChatImportProposal(proposal, targetDisposition, DateTimeOffset.UtcNow, modelId, rawModelOutput, contextSummary);
        }).ConfigureAwait(false);
        return saved!;
    }

    private void SetNotice(string? notice, bool refresh = false)
    {
        lock (_gate)
        {
            if (!refresh && _notice == notice) return;
            _notice = notice;
        }
        Changed?.Invoke();
    }

    private IReadOnlyList<AcademicProcessingLiveMessage> BuildQuietWaitingMessages(
        string account, IReadOnlyList<AcademicJob> waitingJobs, CancellationToken token)
    {
        var list = new List<AcademicProcessingLiveMessage>(Math.Min(waitingJobs.Count, AcademicProcessingLedgerBuilder.MaximumLivePreviewMessages));
        foreach (var job in waitingJobs.Take(AcademicProcessingLedgerBuilder.MaximumLivePreviewMessages))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var message = _session.ReadAcademicSource(account, job.Source);
                var text = AcademicNoticeContextSelector.PlainText(message);
                var mediaCount = AcademicNoticeContextSelector.MediaOf(message, job.Source).Count;
                list.Add(new AcademicProcessingLiveMessage(
                    job.Source.MessageId,
                    job.Source.GroupId,
                    AcademicProcessingLedgerBuilder.CleanSingleLine(job.Source.GroupName, 128) ?? job.Source.GroupId,
                    job.Source.SentAtUtc,
                    AcademicProcessingLedgerBuilder.CleanSingleLine(message?.SenderDisplayName, 64),
                    AcademicProcessingLedgerBuilder.Truncate(text, AcademicProcessingLedgerBuilder.MaximumLivePreviewLength),
                    mediaCount,
                    job.Source.IsCommunity));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch
            {
                list.Add(new AcademicProcessingLiveMessage(
                    job.Source.MessageId,
                    job.Source.GroupId,
                    AcademicProcessingLedgerBuilder.CleanSingleLine(job.Source.GroupName, 128) ?? job.Source.GroupId,
                    job.Source.SentAtUtc,
                    null,
                    string.Empty,
                    0,
                    job.Source.IsCommunity));
            }
        }
        return list.ToArray();
    }

    private void SetBusy(bool value, string? groupName = null, string? stage = null, DateTimeOffset? startedAtUtc = null,
        IReadOnlyList<AcademicNotice>? notices = null)
    {
        var liveMessages = value && notices is not null ? AcademicProcessingLedgerBuilder.BuildLiveMessages(notices) : null;
        lock (_gate)
        {
            _busy = value;
            _activeRunGroupName = value ? groupName : null;
            _activeRunStage = value ? stage : null;
            _activeRunStartedUtc = value ? startedAtUtc : null;
            if (!value)
            {
                _activeRunMessages = [];
                _activeRunMessageTotalCount = 0;
            }
            else if (liveMessages is not null)
            {
                _activeRunMessages = liveMessages;
                _activeRunMessageTotalCount = notices!.Count;
            }
        }
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _session.AcademicMessageArchived -= OnMessageArchived;
            _session.CanTrackAcademicMessage = null;
            _session.CanTrackAcademicHistoryMessage = null;
            _session.ReadsAcademicImages = null;
            _lifetime.Cancel();
        }
        await Task.WhenAll(_worker, _communityWorker, _learningWorker);
        if (_groupBackgroundTask is { } backgroundTask) await backgroundTask;
        if (_groupBackgroundClearTask is { } clearTask)
            try { await clearTask; } catch (ObjectDisposedException) { }
        _lifetime.Dispose();
        _wake.Dispose();
        _communityWake.Dispose();
        _learningWake.Dispose();
    }
}
