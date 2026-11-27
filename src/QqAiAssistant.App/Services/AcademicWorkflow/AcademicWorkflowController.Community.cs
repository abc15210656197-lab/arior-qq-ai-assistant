using System.Diagnostics;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private readonly Task _communityWorker;
    private readonly SemaphoreSlim _communityWake = new(0, 1);
    private readonly Queue<CommunityLedgerRetry> _communityLedgerRetries = new();
    private AcademicDrawerGroup[] _communityGroups = [];
    private CancellationTokenSource? _communityRun;
    private DateTimeOffset _communityRetryAfter;
    // A failed run keeps its cursor. Successful message IDs avoid repeated model calls in this process.
    private int _communityFailures;
    private string? _communityStatus;
    private string? _communityActiveGroup;
    private string? _communityActiveStage;
    private DateTimeOffset? _communityActiveStartedUtc;
    private IReadOnlyList<AcademicProcessingLiveMessage> _communityActiveMessages = [];
    private int _communityActiveMessageTotalCount;
    private bool _communityRefreshRequested;
    private DateTimeOffset? _communitySucceededStart;
    private long _communitySucceededAuthorization;
    private readonly HashSet<string> _communitySucceededIds = new(StringComparer.Ordinal);

    private sealed record CommunityLedgerRetry(string GroupId, string GroupName,
        (string MessageId, DateTimeOffset SentAtUtc)[] Messages, bool ReplaceEarlierResults);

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
        _communityActiveStartedUtc = null;
        _communityActiveMessages = [];
        _communityActiveMessageTotalCount = 0;
        _communityRefreshRequested = false;
        _communitySucceededStart = null;
        _communitySucceededIds.Clear();
        _communityLedgerRetries.Clear();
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
                while (await ProcessCommunityRetryAsync(stop).ConfigureAwait(false)) { }
                await ProcessCommunityAsync(stop).ConfigureAwait(false);
                await _communityWake.WaitAsync(TimeSpan.FromSeconds(15), stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task<bool> ProcessCommunityRetryAsync(CancellationToken stop)
    {
        CancellationTokenSource? operation = null;
        CommunityLedgerRetry retry;
        AcademicWorkflowStore store;
        string account;
        AcademicDrawerGroup group;
        long authorizationVersion;
        DateTimeOffset authorizedFrom;
        AcademicGroupBackgroundModelSelection? selectedProvider;
        lock (_gate)
        {
            if (_disposed || _groupBackgroundRun is not null || _itemRecheckRun is not null || stop.IsCancellationRequested ||
                _communityLedgerRetries.Count == 0 || _store is not { } current || _account is not { } active)
                return false;
            retry = _communityLedgerRetries.Dequeue();
            var snapshot = current.Snapshot(includeTimetableItems: false);
            if (!snapshot.Enabled || snapshot.EnabledAtUtc is null || snapshot.RequiresProviderAuthorization ||
                !snapshot.CommunityGroupIds.Contains(retry.GroupId, StringComparer.Ordinal) ||
                _communityGroups.FirstOrDefault(candidate => candidate.Id == retry.GroupId) is not { } matchedGroup)
                return _communityLedgerRetries.Count > 0;
            store = current;
            account = active;
            group = matchedGroup;
            authorizationVersion = snapshot.CommunityAuthorizationVersion;
            authorizedFrom = snapshot.EnabledAtUtc.Value.AddDays(-7);
            selectedProvider = CaptureProviderOverride();
            operation = _communityRun = CancellationTokenSource.CreateLinkedTokenSource(stop);
            _communityActiveGroup = group.Name;
            _communityActiveStage = $"准备重新整理指定批次（{retry.Messages.Length:N0} 条）…";
            _communityActiveStartedUtc = DateTimeOffset.UtcNow;
            _communityActiveMessages = [];
            _communityActiveMessageTotalCount = retry.Messages.Length;
            _communityStatus = $"正在重新整理 {group.Name} 的指定批次…";
        }

        var token = operation.Token;
        Changed?.Invoke();
        var batchStartedUtc = DateTimeOffset.UtcNow;
        var preparedBatch = new List<AcademicNotice>();
        AcademicSummaryModel? model = null;
        try
        {
            var targetIds = retry.Messages.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
            var earliestTarget = retry.Messages.Min(item => item.SentAtUtc);
            var latestTarget = retry.Messages.Max(item => item.SentAtUtc);
            var readEnd = latestTarget.AddSeconds(1);
            var now = DateTimeOffset.UtcNow;
            if (readEnd > now) readEnd = now;
            if (readEnd <= latestTarget) readEnd = latestTarget.AddTicks(1);
            var contextStart = CommunityTranscriptStart(earliestTarget, readEnd, authorizedFrom);
            var messages = _session.ReadCommunityAcademicMessages(account, [group], contextStart, readEnd, token,
                out _, authorizedFromUtc: authorizedFrom);
            var matched = messages.Where(notice => targetIds.Contains(notice.Source.MessageId))
                .OrderBy(notice => notice.Source.SentAtUtc).ThenBy(notice => notice.Source.MessageId, StringComparer.Ordinal).ToArray();
            if (matched.Length == 0)
            {
                lock (_gate) _communityStatus = $"未在本机归档中找到 {group.Name} 该批次的原消息。";
                return true;
            }
            preparedBatch = matched.ToList();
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
            UpdateRetryBatch($"准备本批 {preparedBatch.Count:N0} 条消息和附件");
            var overlapLimit = ReadingOptionsFor(preparedBatch[0].Source).CommunityOverlapMessages;
            var firstAnchorTime = preparedBatch[0].Source.SentAtUtc;
            var transcript = messages
                .Where(notice => !targetIds.Contains(notice.Source.MessageId) && notice.Source.SentAtUtc <= firstAnchorTime)
                .OrderBy(notice => notice.Source.SentAtUtc).ThenBy(notice => notice.Source.MessageId, StringComparer.Ordinal)
                .TakeLast(overlapLimit == AcademicReadingOptions.Unlimited ? 200 : overlapLimit)
                .ToArray();
            var memory = ReadWorkspaceMemory(_readWorkspaceMemory);
            model = SummaryModel(store.ReadLearningSnapshot().Settings, selectedProvider);
            var dynamicMemory = BuildNoticeMemory(store, preparedBatch);
            for (var index = 0; index < preparedBatch.Count; index++)
                preparedBatch[index] = preparedBatch[index] with
                    { ReadsWebLinks = ReadingOptionsFor(preparedBatch[index].Source).ReadWebLinks };
            await AttachMediaAsync(account, authorizedFrom, preparedBatch, token).ConfigureAwait(false);
            var bound = new Dictionary<string, List<AcademicNotice>>(StringComparer.Ordinal);
            var originalTranscript = transcript.Concat(preparedBatch).ToArray();
            var verification = VerificationOptionsFor(preparedBatch[0].Source);
            using var checks = UseChecksOf(model, preparedBatch[0].Source);
            UpdateRetryBatch($"模型正在重新通读本批 {preparedBatch.Count:N0} 条消息");
            var candidates = await ExtractInImageBudgetBatchesAsync(preparedBatch, subBatch =>
                ExtractWithContextExpansionAsync(account, store, subBatch,
                    part => model.Extractor.ExtractCommunityChronologicalAsync(part,
                        part.All(item => item.Context is null) ? originalTranscript : SupplementCommunityTranscript(part, originalTranscript),
                        token, memory.Text, dynamicMemory, model.ModelId, model.ReasoningEffort,
                        (id, sources) =>
                        {
                            if (!bound.TryGetValue(id, out var all)) bound[id] = all = [];
                            all.AddRange(sources);
                        },
                        verifyWithProgram: verification.VerifyWithProgram, verifyWithAi: verification.VerifyWithAi),
                    token, includeRelatedGroups: false), token).ConfigureAwait(false);
            for (var index = 0; index < preparedBatch.Count; index++)
            {
                var notice = preparedBatch[index];
                if (bound.TryGetValue(notice.Source.MessageId, out var sources))
                    preparedBatch[index] = notice with { Context = sources.Concat(notice.Context ?? [])
                        .OrderBy(item => item.IsBackgroundOnlyContext)
                        .DistinctBy(item => (item.Source.MessageId, item.LinkedMaterial)).ToArray() };
            }
            var batchResults = matched.Select(notice => (notice.Source, candidates[notice.Source.MessageId])).ToArray();
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(store, _store) || !store.TryApplyCommunityRetryBatch(
                    authorizationVersion, group.Id, readEnd, batchResults, preparedBatch, retry.ReplaceEarlierResults)) return true;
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
                    triggerReason: "手动重跑批次",
                    reasoningEffort: model.ReasoningEffort);
                try { store.RecordProcessingRun(ledgerRun); } catch { }
                SignalLearning();
                _communityStatus = $"已重新整理 {group.Name} 的 {preparedBatch.Count:N0} 条原消息。";
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is LocalAiException or System.IO.InvalidDataException)
        {
            if (preparedBatch.Count > 0)
                RecordBatchFailureSafe(store, AcademicProcessingRunMode.Community, batchStartedUtc,
                    group.Id, group.Name, model?.ModelId, preparedBatch, error,
                    triggerReason: "手动重跑批次", reasoningEffort: model?.ReasoningEffort);
            var reason = CommunityFailureReason(error);
            lock (_gate) _communityStatus = $"重新整理 {group.Name} 暂未完成：{CommunityFailureLabel(reason)}";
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

    private async Task ProcessCommunityAsync(CancellationToken stop)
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
            bool wasManualCommunityRefresh;
            lock (_gate)
            {
                if (_disposed || _groupBackgroundRun is not null || _itemRecheckRun is not null || stop.IsCancellationRequested || end < _communityRetryAfter ||
                    _store is not { } current || _account is not { } active) return;
                var schedule = current.ReadCommunitySchedule(end);
                if (schedule.Cursor is not { } cursor || end <= cursor ||
                    CommunityReadStart(cursor, end, _communityRefreshRequested ? 0 : schedule.IntervalMinutes,
                        schedule.LastStarted) is not { } dueStart) return;
                var snapshot = current.Snapshot(includeTimetableItems: false);
                authorizedGroups = snapshot.CommunityGroupIds.ToHashSet(StringComparer.Ordinal);
                groups = _communityGroups.Where(group => authorizedGroups.Contains(group.Id)).ToArray();
                if (groups.Length == 0)
                {
                    _communityRefreshRequested = false;
                    return;
                }
                store = current;
                account = active;
                selectedProvider = CaptureProviderOverride();
                start = dueStart;
                authorizedFrom = snapshot.EnabledAtUtc!.Value.AddDays(-7);
                contextStart = CommunityTranscriptStart(start, end, authorizedFrom);
                authorizationVersion = snapshot.CommunityAuthorizationVersion;
                if (!current.TryMarkCommunityStarted(authorizationVersion, cursor, end)) return;
                nextScheduledStart = end.AddMinutes(schedule.IntervalMinutes);
                if (_communitySucceededStart != start || _communitySucceededAuthorization != authorizationVersion)
                {
                    _communitySucceededIds.Clear();
                    _communitySucceededStart = start;
                    _communitySucceededAuthorization = authorizationVersion;
                }
                wasManualCommunityRefresh = _communityRefreshRequested;
                _communityRefreshRequested = false;
                operation = _communityRun = CancellationTokenSource.CreateLinkedTokenSource(stop);
                _communityStatus = "正在读取定时整理范围内的本机归档。";
            }
            var communityTriggerReason = wasManualCommunityRefresh ? "手动触发定时整理" : "定时周期触发";

            var token = operation.Token;
            Changed?.Invoke();
            var messages = _session.ReadCommunityAcademicMessages(account, groups, contextStart, end, token, out var skippedGroups,
                authorizedFromUtc: authorizedFrom);
            var notices = messages.Where(notice => notice.Source.SentAtUtc >= start).ToArray();
            var memory = ReadWorkspaceMemory(_readWorkspaceMemory);
            var model = SummaryModel(store.ReadLearningSnapshot().Settings, selectedProvider);
            HashSet<string> succeededIds;
            lock (_gate) succeededIds = new(_communitySucceededIds, StringComparer.Ordinal);
            var remainingNotices = notices.Where(notice => !succeededIds.Contains(notice.Source.MessageId)).ToArray();
            var oversized = remainingNotices.Count(notice => notice.Text.Length > AcademicNoticeExtractor.MaximumCommunityBatchCharacters);
            var pendingBatches = new Stack<AcademicCommunityReadBatch>(AcademicCommunityReadBatch.Plan(messages, start, succeededIds,
                groupId => ReadingOptionsFor(new(string.Empty, groupId, string.Empty, default, IsCommunity: true)).CommunityOverlapMessages).Reverse());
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
                    await AttachMediaAsync(account, authorizedFrom, preparedBatch, token).ConfigureAwait(false);
                    var bound = new Dictionary<string, List<AcademicNotice>>(StringComparer.Ordinal);
                    var originalTranscript = reading.Transcript.Concat(batch).ToArray();
                    var verification = VerificationOptionsFor(preparedBatch[0].Source);
                    using var checks = UseChecksOf(model, preparedBatch[0].Source);
                    UpdateActiveBatch($"模型正在通读本批 {batch.Count:N0} 条消息");
                    var candidates = await ExtractInImageBudgetBatchesAsync(preparedBatch, subBatch =>
                        ExtractWithContextExpansionAsync(account, store, subBatch,
                            part => model.Extractor.ExtractCommunityChronologicalAsync(part,
                                part.All(item => item.Context is null) ? originalTranscript : SupplementCommunityTranscript(part, originalTranscript),
                                token, memory.Text, dynamicMemory, model.ModelId, model.ReasoningEffort,
                                (id, sources) =>
                                {
                                    if (!bound.TryGetValue(id, out var all)) bound[id] = all = [];
                                    all.AddRange(sources);
                                },
                                verifyWithProgram: verification.VerifyWithProgram, verifyWithAi: verification.VerifyWithAi),
                            token, includeRelatedGroups: false), token).ConfigureAwait(false);
                    for (var index = 0; index < preparedBatch.Count; index++)
                    {
                        var notice = preparedBatch[index];
                        if (bound.TryGetValue(notice.Source.MessageId, out var sources))
                            preparedBatch[index] = notice with { Context = sources.Concat(notice.Context ?? [])
                                .OrderBy(item => item.IsBackgroundOnlyContext)
                                .DistinctBy(item => (item.Source.MessageId, item.LinkedMaterial)).ToArray() };
                    }
                    var batchResults = batch.Select(notice => (notice.Source, candidates[notice.Source.MessageId])).ToArray();
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(store, _store) || !store.TryApplyCommunityBatch(
                            authorizationVersion, start, end, batchResults, preparedBatch, advanceCursor: false)) return;
                        foreach (var notice in batch) _communitySucceededIds.Add(notice.Source.MessageId);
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
                    if (preparedBatch.Count > 0)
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
                    if (IsCommunityBatchSizeError(error) && reading.Split() is { } split)
                    {
                        pendingBatches.Push(split.Second);
                        pendingBatches.Push(split.First);
                        totalBatches++;
                    }
                    else
                    {
                        var label = CommunityFailureLabel(reason);
                        failures[label] = failures.GetValueOrDefault(label) + 1;
                        failed++;
                        if (IsCommunityOutageOrAuthFailure(error)) break;
                    }
                }
                ReportProgress();
            }

            var windowSummarized = false;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                // An over-long message can never fit a batch, so retrying cannot help: it is reported, not retried forever.
                if (skippedGroups > 0 || failed > 0)
                {
                    var pause = DelayCommunityRetry(nextScheduledStart);
                    _communityStatus = CommunityProgressText("仍有消息待定时整理", notices.Length, totalBatches,
                        succeeded, failed, skippedGroups) +
                        (oversized > 0 ? $" · {oversized:N0} 条消息过长，已保留" : "") +
                        (succeeded > 0 ? " · 已保存成功批次" : "") +
                        $" · {PauseText(pause)}后重试未完成部分" + CommunityFailureStatus(failures);
                }
                else if (store.TryApplyCommunityBatch(authorizationVersion, start, end, []))
                {
                    windowSummarized = true;
                    _communityFailures = 0;
                    _communityRetryAfter = default;
                    _communitySucceededIds.Clear();
                    _communitySucceededStart = null;
                    SignalLearning();
                    _communityStatus = CommunityProgressText("本轮定时整理已完成", notices.Length, totalBatches,
                        succeeded, failed, skippedGroups) +
                        (oversized > 0 ? $" · {oversized:N0} 条消息过长，未能整理" : "") +
                        (memory.Unavailable ? " · 记忆文档暂不可读" : "");
                }
                else _communityStatus = null;
            }
            // Every authorized group was read for the whole window, so all of them are summarized up to its end.
            if (windowSummarized) _session.MarkConversationsSummarized(account, groups.Select(group => (group.Id, end)));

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

    private static bool IsCommunityOutageOrAuthFailure(Exception error) =>
        error is LocalAiException local && (IsModelOutage(local.Code) ||
            local.Code is "authentication_failed" or "credential_unavailable" or "model_not_listed");

}
