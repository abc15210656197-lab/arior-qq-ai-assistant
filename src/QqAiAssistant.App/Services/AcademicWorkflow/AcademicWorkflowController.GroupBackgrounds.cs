using System.Diagnostics;
using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private readonly Func<int> _groupMemoryParallelism;
    private AcademicDrawerGroup[] _backgroundGroups = [];
    private CancellationTokenSource? _groupBackgroundRun;
    private Task? _groupBackgroundTask;
    private bool _groupMemoryResetPending;
    private string? _groupBackgroundStatus;
    private AcademicGroupBackgroundActivity? _groupBackgroundActivity;
    private readonly Dictionary<string, AcademicGroupBackgroundFailure> _groupBackgroundFailures = new(StringComparer.Ordinal);

    public Task BuildGroupBackgroundsAsync() => StartGroupMemories(initialize: false);

    public Task InitializeGroupMemoriesAsync() => StartGroupMemories(initialize: true);

    public Task RetryFailedGroupMemoriesRecentWeekAsync(CancellationToken requestToken = default) =>
        StartGroupMemories(initialize: false, retryRecentWeek: true, requestToken: requestToken);

    public Task BuildGroupBackgroundAsync(string groupId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        return StartGroupMemories(initialize: false, groupId);
    }

    private Task StartGroupMemories(bool initialize, string? groupId = null, bool retryRecentWeek = false,
        CancellationToken requestToken = default)
    {
        var rebuildFromScratch = initialize;
        Task task;
        lock (_gate)
        {
            requestToken.ThrowIfCancellationRequested();
            if (_clearingGroupBackgrounds) throw new InvalidOperationException("正在清除自动整理内容，请稍后再试。");
            if (_disposed || _store is not { } store || _account is not { } account)
                throw new InvalidOperationException("请先连接 QQ 本机归档。");
            if (_groupBackgroundRun is not null) return _groupBackgroundTask ?? Task.CompletedTask;
            var pendingRecentRetry = store.HasPendingRecentWeekMemoryRetry();
            if (!initialize && groupId is null && pendingRecentRetry) retryRecentWeek = true;
            if (groupId is not null && pendingRecentRetry)
                throw new InvalidOperationException("最近七天的失败群重试尚未完成，请先继续这轮重试。");
            var groups = _backgroundGroups.Where(group => groupId is null || group.Id == groupId).ToArray();
            if (groups.Length == 0) throw new InvalidOperationException("当前没有未隐藏的已归档群聊。");
            if (retryRecentWeek)
            {
                var targets = store.ReadFailedGroupMemoryRetryTargets(groups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal))
                    .ToHashSet(StringComparer.Ordinal);
                groups = groups.Where(group => targets.Contains(group.Id)).ToArray();
                if (groups.Length == 0) throw new InvalidOperationException("当前没有可重试的失败群；已成功群保持不变。");
            }
            if (!retryRecentWeek && groupId is not null && store.HasPendingInitialMemoryRun(_backgroundGroups.Select(group => group.Id).ToArray()))
                throw new InvalidOperationException("首次全量记忆尚未完成，请用“继续全部”保留所有群的进度；完成后可逐群更新。");
            if (!retryRecentWeek) initialize |= store.HasPendingInitialMemoryRun(groups.Select(group => group.Id).ToArray());
            var selection = CaptureProviderOverride() ?? (initialize || retryRecentWeek
                ? AcademicGroupBackgroundModelSelection.InitialMemory(_client)
                : _captureBackgroundModel?.Invoke() ?? throw new InvalidOperationException("请先选择模型，再整理群背景。"));
            var action = retryRecentWeek ? "失败群最近七天重试"
                : rebuildFromScratch ? "群聊记忆重新建立"
                : initialize ? "继续建立群聊记忆"
                : groupId is not null ? "单群记忆更新"
                : "群聊记忆增量更新";
            var entry = ModelActivityHub.CurrentTriggerReason(ModelPlanetKind.Memory);
            var triggerReason = entry is null ? action : $"{entry} · {action}";
            requestToken.ThrowIfCancellationRequested();
            // A fresh rebuild deletes generated learning state before the group reads start.
            _groupMemoryResetPending = rebuildFromScratch;
            if (rebuildFromScratch) ResetLearningRun();
            var operation = _groupBackgroundRun = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var parallelism = Math.Clamp(_groupMemoryParallelism(), 1, ClientPreferences.MaximumGroupMemoryParallelism);
            _groupBackgroundFailures.Clear();
            _groupBackgroundStatus = retryRecentWeek
                ? $"{selection.ModelId} / {selection.ReasoningEffort} · 准备用最近七天归档重试 {groups.Length} 个失败群；成功群保留，本轮不新增问题。"
                : $"{selection.ModelId} / {selection.ReasoningEffort} · 正在检查 {groups.Length} 个群的新增归档…";
            _groupBackgroundActivity = new(groups.Length, selection.ModelId, selection.ReasoningEffort, Stopwatch.GetTimestamp())
            {
                TargetGroupIds = groups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal),
                TriggerReason = triggerReason
            };
            // Clicking this explicit full-archive action authorizes these visible groups for this run.
            // No MCP authorization, hidden group preference, or stored provider permission is modified.
            task = _groupBackgroundTask = Task.Run(() => BuildGroupBackgroundsCoreAsync(store, account, groups, operation, selection,
                initialize, rebuildFromScratch, retryRecentWeek, parallelism, triggerReason));
        }
        Changed?.Invoke();
        return task;
    }

    public Task PauseGroupBackgroundsAsync(CancellationToken requestToken = default)
    {
        lock (_gate)
        {
            requestToken.ThrowIfCancellationRequested();
            if (_disposed || _groupBackgroundRun is not { IsCancellationRequested: false } operation) return Task.CompletedTask;
            operation.Cancel();
            FinishGroupBackgroundActivity();
            _groupBackgroundStatus = "阅读已暂停；成功读取的片段和进度已保存，更新时继续。";
        }
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task SaveGroupBackgroundNoteAsync(string groupId, string note) => ChangeAsync(store =>
    {
        if (!_backgroundGroups.Any(group => group.Id == groupId)) throw new InvalidOperationException("此群已隐藏或不在当前账号中。");
        store.SaveGroupBackgroundNote(groupId, note);
    });

    private async Task BuildGroupBackgroundsCoreAsync(AcademicWorkflowStore store, string account,
        AcademicDrawerGroup[] groups, CancellationTokenSource operation, AcademicGroupBackgroundModelSelection selection,
        bool initialize, bool rebuildFromScratch, bool retryRecentWeek, int parallelism, string triggerReason)
    {
        using var monitorTrigger = ModelActivityHub.PushTriggerReason(ModelPlanetKind.Memory, triggerReason);
        var token = operation.Token;
        var runStartedUtc = DateTimeOffset.UtcNow;
        var summaryGate = new Lock();
        var groupDetails = new List<(string GroupId, string GroupName, string Detail, bool Failed, bool Unchanged)>();
        long totalReadMessages = 0;
        var completed = new HashSet<string>(StringComparer.Ordinal);
        var unchanged = new HashSet<string>(StringComparer.Ordinal);
        var failed = new List<string>();
        var usage = new AiTokenUsageAccumulator();
        var modelReady = new Lazy<Task>(PrepareModelAsync);
        try
        {
            if (rebuildFromScratch)
            {
                if (CaptureWorkspaceMemory(token).Unavailable)
                    throw new InvalidDataException("无法读取用户确认资料，原有记忆已保留。");
                await modelReady.Value.ConfigureAwait(false);
            }
            AcademicGroupBackgroundRun run;
            lock (_gate)
            {
                CheckBackgroundRun(store, account, groups[0].Id, operation);
                if (rebuildFromScratch)
                {
                    store.ResetGeneratedMemoriesForFreshRead();
                    _groupMemoryResetPending = false;
                    SignalLearning();
                }
                run = retryRecentWeek
                    ? store.BeginOrResumeRecentWeekMemoryRetry(groups.Select(group => group.Id).ToArray(), DateTimeOffset.UtcNow.AddTicks(1),
                        selection.Provider, selection.ModelId, selection.ReasoningEffort)
                    : store.BeginOrResumeGroupBackgroundRun(groups.Select(group => group.Id).ToArray(), DateTimeOffset.UtcNow.AddTicks(1),
                        selection.Provider, selection.ModelId, selection.ReasoningEffort, initialize);
            }
            var pending = new List<AcademicDrawerGroup>(groups.Length);
            foreach (var group in groups)
            {
                CheckBackgroundRun(store, account, group.Id, operation, token);
                if (store.IsGroupBackgroundComplete(group.Id, run))
                {
                    completed.Add(group.Id);
                    if (store.ReadGroupBackgroundProgress(group.Id)?.Unchanged == true) unchanged.Add(group.Id);
                }
                else pending.Add(group);
            }
            UpdateActivity(PublishCompletedGroups);
            if (pending.Count > 0)
            {
                var workers = Math.Min(pending.Count, parallelism);
                SetBackgroundStatus(store, account, groups, operation,
                    workers > 1 ? $"正在整理群聊记忆 · 本轮最多同时处理 {workers} 个群" : "正在逐群整理记忆…");
                await Parallel.ForEachAsync(pending, new ParallelOptions
                {
                    MaxDegreeOfParallelism = workers,
                    CancellationToken = token
                }, (group, workerToken) => ProcessGroupAsync(group, run, workerToken)).ConfigureAwait(false);
            }
            SetBackgroundStatus(store, account, groups, operation, retryRecentWeek
                ? failed.Count == 0
                    ? $"已完成 {completed.Count} 个失败群最近七天的记忆重试；仅覆盖这七天，其他成功群保持不变，本轮未新增问题。"
                    : $"最近七天重试已完成 {completed.Count}/{groups.Length} 个群；{failed.Count} 个群仍未完成，可继续已保存进度：{string.Join("、", failed)}。"
                : failed.Count == 0
                    ? $"已处理 {completed.Count} 个群，其中 {unchanged.Count} 个无新增消息。图片、文件及链接内部内容未读取。"
                    : $"已完成 {completed.Count}/{groups.Length} 个群；{failed.Count} 个群尚未读完，点击更新可续读：{string.Join("、", failed)}。");
            RecordGroupMemoryLedgerSafe(
                failed.Count == 0 ? AcademicProcessingRunStatus.Succeeded : AcademicProcessingRunStatus.Failed,
                failed.Count == 0 ? null : $"{failed.Count} 个群未完成：{string.Join("、", failed)}");
        }
        catch (OperationCanceledException)
        {
            if (usage.ReportedRequests > 0 || completed.Count > 0 || failed.Count > 0)
                RecordGroupMemoryLedgerSafe(AcademicProcessingRunStatus.Failed, "已手动暂停，已完成片段和进度已保存。");
            // Pause publishes its status synchronously. A canceled operation must never
            // overwrite a newer account, scope, or operation's status while unwinding.
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or LocalAiException or ArgumentException or KeyNotFoundException)
        {
            var failureText = BackgroundFailure(error);
            SetBackgroundStatus(store, account, groups, operation,
                $"群背景阅读未完成（{failureText}），已保存进度。请检查模型连接及归档后再次更新。");
            RecordGroupMemoryLedgerSafe(AcademicProcessingRunStatus.Failed, failureText);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_groupBackgroundRun, operation))
                {
                    _groupBackgroundRun = null;
                    _groupMemoryResetPending = false;
                    FinishGroupBackgroundActivity();
                }
                operation.Dispose();
                if (!_disposed) { Signal(); SignalLearning(); }
            }
            Changed?.Invoke();
        }

        void RecordGroupMemoryLedgerSafe(AcademicProcessingRunStatus status, string? errorSummary)
        {
            try
            {
                (string GroupId, string GroupName, string Detail, bool Failed, bool Unchanged)[] detailsSnapshot;
                long readSnapshot;
                lock (summaryGate)
                {
                    detailsSnapshot = groupDetails.OrderBy(item => item.GroupName, StringComparer.CurrentCulture).ToArray();
                    readSnapshot = totalReadMessages;
                }
                var singleGroupId = groups.Length == 1 ? groups[0].Id : null;
                var scopeTitle = groups.Length == 1 ? groups[0].Name
                    : groups.Length > 1 ? $"{groups[0].Name} 等 {groups.Length} 个群" : "群聊记忆";
                AiTokenUsage? usageSnapshot;
                int reportedRequests;
                int completedCount;
                int unchangedCount;
                lock (_gate)
                {
                    usageSnapshot = usage.Usage;
                    reportedRequests = usage.ReportedRequests;
                    completedCount = completed.Count;
                    unchangedCount = unchanged.Count;
                }
                var ledgerRun = AcademicProcessingLedgerBuilder.BuildGroupMemory(
                    runStartedUtc,
                    DateTimeOffset.UtcNow,
                    singleGroupId,
                    scopeTitle,
                    selection.ModelId,
                    selection.ReasoningEffort,
                    triggerReason,
                    totalGroups: groups.Length,
                    updatedGroups: Math.Max(0, completedCount - unchangedCount),
                    unchangedGroups: unchangedCount,
                    totalReadMessages: readSnapshot,
                    usageReportedRequests: reportedRequests,
                    tokenUsage: usageSnapshot,
                    status: status,
                    errorSummary: errorSummary,
                    groupDetails: detailsSnapshot);
                lock (_gate)
                {
                    if (!_disposed && ReferenceEquals(store, _store)) store.RecordProcessingRun(ledgerRun);
                }
            }
            catch { /* Best-effort diagnostic ledger. */ }
        }

        async Task PrepareModelAsync()
        {
            var models = await selection.Client.GetModelsAsync(token).ConfigureAwait(false);
            if (!models.Any(model => model.Id == selection.ModelId))
                throw new InvalidOperationException("当前来源未提供所选模型。已保存的群记忆仍可查看。");
        }

        async ValueTask ProcessGroupAsync(AcademicDrawerGroup group, AcademicGroupBackgroundRun run, CancellationToken workerToken)
        {
            var work = new AcademicGroupBackgroundWork(group.Id, group.Name, "正在打开归档…");
            string? lastRequestDescription = null;
            UpdateActivity(activity => SetGroupWork(activity, group.Id, work));
            var reader = new AcademicGroupBackgroundReader(selection.Client, selection.ModelId, selection.ReasoningEffort,
                run.CutoffUtc, run.GenerateQuestions)
            {
                ModelRequestChanged = (description, reported) =>
                {
                    if (description is not null) lastRequestDescription = description;
                    work = work with { RequestDescription = description, RequestStarted = description is null ? null : Stopwatch.GetTimestamp() };
                    UpdateActivity(activity =>
                    {
                        usage.Add(reported);
                        return SetGroupWork(activity, group.Id, work) with
                        {
                            Requests = activity.Requests + (description is null ? 0 : 1),
                            Usage = usage.Usage,
                            UsageReportedRequests = usage.ReportedRequests
                        };
                    });
                }
            };
            try
            {
                var noNewMessages = false;
                long groupReadMessages = 0;
                await ReadWithSnapshotRecoveryAsync(async restart =>
                    {
                        (noNewMessages, groupReadMessages) = await ReadOneGroupBackgroundAsync(store, account, group,
                            run, reader, operation, restart, PublishStage, modelReady, workerToken).ConfigureAwait(false);
                    },
                    () => PublishStage("原文快照已变化，正在重新读取…"), workerToken).ConfigureAwait(false);
                lock (summaryGate)
                {
                    totalReadMessages += groupReadMessages;
                    groupDetails.Add((group.Id, group.Name,
                        noNewMessages ? "无新增消息，保留原记忆。" : $"读取 {groupReadMessages:N0} 条消息并更新群记忆。",
                        Failed: false, Unchanged: noNewMessages));
                }
                UpdateActivity(activity =>
                {
                    completed.Add(group.Id);
                    if (noNewMessages) unchanged.Add(group.Id);
                    return PublishCompletedGroups(SetGroupWork(activity, group.Id, null));
                });
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or LocalAiException or ArgumentException or KeyNotFoundException)
            {
                var reason = BackgroundFailure(error);
                if (error is LocalAiException && lastRequestDescription is not null)
                    reason += $" · {lastRequestDescription}";
                lock (summaryGate)
                    groupDetails.Add((group.Id, group.Name, reason, Failed: true, Unchanged: false));
                lock (_gate)
                {
                    CheckBackgroundRun(store, account, group.Id, operation, workerToken);
                    failed.Add(group.Name);
                    try { store.SaveGroupBackgroundFailure(group.Id, run, reason); }
                    catch (Exception writeError) when (writeError is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
                    { /* Storage may itself be the cause. Keep the in-session status. */ }
                    _groupBackgroundFailures[group.Id] = new(run.RunId, reason);
                }
                UpdateActivity(activity => SetGroupWork(activity, group.Id, null) with
                {
                    FailedGroupIds = activity.FailedGroupIds.Append(group.Id).ToHashSet(StringComparer.Ordinal)
                });
            }
            finally { UpdateActivity(activity => SetGroupWork(activity, group.Id, null)); }

            void PublishStage(string stage)
            {
                work = work with { Stage = stage };
                UpdateActivity(activity => SetGroupWork(activity, group.Id, work));
            }
        }

        AcademicGroupBackgroundActivity PublishCompletedGroups(AcademicGroupBackgroundActivity activity) => activity with
        {
            CompletedGroups = completed.Count,
            CompletedGroupIds = completed.ToHashSet(StringComparer.Ordinal),
            UnchangedGroupIds = unchanged.ToHashSet(StringComparer.Ordinal)
        };

        void UpdateActivity(Func<AcademicGroupBackgroundActivity, AcademicGroupBackgroundActivity> update)
        {
            lock (_gate)
            {
                if (_disposed || token.IsCancellationRequested || !ReferenceEquals(_groupBackgroundRun, operation) ||
                    _groupBackgroundActivity is not { } activity) return;
                _groupBackgroundActivity = update(activity);
            }
            Changed?.Invoke();
        }
    }

    private static AcademicGroupBackgroundActivity SetGroupWork(AcademicGroupBackgroundActivity activity,
        string groupId, AcademicGroupBackgroundWork? work)
    {
        var others = activity.ActiveGroups.Where(group => group.GroupId != groupId);
        return activity with { ActiveGroups = (work is null ? others : others.Append(work)).OrderBy(group => group.Name).ToArray() };
    }

    private async Task<(bool Unchanged, long ReadMessages)> ReadOneGroupBackgroundAsync(AcademicWorkflowStore store, string account, AcademicDrawerGroup group,
        AcademicGroupBackgroundRun run, AcademicGroupBackgroundReader reader,
        CancellationTokenSource operation, bool restart, Action<string> publishStage, Lazy<Task> modelReady, CancellationToken token)
    {
        var archiveStart = DateTimeOffset.MinValue.AddTicks(1);
        AcademicGroupBackgroundProgress? progress;
        AcademicGroupBackground? baseline;
        lock (_gate)
        {
            CheckBackgroundRun(store, account, group.Id, operation, token);
            progress = store.ReadGroupBackgroundProgress(group.Id);
            // An explicit rebuild cleared this account's generated memory before the run.
            // Resuming an unfinished first run can still reuse a group's completed history.
            baseline = store.ReadCompletedGroupBackground(group.Id);
        }
        var coverageStart = baseline is null ? run.StartUtc : baseline.CoverageStartUtc;
        var scope = new QueryScope([group.Id], coverageStart ?? archiveStart, run.CutoffUtc, allowContext: true);
        var retryStart = run.StartUtc is { } start && start >= scope.StartUtcInclusive ? start : coverageStart;
        var baselineId = baseline?.CompletedSnapshotId;
        if (baseline is not null && baselineId is null)
        {
            if (progress is { FinishedReading: true, BaselineSnapshotId: null } && progress.RunId == baseline.RunId &&
                progress.ReadMessages == baseline.ReadMessageCount)
                baselineId = progress.SnapshotId;
            else if (progress is { Unchanged: true, BaselineSnapshotId: not null })
                baselineId = progress.BaselineSnapshotId;
            else
            {
                var originalScope = new QueryScope([group.Id], coverageStart ?? archiveStart, baseline.CoverageEndUtc ?? run.CutoffUtc,
                    allowContext: true);
                baselineId = _session.FindCompletedGroupBackgroundSnapshot(account, originalScope, baseline.UpdatedAtUtc,
                    baseline.ReadMessageCount, baseline.EarliestAtUtc, baseline.LatestAtUtc, token,
                    requireExactEnd: baseline.CoverageEndUtc is not null)?.SnapshotId;
            }
            if (baselineId is null) throw new InvalidDataException("旧群记忆缺少可验证的归档切割点，已保留原记忆。");
        }
        AcademicNotice[] priorContext = [];
        GroupMessageReadSnapshot snapshot;
        if (!restart && progress is not null && progress.RunId == run.RunId && progress.CutoffUtc == run.CutoffUtc &&
            progress.StartUtc == coverageStart && progress.BaselineSnapshotId == baselineId)
            snapshot = _session.ResumeGroupBackgroundRead(account, scope, progress.SnapshotId, token);
        else
        {
            snapshot = baselineId is not null
                ? _session.BeginIncrementalGroupBackgroundRead(account, scope, baselineId, token, run.IsRecentFailureRetry ? retryStart : null)
                : run.IsRecentFailureRetry
                ? _session.BeginGroupBackgroundRecentWeekRead(account, group.Id, run.CutoffUtc, token)
                : _session.BeginGroupBackgroundRead(account, scope, token);
            var started = new AcademicGroupBackgroundProgress(snapshot.SnapshotId, 0, 0, 0, snapshot.TotalMessages == 0,
                run.RunId, run.CutoffUtc, coverageStart) { BaselineSnapshotId = baselineId };
            lock (_gate)
            {
                CheckBackgroundRun(store, account, group.Id, operation, token);
                if (baseline is not null && snapshot.TotalMessages == 0)
                {
                    store.SaveUnchangedGroupBackground(group.Id, progress, started with { Unchanged = true }, baseline);
                    return (true, 0);
                }
                store.SaveGroupBackgroundProgress(group.Id, progress, started, MakeBackground("正在阅读本机归档，背景尚未生成。", [], [], false, 0));
            }
            progress = started;
        }
        priorContext = baseline is null || snapshot.TotalMessages == 0 ? [] :
            _session.ReadGroupBackgroundContext(account, scope, snapshot.SnapshotId, token)
                .Select(message => LiveDesktopSession.ToGroupBackgroundNotice(message, group.Name, account)).ToArray();
        string CaptureProfile()
        {
            var currentMemory = CaptureWorkspaceMemory(token);
            if (currentMemory.Unavailable) throw new InvalidDataException("无法读取用户确认资料，阅读进度已保留。");
            lock (_gate)
            {
                CheckBackgroundRun(store, account, group.Id, operation, token);
                var visible = new HashSet<string>([group.Id], StringComparer.Ordinal);
                // Keep the original full-read envelope byte-for-byte stable when no new
                // user revision or range is present; existing content-addressed checkpoints survive.
                var profile = new Dictionary<string, object?>
                {
                    ["user_memory_document"] = currentMemory.Text,
                    ["user_confirmed_clarifications"] = null,
                    ["user_group_note"] = store.ReadGroupBackgroundNotes(visible).GetValueOrDefault(group.Id) is { } note
                        ? MemoryDisplayText.Clean(note) : null
                };
                if (store.ReadGroupMemoryRevisions(visible).GetValueOrDefault(group.Id) is { } revision &&
                    revision.IncludedAnswers is not { Count: > 0 })
                    profile["user_group_memory_revision"] = revision with
                    { Text = MemoryDisplayText.Clean(revision.Text), IncludedAnswers = null };
                if (run.StartUtc is not null)
                {
                    profile["reading_scope"] = "recent_window";
                    profile["coverage_start"] = run.StartUtc;
                    profile["coverage_end"] = run.CutoffUtc;
                }
                if (!run.GenerateQuestions) profile["generate_questions"] = false;
                return JsonSerializer.Serialize(profile,
                    new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            }
        }
        while (!progress.FinishedReading)
        {
            CheckBackgroundRun(store, account, group.Id, operation, token);
            var saved = (run.IsRecentFailureRetry ? "最近七天 · " : "") + (baseline is null ? "已保存进度 " : "新增消息已保存 ") +
                $"{progress.ReadMessages:N0}/{snapshot.TotalMessages:N0} 条";
            publishStage(saved + " · 正在读取归档");
            var page = _session.ReadGroupBackgroundPage(account, scope, snapshot.SnapshotId, progress.AfterSequence, token);
            if (page.Messages.Count == 0 && !page.IsComplete || page.NextSequence < progress.AfterSequence)
                throw new InvalidDataException("归档分页没有前进。");
            CheckBackgroundRun(store, account, group.Id, operation, token);
            if (page.Messages.Count == 0)
            {
                if (progress.ReadMessages != snapshot.TotalMessages) throw new InvalidDataException("归档总数与已读数不一致。");
                var finished = progress with { FinishedReading = true };
                lock (_gate)
                {
                    CheckBackgroundRun(store, account, group.Id, operation, token);
                    store.SaveGroupBackgroundProgress(group.Id, progress, finished,
                        MakeBackground("消息已经逐条读完，正在整合背景。", [], [], false, finished.ReadMessages));
                }
                progress = finished;
                break;
            }
            var notices = page.Messages.Select(message => LiveDesktopSession.ToGroupBackgroundNotice(message, group.Name, account)).ToArray();
            publishStage(saved);
            var savedSubBatches = 0;
            var readCheckpoint = new GroupBackgroundReadCheckpoint(_gate, store, group.Id, progress,
                () => CheckBackgroundRun(store, account, group.Id, operation, token), () =>
                {
                    var count = Interlocked.Increment(ref savedSubBatches);
                    publishStage($"{saved} · 本页已存 {count:N0} 个片段");
                });
            await modelReady.Value.WaitAsync(token).ConfigureAwait(false);
            var batch = await reader.ReadBatchAsync(group.Id, notices, CaptureProfile(), token, readCheckpoint,
                precedingContext: progress.BatchCount == 0 ? priorContext : null).ConfigureAwait(false);
            CheckBackgroundRun(store, account, group.Id, operation, token);
            if (batch.ReadMessageCount != page.Messages.Count) throw new InvalidDataException("模型阅读消息计数不一致。");
            var next = progress with { AfterSequence = page.NextSequence, ReadMessages = progress.ReadMessages + batch.ReadMessageCount,
                BatchCount = progress.BatchCount + 1, FinishedReading = page.IsComplete };
            if (next.ReadMessages > snapshot.TotalMessages || next.FinishedReading && next.ReadMessages != snapshot.TotalMessages)
                throw new InvalidDataException("阅读覆盖核验未通过。");
            lock (_gate)
            {
                CheckBackgroundRun(store, account, group.Id, operation, token);
                store.SaveGroupBackgroundProgress(group.Id, progress, next,
                    MakeBackground("正在逐片阅读；以下为最新片段笔记，尚非整群结论。\n\n" + batch.Summary,
                        batch.Questions, batch.Citations, false, next.ReadMessages), batch);
            }
            progress = next;
            Changed?.Invoke();
        }
        CheckBackgroundRun(store, account, group.Id, operation, token);
        var batches = Enumerable.Range(0, progress.BatchCount)
            .Select(index => store.ReadGroupBackgroundBatch(group.Id, snapshot.SnapshotId, index)).ToArray();
        if (batches.Sum(batch => batch.ReadMessageCount) != snapshot.TotalMessages)
            throw new InvalidDataException("已保存片段未覆盖全部归档消息。");
        publishStage(baseline is null
            ? $"{snapshot.TotalMessages:N0} 条消息已读完 · 正在整合背景"
            : $"{snapshot.TotalMessages:N0} 条新增消息已读完 · 正在更新记忆");
        var checkpoints = new GroupBackgroundSynthesisCheckpoint(_gate, store, group.Id, progress,
            () => CheckBackgroundRun(store, account, group.Id, operation, token));
        while (true)
        {
            var profile = CaptureProfile();
            var combined = batches.Length == 0
                ? new AcademicGroupBackgroundBatch(run.IsRecentFailureRetry
                    ? "最近七天没有本机已归档消息；此结果未覆盖更早历史，尚无本轮依据判断近期群况。"
                    : "这个群目前没有本机已归档消息，尚无依据判断群用途或本人关系。", [], [], 0)
                : baseline is not null
                    ? await reader.SynthesizeIncrementalAsync(group.Id, group.Name, baseline, batches, profile, token, checkpoints).ConfigureAwait(false)
                    : await reader.SynthesizeAsync(group.Id, group.Name, batches, profile, token, checkpoints).ConfigureAwait(false);
            if (combined.ReadMessageCount != snapshot.TotalMessages) throw new InvalidDataException("背景归并计数不一致。");
            lock (_gate)
            {
                CheckBackgroundRun(store, account, group.Id, operation, token);
                if (batches.Length != 0 && profile != CaptureProfile()) continue;
                store.SaveGroupBackgroundProgress(group.Id, progress, progress,
                    MakeBackground(combined.Summary, combined.Questions, combined.Citations, true, combined.ReadMessageCount));
                if (run.GenerateQuestions)
                    store.SaveClarificationProposals(combined.Clarifications, new HashSet<string>([group.Id], StringComparer.Ordinal), DateTimeOffset.UtcNow);
                break;
            }
        }
        // A whole-archive read covered every message up to the snapshot; a recent-week retry did not.
        if (coverageStart is null && !run.IsRecentFailureRetry && snapshot.CoveredLatestAtUtc is { } latest)
            _session.MarkConversationsSummarized(account, [(group.Id, latest)]);
        Changed?.Invoke();
        return (false, snapshot.TotalMessages);

        AcademicGroupBackground MakeBackground(string summary, string[] questions, AcademicGroupBackgroundCitation[] citations,
            bool complete, long read) => new(group.Id, group.Name, summary, questions, citations,
                complete ? snapshot.CoveredMessageCount : snapshot.TotalMessages,
                complete ? snapshot.CoveredMessageCount : read,
                complete ? snapshot.CoveredEarliestAtUtc : snapshot.EarliestAtUtc,
                complete ? snapshot.CoveredLatestAtUtc : snapshot.LatestAtUtc, DateTimeOffset.UtcNow, complete)
            { ModelId = run.ModelId, ReasoningEffort = run.ReasoningEffort, RunId = run.RunId,
                CoverageStartUtc = coverageStart,
                CoverageEndUtc = baseline is not null && run.IsRecentFailureRetry ? baseline.CoverageEndUtc : run.CutoffUtc,
                CompletedSnapshotId = complete ? snapshot.SnapshotId : null,
                LastUpdateNewMessages = complete && baseline is not null ? read : null,
                LastUpdateContextMessages = complete && baseline is not null ? priorContext.Length : 0 };
    }

    private sealed class GroupBackgroundSynthesisCheckpoint(Lock gate, AcademicWorkflowStore store, string groupId,
        AcademicGroupBackgroundProgress progress, Action check) : IAcademicGroupBackgroundSynthesisCheckpoint
    {
        public AcademicGroupBackgroundBatch? Read(string key)
        {
            lock (gate)
            {
                check();
                return store.ReadGroupBackgroundMerge(groupId, progress.SnapshotId, key);
            }
        }

        public void Save(string key, AcademicGroupBackgroundBatch batch)
        {
            lock (gate)
            {
                check();
                store.SaveGroupBackgroundMerge(groupId, progress, key, batch);
            }
        }
    }

    private sealed class GroupBackgroundReadCheckpoint(Lock gate, AcademicWorkflowStore store, string groupId,
        AcademicGroupBackgroundProgress progress, Action check, Action onValidatedBatch) : IAcademicGroupBackgroundReadCheckpoint
    {
        public AcademicGroupBackgroundReadCheckpoint? Read(string key)
        {
            lock (gate)
            {
                check();
                return store.ReadGroupBackgroundReadCheckpoint(groupId, progress.SnapshotId, key);
            }
        }

        public void Save(string key, AcademicGroupBackgroundReadCheckpoint checkpoint)
        {
            lock (gate)
            {
                check();
                store.SaveGroupBackgroundReadCheckpoint(groupId, progress, key, checkpoint);
            }
            if (checkpoint.Batch is not null) onValidatedBatch();
        }
    }

    // The controller gate protects the activity snapshot alongside the run.
    private void FinishGroupBackgroundActivity()
    {
        if (_groupBackgroundActivity is { Finished: null } activity)
            _groupBackgroundActivity = activity with
            {
                Finished = Stopwatch.GetTimestamp(),
                ActiveGroups = []
            };
    }

    private void CheckBackgroundRun(AcademicWorkflowStore store, string account, string groupId,
        CancellationTokenSource operation, CancellationToken token = default)
    {
        lock (_gate)
        {
            operation.Token.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (_disposed || !ReferenceEquals(_store, store) || _account != account ||
                !ReferenceEquals(_groupBackgroundRun, operation) || !_backgroundGroups.Any(group => group.Id == groupId))
                throw new OperationCanceledException("群聊背景的读取范围或账号已变化。", operation.Token);
        }
    }

    internal static async Task ReadWithSnapshotRecoveryAsync(Func<bool, Task> read, Action onRestart, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { await read(false).ConfigureAwait(false); }
        catch (Exception error) when (error is GroupMessageSnapshotChangedException or KeyNotFoundException)
        {
            token.ThrowIfCancellationRequested();
            onRestart();
            token.ThrowIfCancellationRequested();
            // Exactly one automatic retry, with a new snapshot and zero read count. A second
            // change propagates to the normal failed-group path rather than looping forever.
            await read(true).ConfigureAwait(false);
        }
    }

    private void SetBackgroundStatus(AcademicWorkflowStore store, string account, AcademicDrawerGroup[] groups,
        CancellationTokenSource operation, string status)
    {
        lock (_gate)
        {
            if (_disposed || operation.IsCancellationRequested || !ReferenceEquals(_store, store) || _account != account ||
                !ReferenceEquals(_groupBackgroundRun, operation) || groups.Any(group => !_backgroundGroups.Contains(group))) return;
            _groupBackgroundStatus = status;
        }
        Changed?.Invoke();
    }

    private static string BackgroundFailure(Exception error) => error switch
    {
        LocalAiException { Code: "timeout" } => "模型请求超时",
        LocalAiException { Code: "invalid_response" } => "模型结果未通过校验",
        LocalAiException model when AcademicGroupBackgroundReader.DescribeValidationFailure(model) is { } detail =>
            "模型总结校验失败：" + detail,
        LocalAiException { Code: "background_invalid_json" } => "模型返回的总结格式不正确",
        LocalAiException { Code: "background_invalid_fields" } => "模型总结的字段或条数不符合要求",
        LocalAiException { Code: "background_invalid_citation" } => "模型总结的引用与原文不符",
        LocalAiException { Code: "input_too_large" } => "模型单批输入超出容量",
        LocalAiException { Code: "response_too_large" } => "模型单批输出超出容量",
        LocalAiException { Code: "rate_limited" or "provider_rate_limited" } => "模型额度或请求频率受限",
        LocalAiException { Code: "provider_unavailable" } => "模型服务暂不可用",
        LocalAiException { Code: "authentication_failed" } => "模型服务登录或授权失效",
        LocalAiException { Code: "provider_transport_failed" } => "连接模型服务时中断",
        LocalAiException { Code: "connection_failed" } => "无法启动或连接模型服务",
        LocalAiException { Code: "provider_error" } => "模型服务请求失败（服务未返回明确原因）",
        LocalAiException model => "模型：" + model.Code,
        GroupMessageSnapshotChangedException => "原文快照已变化",
        KeyNotFoundException => "原文快照已失效",
        GroupMessageSnapshotReadLimitException => "单条消息超出读取容量",
        InvalidDataException => "阅读记录未通过完整性核对",
        IOException => "本机归档读写失败",
        _ => "模型或归档暂不可用"
    };
}
