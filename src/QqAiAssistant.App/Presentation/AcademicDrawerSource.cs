using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal interface IAcademicDrawerSource
{
    event Action? Changed;
    AcademicDrawerSnapshot GetSnapshot();
    AcademicDrawerSnapshot GetScheduleSnapshot() => GetSnapshot();
    AcademicStandaloneReviewSnapshot? ReadStandaloneReview() => null;
    Task<AcademicStandaloneReviewLabel?> SubmitStandaloneReviewChoiceAsync(string context, string itemId,
        string revision, AcademicStandaloneReviewDecision decision, string? reason, CancellationToken requestToken = default) =>
        Task.FromException<AcademicStandaloneReviewLabel?>(new NotSupportedException("当前学业数据源不支持独立审阅。"));
    Task<AcademicStandaloneRelearnResult?> RelearnStandaloneReviewAsync(string context, bool joint = false, CancellationToken requestToken = default) =>
        Task.FromException<AcademicStandaloneRelearnResult?>(new NotSupportedException("当前学业数据源不支持重新学习独立审阅。"));
    Task EnableAsync(IReadOnlyList<string> groupIds);
    Task EnableCommunityAsync(IReadOnlyList<string> groupIds);
    Task SaveReadingRulesAsync(IReadOnlyList<AcademicReadingRule> rules, string? expectedContext = null) =>
        Task.FromException(new NotSupportedException("当前数据源不支持保存读取规则。"));
    Task AuthorizeReadingRuleAsync(string ruleId, IReadOnlyList<string> expectedGroupIds, string? expectedContext = null) =>
        Task.FromException(new NotSupportedException("当前数据源不支持授权规则组。"));
    Task SetPausedAsync(bool paused);
    Task ImportPreviewAsync();
    Task RetryAsync();
    Task RetryFailedNotificationsAsync() =>
        Task.FromException(new NotSupportedException("当前数据源不支持重试失败通知。"));
    Task RefreshAsync();
    /// <summary>Flushes only the official groups currently waiting in the quiet-window buffer without triggering a full archive/resummary refresh.</summary>
    Task FlushQuietWindowAsync() => RefreshAsync();
    /// <summary>Clears all pending extraction jobs and cancels any unfinished archive refresh or resummary without deleting saved items or ledger history.</summary>
    Task ClearPendingQueueAsync() => Task.CompletedTask;
    Task RecheckItemAsync(string itemId);
    Task<AcademicItemRecheckResult> RecheckSingleItemWhenIdleAsync(string itemId, CancellationToken requestToken = default) =>
        Task.FromException<AcademicItemRecheckResult>(new NotSupportedException("此数据源不支持后台核对事项。"));
    Task SaveAsync(AcademicDrawerDraft draft);
    Task SetCompletedAsync(string itemId, bool completed);
    Task ResolveReviewAsync(string itemId, bool accept);
    Task ResolveScheduleProposalAsync(string itemId, string proposalId, bool accept, AcademicDrawerDraft? correction = null) =>
        Task.FromException(new NotSupportedException("当前数据源不支持处理待核实建议。"));
    Task SetItemDispositionAsync(string itemId, AcademicItemDisposition disposition) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持移动事项。"));
    Task SetParticipationAsync(string itemId, bool participate) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持保存报名决定。"));
    Task SetRegistrationSessionAsync(string itemId, AcademicRegistrationSession session, bool selected) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持选择活动场次。"));
    Task RestoreReadItemAsync(string itemId) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持恢复已读事项。"));
    /// <summary>Records that the user has looked at the item's updates; a source without persistence ignores it.</summary>
    Task MarkUpdatesSeenAsync(string itemId, DateTimeOffset seenAtUtc) => Task.CompletedTask;
    Task AcknowledgeSupplementBatchAsync(string itemId, DateTimeOffset batchTime) =>
        Task.FromException(new NotSupportedException("当前数据源不支持处理补充通知。"));
    Task AcknowledgeScheduleUpdateAsync(string itemId, string key) =>
        Task.FromException(new NotSupportedException("当前数据源不支持处理时间更新提醒。"));
    Task AcknowledgeUserScheduleUpdateAsync(string itemId, string key) =>
        Task.FromException(new NotSupportedException("当前数据源不支持处理手动时间的通知。"));
    Task AdoptUserScheduleUpdateAsync(string itemId, string key) =>
        Task.FromException(new NotSupportedException("当前数据源不支持采用新时间。"));
    Task AcknowledgeCalendarCancellationAsync(string itemId, string key) =>
        Task.FromException(new NotSupportedException("当前数据源不支持处理取消提醒。"));
    Task RemoveCancelledCalendarItemAsync(string itemId, string key) =>
        Task.FromException(new NotSupportedException("当前数据源不支持从周历移除已取消的安排。"));
    Task PlaceHeldItemAsync(string itemId, DateOnly date, TimeOnly? time) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持将挂起事项加入周历。"));
    Task RescheduleWeekItemAsync(string itemId, DateOnly date, TimeOnly? time) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持调整周历时间。"));
    Task DeleteWeekItemAsync(string itemId) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持删除周历事项。"));
    Task DismissReviewBeforeAsync(DateTimeOffset cutoffExclusiveUtc) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持批量忽略。"));
    Task OpenEvidenceAsync(AcademicSource source);
    /// <summary>Local preview pictures of an evidence message; none where this source cannot read them.</summary>
    Task<QqAiAssistant.App.Services.AcademicEvidenceImages> ReadEvidenceImagesAsync(AcademicSource source) =>
        Task.FromResult(QqAiAssistant.App.Services.AcademicEvidenceImages.None);
    Task<string?> OpenEvidenceImageAsync(AcademicSource source, int position, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(QqAiAssistant.App.Services.AcademicOriginalImage.Unavailable);
    /// <summary>Lightweight local archive file/image metadata for collapsed card attachment chips.</summary>
    Task<IReadOnlyList<QqAiAssistant.App.Services.AcademicEvidenceMediaItem>> ReadEvidenceAttachmentsAsync(AcademicSource source) =>
        Task.FromResult<IReadOnlyList<QqAiAssistant.App.Services.AcademicEvidenceMediaItem>>([]);
    Task<AcademicProfileDiscovery?> DiscoverProfileAsync();
    Task SaveProfileAsync(AcademicProfile profile);
    Task KeepItemAsync(string itemId);
    Task MarkItemUnrelatedAsync(string itemId) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持移动事项。"));
    Task DeleteUnrelatedItemAsync(string itemId) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持删除事项。"));
    Task BuildGroupBackgroundsAsync() =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持生成群聊背景。"));
    Task InitializeGroupMemoriesAsync() =>
        Task.FromException(new NotSupportedException("当前数据源不支持首次全量记忆整理。"));
    Task BuildGroupBackgroundAsync(string groupId) =>
        Task.FromException(new NotSupportedException("当前数据源不支持逐群更新记忆。"));
    Task RetryFailedGroupMemoriesRecentWeekAsync(CancellationToken requestToken = default) =>
        Task.FromException(new NotSupportedException("当前数据源不支持近一周重试。"));
    Task SaveGroupBackgroundSummaryAsync(string groupId, string text, string? expectedVersion) =>
        Task.FromException(new NotSupportedException("当前数据源不支持编辑记忆正文。"));
    Task SaveGroupBackgroundSummaryAsync(string groupId, string text, string? expectedVersion,
        IReadOnlyDictionary<string, DateTimeOffset> includedAnswers) =>
        SaveGroupBackgroundSummaryAsync(groupId, text, expectedVersion);
    Task<MemoryEditProposal> ProposeMemoryEditAsync(string target, string text, string instruction,
        CancellationToken cancellationToken) =>
        Task.FromException<MemoryEditProposal>(new NotSupportedException("当前数据源不支持 AI 帮改。"));
    Task PauseGroupBackgroundsAsync(CancellationToken requestToken = default) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持暂停群聊背景阅读。"));
    Task<AcademicReviewRuleLearningResetResult> ResetReviewRuleLearningAsync(CancellationToken requestToken = default) =>
        Task.FromException<AcademicReviewRuleLearningResetResult>(new NotSupportedException("当前数据源不支持清空待确认规则。"));
    Task ClearGeneratedGroupBackgroundsAsync() =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持清除自动整理的群背景。"));
    Task SaveGroupBackgroundNoteAsync(string groupId, string note) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持保存群聊背景补充。"));
    Task AnswerClarificationAsync(string id, string answer) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持保存补充回答。"));
    Task DismissClarificationAsync(string id) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持暂不回答。"));
    /// <summary>Adds a knowledge card the user wrote (null id), or saves the user's edit of one; null group is every group.</summary>
    Task SaveKnowledgeCardAsync(string? id, AcademicKnowledgeKind kind, string text, string? key, string? groupId) =>
        Task.FromException(new NotSupportedException("当前数据源不支持编辑知识。"));
    Task ConfirmKnowledgeCardAsync(string id) =>
        Task.FromException(new NotSupportedException("当前数据源不支持确认知识。"));
    Task DeleteKnowledgeCardAsync(string id) =>
        Task.FromException(new NotSupportedException("当前数据源不支持删除知识。"));
    /// <summary>Takes a group's old memory into knowledge cards now, ahead of the other groups.</summary>
    Task MigrateKnowledgeGroupNowAsync(string groupId) =>
        Task.FromException(new NotSupportedException("当前数据源不支持整理成卡片。"));
    Task RetryLedgerRunAsync(string runId) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持重跑该批次。"));
    /// <summary>Re-runs a ledger batch, replacing (or not) what its earlier reading left untouched; null follows the option.</summary>
    Task RetryLedgerRunAsync(string runId, bool? replaceEarlierResults) => RetryLedgerRunAsync(runId);
    /// <summary>The user's advanced options of the academic workflow; the defaults where this source has none.</summary>
    AcademicAdvancedOptions AdvancedOptions => AcademicAdvancedOptions.Default;
    Task ClearProcessingLedgerAsync() =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持清空整理流水。"));
    Task CloseFragmentAsync(string fragmentId) =>
        Task.FromException(new NotSupportedException("当前学业数据源不支持清掉存疑碎片。"));
    Task<string?> UndoAsync() => Task.FromResult<string?>(null);
    Task<string?> RedoAsync() => Task.FromResult<string?>(null);
}

internal sealed record AcademicReviewRuleLearningResetResult(int RemainingRules, int RemainingPendingRecords, int RemainingRecentRecords);

internal sealed record AcademicDrawerGroup(string Id, string Name);

internal sealed record AcademicReadingRuleScope(IReadOnlyList<string> EligibleGroupIds, IReadOnlySet<string> AuthorizedGroupIds)
{
    internal bool NeedsAuthorization => EligibleGroupIds.Any(id => !AuthorizedGroupIds.Contains(id));
}

internal sealed record AcademicDrawerSnapshot(
    AcademicWorkflowSnapshot? Workflow,
    IReadOnlyList<AcademicDrawerGroup> EligibleGroups,
    string StatusText,
    bool CanEnable,
    bool IsPaused = false,
    int PreviewFailures = 0,
    bool ScopeChanged = false,
    bool CanRetryResummary = false,
    AcademicProfile? Profile = null,
    IReadOnlyDictionary<string, string>? UnrelatedItems = null)
{
    internal IReadOnlyList<AcademicDrawerGroup> EligibleCommunityGroups { get; init; } = [];
    internal IReadOnlyList<AcademicReadingRule> ReadingRules { get; init; } = AcademicReadingRule.Defaults();
    internal IReadOnlyDictionary<string, AcademicReadingRuleScope> ReadingScopesByRule { get; init; } =
        new Dictionary<string, AcademicReadingRuleScope>(StringComparer.Ordinal);
    internal string? ReadingRulesContext { get; init; }
    internal bool CommunityScopeChanged { get; init; }
    internal bool CommunityEnabled { get; init; }
    internal bool CommunityRetryPending { get; init; }
    internal string? CommunityStatusText { get; init; }
    internal bool IsRefreshing { get; init; }
    internal IReadOnlyList<AcademicGroupBackground> GroupBackgrounds { get; init; } = [];
    internal IReadOnlyList<AcademicGroupRecentContext> RecentGroupContexts { get; init; } = [];
    internal IReadOnlyList<AcademicDrawerGroup> AllVisibleGroups { get; init; } = [];
    internal bool IsBuildingGroupBackgrounds { get; init; }
    internal string? GroupBackgroundStatus { get; init; }
    internal AcademicGroupBackgroundActivity? GroupBackgroundActivity { get; init; }
    internal IReadOnlyList<AcademicGroupBackgroundOutcome> GroupBackgroundOutcomes { get; init; } = [];
    internal IReadOnlyDictionary<string, string> GroupBackgroundNotes { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
    internal IReadOnlyDictionary<string, AcademicGroupMemoryRevision> GroupMemoryRevisions { get; init; } =
        new Dictionary<string, AcademicGroupMemoryRevision>(StringComparer.Ordinal);
    internal IReadOnlyList<AcademicGroupMemoryEntry> GroupMemoryEntries { get; init; } = [];
    internal IReadOnlyList<AcademicClarificationQuestion> Clarifications { get; init; } = [];
    /// <summary>Knowledge cards of the visible groups and those for every group, replaced ones left out.</summary>
    internal IReadOnlyList<AcademicKnowledgeCard> KnowledgeCards { get; init; } = [];
    /// <summary>Visible groups whose old memory text has been taken into cards and is no longer used.</summary>
    internal IReadOnlySet<string> KnowledgeMigratedGroups { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    /// <summary>What taking old memory into cards is doing, or why it is waiting; null when there is nothing to tell.</summary>
    internal string? KnowledgeStatus { get; init; }
    private readonly IReadOnlyList<AcademicProcessingRunRecord> _visibleLedger = [];
    internal IReadOnlyList<AcademicProcessingRunRecord> RecordedProcessingLedger { get; private init; } = [];
    internal IReadOnlyList<AcademicProcessingRunRecord> ProcessingLedger
    {
        get => _visibleLedger;
        init
        {
            RecordedProcessingLedger = value;
            _visibleLedger = AcademicLedgerRetryHistory.VisibleRuns(value);
        }
    }
    /// <summary>Open fragments of authorized groups, newest first.</summary>
    internal IReadOnlyList<AcademicOpenFragment> OpenFragments { get; init; } = [];
    internal AcademicProcessingLiveState? ProcessingLiveState { get; init; }
    internal string? UnrelatedReason(AcademicItem item) => UnrelatedItems?.GetValueOrDefault(item.Id);
}

internal sealed record AcademicDrawerDraft(
    string? Id,
    string Title,
    AcademicItemKind Kind,
    string? Course,
    DateOnly? Date,
    TimeOnly? Time,
    string? Location,
    string? Details,
    TimeOnly? EndTime = null);
