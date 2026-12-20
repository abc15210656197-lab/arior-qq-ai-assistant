using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private CancellationTokenSource? _itemRecheckRun;
    private Task? _itemRecheckTask;
    private string? _recheckActiveGroup;
    private string? _recheckActiveStage;
    private string? _recheckTriggerReason;
    private DateTimeOffset? _recheckActiveStartedUtc;
    private IReadOnlyList<AcademicProcessingLiveMessage> _recheckActiveMessages = [];

    public Task RecheckItemAsync(string itemId) => RecheckItemAsync(itemId, afterParticipation: false);

    public Task<AcademicItemRecheckResult> RecheckSingleItemWhenIdleAsync(string itemId, CancellationToken requestToken = default) =>
        RecheckItemAsync(itemId, afterParticipation: false, singleItemWhenIdle: true, requestToken: requestToken);

    /// <param name="afterParticipation">Started by "I will take part": re-reads the notice and its linked pages for the
    /// registration deadline and sessions, and never hides the item the user just chose.</param>
    internal async Task<AcademicItemRecheckResult> RecheckItemAsync(string itemId, bool afterParticipation,
        bool singleItemWhenIdle = false, CancellationToken requestToken = default)
    {
        AcademicWorkflowStore store;
        AcademicItemRecheckBatch batch;
        string account;
        DateTimeOffset enabledAt;
        CancellationTokenSource operation;
        TaskCompletionSource recheckFinished;
        AcademicGroupBackgroundModelSelection? selectedProvider;
        var triggerReason = afterParticipation ? "选择参加后回查原通知"
            : singleItemWhenIdle ? "Arior 控制接口单条重核"
            : "手动回查单条通知";
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (singleItemWhenIdle && (_running is not null || _communityRun is not null || _learningRun is not null ||
                _itemRecheckRun is not null || _busy || _refreshRequested || _communityRefreshRequested))
                throw new AcademicRecheckBusyException();
            if (_itemRecheckRun is not null) throw new InvalidOperationException("正在核对另一条通知，请稍候。");
            if (_store is not { } current || _account is not { } active ||
                current.GetItemRecheckBatch(itemId, LearningGroups(current), DateTimeOffset.UtcNow) is not { } selected)
                throw new InvalidOperationException("此事项已变化，或其来源群已隐藏、未授权；请刷新后重试。");
            store = current;
            account = active;
            selectedProvider = CaptureProviderOverride();
            batch = selected;
            enabledAt = current.Snapshot(false).EnabledAtUtc!.Value;
            requestToken.ThrowIfCancellationRequested();
            if (!singleItemWhenIdle)
            {
                _running?.Cancel();
                // Stopping those runs for one recheck must not also lift their back-off after model failures.
                var (communityRetry, communityFailures) = (_communityRetryAfter, _communityFailures);
                var (learningRetry, learningFailures) = (_learningRetryAfter, _learningFailures);
                ResetCommunityRun();
                ResetLearningRun();
                (_communityRetryAfter, _communityFailures) = (communityRetry, communityFailures);
                (_learningRetryAfter, _learningFailures) = (learningRetry, learningFailures);
            }
            operation = _itemRecheckRun = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            recheckFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _itemRecheckTask = recheckFinished.Task;
            _recheckActiveGroup = batch.Source.GroupName;
            _recheckTriggerReason = triggerReason;
            _recheckActiveStage = afterParticipation ? "正在回查通知与附带网页，补全报名截止与活动时间…" : "正在回查这条通知、附带网页和同群的历史安排…";
            _recheckActiveStartedUtc = DateTimeOffset.UtcNow;
            _recheckActiveMessages = [];
            _notice = afterParticipation ? "已记下你的选择，正在读取通知和附带网页，补全报名截止与活动时间…" : "正在回查这条通知、附带网页和同群的历史安排…";
        }
        using var monitorTrigger = ModelActivityHub.PushTriggerReason(ModelPlanetKind.Academic, triggerReason);
        Changed?.Invoke();
        var token = operation.Token;
        try
        {
            var reading = ReadingOptionsFor(batch.Source);
            var (archived, notice, neighbors, end) = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var message = _session.ReadAcademicSource(account, batch.Source);
                var original = CreateArchivedNotice(batch.Source, message, reading);
                if (message is null || !HasReadableSource(original, reading, allowStandaloneFile: true))
                    throw new InvalidOperationException("本机尚未保存这条通知的完整原文。");
                if (original.Text.Length > AcademicNoticeExtractor.MaximumBatchCharacters / 2)
                    throw new InvalidOperationException("这条通知过长，暂时无法单独核对；原事项已保留。");
                var through = DateTimeOffset.UtcNow;
                return (message, original, _session.ReadAcademicContextCandidates(account, message, enabledAt.AddDays(-7), through, token,
                    reading.Window), through);
            }, token).ConfigureAwait(false);
            var anchor = archived;
            var refreshedNeighbors = neighbors;
            if (reading.ReadWebLinks)
            {
                var shares = await _session.RecoverAcademicContextSharesAsync(account, anchor, batch.Source.GroupName,
                    neighbors, enabledAt.AddDays(-7), end, token).ConfigureAwait(false);
                anchor = shares.Anchor;
                refreshedNeighbors = shares.Candidates;
                if (shares.Attempted != 0)
                    SetNotice(shares.Recovered == 0 ? "QQ 分享卡片未返回可用网页，正在核对已读到的原文…" :
                        $"从 QQ 重新读到 {shares.Recovered} 条分享消息，正在核对正文与网页资料…", true);
            }
            notice = CreateArchivedNotice(batch.Source, anchor, reading);
            var start = enabledAt.AddDays(-7);
            var recheckContext = _session.SelectAcademicContext(account, anchor, batch.Source.GroupName, refreshedNeighbors,
                start, end, AcademicNoticeExtractor.MaximumBatchCharacters - notice.Text.Length, token, reading.Window);
            if (recheckContext.Count != 0) notice = notice with { Context = recheckContext };
            var notices = new List<AcademicNotice> { AttachMediaCarriers(notice, anchor, refreshedNeighbors, start, end, reading) };
            await AttachMediaAsync(account, start, notices, token, promoteFileOnly: true,
                supportsImages: selectedProvider is null || ApiConnection.SupportsImages).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(notices[0].Text))
                throw new InvalidOperationException("本机尚未读到这条通知的可用原文或附件。");
            notices[0] = notices[0] with
            {
                RecheckTarget = AcademicRecheckTarget.From(batch.Targets.Single(target => target.Original.Id == itemId).Original,
                    batch.Source, notices[0].Text)
            };
            var recheckPreviews = AcademicProcessingLedgerBuilder.BuildLiveMessages(notices);
            lock (_gate)
            {
                if (ReferenceEquals(_itemRecheckRun, operation))
                {
                    _recheckActiveMessages = recheckPreviews;
                    _recheckActiveStage = "模型正在单条重核这条通知…";
                }
            }
            Changed?.Invoke();
            var memory = ReadWorkspaceMemory(_readWorkspaceMemory);
            if (memory.Unavailable) throw new InvalidOperationException("记忆文档暂不可读，原事项已保留。");
            var model = SummaryModel(store.ReadLearningSnapshot().Settings, selectedProvider);
            if (!await PrepareModelAsync(model, token).ConfigureAwait(false))
                throw new InvalidOperationException("模型暂不可用，原事项已保留。");
            token.ThrowIfCancellationRequested();
            var groups = LearningGroups(store);
            var dynamicMemory = BuildNoticeMemory(store, notices, groups);
            var verification = VerificationOptionsFor(batch.Source);
            using var checks = UseChecksOf(model, batch.Source);
            var extracted = await ExtractWithContextExpansionAsync(account, store, notices,
                part => ExtractSavedNoticesAsync(part, token, memory.Text, dynamicMemory, model, verification), token,
                maximumConcurrentTurns: model.Extractor.MaximumConcurrentAuxiliaryTurns).ConfigureAwait(false);
            var (selectedBatch, match) = MatchSingleItemRecheck(batch, itemId, extracted.GetValueOrDefault(batch.Source.MessageId) ?? []);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_disposed || !ReferenceEquals(store, _store) || account != _account ||
                    store.ApplyItemRecheckBatch(selectedBatch, [match], LearningGroups(store), DateTimeOffset.UtcNow, notices, extracted,
                        allowDismiss: !afterParticipation && !singleItemWhenIdle) is not { } result)
                    throw new InvalidOperationException("读取范围或事项已变化，核对结果未写入。");
                _notice = result.Updated + result.Dismissed == 0
                    ? "这条通知未找到可唯一核实的新安排，原事项已保留。"
                    : "已核对所选事项。" +
                        (result.Updated > 0 ? $" 更新 {result.Updated} 项。" : "") +
                        (result.Dismissed > 0 ? $" {result.Dismissed} 项经核对属于背景信息，已从事项列表收起。" : "") +
                        (result.Conflicted > 0 ? $" {result.Conflicted} 项有冲突，已保留原安排并标为待核对。" : "") +
                        (result.Unmatched + result.Skipped > 0 ? " 无法唯一匹配或已被修改的事项保持原样。" : "");
                SaveClarificationResults(store, extracted, result.Skipped < selectedBatch.Targets.Count ? [batch.Source] : []);
                SignalLearning();
                return result;
            }
        }
        catch
        {
            lock (_gate)
                if (!_disposed && ReferenceEquals(_itemRecheckRun, operation))
                    _notice = token.IsCancellationRequested ? "本次核对已停止，原事项已保留，可重试。" : "这条通知暂未核对完成，原事项已保留，可重试。";
            throw;
        }
        finally
        {
            var disposed = false;
            lock (_gate)
            {
                disposed = _disposed;
                if (ReferenceEquals(_itemRecheckRun, operation))
                {
                    _itemRecheckRun = null;
                    _itemRecheckTask = null;
                    _recheckActiveGroup = _recheckActiveStage = null;
                    _recheckTriggerReason = null;
                    _recheckActiveStartedUtc = null;
                    _recheckActiveMessages = [];
                }
                operation.Dispose();
                if (!disposed) Signal();
            }
            recheckFinished.TrySetResult();
            if (!disposed) Changed?.Invoke();
        }
    }

    internal static (AcademicItemRecheckBatch Batch, (AcademicResummaryTarget Target, AcademicCandidate? Candidate) Match)
        MatchSingleItemRecheck(AcademicItemRecheckBatch batch, string itemId, IReadOnlyList<AcademicCandidate> candidates)
    {
        // Resolve contention across the entire source before writing only the item the caller selected.
        var match = MatchItemRecheckCandidates(batch, candidates).Single(entry => entry.Target.Original.Id == itemId);
        return (batch with { Targets = [match.Target] }, match);
    }

    internal static IReadOnlyList<(AcademicResummaryTarget Target, AcademicCandidate? Candidate)> MatchItemRecheckCandidates(
        AcademicItemRecheckBatch batch, IReadOnlyList<AcademicCandidate> candidates)
    {
        var hasSavedRegistration = batch.Targets.Any(target => target.Original.Value.Registration is not null);
        var matches = batch.Targets.Select(target => (Target: target, Candidate: Match(target))).ToArray();
        var contested = matches.Where(result => result.Candidate is not null).GroupBy(result => result.Candidate)
            .Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet();
        return matches.Select(result => contested.Contains(result.Candidate)
            ? (result.Target, (AcademicCandidate?)null) : result).ToArray();

        AcademicCandidate? Match(AcademicResummaryTarget target)
        {
            var original = target.Original.Value;
            var sameKind = candidates.Where(candidate => candidate.Kind == original.Kind && candidate.Change == AcademicChange.Create);
            if (original.Registration is { } registration)
            {
                // A source may describe both signing up and preparing. Saved captions and excerpts can describe either.
                var sameActivity = sameKind.Where(candidate =>
                    AcademicWorkflowStore.MatchesSavedRegistration(registration, candidate.Registration)).Take(2).ToArray();
                return sameActivity is [var match] ? match : null;
            }
            var compatible = sameKind.Where(candidate => !hasSavedRegistration || candidate.Registration is null).ToArray();
            var strong = compatible.Where(candidate => candidate.Title == original.Title ||
                candidate.Evidence.Length >= 12 && original.Evidence.Contains(candidate.Evidence, StringComparison.Ordinal) ||
                original.Evidence.Length >= 12 && candidate.Evidence.Contains(original.Evidence, StringComparison.Ordinal)).ToArray();
            if (strong is [var only]) return only;
            if (strong.Length == 0) return target.IsOnlyItemForSource && compatible is [var single] ? single : null;
            var ranked = strong.Select(candidate => (Candidate: candidate, Score:
                (original.Location is { Length: > 0 } && candidate.Location is { Length: > 0 }
                    && AcademicWorkflowStore.RecheckLocationsCompatible(original.Location, candidate.Location) ? 8 : 0) +
                (original.Date is { } date && candidate.Date is { } nextDate ? date == nextDate ? 4 : -4 : 0) +
                (original.Time is { } time && candidate.Time is { } nextTime ? time == nextTime ? 2 : -2 : 0)))
                .OrderByDescending(entry => entry.Score).ToArray();
            return ranked[0].Score > 0 && ranked[0].Score > ranked[1].Score ? ranked[0].Candidate : null;
        }
    }
}

internal sealed class AcademicRecheckBusyException : InvalidOperationException { }
