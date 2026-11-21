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
    private long _refreshRequestVersion;
    private bool _disposed;
    private volatile bool _modelPrepared;
    private string? _preparedSummaryModel;
    private DateTimeOffset _officialNextSummaryUtc;
    private bool _officialSummaryCycleActive;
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
        Func<AcademicGroupBackgroundModelSelection?>? captureProviderOverride = null)
    {
        _session = session;
        _client = client;
        _extractor = new(client, _materialReader);
        _showEvidence = showEvidence;
        _profileDisplayName = profileDisplayName ?? (() => null);
        _readWorkspaceMemory = readWorkspaceMemory;
        _captureBackgroundModel = captureBackgroundModel;
        _captureProviderOverride = captureProviderOverride;
        _groupMemoryParallelism = groupMemoryParallelism ?? (() => ClientPreferences.DefaultGroupMemoryParallelism);
        _session.CanTrackAcademicMessage = CanTrackMessage;
        _session.CanTrackAcademicHistoryMessage = CanTrackHistoryMessage;
        _session.AcademicMessageArchived += OnMessageArchived;
        _worker = Task.Run(WorkAsync);
        _communityWorker = Task.Run(WorkCommunityAsync);
        _learningWorker = Task.Run(WorkLearningAsync);
    }

    public event Action? Changed;

    public void SetContext(string? account, IReadOnlyList<AcademicDrawerGroup> groups,
        IReadOnlyList<AcademicDrawerGroup>? communityGroups = null, IReadOnlyList<AcademicDrawerGroup>? backgroundGroups = null,
        IReadOnlyList<AcademicReadingCandidate>? readingCandidates = null)
    {
        lock (_gate)
        {
            if (_disposed) return;
            communityGroups ??= [];
            backgroundGroups ??= groups.Concat(communityGroups).DistinctBy(group => group.Id).ToArray();
            readingCandidates ??= groups.Select(group => new AcademicReadingCandidate(group, "academic", true, false))
                .Concat(communityGroups.Select(group => new AcademicReadingCandidate(group, "unclassified", false, true))).ToArray();
            if (account == _account && _readingCandidates.SequenceEqual(readingCandidates) &&
                _backgroundGroups.SequenceEqual(backgroundGroups) &&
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
                _refreshRequestVersion++;
                _officialNextSummaryUtc = default;
                _officialSummaryCycleActive = false;
            }
            _readingCandidates = readingCandidates.ToArray();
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
            ApplyReadingScope(ResolveReadingScope(_readingRules), accountChanged);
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
                !workflow.GroupIds.ToHashSet(StringComparer.Ordinal).SetEquals(_groups.Select(item => item.Id));
            var status = _notice ?? (workflow is null ? "连接 QQ 后即可开启学业助手。" :
                workflow.EnabledAtUtc is null ? "确认读取范围后，从近七天的本机消息开始整理。" :
                workflow.RequiresProviderAuthorization ? $"确认 {EffectiveProviderLabel} 的读取范围后继续整理。" :
                !workflow.Enabled ? "后台处理已暂停，已保存的学业事项可继续查看。" :
                _busy ? "正在整理学业通知…" :
                workflow.Failed > 0 ? $"有 {workflow.Failed:N0} 条通知多次处理未完成，可手动重试。" :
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
                    !workflow.CommunityGroupIds.ToHashSet(StringComparer.Ordinal).SetEquals(_communityGroups.Select(group => group.Id)),
                CommunityStatusText = _communityStatus,
                AllVisibleGroups = _backgroundGroups,
                IsBuildingGroupBackgrounds = _groupBackgroundRun is not null,
                GroupBackgroundStatus = _groupBackgroundStatus,
                GroupBackgroundActivity = _groupBackgroundActivity,
                Clarifications = _store?.ReadClarifications(visibleBackgroundGroups) ?? [],
                IsRefreshing = _busy || _communityRun is not null || _itemRecheckRun is not null || _refreshRequested || _communityRefreshRequested
            };
            if (!includeGroupMemories || _store is null) return snapshot;
            return snapshot with
            {
                GroupBackgrounds = _store.ReadGroupBackgrounds(visibleBackgroundGroups),
                GroupBackgroundNotes = _store.ReadGroupBackgroundNotes(visibleBackgroundGroups),
                GroupMemoryRevisions = _store.ReadGroupMemoryRevisions(visibleBackgroundGroups),
                GroupMemoryEntries = _store.ReadGroupMemoryEntries(visibleBackgroundGroups),
                RecentGroupContexts = _store.ReadGroupRecentContexts(visibleBackgroundGroups),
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
        if (paused) store.Disable();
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
        _communityRetryAfter = default;
        _communityRefreshRequested |= _communityFailures > 0;
        store.RetryPending(DateTimeOffset.UtcNow);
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
        store.RetryPending(now);
        store.StartArchiveRefresh(snapshot.AuthorizationVersion, now);
        store.StartResummary(snapshot.AuthorizationVersion, force: true);
        _refreshRequestVersion++;
        _refreshRequested = true;
        _communityRefreshRequested = snapshot.CommunityGroupIds.Count != 0;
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
    public Task SetCompletedAsync(string itemId, bool completed) => ChangeAsync(store => store.SetCompleted(itemId, completed));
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
        store.SetItemDisposition(itemId, disposition, unrelatedReason);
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
        store.RestoreReadItem(itemId, recovered);
    });

    public Task PlaceHeldItemAsync(string itemId, DateOnly date, TimeOnly? time) => ChangeAsync(store =>
    {
        RequireVisibleDispositionItem(GetSnapshot(), itemId);
        store.PlaceHeldItem(itemId, date, time);
    });

    private static void RequireVisibleDispositionItem(AcademicDrawerSnapshot snapshot, string itemId)
    {
        if (snapshot.Workflow?.Items.Any(item => item.Id == itemId && item.Timetable is null) != true)
            throw new InvalidOperationException("这条事项已变化，请刷新后再操作。");
    }

    public Task ResolveReviewAsync(string itemId, bool accept) => ChangeAsync(store =>
    {
        if (accept) store.Approve(itemId);
        else store.Dismiss(itemId);
    });

    public Task DismissReviewBeforeAsync(DateTimeOffset cutoffExclusiveUtc)
    {
        var count = 0;
        return ChangeAsync(store =>
        {
            var visibleGroups = _groups.Concat(_communityGroups).Select(group => group.Id)
                .ToHashSet(StringComparer.Ordinal);
            var unrelatedIds = GetSnapshot().UnrelatedItems?.Keys.ToHashSet(StringComparer.Ordinal);
            count = store.DismissReviewsBefore(cutoffExclusiveUtc, visibleGroups, unrelatedIds);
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
        store.SaveManual(draft.Id, new(draft.Title, draft.Kind, "", draft.Course, draft.Date, draft.Time,
            draft.Location, Details: draft.Details, EndTime: draft.EndTime)));

    public Task SaveProfileAsync(AcademicProfile profile) => Task.FromException(
        new InvalidOperationException("个人资料已合并到整体记忆，请在记忆管理中编辑并保存。"));

    public Task MarkItemUnrelatedAsync(string itemId) => ChangeAsync(store => store.MarkItemUnrelated(itemId));

    public Task DeleteUnrelatedItemAsync(string itemId) => ChangeAsync(store =>
    {
        var snapshot = GetSnapshot();
        var item = snapshot.Workflow?.Items.FirstOrDefault(entry => entry.Id == itemId);
        if (item?.GetDisposition(snapshot.UnrelatedItems?.ContainsKey(itemId) == true) != AcademicItemDisposition.Unrelated)
            throw new InvalidOperationException("此事项已不在与我无关中，请刷新后再试。");
        store.DeleteUnrelatedItem(itemId);
    });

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
                    lock (_gate)
                    {
                        changed = refreshVersion == _refreshRequestVersion && _refreshRequested;
                        if (changed) _refreshRequested = false;
                    }
                    if (changed) Changed?.Invoke();
                    await _wake.WaitAsync(TimeSpan.FromSeconds(15), stop);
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

    private static string ModelOutageNotice(string code, TimeSpan pause, string service) =>
        (code is "rate_limited" or "provider_rate_limited"
            ? $"{service}额度或请求频率受限，"
            : code == "cli_unavailable" ? "本机 Codex CLI 暂不可用，" : $"{service}暂时连不上，") +
        $"待处理通知已保留，未计入失败次数；约 {Math.Max(1, (int)Math.Round(pause.TotalMinutes))} 分钟后自动重试，也可在学业页手动重试。";

    private AcademicCandidate RecoverStoredSchedule(string account, Dictionary<string, string> allowed,
        AcademicItem item, CancellationToken token)
    {
        AcademicCandidate? recovered = null;
        foreach (var source in item.Sources)
        {
            token.ThrowIfCancellationRequested();
            if (source.IsCommunity || !allowed.ContainsKey(source.GroupId)) continue;
            var text = AcademicNoticeContextSelector.PlainText(_session.ReadAcademicSource(account, source));
            if (text.Length == 0 && item.Sources.Count == 1) text = item.Value.Evidence;
            if (!text.Contains(item.Value.Evidence, StringComparison.Ordinal)) continue;
            var candidate = AcademicNoticeExtractor.RecoverGroundedSchedule(item.Value, new(source, text));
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

    private async Task<bool> ProcessAsync(CancellationToken stop)
    {
        AcademicWorkflowStore store;
        AcademicWorkflowSnapshot snapshot;
        string account;
        Dictionary<string, string> allowed;
        CancellationTokenSource operation;
        AcademicGroupBackgroundModelSelection? selectedProvider;
        lock (_gate)
        {
            if (_groupBackgroundRun is not null || _itemRecheckRun is not null || _store is not { } current || _account is not { } currentAccount ||
                current.Snapshot(includeTimetableItems: false) is not { EnabledAtUtc: not null } state)
                return false;
            store = current;
            account = currentAccount;
            snapshot = state;
            selectedProvider = state.Enabled && !state.RequiresProviderAuthorization ? CaptureProviderOverride() : null;
            var authorized = state.GroupIds.ToHashSet(StringComparer.Ordinal);
            allowed = _groups.Where(group => authorized.Contains(group.Id))
                .ToDictionary(group => group.Id, group => group.Name, StringComparer.Ordinal);
            operation = _running = CancellationTokenSource.CreateLinkedTokenSource(stop);
        }
        var token = operation.Token;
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
                    var recovered = RecoverStoredSchedule(account, allowed, item, token);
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
            if (!snapshot.Enabled || snapshot.RequiresProviderAuthorization) return false;
            if (allowed.Count > 0 && !memory.Unavailable)
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    store.EnsureArchiveReconciliation(snapshot.AuthorizationVersion, DateTimeOffset.UtcNow);
                    store.StartResummary(snapshot.AuthorizationVersion);
                }

            var receiptCapacity = Math.Min(24, AcademicWorkflowStore.MaximumPendingJobs - snapshot.Pending);
            if (receiptCapacity > 0) ReceiveRealtimeJobs(account, store, allowed, receiptCapacity, token);
            var archiveRefreshPending = ReceiveArchiveRefreshPage(account, store, allowed, snapshot.AuthorizationVersion, token);
            var jobs = store.GetDueJobs(DateTimeOffset.UtcNow, AcademicNoticeExtractor.MaximumBatchSize,
                allowed.Keys.ToHashSet(StringComparer.Ordinal));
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
                lock (_gate)
                {
                    if (_officialSummaryCycleActive && !archiveRefreshPending)
                    {
                        _officialSummaryCycleActive = false;
                        _officialNextSummaryUtc = DateTimeOffset.UtcNow.AddMinutes(
                            store.ReadLearningSnapshot().Settings.OfficialSummaryDelayMinutes);
                    }
                }
                if (archiveRefreshPending) return true;
                var more = !memory.Unavailable && await ResummarizeAsync(store, account, allowed, snapshot, token, memory.Text, selectedProvider);
                if (!more)
                {
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        if (_refreshRequested)
                        {
                            _refreshRequested = false;
                            var current = store.Snapshot(includeTimetableItems: false);
                            if (!_resummaryBlocked && !memory.Unavailable)
                            {
                                var summaryGroups = allowed.Keys.Concat(_communityGroups.Where(group =>
                                        current.CommunityGroupIds.Contains(group.Id, StringComparer.Ordinal)).Select(group => group.Id))
                                    .ToHashSet(StringComparer.Ordinal);
                                var result = store.GetResummaryBatch(summaryGroups,
                                    snapshot.AuthorizationVersion, 1);
                                if (result.Pending > 0)
                                    _notice ??= $"仍有 {result.Pending:N0} 项待重新整理，可重试刷新。";
                                else _notice = current.Pending > 0
                                    ? $"本轮刷新结束，仍有 {current.Pending:N0} 条通知等待重试。"
                                    : $"刷新完成，重新整理 {result.Updated + result.Skipped:N0} 项，更新 {result.Updated:N0} 项。" +
                                        (result.Rejected > 0 ? $" {result.Rejected:N0} 项输出未通过核验，已保留原内容。" : "");
                            }
                        }
                    }
                    Changed?.Invoke();
                }
                return more;
            }
            var first = jobs[0];
            // Retrying separately lets a malformed or unusually dense notice
            // fail independently of the other notices in its original batch.
            var batch = first.Attempts > 0 ? [first] : jobs.Where(job =>
                job.Attempts == 0 && job.Source.GroupId == first.Source.GroupId && job.IsPreview == first.IsPreview).ToArray();
            if (memory.Unavailable) return false;
            var model = SummaryModel(store.ReadLearningSnapshot().Settings, selectedProvider);
            if (!first.IsPreview)
            {
                lock (_gate)
                {
                    if (!_refreshRequested && !_officialSummaryCycleActive && DateTimeOffset.UtcNow < _officialNextSummaryUtc) return false;
                    _officialSummaryCycleActive = true;
                }
            }
            if (!await PrepareModelAsync(model, token)) return false;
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
                notices.Add(new(job.Source, text, message?.SenderDisplayName)
                {
                    LinkedUrls = AcademicNoticeMaterialReader.ArchivedUrls(message)
                });
                characters += text.Length;
            }
            IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> extracted;
            IReadOnlyList<(AcademicJob Trigger, AcademicItem Original, AcademicCandidate Value)> followUps;
            var followUpQuestions = new List<AcademicClarificationProposal>();
            SetBusy(true);
            try
            {
                token.ThrowIfCancellationRequested();
                AttachContext(account, snapshot.EnabledAtUtc!.Value, notices, anchors, selected.Select(job => job.IsPreview).ToArray(),
                    AcademicNoticeExtractor.MaximumBatchCharacters - Math.Min(characters, maximumAnchorCharacters), token,
                    store, selected);
                var dynamicMemory = BuildNoticeMemory(store, notices);
                extracted = await ExtractWithContextExpansionAsync(account, store, notices, part =>
                    part is [var longNotice] && longNotice.Text.Length > maximumAnchorCharacters
                        ? ExtractLongNoticeAsync(longNotice, token, memory.Text, null, dynamicMemory, model)
                        : model.Extractor.ExtractAsync(part, token, memory.Text, null, dynamicMemory,
                            model.ModelId, model.ReasoningEffort), token);
                followUps = await ExtractLateFollowUpsAsync(store, notices, anchors, selected, token, memory.Text, null,
                    dynamicMemory, model, followUpQuestions);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (LocalAiException error) when (error.Code is "authentication_failed" or "credential_unavailable" or "model_not_listed")
            {
                _modelPrepared = false;
                // Without a pause the worker would resend the same batch on every wake-up until the sign-in is fixed.
                lock (_gate) _retryAfterUtc = DateTimeOffset.UtcNow + ModelOutagePause(++_modelOutageStreak);
                SetNotice($"{model.ProviderLabel} 暂无法使用 {model.ModelId}。待处理通知已保存在本机。", true);
                return false;
            }
            catch (LocalAiException error) when (IsModelOutage(error.Code))
            {
                // Quota, rate limit or an unreachable service says nothing about these notices. Retrying them
                // at 10/20/40 s would mark every pending notice as failed within a minute of a quota running out.
                // Keep their attempts and pause the whole worker instead, growing while the outage lasts.
                _modelPrepared = false;
                TimeSpan pause;
                lock (_gate)
                {
                    pause = ModelOutagePause(++_modelOutageStreak);
                    _retryAfterUtc = DateTimeOffset.UtcNow + pause;
                }
                SetNotice(ModelOutageNotice(error.Code, pause, model.ProviderLabel), true);
                return false;
            }
            catch (Exception error)
            {
                if (error is LocalAiException) _modelPrepared = false;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var job in selected) store.Retry(job, DateTimeOffset.UtcNow);
                }
                var failed = store.Snapshot(includeTimetableItems: false).Failed;
                SetNotice(failed > 0
                    ? $"有 {failed:N0} 条通知多次处理未完成，可手动重试。"
                    : "所选模型暂未完成本批通知，记录已保留，会自动重试。", true);
                return true;
            }
            finally { SetBusy(false); }
            lock (_gate) _modelOutageStreak = 0;
            var folded = followUps.Select(repair => repair.Trigger.Source.MessageId).ToHashSet(StringComparer.Ordinal);
            var modelItems = notices.Where(notice => notice.ExistingItems is { Count: > 0 }).ToDictionary(
                notice => notice.Source.MessageId, notice => notice.ExistingItems!, StringComparer.Ordinal);
            Apply(store, selected.Select(job => (job, folded.Contains(job.Source.MessageId)
                ? (IReadOnlyList<AcademicCandidate>)extracted[job.Source.MessageId]
                    .Where(candidate => candidate.Change != AcademicChange.Create).ToArray()
                : extracted[job.Source.MessageId])).ToArray(), token, followUps, modelItems, notices, extracted, followUpQuestions);
            return true;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_running, operation)) _running = null;
                operation.Dispose();
            }
        }
    }

    private void AttachContext(string account, DateTimeOffset enabledAtUtc, List<AcademicNotice> notices,
        IReadOnlyList<CanonicalMessage?> anchors, IReadOnlyList<bool> preview, int budget, CancellationToken token,
        AcademicWorkflowStore? store = null, IReadOnlyList<AcademicJob>? jobs = null)
    {
        var now = DateTimeOffset.UtcNow;
        var start = enabledAtUtc.AddDays(-7);
        for (var index = 0; index < notices.Count && budget > 0; index++)
        {
            token.ThrowIfCancellationRequested();
            if (anchors[index] is not { } anchor || string.IsNullOrWhiteSpace(notices[index].Text)) continue;
            var end = preview[index] ? enabledAtUtc : now;
            if (anchor.ServerTimestampUtc < start || anchor.ServerTimestampUtc >= end) continue;
            var candidates = _session.ReadAcademicContextCandidates(account, anchor, start, end, token);
            // A backlog batch can already contain an exact reply outside the
            // short neighbor window. Its canonical reference still binds it.
            var repliesInBatch = anchors.OfType<CanonicalMessage>().Where(message =>
                message.GroupId == anchor.GroupId && message.ServerTimestampUtc >= start && message.ServerTimestampUtc < end &&
                LiveDesktopSession.AcademicReplyIds(message).Contains(anchor.MessageId, StringComparer.Ordinal));
            candidates = candidates.Concat(repliesInBatch).ToArray();
            var share = budget / (notices.Count - index);
            var context = _session.SelectAcademicContext(account, anchor, notices[index].Source.GroupName,
                candidates, start, end, share, token);
            if (store is not null && jobs is not null && !preview[index])
            {
                var (combined, prior) = AttachExistingItems(account, start, store, jobs[index], context, share, token);
                context = combined;
                if (prior.Count != 0) notices[index] = notices[index] with { ExistingItems = prior };
            }
            if (context.Count == 0) continue;
            notices[index] = notices[index] with { Context = context };
            budget -= context.Sum(notice => notice.Text.Length);
        }
    }

    private (IReadOnlyList<AcademicNotice> Context, IReadOnlyList<AcademicItem> Items) AttachExistingItems(
        string account, DateTimeOffset start, AcademicWorkflowStore store, AcademicJob job,
        IReadOnlyList<AcademicNotice> context, int budget, CancellationToken token)
    {
        var byId = context.ToDictionary(notice => notice.Source.MessageId, StringComparer.Ordinal);
        var matched = store.GetModelContextItems(job, byId.Keys.ToHashSet(StringComparer.Ordinal), maximum: 6);
        var prior = new List<AcademicItem>();
        var selected = context.Where(notice => !notice.IsBackgroundOnlyContext)
            .ToDictionary(notice => notice.Source.MessageId, StringComparer.Ordinal);
        var remaining = budget - selected.Values.Sum(notice => notice.Text.Length);
        foreach (var item in matched)
        {
            token.ThrowIfCancellationRequested();
            var sameGroupSources = item.Sources.Where(source => source.GroupId == job.Source.GroupId &&
                source.SentAtUtc >= start && source.SentAtUtc < job.Source.SentAtUtc).ToArray();
            var source = sameGroupSources.OrderByDescending(source => byId.ContainsKey(source.MessageId))
                .ThenByDescending(source => source.SentAtUtc).FirstOrDefault();
            if (source is null) continue;
            if (!selected.ContainsKey(source.MessageId))
            {
                if (selected.Count >= AcademicNoticeContextSelector.MaximumPerNotice || remaining <= 0) continue;
                var earlier = byId.TryGetValue(source.MessageId, out var nearby) ? null : _session.ReadAcademicSource(account, source);
                var text = nearby?.Text ?? AcademicNoticeContextSelector.PlainText(earlier);
                if (string.IsNullOrWhiteSpace(text) || text.Length > remaining) continue;
                selected.Add(source.MessageId, nearby ??
                    new AcademicNotice(source, text, earlier?.SenderDisplayName, IsBackgroundOnlyContext: true));
                remaining -= text.Length;
            }
            prior.Add(item);
        }
        foreach (var notice in context)
        {
            if (selected.Count >= AcademicNoticeContextSelector.MaximumPerNotice || remaining <= 0) break;
            if (notice.Text.Length <= remaining && selected.TryAdd(notice.Source.MessageId, notice))
                remaining -= notice.Text.Length;
        }
        return (selected.Values.OrderBy(notice => notice.Source.SentAtUtc)
            .ThenBy(notice => notice.Source.MessageId, StringComparer.Ordinal).ToArray(), prior);
    }

    private async Task<IReadOnlyList<(AcademicJob Trigger, AcademicItem Original, AcademicCandidate Value)>>
        ExtractLateFollowUpsAsync(AcademicWorkflowStore store, IReadOnlyList<AcademicNotice> notices,
            IReadOnlyList<CanonicalMessage?> anchors, IReadOnlyList<AcademicJob> jobs, CancellationToken token,
            string? workspaceMemory, string? workspaceFeedback, string? dynamicContextMemory,
            AcademicSummaryModel model, List<AcademicClarificationProposal>? questions = null)
    {
        var repairs = new List<(AcademicJob, AcademicItem, AcademicCandidate)>();
        for (var index = 0; index < notices.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var notice = notices[index];
            if (anchors[index] is not { } anchor || notice.Context is null ||
                !AcademicNoticeContextSelector.IsStandaloneScheduleContinuation(notice.Text)) continue;
            var replied = LiveDesktopSession.AcademicReplyIds(anchor).ToHashSet(StringComparer.Ordinal);
            var targets = notice.Context.Where(item => item.IsExplicitReplyContext && replied.Contains(item.Source.MessageId) &&
                item.Source.SentAtUtc <= notice.Source.SentAtUtc).ToArray();
            if (targets is not [var earlier]) continue;
            var trigger = jobs[index];
            var original = store.GetFollowUpTarget(trigger, earlier.Source);
            if (original is null) continue;
            var recheck = earlier with
            {
                IsExplicitReplyContext = false,
                Context = [notice with { Context = null, IsExplicitReplyContext = true }]
            };
            var checkedItems = await model.Extractor.ExtractAsync([recheck], token, workspaceMemory, workspaceFeedback, dynamicContextMemory,
                model.ModelId, model.ReasoningEffort);
            var matching = checkedItems[earlier.Source.MessageId].Where(candidate =>
                candidate.Change == AcademicChange.Create && !candidate.NeedsReview && candidate.Kind == original.Value.Kind &&
                candidate.Title == original.Value.Title &&
                candidate.ScheduleEvidence?.Source.MessageId == trigger.Source.MessageId &&
                candidate.Date is not null &&
                (original.Value.Date is null || candidate.Date == original.Value.Date) &&
                (original.Value.Date is null || original.Value.Time is null && candidate.Time is not null))
                .ToArray();
            if (matching is [var grounded])
            {
                repairs.Add((trigger, original, grounded));
                questions?.AddRange(AcademicExtractionResult.Questions(checkedItems));
            }
        }
        return repairs;
    }

    private async Task<bool> PrepareModelAsync(AcademicSummaryModel model, CancellationToken token)
    {
        if (_modelPrepared && _preparedSummaryModel == model.ModelId) return true;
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
                respectPreviewBoundary: true);
            // Queue inserts are idempotent by canonical ID if shutdown occurs
            // after the queue commit and before this receipt acknowledgement.
            _session.CompleteAcademicRealtimeReceipts(account, receipts.Select(receipt => receipt.MessageId).ToArray());
        }
        Changed?.Invoke();
    }

    private bool ReceiveArchiveRefreshPage(string account, AcademicWorkflowStore store,
        IReadOnlyDictionary<string, string> allowed, long authorizationVersion, CancellationToken token)
    {
        var refresh = store.ReadArchiveRefresh(authorizationVersion, allowed.Keys.ToHashSet(StringComparer.Ordinal));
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
        string? dynamicContextMemory, AcademicSummaryModel model)
    {
        var results = new List<AcademicCandidate>();
        var questions = new List<AcademicClarificationProposal>();
        var resolutions = new List<AcademicClarificationResolution>();
        const int chunkLength = AcademicNoticeExtractor.MaximumBatchCharacters / 2;
        for (var start = 0; start < notice.Text.Length;)
        {
            var length = Math.Min(chunkLength, notice.Text.Length - start);
            if (start + length < notice.Text.Length && char.IsHighSurrogate(notice.Text[start + length - 1])) length--;
            var parts = await model.Extractor.ExtractAsync([notice with { Text = notice.Text.Substring(start, length) }], token,
                workspaceMemory, workspaceFeedback, dynamicContextMemory, model.ModelId, model.ReasoningEffort);
            results.AddRange(parts[notice.Source.MessageId].Select(candidate => candidate.ReviewReason is not null
                ? candidate : candidate.RequireReview("原通知过长，已分段整理，请核对其他段落是否有补充条件。")));
            questions.AddRange(AcademicExtractionResult.Questions(parts));
            resolutions.AddRange(AcademicExtractionResult.Resolutions(parts));
            start += length;
        }
        var result = new AcademicExtractionResult { [notice.Source.MessageId] = results.Distinct().ToArray() };
        result.Clarifications.AddRange(questions);
        result.ClarificationResolutions.AddRange(resolutions);
        return result;
    }

    private void Apply(AcademicWorkflowStore store,
        IReadOnlyList<(AcademicJob Job, IReadOnlyList<AcademicCandidate> Candidates)> results, CancellationToken token,
        IReadOnlyList<(AcademicJob Trigger, AcademicItem Original, AcademicCandidate Value)>? followUps = null,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicItem>>? modelItems = null,
        IReadOnlyList<AcademicNotice>? learningNotices = null,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>? extractionResult = null,
        IReadOnlyList<AcademicClarificationProposal>? followUpQuestions = null)
    {
        string? summarizedAccount;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            summarizedAccount = ReferenceEquals(store, _store) ? _account : null;
            var acceptedSources = store.ApplyBatch(results, DateTimeOffset.UtcNow, followUps, modelItems, learningNotices);
            if (extractionResult is not null) SaveClarificationResults(store, extractionResult, acceptedSources);
            if (followUpQuestions is { Count: > 0 } && ReferenceEquals(store, _store) && !_disposed)
                store.SaveClarificationProposals(followUpQuestions, LearningGroups(store), DateTimeOffset.UtcNow);
            SignalLearning();
        }
        // These notices have now been read by the model (or settled as outside the scope).
        if (summarizedAccount is not null && results.Count > 0)
            _session.MarkConversationsSummarized(summarizedAccount,
                results.Select(result => (result.Job.Source.GroupId, result.Job.Source.SentAtUtc)));
        SetNotice(null, true);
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

    private void SetBusy(bool value)
    {
        lock (_gate) _busy = value;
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
            _lifetime.Cancel();
        }
        await Task.WhenAll(_worker, _communityWorker, _learningWorker);
        if (_groupBackgroundTask is { } backgroundTask) await backgroundTask;
        if (_groupBackgroundClearTask is { } clearTask)
            try { await clearTask; } catch (ObjectDisposedException) { }
        _lifetime.Dispose();
        _wake.Dispose();
        _learningWake.Dispose();
    }
}
