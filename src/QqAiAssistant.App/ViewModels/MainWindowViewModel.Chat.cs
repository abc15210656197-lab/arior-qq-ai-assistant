using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Func<QueryScope, LocalArchiveSnapshot>? _readArchiveSnapshot;
    private LocalArchiveSnapshot? _archiveSnapshot;
    private string? _archiveSnapshotKey;
    private long _archiveSnapshotVersion;
    private (QueryScope Scope, long Version)? _pendingArchiveAvailability;
    private bool _archiveAvailabilityLoading;
    private string _archiveAvailabilityText = "选择群聊和时间，查看可用归档";
    private string _archiveAvailabilityDetail = "本地归档不会自动变成今天的新消息。";
    private string _archivedRangeText = string.Empty;
    private string _aiPendingQuestion = string.Empty;
    private IReadOnlyList<AttachedDocumentViewModel> _pendingQuestionImages = [];
    private string _lastAiFailureQuestion = string.Empty;
    private string _lastAiFailureHeading = string.Empty;
    private string _lastAiFailureMessage = string.Empty;
    private string _lastAiFailureMeta = string.Empty;
    private static readonly HashSet<string> CapabilityQuestions = new(StringComparer.Ordinal)
    {
        "你都能看到什么", "你能看到什么", "你可以看到什么", "你能看什么", "能看到什么",
        "看看当前可参考的范围", "当前可参考的范围", "你能做什么", "你都能做什么",
        "你有什么功能", "你有哪些功能", "你能读取哪些内容", "你能读取什么",
        "你可以读取哪些消息", "我能问什么", "你可以帮我什么", "whatcanyousee", "whatcanyoudo"
    };
    // Match only standalone questions about the previous answer. A new request to read files
    // or a question about whether someone in the group read them still goes through normal routing.
    private static readonly Regex MediaReceiptQuestion = new(
        """
        ^(?:(?:请问|告诉我)[,，:：]?)?你?
        (?:刚才|刚刚|之前那次|上次|上一轮|上轮|上一个回答|上一条回答|上一次回答|上一个回复|上一条回复)
        你?(?:是否|有没有|有)?(?:真的|实际|已经)?
        (?:读取|读|查看|看|用|参考|发送)(?:了|过|到|了多少)?
        (?:所选群的|群聊的|群里的|群里的那些|QQ的|QQ|附件里的)?
        (?:图片|图|照片|文件|附件|PDF)
        (?:(?:和|与|或|以及|、)(?:图片|图|照片|文件|附件|PDF))?
        (?:了|了吗|吗|没有|没)?[吧呢呀]?$
        """,
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.NonBacktracking);

    public ObservableCollection<ChatTurnViewModel> ChatTurns { get; } = [];
    public bool HasChatTurns => ChatTurns.Count != 0;
    public bool IsAiBusy => _aiBusy;
    public bool HasLastAiFailure => !_aiBusy && !string.IsNullOrEmpty(_lastAiFailureMessage);
    public string LastAiFailureQuestion => _lastAiFailureQuestion;
    public bool HasLastAiFailureQuestion => !string.IsNullOrWhiteSpace(_lastAiFailureQuestion);
    public string LastAiFailureHeading => _lastAiFailureHeading;
    public string LastAiFailureMessage => _lastAiFailureMessage;
    public string LastAiFailureMeta => _lastAiFailureMeta;
    public bool HasLastAiFailureMeta => !string.IsNullOrWhiteSpace(_lastAiFailureMeta);
    public RelayCommand DismissLastAiFailureCommand { get; private set; } = null!;
    public RelayCommand RetryLastAiFailureCommand { get; private set; } = null!;
    public bool IsChatEmpty => !HasChatTurns && !_aiBusy && !HasLastAiFailure;
    public string AiEffortLabel => SelectedAiReasoningOption?.Label ?? (IsQwenProvider ? "关闭思考" : "低");
    public string AiPendingQuestion { get => _aiPendingQuestion; private set => SetProperty(ref _aiPendingQuestion, value); }
    public IReadOnlyList<AttachedDocumentViewModel> PendingQuestionImages
    {
        get => _pendingQuestionImages;
        private set => SetProperty(ref _pendingQuestionImages, value);
    }
    public string ArchiveAvailabilityText { get => _archiveAvailabilityText; private set => SetProperty(ref _archiveAvailabilityText, value); }
    public string ArchiveAvailabilityDetail { get => _archiveAvailabilityDetail; private set => SetProperty(ref _archiveAvailabilityDetail, value); }
    public string ArchivedRangeText { get => _archivedRangeText; private set => SetProperty(ref _archivedRangeText, value); }
    public RelayCommand UseArchivedRangeCommand { get; private set; } = null!;
    public AsyncRelayCommand RefreshArchiveAvailabilityCommand { get; private set; } = null!;
    public RelayCommand ShowScopeCommand { get; private set; } = null!;
    public string SummaryQuickQuestion => "总结内容";
    public string UnusualQuickQuestion => "最近有什么猎奇消息";
    public RelayCommand SendSummaryQuestionCommand { get; private set; } = null!;
    public RelayCommand SendUnusualQuestionCommand { get; private set; } = null!;
    public Task ArchiveAvailabilityRefreshTask { get; private set; } = Task.CompletedTask;

    public static bool IsCapabilityQuestion(string question)
    {
        var normalized = new string(question.Where(character => !char.IsWhiteSpace(character) &&
            !char.IsPunctuation(character)).ToArray()).ToLowerInvariant();
        return CapabilityQuestions.Contains(normalized);
    }

    private static bool IsMediaReceiptQuestion(string question)
    {
        var normalized = new string(question.Trim().TrimEnd('?', '？', '。', '！', '!').Where(character =>
            !char.IsWhiteSpace(character)).ToArray());
        return normalized.Length <= 100 && MediaReceiptQuestion.IsMatch(normalized);
    }

    private void InitializeChat(Func<QueryScope, LocalArchiveSnapshot>? readArchiveSnapshot)
    {
        InitializeChatHistory();
        _readArchiveSnapshot = readArchiveSnapshot;
        ChatTurns.CollectionChanged += (_, _) => RefreshChatProperties();
        UseArchivedRangeCommand = new RelayCommand(UseArchivedRange, () => !_disposed && !_aiBusy &&
            _archiveSnapshot is { SelectedGroupArchivedMessages: > 0, FirstArchivedUtc: not null, LastArchivedUtc: not null });
        RefreshArchiveAvailabilityCommand = new AsyncRelayCommand(async () =>
        {
            RefreshArchiveAvailability(force: true);
            await ArchiveAvailabilityRefreshTask;
        }, () => !_disposed && _readArchiveSnapshot is not null);
        ShowScopeCommand = new RelayCommand(() =>
        {
            AiQuestion = "你都能看到什么？";
            if (AskAiCommand.CanExecute(null)) AskAiCommand.Execute(null);
        }, () => IsAiAvailable && !_aiBusy && !_disposed);
        SendSummaryQuestionCommand = CreateQuickQuestionCommand(SummaryQuickQuestion);
        SendUnusualQuestionCommand = CreateQuickQuestionCommand(UnusualQuickQuestion);
        DismissLastAiFailureCommand = new RelayCommand(ClearLastAiFailure, () => !_disposed && HasLastAiFailure);
        RetryLastAiFailureCommand = new RelayCommand(() =>
        {
            if (_disposed || _aiBusy || !HasLastAiFailure || string.IsNullOrWhiteSpace(_lastAiFailureQuestion)) return;
            var question = _lastAiFailureQuestion;
            if (!string.IsNullOrEmpty(AiQuestion) && !string.Equals(AiQuestion, question, StringComparison.Ordinal)) return;
            var retry = Interlocked.Exchange(ref _failedFullReadAttempt, null);
            AiQuestion = question;
            if (string.Equals(_failedAiDraft, question, StringComparison.Ordinal))
            {
                _failedAiDraft = string.Empty;
                OnPropertyChanged(nameof(HasRecoverableAiDraft));
            }
            ClearLastAiFailure();
            RefreshLocalAiAvailability();
            if (AskAiCommand.CanExecute(null))
            {
                _requestedFullReadRetry = retry;
                AskAiCommand.Execute(null);
            }
            else retry?.Dispose();
        }, () => !_disposed && !_aiBusy && HasLastAiFailure &&
            !string.IsNullOrWhiteSpace(_lastAiFailureQuestion) &&
            (string.IsNullOrEmpty(AiQuestion) || string.Equals(AiQuestion, _lastAiFailureQuestion, StringComparison.Ordinal)) &&
            CanSubmitAiQuestion(_lastAiFailureQuestion));
        AskAiCommand.CanExecuteChanged += (_, _) =>
        {
            SendSummaryQuestionCommand.NotifyCanExecuteChanged();
            SendUnusualQuestionCommand.NotifyCanExecuteChanged();
            RetryLastAiFailureCommand?.NotifyCanExecuteChanged();
        };
        RefreshArchiveAvailability();
    }

    private void RecordAiFailure(string question, string message, bool cancelled = false)
    {
        if (ShowFullReadProgress)
            FullReadTimeline.End(cancelled ? ChatHistoryFullReadEnd.Cancelled : ChatHistoryFullReadEnd.Failed);
        var elapsed = _aiStopwatch?.Elapsed ?? TimeSpan.Zero;
        _lastAiFailureQuestion = question ?? string.Empty;
        _lastAiFailureHeading = cancelled ? "本次提问已中断" : "本次提问未完成";
        _lastAiFailureMessage = string.IsNullOrWhiteSpace(message)
            ? (cancelled ? "问题已取消或范围已改变；未展示旧范围回答。" : "本次 AI 请求未完成，请重试。")
            : message;
        var elapsedText = elapsed.TotalSeconds >= 1
            ? $"耗时 {Presentation.AcademicDrawer.FormatDuration(elapsed)}"
            : string.Empty;
        _lastAiFailureMeta = string.Join(" · ", new[]
        {
            $"{TimeZoneInfo.ConvertTime(TimeRange.CaptureUtcNow(), _displayTimeZone):HH:mm:ss}",
            elapsedText,
            "原问题已保留，可重试或恢复到输入框"
        }.Where(part => !string.IsNullOrWhiteSpace(part)));
        NotifyLastAiFailureChanged();
    }

    private void ClearLastAiFailure()
    {
        ClearFullReadRetry();
        if (string.IsNullOrEmpty(_lastAiFailureMessage) && string.IsNullOrEmpty(_lastAiFailureQuestion)) return;
        _lastAiFailureQuestion = string.Empty;
        _lastAiFailureHeading = string.Empty;
        _lastAiFailureMessage = string.Empty;
        _lastAiFailureMeta = string.Empty;
        NotifyLastAiFailureChanged();
    }

    private void NotifyLastAiFailureChanged()
    {
        OnPropertyChanged(nameof(HasLastAiFailure));
        OnPropertyChanged(nameof(LastAiFailureQuestion));
        OnPropertyChanged(nameof(HasLastAiFailureQuestion));
        OnPropertyChanged(nameof(LastAiFailureHeading));
        OnPropertyChanged(nameof(LastAiFailureMessage));
        OnPropertyChanged(nameof(LastAiFailureMeta));
        OnPropertyChanged(nameof(HasLastAiFailureMeta));
        OnPropertyChanged(nameof(IsChatEmpty));
        DismissLastAiFailureCommand?.NotifyCanExecuteChanged();
        RetryLastAiFailureCommand?.NotifyCanExecuteChanged();
    }

    // The quick questions are about the whole selected range, so they read it in full without asking the router first.
    private RelayCommand CreateQuickQuestionCommand(string caption) => new(() =>
    {
        AiQuestion = caption;
        _fullReadQuestion = caption;
        AskAiCommand.Execute(null);
    }, () => (!PublicWebEnabled || _enableAutomaticChatRouting) && !AskAiCommand.IsRunning &&
        string.IsNullOrWhiteSpace(AiQuestion) && CanSubmitArchiveQuickQuestion(caption));

    private void RefreshChatProperties()
    {
        RefreshHistoryCommands();
        OnPropertyChanged(nameof(HasChatTurns));
        OnPropertyChanged(nameof(IsChatEmpty));
        UseArchivedRangeCommand?.NotifyCanExecuteChanged();
        ShowScopeCommand?.NotifyCanExecuteChanged();
        DismissLastAiFailureCommand?.NotifyCanExecuteChanged();
        RetryLastAiFailureCommand?.NotifyCanExecuteChanged();
    }

    private void RefreshArchiveAvailability(bool force = false)
    {
        if (UseArchivedRangeCommand is null || _disposed) return;
        if (SelectedCount is < 1 or > MaximumSelectedGroups || !TimeRange.IsValid)
        {
            _archiveSnapshotVersion++;
            _archiveSnapshotKey = null;
            _archiveSnapshot = null;
            ArchiveAvailabilityText = "请选择群聊和有效时间";
            ArchiveAvailabilityDetail = "选定范围后会显示本机实际已归档的消息数量。";
            ArchivedRangeText = string.Empty;
            UseArchivedRangeCommand.NotifyCanExecuteChanged();
            return;
        }
        if (_readArchiveSnapshot is null)
        {
            ArchiveAvailabilityText = "归档数量将在提问时核对";
            return;
        }
        var groups = Groups.Where(group => group.IsSelected).Select(group => group.GroupId).Order(StringComparer.Ordinal).ToArray();
        var key = string.Join('|', groups) + $"/{TimeRange.StartUtcInclusive.UtcTicks}/{TimeRange.EndUtcExclusive.UtcTicks}";
        if (!force && key == _archiveSnapshotKey) return;
        _archiveSnapshotKey = key;
        var version = ++_archiveSnapshotVersion;
        _archiveSnapshot = null;
        ArchiveAvailabilityText = "正在核对本地归档…";
        ArchivedRangeText = string.Empty;
        UseArchivedRangeCommand.NotifyCanExecuteChanged();
        var scope = new QueryScope(groups, TimeRange.StartUtcInclusive, TimeRange.EndUtcExclusive);
        _pendingArchiveAvailability = (scope, version);
        if (!_archiveAvailabilityLoading) ArchiveAvailabilityRefreshTask = DrainArchiveAvailabilityAsync();
    }

    private async Task DrainArchiveAvailabilityAsync()
    {
        _archiveAvailabilityLoading = true;
        try
        {
            while (!_disposed && _pendingArchiveAvailability is { } pending)
            {
                _pendingArchiveAvailability = null;
                if (pending.Version != _archiveSnapshotVersion) continue;
                await LoadArchiveAvailabilityAsync(pending.Scope, pending.Version, _lifetime.Token);
            }
        }
        finally { _archiveAvailabilityLoading = false; }
    }

    private async Task LoadArchiveAvailabilityAsync(QueryScope scope, long version, CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await Task.Run(() => _readArchiveSnapshot!(scope), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || version != _archiveSnapshotVersion) return;
            _archiveSnapshot = snapshot;
            ArchiveAvailabilityText = snapshot.ScopedMessages == 0 ? "当前范围暂无归档消息" : $"当前范围有 {snapshot.ScopedMessages} 条已归档消息";
            ArchiveAvailabilityDetail = snapshot.ScopedMessages == 0
                ? "这不是模型故障。请调整参考时间，或连接 QQ 后同步；不会自动扩大范围。"
                : "只参考左侧选定区段；已归档不代表历史完整。";
            ArchivedRangeText = snapshot.FirstArchivedUtc is { } first && snapshot.LastArchivedUtc is { } last
                ? $"所选群本机已有 {snapshot.SelectedGroupArchivedMessages} 条\n{TimeZoneInfo.ConvertTime(first, _displayTimeZone):yyyy-MM-dd HH:mm} ～ {TimeZoneInfo.ConvertTime(last, _displayTimeZone):yyyy-MM-dd HH:mm}（不保证完整）"
                : "所选群还没有本机归档，请先同步。";
            UseArchivedRangeCommand.NotifyCanExecuteChanged();
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (_disposed || version != _archiveSnapshotVersion) return;
            ArchiveAvailabilityText = "未能核对归档数量";
            ArchiveAvailabilityDetail = "没有读取或上传消息正文；请检查 D 盘后点刷新。";
        }
    }

    private void UseArchivedRange()
    {
        if (_archiveSnapshot?.FirstArchivedUtc is not { } first || _archiveSnapshot.LastArchivedUtc is not { } last) return;
        // An explicit click changes the visible range. Never change it on an empty search.
        var start = new DateTimeOffset(first.UtcTicks - first.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
        var endTicks = last.UtcTicks - last.UtcTicks % TimeSpan.TicksPerMinute + TimeSpan.TicksPerMinute;
        TimeRange.SetRange(start, new DateTimeOffset(endTicks, TimeSpan.Zero));
    }

    private async Task AnswerCapabilitiesAsync(string question, CancellationToken cancellationToken)
    {
        var active = _chatScopeManager!.GetCurrent();
        if (active is null)
        {
            AiAnswer = "归档提问可按选定会话和时间查找本机原文、回答并给出处。当前没有已授权范围，不能读取消息。请在左侧勾选参考会话和时间。\n\n输入框旁的「联网」可以搜索和读取公开网页。" + PublicWebInputDescription;
        }
        else
        {
            var scopedCount = _readArchiveSnapshot is null ? (long?)null :
                (await Task.Run(() => _readArchiveSnapshot(active.Scope), cancellationToken)).ScopedMessages;
            cancellationToken.ThrowIfCancellationRequested();
            _chatScopeManager!.GetActive(active.Generation);
            var groupNames = string.Join("、", Groups.Where(group => active.Scope.GroupIds.Contains(group.GroupId)).Select(group => group.DisplayName));
            var readingPath = _enableAutomaticChatRouting
                ? $"一般问题可以用对话上下文直接回答。查群聊事实时，通读所选范围的全部已归档文本，较长时分段处理；所选范围的授权原文会发给{AiRecipient}。"
                : $"普通提问前会核对同步缺口，然后全量阅读这个范围的已归档文本，太长就分段全部处理；会发送所选范围全部文本给{AiRecipient}，历史仍可能缺失。";
            AiAnswer = $"归档提问参考左侧选定的本机归档。\n参考会话：{groupNames}\n时间：{TimeRange.StartLocalText} 至 {TimeRange.EndLocalText}（结束不含）。\n" +
                (scopedCount.HasValue ? $"这个范围目前有 {scopedCount} 条已归档消息。\n" : "当前数量尚未核对。\n") +
                (scopedCount == 0 ? "需要归档回答的问题可在发送前补查所选区段。\n" : readingPath + "\n") +
                "左侧会话名旁的回形针决定这个会话的 QQ 图片和文件怎样交给模型，点击在三档间切换：灰色不给；金色线条按需读取，模型需要时再取（按单题 5 MiB 视觉大小上限读取图片或 PDF 页）；金底全部附上，提问时把范围内的图片、文件全文和扫描版 PDF 一起发送。官方群默认全部附上，其他会话默认不给。\n" +
                "输入框旁的「联网」可搜索和读取公开网页。" + PublicWebInputDescription +
                "归档提问按授权会话和时间读取，旧对话不作为额外证据。";
        }
        cancellationToken.ThrowIfCancellationRequested();
        AiEvidenceNotice = "本地能力与范围说明；未读取或上传消息正文。";
        AiRuntimeStatus = "未调用模型，不消耗订阅额度。";
        AddChatTurn(question, "本地范围说明", active?.Generation, cancellationToken);
    }

    private void AnswerMediaReceipt(string question, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var available = TryReadPreviousMediaReceipt(out var receipt, out var publicWeb);
        AiAnswer = publicWeb
            ? "上一条完成的 AI 回答使用了公开联网通道，没有读取 QQ 群聊的图片或文件。"
            : receipt is not null
            ? $"上一条完成的 AI 回答有以下材料记录。\n\n{receipt.Describe()}\n\n{receipt.ToolAvailability()}" +
              "候选数量只代表目录。文件分段和 PDF 页面只统计实际提供的部分。"
            : available
                ? "上一条完成的 AI 回答缺少逐项读取记录，无法确认图片和文件是否实际提供给模型。"
                : "这个对话里还没有可核验的已完成 AI 回答。";
        AiEvidenceNotice = "本地核对上一条回答的材料记录。";
        AiRuntimeStatus = "未调用模型，不消耗订阅额度。";
        AddChatTurn(question, "本地材料记录", null, token, includeInModelContext: false);
    }

    private void AddChatTurn(string question, string modelLabel, Guid? generation, CancellationToken cancellationToken,
        IReadOnlyList<AiEvidence>? sources = null, ChatHistoryMediaScope? mediaScope = null, ChatHistoryMediaReceipt? mediaReceipt = null,
        bool includeInModelContext = true, AiPublicWebSource[]? publicWebSources = null,
        ObservableCollection<AcademicChatProposalViewModel>? academicProposals = null,
        ObservableCollection<AcademicChatReferenceChip>? referencedAcademicItems = null,
        bool isAcademicChatContext = false, ObservableCollection<KnowledgeChatProposalViewModel>? knowledgeProposals = null,
        IReadOnlyList<AttachedDocumentViewModel>? questionImages = null, bool allowScopedHistory = true,
        FullReadAiResult? fullRead = null, CodexCliScopedMedia.AnswerSourceMap? sourceMap = null,
        ChatHistoryAcademicImport? academicImport = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (generation.HasValue) _chatScopeManager!.GetActive(generation.Value);
        var now = TimeRange.CaptureUtcNow();
        string? account = null;
        try { account = _chatHistoryStore?.AccountId; }
        catch { ReportHistoryFailure(); }
        var elapsed = _aiStopwatch?.Elapsed ?? TimeSpan.Zero;
        var fullReadProgress = fullRead is null ? null : CaptureFullReadTimeline(
            fullRead.Completion.Status == AiCompletionStatus.Completed ? ChatHistoryFullReadEnd.Completed : ChatHistoryFullReadEnd.Failed);
        var processingSteps = fullReadProgress is null ? _aiLoadingTrail.CaptureCompletedSnapshot(elapsed,
            string.IsNullOrWhiteSpace(modelLabel) ? "已完成本次处理" : $"已完成：{modelLabel}") : null;
        // A card is authorized by the explicit mention in this request, not by its chat range.
        var hasMentionedCards = referencedAcademicItems is { Count: > 0 };
        var carriesAcademicContext = isAcademicChatContext && sources is not { Count: > 0 };
        var historyScope = allowScopedHistory
            ? _pendingHistoryTurn?.Scope ?? CaptureHistoryScope(account, _chatScopeManager?.GetCurrent()?.Scope) : null;
        var completed = new ChatTurnViewModel(question, AiAnswer, AiCitations, AiEvidenceNotice, modelLabel, sources)
        {
            TurnId = _pendingHistoryTurn?.TurnId ?? Guid.NewGuid().ToString("N"),
            StartedAtUtc = _pendingHistoryTurn?.StartedAtUtc ?? now,
            ScopeSnapshot = includeInModelContext && !isAcademicChatContext && !hasMentionedCards ? historyScope : null,
            ContextScope = !hasMentionedCards && (carriesAcademicContext || publicWebSources is not null) ? historyScope : null,
            MediaScope = mediaScope,
            MediaReceipt = mediaReceipt,
            PublicWebSources = publicWebSources,
            AnswerDraft = fullRead?.AnswerDraft,
            ReviewSnapshot = fullRead?.ReviewSnapshot,
            ReviewSourceMap = fullRead?.ReviewSnapshot is not null ? sourceMap : null,
            FullReadNotice = fullRead?.Notice ?? string.Empty,
            IsAcademicChatContext = carriesAcademicContext,
            AcademicScopeRecorded = isAcademicChatContext,
            AcademicScope = isAcademicChatContext ? _chatScopeManager?.GetCurrent()?.Scope : null,
            AcademicProposals = academicProposals,
            AcademicImport = academicImport,
            QuestionImages = questionImages ?? [],
            KnowledgeProposals = knowledgeProposals,
            ReferencedAcademicItems = referencedAcademicItems,
            CompletedAtUtc = now,
            Elapsed = elapsed,
            TokenUsage = _answerTokenUsage,
            ModelRequests = _answerModelRequests,
            UsageReportedRequests = _answerUsageRequests,
            ProcessingSteps = processingSteps,
            FullReadProgress = fullReadProgress
        };
        completed.RequestCompletionEntrance();
        ClearLastAiFailure();
        ChatTurns.Add(completed);
        RecordCompletedChatTurn(completed);
        AddApplicationNotice($"回答完成 · {_aiStopwatch?.Elapsed.TotalSeconds ?? 0:F1} 秒");
    }
}
