using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private readonly SemaphoreSlim _learningWake = new(0, 1);
    private readonly Task _learningWorker;
    private CancellationTokenSource? _learningRun;
    private DateTimeOffset _learningRetryAfter;
    // The failed batch stays first in the queue, so each retry sends the same records to the model again.
    private int _learningFailures;
    private string? _learningStatus;
    private bool _learningCycleActive;
    private bool _learningForce;
    internal event Action? LearningChanged;

    internal AcademicLearningSnapshot? ReadLearningSnapshot()
    {
        lock (_gate)
        {
            if (_disposed || _store is not { } store) return null;
            var snapshot = store.ReadLearningSnapshot(LearningGroups(store));
            return _learningStatus is null ? snapshot : snapshot with { Status = _learningStatus };
        }
    }

    internal Task<IReadOnlyList<AiModel>> GetLearningModelsAsync(CancellationToken token = default) =>
        _client.GetModelsAsync(token);

    internal string? ReadDynamicMemoryPrompt(QqAiAssistant.Search.Authorization.QueryScope scope, string question)
    {
        lock (_gate)
        {
            if (_disposed || _store is not { } store) return null;
            IReadOnlySet<string>? unrelatedIds = null;
            try
            {
                var workflow = store.Snapshot(includeTimetableItems: false, availableGroupIds: scope.GroupIds);
                var memory = _workspaceMemory.Text;
                unrelatedIds = AcademicNoticeRelevance.Classify(workflow, PersonalMemoryPolicy.ForRelevance(memory),
                    store.ReadProfileKeptItemIds(), memory, workflow.CommunityGroupIds.ToHashSet(StringComparer.Ordinal),
                    store.ReadActiveRelevanceRules(scope.GroupIds)).Keys.ToHashSet(StringComparer.Ordinal);
            }
            catch (System.IO.InvalidDataException)
            {
                // The schedule still marks surviving notices as pending when relevance cannot be read.
            }
            return store.BuildDynamicMemoryPrompt(scope, question, unrelatedIds);
        }
    }

    internal Task SaveLearningSettingsAsync(AcademicLearningSettings settings, string? expectedAccount = null) => ChangeLearningAsync(store =>
    {
        CheckLearningAccount(expectedAccount);
        var previous = store.ReadLearningSnapshot().Settings;
        ResetLearningRun();
        store.SaveLearningSettings(settings);
        if (previous.SummaryModelId != settings.SummaryModelId ||
            previous.SummaryReasoningEffort != settings.SummaryReasoningEffort ||
            previous.OfficialSummaryDelayMinutes != settings.OfficialSummaryDelayMinutes ||
            previous.OfficialGroupQuietWindowMinutes != settings.OfficialGroupQuietWindowMinutes ||
            previous.OfficialQuietSettleSeconds != settings.OfficialQuietSettleSeconds ||
            previous.OfficialGroupMaxAgeMinutes != settings.OfficialGroupMaxAgeMinutes ||
            previous.CommunitySummaryIntervalMinutes != settings.CommunitySummaryIntervalMinutes)
        {
            _running?.Cancel();
            _itemRecheckRun?.Cancel();
            ResetCommunityRun();
            _modelPrepared = false;
            _officialNextSummaryUtc = default;
            _officialSummaryCycleActive = false;
        }
    });

    internal async Task<AcademicLearningSettings> SaveLearningIntervalAsync(AcademicLearningInterval interval, int minutes,
        string expectedAccount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccount);
        AcademicLearningSettings? saved = null;
        await ChangeLearningAsync(store =>
        {
            CheckLearningAccount(expectedAccount);
            var previousDelay = interval == AcademicLearningInterval.OfficialSummary && _officialNextSummaryUtc != default
                ? store.ReadLearningSnapshot().Settings.OfficialSummaryDelayMinutes : (int?)null;
            saved = store.SaveLearningInterval(interval, minutes);
            if (previousDelay is { } previous)
                _officialNextSummaryUtc = _officialNextSummaryUtc.AddMinutes(minutes - previous);
        }).ConfigureAwait(false);
        return saved!;
    }

    internal async Task<AcademicManualRejectRule> AddManualRejectRuleAsync(string text, string expectedAccount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccount);
        AcademicManualRejectRule? added = null;
        await ChangeLearningAsync(store =>
        {
            CheckLearningAccount(expectedAccount);
            added = store.AddManualRejectRule(text, DateTimeOffset.UtcNow);
        }).ConfigureAwait(false);
        return added!;
    }

    internal async Task RemoveManualRejectRuleAsync(string id, string expectedAccount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccount);
        await ChangeLearningAsync(store =>
        {
            CheckLearningAccount(expectedAccount);
            store.RemoveManualRejectRule(id);
        }).ConfigureAwait(false);
    }

    internal async Task<AcademicLearningSettings> SaveAdvancedOptionsAsync(AcademicAdvancedOptions options, string expectedAccount)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccount);
        AcademicLearningSettings? saved = null;
        await ChangeLearningAsync(store =>
        {
            CheckLearningAccount(expectedAccount);
            saved = store.SaveAdvancedOptions(options);
        }).ConfigureAwait(false);
        return saved!;
    }

    /// <summary>
    /// The saved advanced options, for paths that run outside a summarizing cycle (chat, ledger). Takes no lock, so the UI
    /// thread may call it while background work holds the workflow lock.
    /// </summary>
    internal AcademicAdvancedOptions ReadAdvancedOptions() => _store?.AdvancedOptions ?? AcademicAdvancedOptions.Default;

    public AcademicAdvancedOptions AdvancedOptions => ReadAdvancedOptions();

    internal async Task<AcademicLearningSettings> SaveLearningAutoApplyAsync(bool autoApply, string expectedAccount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccount);
        AcademicLearningSettings? saved = null;
        await ChangeLearningAsync(store =>
        {
            CheckLearningAccount(expectedAccount);
            saved = store.SaveLearningAutoApply(autoApply);
            ResetLearningRun();
            _learningStatus = null;
        }).ConfigureAwait(false);
        return saved!;
    }

    internal Task ClearLearnedMemoryAsync(string? expectedAccount = null) => ChangeLearningAsync(store =>
    {
        CheckLearningAccount(expectedAccount);
        ResetLearningRun();
        store.ClearLearnedMemory();
    });

    public async Task<AcademicReviewRuleLearningResetResult> ResetReviewRuleLearningAsync(CancellationToken requestToken = default)
    {
        AcademicReviewRuleLearningResetResult? result = null;
        await ChangeLearningAsync(store =>
        {
            requestToken.ThrowIfCancellationRequested();
            ResetLearningRun();
            store.ClearLearnedMemory();
            var state = store.ReadLearningSnapshot();
            result = new(state.Memories.Count, state.Pending, store.ReadFeedback().Count);
        }).ConfigureAwait(false);
        return result!;
    }

    internal Task ForgetLearnedMemoryAsync(string id, string? expectedAccount = null) => ChangeLearningAsync(store =>
    {
        CheckLearningAccount(expectedAccount);
        ResetLearningRun();
        store.ForgetLearnedMemory(id);
    });

    internal Task ResolveLearningProposalAsync(string id, bool approve, string expectedAccount) => ChangeLearningAsync(store =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccount);
        CheckLearningAccount(expectedAccount);
        if (!store.ResolveLearningProposal(id, approve, LearningGroups(store)))
            throw new InvalidOperationException("这条规则提议或它的依据已变化，请刷新后再处理。");
        _learningStatus = null;
        SignalLearning();
    });

    internal Task RetryLearningAsync(string? expectedAccount = null) => ChangeLearningAsync(_ =>
    {
        CheckLearningAccount(expectedAccount);
        _learningRetryAfter = default;
        _learningFailures = 0;
        _learningStatus = null;
        _learningForce = true;
    });

    /// <summary>Pause after the given number of consecutive learning failures: 2 minutes, doubling, at most one hour.</summary>
    internal static TimeSpan LearningRetryPause(int consecutiveFailures) =>
        GrowingPause(TimeSpan.FromMinutes(2), TimeSpan.FromHours(1), consecutiveFailures);

    private async Task ChangeLearningAsync(Action<AcademicWorkflowStore> change)
    {
        await ChangeAsync(change).ConfigureAwait(false);
        LearningChanged?.Invoke();
    }

    private void CheckLearningAccount(string? expectedAccount)
    {
        if (expectedAccount is not null && expectedAccount != _account)
            throw new InvalidOperationException("QQ 账号已变化，请刷新后再操作。");
    }

    private HashSet<string> LearningGroups(AcademicWorkflowStore store)
    {
        lock (_gate)
        {
            var snapshot = store.Snapshot(includeTimetableItems: false);
            return _groups.Where(group => snapshot.GroupIds.Contains(group.Id, StringComparer.Ordinal))
                .Concat(_communityGroups.Where(group => snapshot.CommunityGroupIds.Contains(group.Id, StringComparer.Ordinal)))
                .Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        }
    }

    // Called under _gate. A new account, scope or setting cannot accept an old learning result.
    private void ResetLearningRun()
    {
        _learningRun?.Cancel();
        _learningRetryAfter = default;
        _learningFailures = 0;
        _learningStatus = null;
        _learningCycleActive = false;
        _learningForce = false;
    }

    private void SignalLearning()
    {
        if (_learningWake.CurrentCount == 0) _learningWake.Release();
    }

    private async Task WorkLearningAsync()
    {
        var stop = _lifetime.Token;
        try
        {
            await _backgroundWorkersReady.Task.WaitAsync(stop).ConfigureAwait(false);
            while (!stop.IsCancellationRequested)
            {
                bool more;
                // The old group memory is taken into knowledge cards one group per pass, between learning batches.
                var migrating = false;
                try { migrating = await MigrateNextKnowledgeGroupAsync(stop).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                catch (Exception) { migrating = false; }
                try { more = await LearnNextBatchAsync(stop).ConfigureAwait(false) || migrating; }
                catch (OperationCanceledException) { more = false; }
                catch (Exception error)
                {
                    lock (_gate)
                    {
                        _learningStatus = error is AcademicStandaloneRelearnException ? error.Message :
                            "学习暂未完成，记录已保留，稍后重试。";
                        _learningRetryAfter = DateTimeOffset.UtcNow + LearningRetryPause(++_learningFailures);
                    }
                    Changed?.Invoke();
                    LearningChanged?.Invoke();
                    more = false;
                }
                if (!more) await _learningWake.WaitAsync(TimeSpan.FromSeconds(15), stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task<bool> LearnNextBatchAsync(CancellationToken stop)
    {
        AcademicWorkflowStore store;
        AcademicLearningBatch batch;
        CancellationTokenSource operation;
        AcademicGroupBackgroundModelSelection? selectedProvider;
        string triggerReason;
        lock (_gate)
        {
            if (_disposed || _groupMemoryResetPending || _itemRecheckRun is not null || stop.IsCancellationRequested || DateTimeOffset.UtcNow < _learningRetryAfter ||
                _store is not { } current) return false;
            var groups = LearningGroups(current);
            var snapshot = current.ReadLearningSnapshot(groups);
            if (!LearningIsDue(snapshot.LastLearnedAtUtc, snapshot.Settings.LearningIntervalMinutes,
                DateTimeOffset.UtcNow, _learningCycleActive || _learningForce || snapshot.HasPendingStandaloneReplay)) return false;
            if (current.GetLearningBatch(groups) is not { } pending)
            {
                _learningCycleActive = false;
                _learningForce = false;
                return false;
            }
            store = current;
            batch = pending;
            selectedProvider = CaptureProviderOverride();
            var subject = batch.IsStandaloneReviewCorpus ? "审阅反馈学习" : "规则学习";
            triggerReason = _learningForce ? $"手动触发{subject}"
                : _learningFailures > 0 ? $"自动重试{subject}"
                : snapshot.HasPendingStandaloneReplay && batch.IsStandaloneReviewCorpus ? "继续已登记的审阅反馈学习"
                : _learningCycleActive ? $"继续本轮{subject}"
                : $"定期{subject}";
            _learningCycleActive = true;
            _learningForce = false;
            operation = _learningRun = CancellationTokenSource.CreateLinkedTokenSource(stop);
            _learningStatus = batch.IsStandaloneReviewCorpus ? "正在整批归纳审阅反馈…" : "正在归纳与我无关规则…";
        }
        using var monitorTrigger = ModelActivityHub.PushTriggerReason(ModelPlanetKind.Memory, triggerReason);
        Changed?.Invoke();
        LearningChanged?.Invoke();
        var token = operation.Token;
        try
        {
            var client = selectedProvider?.Client ?? _client;
            var modelId = selectedProvider?.ModelId ?? batch.Settings.ModelId;
            var effort = selectedProvider?.ReasoningEffort ?? batch.Settings.ReasoningEffort;
            var models = await client.GetModelsAsync(token).ConfigureAwait(false);
            if (!models.Any(model => model.Id == modelId))
                throw new LocalAiException("model_not_listed", "所选学习模型当前不可用。");
            _ = ReasoningEffortPolicy.Resolve(selectedProvider is not null, modelId, effort);
            var requestBatch = batch with { Settings = batch.Settings with { ModelId = modelId, ReasoningEffort = effort } };
            var result = await new AcademicMemoryLearner(client).LearnAsync(requestBatch, null, token, groups =>
            {
                if (batch.IsStandaloneReviewCorpus) return null;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (_disposed || !ReferenceEquals(store, _store)) throw new OperationCanceledException(token);
                    var allowed = LearningGroups(store);
                    var names = _groups.Concat(_communityGroups).Where(group => groups.Contains(group.Id) && allowed.Contains(group.Id))
                        .DistinctBy(group => group.Id).ToDictionary(group => group.Id, group => group.Name, StringComparer.Ordinal);
                    return store.BuildGroupBackgroundPrompt(allowed, groups, 8 * 1024, currentGroupNames: names);
                }
            }, reportJointInputSize: (bytes, limit) =>
            {
                lock (_gate)
                    if (ReferenceEquals(_learningRun, operation) && !token.IsCancellationRequested)
                        _learningStatus = $"正在整批归纳审阅反馈 · 输入 {bytes:N0} 字节 · 单次上限 {limit:N0} 字节";
                LearningChanged?.Invoke();
            }).ConfigureAwait(false);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_disposed || !ReferenceEquals(store, _store)) return false;
                var applied = store.TryApplyLearning(batch, result, DateTimeOffset.UtcNow, LearningGroups(store));
                _learningStatus = applied ? null : "反馈已变化，将按最新记录继续学习。";
                _learningRetryAfter = default;
                _learningFailures = 0;
                return true;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            lock (_gate)
            {
                if (_disposed || !ReferenceEquals(store, _store) || token.IsCancellationRequested) return false;
                _learningStatus = error switch
                {
                    LocalAiException { Code: "model_not_listed" } => "所选学习模型暂不可用，记录已保留。可在这里更换模型或稍后重试。",
                    LocalAiException { Code: "input_too_large" } when batch.IsStandaloneReviewCorpus =>
                        "整批审阅材料超出单次模型容量，原反馈和已有提议均已保留。",
                    // Retrying cannot help until the user removes entries; say so instead of "稍后重试".
                    InvalidOperationException { Message: AcademicWorkflowStore.LearnedMemoryFullMessage } =>
                        AcademicWorkflowStore.LearnedMemoryFullMessage + "新记录已保留。",
                    InvalidOperationException { Message: AcademicWorkflowStore.ConfirmedLearnedMemoryFullMessage } =>
                        AcademicWorkflowStore.ConfirmedLearnedMemoryFullMessage + "新记录已保留。",
                    _ => "学习暂未完成，记录已保留，稍后重试。"
                };
                _learningRetryAfter = DateTimeOffset.UtcNow + LearningRetryPause(++_learningFailures);
            }
            return false;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_learningRun, operation)) _learningRun = null;
                operation.Dispose();
            }
            Changed?.Invoke();
            LearningChanged?.Invoke();
        }
    }

    internal static bool LearningIsDue(DateTimeOffset? lastLearnedAtUtc, int intervalMinutes,
        DateTimeOffset now, bool drainCurrentCycle = false) => drainCurrentCycle ||
        lastLearnedAtUtc is null || now >= lastLearnedAtUtc.Value.AddMinutes(intervalMinutes);
}
