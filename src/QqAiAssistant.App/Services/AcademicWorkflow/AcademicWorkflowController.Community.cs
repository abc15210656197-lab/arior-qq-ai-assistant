using System.Diagnostics;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private readonly Task _communityWorker;
    private readonly SemaphoreSlim _communityWake = new(0, 1);
    private readonly AcademicMediaReadAhead _communityMediaReadAhead = new(preserveEarlierDeferrals: true);
    private AcademicDrawerGroup[] _communityGroups = [];
    private CancellationTokenSource? _communityRun;
    private DateTimeOffset _communityRetryAfter;
    // Source retry budgets live in the store, separately from this process's scheduling backoff.
    private int _communityFailures;
    private string? _communityStatus;
    private string? _communityActiveGroup;
    private string? _communityActiveStage;
    private string? _communityTriggerReason;
    private DateTimeOffset? _communityActiveStartedUtc;
    private IReadOnlyList<AcademicProcessingLiveMessage> _communityActiveMessages = [];
    private int _communityActiveMessageTotalCount;
    private bool _communityRefreshRequested;

    private void SignalCommunity()
    {
        if (_communityWake.CurrentCount == 0) _communityWake.Release();
    }

    public Task EnableCommunityAsync(IReadOnlyList<string> groupIds) => ChangeAsync(store =>
    {
        if (!groupIds.ToHashSet(StringComparer.Ordinal).SetEquals(_communityGroups.Select(group => group.Id)))
            throw new InvalidOperationException("定时整理范围已变化，请重新打开面板。");
        store.SetCommunityScope(groupIds, DateTimeOffset.UtcNow);
    }, cancelCurrent: true);

    private void ResetCommunityRun()
    {
        _communityRun?.Cancel();
        _communityRetryAfter = default;
        _communityFailures = 0;
        _communityStatus = null;
        _communityActiveGroup = _communityActiveStage = null;
        _communityTriggerReason = null;
        _communityActiveStartedUtc = null;
        _communityActiveMessages = [];
        _communityActiveMessageTotalCount = 0;
        _communityRefreshRequested = false;
    }

    /// <summary>Pause after the given number of consecutive failed runs: 15 minutes, doubling, at most four hours.</summary>
    internal static TimeSpan CommunityRetryPause(int consecutiveFailures) =>
        GrowingPause(TimeSpan.FromMinutes(15), TimeSpan.FromHours(4), consecutiveFailures);

    internal static string PauseText(TimeSpan pause) =>
        pause < TimeSpan.FromHours(1) ? $"{pause.TotalMinutes:0} 分钟" : $"{pause.TotalHours:0.#} 小时";

    private async Task WorkCommunityAsync()
    {
        var stop = _lifetime.Token;
        try
        {
            await _backgroundWorkersReady.Task.WaitAsync(stop).ConfigureAwait(false);
            while (!stop.IsCancellationRequested)
            {
                var retried = await ProcessCommunityRetryAsync(stop).ConfigureAwait(false);
                if (!retried) _communityMediaReadAhead.Clear();
                var hasDueRetry = await ProcessCommunityAsync(stop).ConfigureAwait(false);
                if (!retried && !hasDueRetry)
                    await _communityWake.WaitAsync(TimeSpan.FromSeconds(15), stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { _communityMediaReadAhead.Clear(); }
    }

    private async Task<bool> ProcessCommunityRetryAsync(CancellationToken stop)
    {
        CancellationTokenSource? operation = null;
        AcademicCommunityAttempt retry;
        AcademicWorkflowStore store;
        string account;
        AcademicDrawerGroup group;
        long authorizationVersion;
        DateTimeOffset authorizedFrom;
        AcademicGroupBackgroundModelSelection? selectedProvider;
        string triggerReason;
        lock (_gate)
        {
            if (_disposed || _communityRun is not null || _itemRecheckRun is not null ||
                stop.IsCancellationRequested || DateTimeOffset.UtcNow < _communityRetryAfter ||
                _store is not { } current || _account is not { } active)
                return false;
            var available = _communityGroups.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            if (current.ReadDueCommunityAttempt(DateTimeOffset.UtcNow, available) is not { } due) return false;
            retry = due;
            triggerReason = retry.ManualQueued ? "手动重试一次" :
                retry.TotalAttempts == 0 ? "继续已登记消息" : "自动重试失败消息";
            var snapshot = current.Snapshot(includeTimetableItems: false);
            if (!snapshot.Enabled || snapshot.EnabledAtUtc is null || snapshot.RequiresProviderAuthorization ||
                !snapshot.CommunityGroupIds.Contains(retry.Source.GroupId, StringComparer.Ordinal) ||
                _communityGroups.FirstOrDefault(candidate => candidate.Id == retry.Source.GroupId) is not { } matchedGroup)
                return false;
            store = current;
            account = active;
            group = matchedGroup;
            authorizationVersion = snapshot.CommunityAuthorizationVersion;
            _communityMediaReadAhead.SetScopeVersion(_quietWindowRevision, authorizationVersion);
            authorizedFrom = snapshot.EnabledAtUtc.Value.AddDays(-7);
            selectedProvider = CaptureProviderOverride();
            operation = _communityRun = CancellationTokenSource.CreateLinkedTokenSource(stop);
            _communityActiveGroup = group.Name;
            _communityActiveStage = "准备重新整理这条消息…";
            _communityTriggerReason = triggerReason;
            _communityActiveStartedUtc = DateTimeOffset.UtcNow;
            _communityActiveMessages = [];
            _communityActiveMessageTotalCount = 1;
            _communityStatus = $"正在重新整理 {group.Name} 的指定批次…";
        }

        using var monitorTrigger = ModelActivityHub.PushTriggerReason(ModelPlanetKind.Academic, triggerReason);
        var token = operation.Token;
        Changed?.Invoke();
        var batchStartedUtc = DateTimeOffset.UtcNow;
        var preparedBatch = new List<AcademicNotice>();
        AcademicCommunityAttempt[] previousAttempts = [];
        string? dispatchedAccount = null;
        AcademicSummaryModel? model = null;
        try
        {
            var targetIds = retry.TotalAttempts == 0 && !retry.ManualQueued
                ? store.ReadUnstartedCommunityIds(group.Id, DateTimeOffset.UtcNow).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>([retry.Source.MessageId], StringComparer.Ordinal);
            var earliestTarget = retry.Source.SentAtUtc;
            var latestTarget = retry.Source.SentAtUtc;
            var readEnd = targetIds.Count > 1 ? DateTimeOffset.UtcNow : latestTarget.AddSeconds(1);
            var now = DateTimeOffset.UtcNow;
            if (readEnd > now) readEnd = now;
            if (readEnd <= latestTarget) readEnd = latestTarget.AddTicks(1);
            var contextStart = CommunityTranscriptStart(earliestTarget, readEnd, authorizedFrom);
            var messages = _session.ReadCommunityAcademicMessages(account, [group], contextStart, readEnd, token,
                out _, authorizedFromUtc: authorizedFrom, readStandaloneImages: source => ReadingOptionsFor(source).ReadImages);
            var matched = messages.Where(notice => targetIds.Contains(notice.Source.MessageId))
                .OrderBy(notice => notice.Source.SentAtUtc).ThenBy(notice => notice.Source.MessageId, StringComparer.Ordinal).ToArray();
            var retryNotice = matched.FirstOrDefault(notice => notice.Source.MessageId == retry.Source.MessageId &&
                notice.Source.SentAtUtc == retry.Source.SentAtUtc);
            if (retryNotice is null)
            {
                const string missing = "未在本机归档中找到原消息，本次手动重试已结束。";
                if (!retry.ManualQueued)
                    store.FailCommunityAttempt([retry.Source], DateTimeOffset.UtcNow);
                else
                {
                    if (!store.CloseMissingCommunityManualRetry(retry)) return false;
                    RecordBatchFailureSafe(store, AcademicProcessingRunMode.Community, batchStartedUtc, group.Id,
                        group.Name, null, [new AcademicNotice(retry.Source, string.Empty)], new InvalidOperationException(missing),
                        triggerReason: triggerReason);
                }
                lock (_gate) _communityStatus = retry.ManualQueued ? $"{group.Name}：{missing}" :
                    $"未在本机归档中找到 {group.Name} 该批次的原消息。";
                return true;
            }
            if (retryNotice.Text.Length > AcademicNoticeExtractor.MaximumCommunityBatchCharacters)
                throw new System.IO.InvalidDataException("原消息超过单批整理上限。");
            var overlapLimit = ReadingOptionsFor(matched[0].Source).CommunityOverlapMessages;
            var retryReading = AcademicCommunityReadBatch.Plan(messages, authorizedFrom,
                messages.Where(item => !targetIds.Contains(item.Source.MessageId)).Select(item => item.Source.MessageId).ToHashSet(StringComparer.Ordinal),
                _ => overlapLimit).First();
            matched = retryReading.Anchors.ToArray();
            if (!retry.ManualQueued)
            {
                var exact = await SettleCommunityExactDuplicatesAsync(store, account, authorizationVersion, matched, token);
                if (exact.Count > 0)
                {
                    matched = matched.Where(notice => !exact.Contains(notice.Source.MessageId)).ToArray();
                    if (matched.Length == 0) return true;
                }
            }
            void UpdateRetryBatch(string stage)
            {
                var previews = AcademicProcessingLedgerBuilder.BuildLiveMessages(preparedBatch);
                lock (_gate)
                {
                    if (!ReferenceEquals(_communityRun, operation) || token.IsCancellationRequested) return;
                    _communityActiveGroup = group.Name;
                    _communityActiveStage = stage;
                    _communityActiveStartedUtc = batchStartedUtc;
                    _communityActiveMessages = previews;
                    _communityActiveMessageTotalCount = preparedBatch.Count;
                }
                Changed?.Invoke();
            }
            var memory = ReadWorkspaceMemory(_readWorkspaceMemory);
            await RefreshServiceIdentityAsync(store, token);
            model = SummaryModel(store.ReadLearningSnapshot().Settings, selectedProvider);
            var pendingBatches = new Stack<AcademicCommunityReadBatch>();
            var completedMessages = 0;
            while (true)
            {
                batchStartedUtc = DateTimeOffset.UtcNow;
                dispatchedAccount = null;
                preparedBatch = matched.ToList();
                UpdateRetryBatch($"准备本批 {preparedBatch.Count:N0} 条消息和附件");
                try
                {
                    var dynamicMemory = BuildNoticeMemory(store, preparedBatch);
                    for (var index = 0; index < preparedBatch.Count; index++)
                        preparedBatch[index] = preparedBatch[index] with
                            { ReadsWebLinks = ReadingOptionsFor(preparedBatch[index].Source).ReadWebLinks };
                    await AttachMediaAsync(account, authorizedFrom, preparedBatch, token, _communityMediaReadAhead,
                        supportsImages: selectedProvider is null || ApiConnection.SupportsImages).ConfigureAwait(false);
                    var originalTranscript = retryReading.Transcript.Concat(matched).ToArray();
                    if (retryReading.UnpreparedSuffix(matched, preparedBatch.Count) is { } deferred)
                    {
                        pendingBatches.Push(deferred);
                        matched = matched.Take(preparedBatch.Count).ToArray();
                    }
                    if (retry.ReplacesEarlierResults && preparedBatch.Any(notice => string.IsNullOrWhiteSpace(notice.Text)))
                        throw new System.IO.InvalidDataException("未读到原消息中的可用材料，原事项已保留。");
                    var candidates = await ExtractCommunityReadingAsync(model, account, store, preparedBatch, originalTranscript,
                        memory.Text, dynamicMemory,
                        () => UpdateRetryBatch($"模型正在重新通读本批 {preparedBatch.Count:N0} 条消息"), () =>
                        {
                            token.ThrowIfCancellationRequested();
                            lock (_gate)
                            {
                                if (!ReferenceEquals(store, _store) || !store.TryBeginCommunityAttempt(authorizationVersion,
                                        matched.Select(item => item.Source).ToArray(), DateTimeOffset.UtcNow, out previousAttempts))
                                {
                                    operation.Cancel();
                                    token.ThrowIfCancellationRequested();
                                }
                                dispatchedAccount = store.CaptureAcademicAccount();
                            }
                        }, token).ConfigureAwait(false);
                    var batchResults = matched.Select(notice => (notice.Source, candidates[notice.Source.MessageId])).ToArray();
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(store, _store) || !store.TryApplyCommunityRetryBatch(
                            authorizationVersion, group.Id, readEnd, batchResults, preparedBatch, retry.ReplacesEarlierResults)) return false;
                        SaveClarificationResults(store, candidates, matched.Select(notice => notice.Source).ToArray());
                        var ruleTexts = store.ReadManualRejectRules().ToDictionary(r => r.Id, r => r.Text, StringComparer.Ordinal);
                        var ledgerRun = AcademicProcessingLedgerBuilder.BuildSucceeded(
                            AcademicProcessingRunMode.Community,
                            batchStartedUtc,
                            DateTimeOffset.UtcNow,
                            group.Id,
                            group.Name,
                            model.ModelId,
                            preparedBatch,
                            candidates,
                            ruleTexts,
                            triggerReason: triggerReason,
                            reasoningEffort: model.ReasoningEffort);
                        try { store.RecordProcessingRun(ledgerRun); } catch { }
                        SignalLearning();
                        completedMessages += preparedBatch.Count;
                        _communityStatus = $"已重新整理 {group.Name} 的 {completedMessages:N0} 条原消息。";
                    }
                    previousAttempts = [];
                }
                catch (LocalAiException error) when (!token.IsCancellationRequested)
                {
                    if (!TrySplitCommunityReading(retryReading, matched, error, store, previousAttempts, pendingBatches))
                        throw;
                    previousAttempts = [];
                }
                if (!pendingBatches.TryPop(out retryReading)) break;
                matched = retryReading.Anchors.ToArray();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !stop.IsCancellationRequested) { return false; }
        catch (Exception error) when (!token.IsCancellationRequested && !stop.IsCancellationRequested)
        {
            try
            {
                // A preparation failure delays this source without consuming an unstarted model attempt.
                var held = await ObserveServiceQuotaAsync(store, error, token, dispatchedAccount);
                var failedAt = DateTimeOffset.UtcNow;
                var retryAt = held ? null : (error as LocalAiException)?.RetryAtUtc;
                // A queued manual retry normally remains immediately due until it dispatches.
                if (!held && retry.ManualQueued && previousAttempts.Length == 0 &&
                    (retryAt is null || retryAt <= failedAt))
                    retryAt = failedAt.Add(CommunityRetryPause(1));
                store.FailCommunityAttempt(previousAttempts.Length > 0 ? preparedBatch.Select(item => item.Source).ToArray() :
                    [preparedBatch.FirstOrDefault()?.Source ?? retry.Source],
                    failedAt, retryAt, waitingForAccount: held);
            }
            catch
            {
                // Storage can be temporarily unavailable too; keep the long-lived worker alive for recovery.
                lock (_gate) _communityRetryAfter = DateTimeOffset.UtcNow.AddMinutes(15);
            }
            if (IsCommunityOutageOrAuthFailure(error)) lock (_gate) _communityRetryAfter = DateTimeOffset.UtcNow.AddMinutes(15);
            if (previousAttempts.Length > 0 && preparedBatch.Count > 0)
                RecordBatchFailureSafe(store, AcademicProcessingRunMode.Community, batchStartedUtc,
                    group.Id, group.Name, model?.ModelId, preparedBatch, error,
                    triggerReason: triggerReason, reasoningEffort: model?.ReasoningEffort);
            var reason = CommunityFailureReason(error);
            lock (_gate) _communityStatus = $"重新整理 {group.Name} 暂未完成：{CommunityFailureLabel(reason)}";
        }
        finally
        {
            if (previousAttempts.Length > 0)
                try { store.EndCommunityAttempts(preparedBatch.Select(item => item.Source).ToArray()); } catch { }
            if (operation is not null)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_communityRun, operation))
                    {
                        _communityRun = null;
                        _communityActiveGroup = _communityActiveStage = null;
                        _communityTriggerReason = null;
                        _communityActiveStartedUtc = null;
                        _communityActiveMessages = [];
                        _communityActiveMessageTotalCount = 0;
                    }
                    operation.Dispose();
                }
                if (!stop.IsCancellationRequested) Changed?.Invoke();
            }
        }
        return true;
    }

    private async Task<bool> ProcessCommunityAsync(CancellationToken stop)
    {
        CancellationTokenSource? operation = null;
        DateTimeOffset? nextScheduledStart = null;
        try
        {
            AcademicWorkflowStore store;
            string account;
            AcademicDrawerGroup[] groups;
            HashSet<string> authorizedGroups;
            long authorizationVersion;
            var end = DateTimeOffset.UtcNow;
            DateTimeOffset start;
            DateTimeOffset contextStart;
            DateTimeOffset authorizedFrom;
            AcademicGroupBackgroundModelSelection? selectedProvider;
            string communityTriggerReason;
            lock (_gate)
            {
                if (_disposed || _itemRecheckRun is not null || stop.IsCancellationRequested || end < _communityRetryAfter ||
                    _store is not { } current || _account is not { } active) return false;
                if (current.ReadAcademicServiceHoldUtc(end) is not null) return false;
                var schedule = current.ReadCommunitySchedule(end);
                if (schedule.Cursor is not { } cursor || end <= cursor ||
                    CommunityReadStart(cursor, end, _communityRefreshRequested ? 0 : schedule.IntervalMinutes,
                        schedule.LastStarted) is not { } dueStart) return false;
                var snapshot = current.Snapshot(includeTimetableItems: false);
                authorizedGroups = snapshot.CommunityGroupIds.ToHashSet(StringComparer.Ordinal);
                groups = _communityGroups.Where(group => authorizedGroups.Contains(group.Id)).ToArray();
                if (groups.Length == 0)
                {
                    _communityRefreshRequested = false;
                    return false;
                }
                store = current;
                account = active;
                selectedProvider = CaptureProviderOverride();
                start = dueStart;
                authorizedFrom = snapshot.EnabledAtUtc!.Value.AddDays(-7);
                contextStart = CommunityTranscriptStart(start, end, authorizedFrom);
                authorizationVersion = snapshot.CommunityAuthorizationVersion;
                _communityMediaReadAhead.SetScopeVersion(_quietWindowRevision, authorizationVersion);
                if (!current.TryMarkCommunityStarted(authorizationVersion, cursor, end)) return false;
                nextScheduledStart = end.AddMinutes(schedule.IntervalMinutes);
                communityTriggerReason = _communityRefreshRequested ? "手动触发定时整理" : "定时周期触发";
                _communityRefreshRequested = false;
                operation = _communityRun = CancellationTokenSource.CreateLinkedTokenSource(stop);
                _communityTriggerReason = communityTriggerReason;
                _communityStatus = "正在读取定时整理范围内的本机归档。";
            }
            using var monitorTrigger = ModelActivityHub.PushTriggerReason(ModelPlanetKind.Academic, communityTriggerReason);

            var token = operation.Token;
            Changed?.Invoke();
            var messages = _session.ReadCommunityAcademicMessages(account, groups, contextStart, end, token, out var skippedGroups,
                authorizedFromUtc: authorizedFrom, readStandaloneImages: source => ReadingOptionsFor(source).ReadImages);
            var notices = messages.Where(notice => notice.Source.SentAtUtc >= start).ToArray();
            // Persist the complete observed window before starting any model call. Failed and unstarted sources
            // remain individually resumable even when this coverage cursor advances or the application restarts.
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(store, _store) || !store.RegisterCommunityWindow(authorizationVersion, start, end,
                        notices.Select(item => item.Source).ToArray(), advanceCursor: skippedGroups == 0)) return false;
            }
            var succeededIds = store.ReadCommunityCompletedOrWaiting(DateTimeOffset.UtcNow).ToHashSet(StringComparer.Ordinal);
            var settled = await SettleCommunityExactDuplicatesAsync(store, account, authorizationVersion,
                notices.Where(notice => !succeededIds.Contains(notice.Source.MessageId)).ToArray(), token).ConfigureAwait(false);
            succeededIds.UnionWith(settled);
            var remainingNotices = notices.Where(notice => !succeededIds.Contains(notice.Source.MessageId)).ToArray();
            var oversized = remainingNotices.Count(notice => notice.Text.Length > AcademicNoticeExtractor.MaximumCommunityBatchCharacters);
            var pendingBatches = new Stack<AcademicCommunityReadBatch>(AcademicCommunityReadBatch.Plan(
                messages.Where(notice => !settled.Contains(notice.Source.MessageId)).ToArray(), start, succeededIds,
                groupId => ReadingOptionsFor(new(string.Empty, groupId, string.Empty, default, IsCommunity: true)).CommunityOverlapMessages).Reverse());
            var memory = pendingBatches.Count > 0 ? ReadWorkspaceMemory(_readWorkspaceMemory) : default;
            if (pendingBatches.Count > 0) await RefreshServiceIdentityAsync(store, token);
            var model = SummaryModel(store.ReadLearningSnapshot().Settings, selectedProvider);
            var totalBatches = pendingBatches.Count;
            int succeeded = 0, failed = 0;
            var failures = new Dictionary<string, int>(StringComparer.Ordinal);
            using var diagnostics = DiagnosticEvents.BeginOperation();
            ReportProgress();
            while (pendingBatches.TryPop(out var reading))
            {
                var batch = reading.Anchors;
                token.ThrowIfCancellationRequested();
                var batchStarted = Stopwatch.GetTimestamp();
                var batchStartedUtc = DateTimeOffset.UtcNow;
                var preparedBatch = batch.ToList();
                AcademicCommunityAttempt[] previousAttempts = [];
                string? dispatchedAccount = null;
                void UpdateActiveBatch(string stage)
                {
                    var previews = AcademicProcessingLedgerBuilder.BuildLiveMessages(preparedBatch);
                    lock (_gate)
                    {
                        if (!ReferenceEquals(_communityRun, operation) || token.IsCancellationRequested) return;
                        _communityActiveGroup = batch[0].Source.GroupName;
                        _communityActiveStage = stage;
                        _communityActiveStartedUtc = batchStartedUtc;
                        _communityActiveMessages = previews;
                        _communityActiveMessageTotalCount = preparedBatch.Count;
                    }
                    Changed?.Invoke();
                }
                try
                {
                    UpdateActiveBatch($"准备本批 {batch.Count:N0} 条消息和附件");
                    var dynamicMemory = BuildNoticeMemory(store, batch);
                    // The rule group decides whether linked pages, images and files of these messages are read.
                    for (var index = 0; index < preparedBatch.Count; index++)
                        preparedBatch[index] = preparedBatch[index] with
                            { ReadsWebLinks = ReadingOptionsFor(preparedBatch[index].Source).ReadWebLinks };
                    await AttachMediaAsync(account, authorizedFrom, preparedBatch, token, _communityMediaReadAhead,
                        supportsImages: selectedProvider is null || ApiConnection.SupportsImages).ConfigureAwait(false);
                    if (reading.UnpreparedSuffix(batch, preparedBatch.Count) is { } deferred)
                    {
                        pendingBatches.Push(deferred);
                        totalBatches++;
                        batch = batch.Take(preparedBatch.Count).ToArray();
                    }
                    var originalTranscript = reading.Transcript.Concat(reading.Anchors).ToArray();
                    var candidates = await ExtractCommunityReadingAsync(model, account, store, preparedBatch, originalTranscript,
                        memory.Text, dynamicMemory,
                        () => UpdateActiveBatch($"模型正在通读本批 {batch.Count:N0} 条消息"), () =>
                        {
                            token.ThrowIfCancellationRequested();
                            lock (_gate)
                            {
                                if (!ReferenceEquals(store, _store) || !store.TryBeginCommunityAttempt(authorizationVersion,
                                        batch.Select(item => item.Source).ToArray(), DateTimeOffset.UtcNow, out previousAttempts))
                                {
                                    operation.Cancel();
                                    token.ThrowIfCancellationRequested();
                                }
                                dispatchedAccount = store.CaptureAcademicAccount();
                            }
                        }, token).ConfigureAwait(false);
                    var batchResults = batch.Select(notice => (notice.Source, candidates[notice.Source.MessageId])).ToArray();
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(store, _store) || !store.TryApplyCommunityRetryBatch(
                            authorizationVersion, batch[0].Source.GroupId, end, batchResults, preparedBatch)) return false;
                        SaveClarificationResults(store, candidates,
                            batch.Select(notice => notice.Source).ToArray());
                        if (preparedBatch.Count > 0)
                        {
                            var firstSource = preparedBatch[0].Source;
                            var ruleTexts = store.ReadManualRejectRules().ToDictionary(r => r.Id, r => r.Text, StringComparer.Ordinal);
                            var ledgerRun = AcademicProcessingLedgerBuilder.BuildSucceeded(
                                AcademicProcessingRunMode.Community,
                                batchStartedUtc,
                                DateTimeOffset.UtcNow,
                                firstSource.GroupId,
                                firstSource.GroupName,
                                model.ModelId,
                                preparedBatch,
                                candidates,
                                ruleTexts,
                                triggerReason: communityTriggerReason,
                                reasoningEffort: model.ReasoningEffort);
                            try { store.RecordProcessingRun(ledgerRun); } catch { }
                        }
                        SignalLearning();
                    }
                    succeeded++;
                }

                catch (Exception error) when (!token.IsCancellationRequested && error is LocalAiException or System.IO.InvalidDataException)
                {
                    if (TrySplitCommunityReading(reading, batch, error, store, previousAttempts, pendingBatches))
                    {
                        previousAttempts = [];
                        totalBatches++;
                        ReportProgress();
                        continue;
                    }
                    var held = await ObserveServiceQuotaAsync(store, error, token, dispatchedAccount);
                    if (previousAttempts.Length > 0)
                        store.FailCommunityAttempt(batch.Select(item => item.Source).ToArray(), DateTimeOffset.UtcNow,
                            held ? null : (error as LocalAiException)?.RetryAtUtc, waitingForAccount: held);
                    if (previousAttempts.Length > 0 && preparedBatch.Count > 0)
                    {
                        var firstSource = preparedBatch[0].Source;
                        RecordBatchFailureSafe(store, AcademicProcessingRunMode.Community, batchStartedUtc,
                            firstSource.GroupId, firstSource.GroupName, model.ModelId, preparedBatch, error,
                            triggerReason: communityTriggerReason, reasoningEffort: model.ReasoningEffort);
                    }
                    var rejected = AcademicNoticeExtractor.RejectionReason(error);
                    var reason = CommunityFailureReason(error);
                    if (rejected is null)
                        DiagnosticEvents.Record(DiagnosticOperation.AcademicCommunityExtraction, DiagnosticOutcome.Failed,
                            reason, (long)Stopwatch.GetElapsedTime(batchStarted).TotalMilliseconds, count: batch.Count);
                    var label = CommunityFailureLabel(reason);
                    failures[label] = failures.GetValueOrDefault(label) + 1;
                    failed++;
                    if (IsCommunityOutageOrAuthFailure(error))
                    {
                        lock (_gate) _communityRetryAfter = DateTimeOffset.UtcNow.AddMinutes(15);
                        break;
                    }
                    if (store.ReadAcademicServiceHoldUtc(DateTimeOffset.UtcNow) is not null) break;
                }
                finally
                {
                    if (previousAttempts.Length > 0)
                        try { store.EndCommunityAttempts(batch.Select(item => item.Source).ToArray()); } catch { }
                }
                ReportProgress();
            }

            var windowSummarized = false;
            var hasDueRetry = false;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                // An over-long message can never fit a batch, so retrying cannot help: it is reported, not retried forever.
                if (skippedGroups > 0)
                {
                    var pause = DelayCommunityRetry(nextScheduledStart);
                    _communityStatus = CommunityProgressText("仍有消息待定时整理", notices.Length, totalBatches,
                        succeeded, failed, skippedGroups) +
                        (oversized > 0 ? $" · {oversized:N0} 条消息过长，已保留" : "") +
                        (succeeded > 0 ? " · 已保存成功批次" : "") +
                        $" · {PauseText(pause)}后重试未完成部分" + CommunityFailureStatus(failures);
                }
                else
                {
                    var unfinished = store.ReadUnfinishedCommunityCount(end);
                    windowSummarized = unfinished == 0;
                    var now = DateTimeOffset.UtcNow;
                    hasDueRetry = unfinished > 0 && now >= _communityRetryAfter &&
                        store.ReadDueCommunityAttempt(now, groups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal)) is not null;
                    _communityFailures = 0;
                    SignalLearning();
                    _communityStatus = CommunityProgressText(unfinished == 0 ? "本轮定时整理已完成" : "本轮消息已保存", notices.Length, totalBatches,
                        succeeded, failed, skippedGroups) +
                        (unfinished > 0 ? $" · {unfinished:N0} 条待处理或等待手动重试" : "") +
                        (oversized > 0 ? $" · {oversized:N0} 条消息过长，未能整理" : "") +
                        (failed > 0 ? " · 失败消息已单独保存，最多自动尝试三次，之后等待手动重试" : "") +
                        (memory.Unavailable ? " · 记忆文档暂不可读" : "");
                }
            }
            // Every authorized group was read for the whole window, so all of them are summarized up to its end.
            if (windowSummarized) _session.MarkConversationsSummarized(account, groups.Select(group => (group.Id, end)));
            return hasDueRetry;

            void ReportProgress()
            {
                lock (_gate)
                {
                    if (_disposed || token.IsCancellationRequested || !ReferenceEquals(_communityRun, operation)) return;
                    _communityStatus = CommunityProgressText("正在逐群通读", notices.Length, totalBatches,
                        succeeded, failed, skippedGroups) +
                        (succeededIds.Count > 0 ? $" · 已保留 {succeededIds.Count:N0} 条消息的整理结果" : "") +
                        (oversized > 0 ? $" · {oversized:N0} 条消息过长待处理" : "") +
                        CommunityFailureStatus(failures);
                }
                Changed?.Invoke();
            }
        }
        catch (Exception error)
        {
            lock (_gate)
            {
                if (!stop.IsCancellationRequested && operation?.IsCancellationRequested != true)
                {
                    var reason = CommunityFailureReason(error);
                    DiagnosticEvents.Record(DiagnosticOperation.AcademicCommunityExtraction, DiagnosticOutcome.Failed, reason);
                    var pause = DelayCommunityRetry(nextScheduledStart);
                    _communityStatus = $"定时整理暂未完成，{PauseText(pause)}后自动继续。\n原因 · {CommunityFailureLabel(reason)}";
                }
            }
            if (operation is null && !stop.IsCancellationRequested) Changed?.Invoke();
            return false;
        }
        finally
        {
            if (operation is not null)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_communityRun, operation))
                    {
                        _communityRun = null;
                        _communityActiveGroup = _communityActiveStage = null;
                        _communityTriggerReason = null;
                        _communityActiveStartedUtc = null;
                        _communityActiveMessages = [];
                        _communityActiveMessageTotalCount = 0;
                    }
                    operation.Dispose();
                }
                if (!stop.IsCancellationRequested) Changed?.Invoke();
            }
        }
    }

    internal static DateTimeOffset? CommunityReadStart(DateTimeOffset cursor, DateTimeOffset now, int intervalMinutes = 180,
        DateTimeOffset? lastStarted = null)
    {
        // The read cursor tracks coverage even when a run fails. Its age must not trigger a new model run early.
        var previous = lastStarted is { } started && started > cursor ? started : cursor;
        return now - previous >= TimeSpan.FromMinutes(intervalMinutes) ? cursor : null;
    }

    private TimeSpan DelayCommunityRetry(DateTimeOffset? nextScheduledStart)
    {
        var now = DateTimeOffset.UtcNow;
        var backoff = CommunityRetryPause(++_communityFailures);
        // The persisted start is checked against the current setting on each tick, including after edits.
        _communityRetryAfter = now + backoff;
        return nextScheduledStart is { } next && next - now > backoff ? next - now : backoff;
    }

    internal static DateTimeOffset CommunityTranscriptStart(DateTimeOffset cursor, DateTimeOffset end, DateTimeOffset authorizedFrom)
    {
        var recent = end.AddDays(-3);
        var context = recent < authorizedFrom ? authorizedFrom : recent;
        return cursor < context ? cursor : context;
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractCommunityReadingAsync(
        AcademicSummaryModel model, string account, AcademicWorkflowStore store, List<AcademicNotice> preparedBatch,
        IReadOnlyList<AcademicNotice> originalTranscript, string? workspaceMemory, string? dynamicMemory,
        Action reportReading, Action beginAttempt, CancellationToken token)
    {
        var verification = VerificationOptionsFor(preparedBatch[0].Source);
        using var checks = UseChecksOf(model, preparedBatch[0].Source);
        reportReading();
        var candidates = await BackgroundLocalAiClient.RunAlongsideChatAsync(model.Client,
            () => ExtractInImageBudgetBatchesAsync(preparedBatch, subBatch =>
                ExtractWithContextExpansionAsync(account, store, subBatch,
                    part => model.Extractor.ExtractCommunityChronologicalAsync(part,
                        part.All(item => item.Context is null) ? originalTranscript : SupplementCommunityTranscript(part, originalTranscript),
                        token, workspaceMemory, dynamicMemory, model.ModelId, model.ReasoningEffort,
                        verifyWithProgram: verification.VerifyWithProgram, verifyWithAi: verification.VerifyWithAi),
                    token, includeRelatedGroups: false, maximumConcurrentTurns: model.Extractor.MaximumConcurrentAuxiliaryTurns),
                token), beforeFirstDispatch: beginAttempt).ConfigureAwait(false);
        for (var index = 0; index < preparedBatch.Count; index++)
        {
            var notice = preparedBatch[index];
            if (AcademicExtractionResult.BoundContext(candidates, notice.Source.MessageId) is { } sources)
                preparedBatch[index] = notice with { Context = sources.Concat(notice.Context ?? [])
                    .OrderBy(item => item.IsBackgroundOnlyContext)
                    .DistinctBy(item => (item.Source.MessageId, item.LinkedMaterial)).ToArray() };
        }
        return candidates;
    }

    private static IReadOnlyList<AcademicNotice> SupplementCommunityTranscript(IReadOnlyList<AcademicNotice> notices,
        IReadOnlyList<AcademicNotice> original)
    {
        var anchors = notices.Select(notice => notice.Source.MessageId).ToHashSet(StringComparer.Ordinal);
        var supplemental = notices.SelectMany(notice => notice.Context ?? [])
            .Where(item => item.Source.GroupId == notices[0].Source.GroupId && !anchors.Contains(item.Source.MessageId))
            .DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal).ToArray();
        // Reserve room for the new originals. A sparse batch can still keep its full first-pass transcript.
        var maximum = AcademicCommunityReadBatch.MaximumCombinedCharacters - notices.Sum(notice => notice.Text.Length);
        var count = 0;
        var seen = new HashSet<string>(anchors, StringComparer.Ordinal);
        return supplemental.Concat(original).Where(item =>
        {
            if (item.Text.Length > maximum - count || !seen.Add(item.Source.MessageId)) return false;
            count += item.Text.Length;
            return true;
        }).ToArray();
    }

    private static string CommunityProgressText(string label, int messages, int total, int succeeded, int failed, int skippedGroups) =>
        $"{label} · 已处理 {succeeded + failed:N0}/{total:N0} 批 · {messages:N0} 条可读消息 · 成功 {succeeded:N0} 批" +
        (failed == 0 ? "" : $" · {failed:N0} 批处理失败待重试") +
        (skippedGroups == 0 ? "" : $" · {skippedGroups:N0} 个群读取失败待重试");

    internal static DiagnosticFailure CommunityFailureReason(Exception error) =>
        AcademicNoticeExtractor.RejectionReason(error) ?? (error switch
        {
            LocalAiException => DiagnosticEvents.ForAskAi(error),
            System.IO.InvalidDataException => DiagnosticFailure.InvalidData,
            System.IO.IOException or UnauthorizedAccessException => DiagnosticFailure.StorageDenied,
            _ => DiagnosticFailure.Unexpected
        });

    internal static string CommunityFailureLabel(DiagnosticFailure reason) => reason switch
    {
        DiagnosticFailure.Authentication => "模型服务认证失败",
        DiagnosticFailure.ModelUnavailable => "所选模型服务或模型不可用",
        DiagnosticFailure.ModelConnection => "无法连接所选模型服务",
        DiagnosticFailure.ModelProviderError => "模型服务请求失败，未提供可识别的原因",
        DiagnosticFailure.ModelTimeout => "模型响应超时",
        DiagnosticFailure.ModelRateLimited => "模型额度或请求频率受限",
        DiagnosticFailure.ModelResourceLimit => "批次超过模型输入限制",
        DiagnosticFailure.ModelOutputLimit => "模型输出超过限制",
        DiagnosticFailure.ModelRequestInvalid => "模型请求格式无效",
        DiagnosticFailure.WorkspaceMemoryUnavailable => "记忆文档暂不可读",
        DiagnosticFailure.ExtractionInvalidJson => "模型返回的 JSON 无效",
        DiagnosticFailure.ExtractionUnknownSource or DiagnosticFailure.ExtractionQuoteNotFound or
            DiagnosticFailure.ModelCitationRejected => "模型引用的来源未通过核验",
        DiagnosticFailure.ExtractionRowCount or DiagnosticFailure.ExtractionItemCount or
            DiagnosticFailure.ExtractionDisposition or DiagnosticFailure.ExtractionItemText or
            DiagnosticFailure.ExtractionFieldValue or DiagnosticFailure.ExtractionTargetItem or
            DiagnosticFailure.ExtractionCommunityShape => "模型返回的事项格式未通过核验",
        DiagnosticFailure.ModelIncomplete => "模型回复未完成或格式不支持",
        DiagnosticFailure.ScheduleReviewUnavailable => "日期独立复核未完成",
        DiagnosticFailure.StorageDenied => "本机存储暂不可用",
        DiagnosticFailure.InvalidData => "本机整理数据未通过核验",
        _ => "整理过程遇到未分类错误"
    };

    private static string CommunityFailureStatus(IReadOnlyDictionary<string, int> failures) => failures.Count == 0 ? "" :
        "\n原因 · " + string.Join("、", failures.OrderByDescending(item => item.Value)
            .Select(item => $"{item.Key}（{item.Value:N0} 批）"));

    internal static (AcademicNotice[] First, AcademicNotice[] Second)? SplitCommunityBatch(IReadOnlyList<AcademicNotice> batch,
        Exception error)
    {
        if (batch.Count <= 1 || !IsCommunityBatchSizeError(error)) return null;
        var midpoint = batch.Count / 2;
        return (batch.Take(midpoint).ToArray(), batch.Skip(midpoint).ToArray());
    }

    private static bool IsCommunityBatchSizeError(Exception error) =>
        error is LocalAiException { Code: "input_too_large" or "output_limit" or "response_too_large" };

    private static bool TrySplitCommunityReading(AcademicCommunityReadBatch? reading, IReadOnlyList<AcademicNotice> anchors,
        Exception error, AcademicWorkflowStore store, IReadOnlyList<AcademicCommunityAttempt> previousAttempts,
        Stack<AcademicCommunityReadBatch> pendingBatches)
    {
        if (!IsCommunityBatchSizeError(error) ||
            reading?.Split(anchors, reduceTranscript: error is LocalAiException { Code: "input_too_large" }) is not { } split)
            return false;

        if (previousAttempts.Count > 0) store.RefundCommunityAttempts(previousAttempts);
        pendingBatches.Push(split.Second);
        pendingBatches.Push(split.First);
        return true;
    }

    private static bool IsCommunityOutageOrAuthFailure(Exception error) =>
        error is LocalAiException local && (IsModelOutage(local.Code) ||
            local.Code is "authentication_failed" or "credential_unavailable" or "model_not_listed");

}
