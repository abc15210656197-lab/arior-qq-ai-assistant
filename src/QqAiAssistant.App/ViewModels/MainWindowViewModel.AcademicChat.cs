using System.Collections.ObjectModel;
using System.IO;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed class AcademicMentionOption(
    string id,
    string title,
    string kindLabel,
    string scheduleLabel,
    string folderLabel,
    string searchText) : ObservableObject
{
    private bool _isHighlighted;

    public string Id { get; } = id;
    public string Title { get; } = title;
    public string KindLabel { get; } = kindLabel;
    public string ScheduleLabel { get; } = scheduleLabel;
    public string FolderLabel { get; } = folderLabel;
    public string SearchText { get; } = searchText;
    public bool IsHighlighted
    {
        get => _isHighlighted;
        set => SetProperty(ref _isHighlighted, value);
    }
}

public sealed record AcademicMentionChip(
    string Id,
    string Title,
    string ToolTip,
    RelayCommand RemoveCommand);

public sealed record AcademicChatReferenceChip(
    string ItemId,
    string Title,
    RelayCommand FocusCommand);

public sealed class AcademicChatProposalViewModel : ObservableObject
{
    private readonly Func<AcademicChatImportProposal, AcademicItemDisposition, Task<AcademicItem>> _commit;
    private readonly Action<AcademicItem>? _onCommitted;
    private bool _busy;
    private string _statusText = string.Empty;
    private bool _resolved;

    internal AcademicChatProposalViewModel(
        AcademicChatImportProposal proposal,
        Func<AcademicChatImportProposal, AcademicItemDisposition, Task<AcademicItem>> commit,
        Action<AcademicItem>? onCommitted = null)
    {
        Proposal = proposal;
        _commit = commit;
        _onCommitted = onCommitted;
        ActionBadge = proposal.Action == AcademicChatProposalAction.Update
            ? "修改已有事项"
            : proposal.Kind switch
            {
                AcademicItemKind.Event => "新建日程",
                AcademicItemKind.Notice => "新建通知",
                _ => "新建待办"
            };
        Title = proposal.Title;
        TargetLabel = string.IsNullOrWhiteSpace(proposal.TargetItemTitle) ? string.Empty : $"原事项：{proposal.TargetItemTitle}";
        var timing = new AcademicCandidate(proposal.Title, proposal.Kind, proposal.Evidence,
            Date: proposal.Date, Time: proposal.Date is null ? null : proposal.Time, EndTime: proposal.EndTime,
            DateRole: proposal.Kind == AcademicItemKind.Task ? AcademicDateRole.Deadline : AcademicDateRole.Start)
            { UndatedTime = proposal.Date is null ? proposal.Time : null };
        DateLabel = proposal.Date is { } date ? AcademicDrawer.FormatCompactCardDay(date) :
            proposal.Kind == AcademicItemKind.Notice ? "知晓通知" : "未定日期";
        TimeLabel = proposal.Kind == AcademicItemKind.Notice && proposal.Date is null && proposal.Time is null
            ? string.Empty : AcademicDrawer.ScheduleTimeLabel(timing);
        MetaLine = string.Join(" · ", new[] { proposal.Course, proposal.Location }.Where(value => !string.IsNullOrWhiteSpace(value)));
        Details = proposal.Details ?? string.Empty;
        ChangeSummary = proposal.ChangeSummary ?? string.Empty;

        SaveToPendingCommand = new AsyncRelayCommand(() => CommitAsync(AcademicItemDisposition.Pending, "✓ 已存入待确认"),
            () => !_busy && !_resolved && IsCreate);
        SaveToHeldCommand = new AsyncRelayCommand(() => CommitAsync(AcademicItemDisposition.Held, "✓ 已直接挂起"),
            () => !_busy && !_resolved && IsCreate);
        ApplyUpdateCommand = new AsyncRelayCommand(() => CommitAsync(AcademicItemDisposition.Pending, "✓ 已更新原事项"),
            () => !_busy && !_resolved && IsUpdate);
        DismissCommand = new RelayCommand(() =>
        {
            if (_busy || _resolved) return;
            _resolved = true;
            StatusText = "已放弃";
            NotifyState();
        }, () => !_busy && !_resolved);
    }

    internal AcademicChatImportProposal Proposal { get; }
    public string ActionBadge { get; }
    public string Title { get; }
    public string DateLabel { get; }
    public string TimeLabel { get; }
    public string TargetLabel { get; }
    public bool HasTarget => TargetLabel.Length > 0;
    public string MetaLine { get; }
    public bool HasMeta => MetaLine.Length > 0;
    public string Details { get; }
    public bool HasDetails => Details.Length > 0;
    public string ChangeSummary { get; }
    public bool HasChangeSummary => ChangeSummary.Length > 0;
    public bool IsCreate => Proposal.Action == AcademicChatProposalAction.Create;
    public bool IsUpdate => Proposal.Action == AcademicChatProposalAction.Update;
    public bool IsPending => !_resolved;
    public bool IsResolved => _resolved;
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public AsyncRelayCommand SaveToPendingCommand { get; }
    public AsyncRelayCommand SaveToHeldCommand { get; }
    public AsyncRelayCommand ApplyUpdateCommand { get; }
    public RelayCommand DismissCommand { get; }

    private async Task CommitAsync(AcademicItemDisposition target, string doneText)
    {
        if (_busy || _resolved) return;
        _busy = true;
        StatusText = "正在保存…";
        NotifyState();
        try
        {
            var saved = await _commit(Proposal, target);
            _resolved = true;
            StatusText = doneText;
            _onCommitted?.Invoke(saved);
        }
        catch (Exception error)
        {
            StatusText = "保存失败：" + error.Message;
        }
        finally
        {
            _busy = false;
            NotifyState();
        }
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(IsResolved));
        SaveToPendingCommand.NotifyCanExecuteChanged();
        SaveToHeldCommand.NotifyCanExecuteChanged();
        ApplyUpdateCommand.NotifyCanExecuteChanged();
        DismissCommand.NotifyCanExecuteChanged();
    }
}

public sealed partial class MainWindowViewModel
{
    private readonly ObservableCollection<AcademicMentionChip> _mentionedAcademicItems = [];
    private readonly ObservableCollection<AcademicMentionOption> _academicMentionSuggestions = [];
    private bool _isAcademicMentionPopupOpen;
    private int _selectedAcademicMentionIndex;

    public event Action<string>? FocusAcademicItemRequested;

    public ReadOnlyObservableCollection<AcademicMentionChip> MentionedAcademicItems { get; private set; } = null!;
    public ReadOnlyObservableCollection<AcademicMentionOption> AcademicMentionSuggestions { get; private set; } = null!;
    public bool HasMentionedAcademicItems => _mentionedAcademicItems.Count > 0;
    public bool IsAcademicMentionPopupOpen
    {
        get => _isAcademicMentionPopupOpen;
        set => SetProperty(ref _isAcademicMentionPopupOpen, value);
    }
    public int SelectedAcademicMentionIndex
    {
        get => _selectedAcademicMentionIndex;
        set
        {
            if (!SetProperty(ref _selectedAcademicMentionIndex, value)) return;
            UpdateMentionHighlights();
        }
    }
    public AsyncRelayCommand ImportToAcademicCommand { get; private set; } = null!;

    public bool CanImportToAcademic => IsAiAvailable && !_disposed && !_historyDraining && !_aiBusy &&
        !IsAttachmentBusy && !IsFileLibraryBusy && !IsStorageManagementBusy && !IsSharedStorageBusy &&
        HasAvailableAiModel && _academicFeedback is not null &&
        (!string.IsNullOrWhiteSpace(AiQuestion) || HasAttachments);

    private void UpdateMentionHighlights()
    {
        for (var i = 0; i < _academicMentionSuggestions.Count; i++)
            _academicMentionSuggestions[i].IsHighlighted = i == _selectedAcademicMentionIndex;
    }

    private void InitializeAcademicChat()
    {
        MentionedAcademicItems = new(_mentionedAcademicItems);
        AcademicMentionSuggestions = new(_academicMentionSuggestions);
        ImportToAcademicCommand = new AsyncRelayCommand(ImportToAcademicAsync, () => CanImportToAcademic);
    }

    private void NotifyAcademicChatCommands()
    {
        OnPropertyChanged(nameof(CanImportToAcademic));
        ImportToAcademicCommand?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasMentionedAcademicItems));
        OnPropertyChanged(nameof(HasAttachmentStrip));
        OnPropertyChanged(nameof(AiQuestionHint));
    }

    public void UpdateAcademicMentionFilter(string? query)
    {
        if (_disposed || _academicFeedback is not { } workflow)
        {
            CloseAcademicMentionPopup();
            return;
        }
        var items = workflow.ReadMentionableItems();
        var pinned = _mentionedAcademicItems.Select(chip => chip.Id).ToHashSet(StringComparer.Ordinal);
        var needle = (query ?? string.Empty).Trim();
        var options = items
            .Where(item => !pinned.Contains(item.Id))
            .Select(ToMentionOption)
            .Where(option => needle.Length == 0 ||
                option.SearchText.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .Take(12)
            .ToArray();

        _academicMentionSuggestions.Clear();
        foreach (var option in options) _academicMentionSuggestions.Add(option);
        _selectedAcademicMentionIndex = options.Length > 0 ? 0 : -1;
        OnPropertyChanged(nameof(SelectedAcademicMentionIndex));
        UpdateMentionHighlights();
        IsAcademicMentionPopupOpen = options.Length > 0;
    }

    public void CloseAcademicMentionPopup()
    {
        IsAcademicMentionPopupOpen = false;
        SelectedAcademicMentionIndex = -1;
    }

    public void AddAcademicMention(AcademicMentionOption option)
    {
        ArgumentNullException.ThrowIfNull(option);
        if (_mentionedAcademicItems.Any(chip => chip.Id == option.Id)) return;
        if (_mentionedAcademicItems.Count >= 8) return;
        var id = option.Id;
        var tip = $"{option.KindLabel} · {option.FolderLabel}" + (option.ScheduleLabel.Length > 0 ? $" · {option.ScheduleLabel}" : "");
        _mentionedAcademicItems.Add(new AcademicMentionChip(id, option.Title, tip,
            new RelayCommand(() => RemoveAcademicMention(id))));
        CloseAcademicMentionPopup();
        NotifyAcademicChatCommands();
        RefreshLocalAiAvailability();
    }

    public void RemoveAcademicMention(string itemId)
    {
        var existing = _mentionedAcademicItems.FirstOrDefault(chip => chip.Id == itemId);
        if (existing is null) return;
        _mentionedAcademicItems.Remove(existing);
        NotifyAcademicChatCommands();
        RefreshLocalAiAvailability();
    }

    public void ClearMentionedAcademicItems()
    {
        if (_mentionedAcademicItems.Count == 0) return;
        _mentionedAcademicItems.Clear();
        NotifyAcademicChatCommands();
    }

    private IReadOnlyList<AcademicItem> ResolveMentionedItemsSnapshot()
    {
        if (_mentionedAcademicItems.Count == 0 || _academicFeedback is not { } workflow) return [];
        var ids = _mentionedAcademicItems.Select(chip => chip.Id).ToHashSet(StringComparer.Ordinal);
        return workflow.ReadMentionableItems().Where(item => ids.Contains(item.Id)).ToArray();
    }

    private static AcademicMentionOption ToMentionOption(AcademicItem item)
    {
        var v = item.Value;
        var title = v.DisplayTitle ?? v.Title;
        var kind = v.Kind switch { AcademicItemKind.Task => "待办", AcademicItemKind.Notice => "通知", _ => "日程" };
        var folder = item.GetDisposition() switch
        {
            AcademicItemDisposition.Held => item.GetCalendarItem() is not null ? "周历" : "挂起",
            AcademicItemDisposition.Read => "已读",
            AcademicItemDisposition.Unrelated => "与我无关",
            _ => "待确认"
        };
        var schedule = v.Date is { } d
            ? d.ToString("MM-dd") + (v.Time is { } t ? " " + AcademicClockTime.Format(t) : "")
            : v.ScheduleWording ?? "";
        var search = $"{title} {v.Course} {v.Location} {v.Details} {schedule} {kind} {folder}";
        return new AcademicMentionOption(item.Id, title, kind, schedule, folder, search);
    }

    private IReadOnlyList<AcademicChatContextTurn> CaptureRecentAcademicChatContext()
    {
        var currentScope = _chatScopeManager?.GetCurrent()?.Scope;
        string? account = null;
        try { account = _chatHistoryStore?.AccountId; }
        catch { account = null; }

        var turns = new List<AcademicChatContextTurn>();
        foreach (var turn in ChatTurns.Where(t => t.HistoryStatus == ChatHistoryTurnStatus.Completed &&
            (IsEligibleAcademicContextTurn(t) ||
             t.IsPublicWebAnswer ||
             (t.ScopeSnapshot is { } saved && currentScope is not null &&
                 (account is null || string.Equals(saved.AccountId, account, StringComparison.Ordinal)) &&
                 saved.ToQueryScope().IsCoverageSubsetOf(currentScope)))).TakeLast(6))
        {
            if (!string.IsNullOrWhiteSpace(turn.Question))
                turns.Add(new AcademicChatContextTurn("user", turn.Question, turn.StartedAtUtc));
            if (!string.IsNullOrWhiteSpace(turn.Answer))
                turns.Add(new AcademicChatContextTurn("assistant", turn.Answer, turn.CompletedAtUtc));
        }
        return turns;
    }

    private AcademicChatReferenceChip CreateAcademicReferenceChip(string itemId, string title) =>
        new(itemId, title, new RelayCommand(() => FocusAcademicItemRequested?.Invoke(itemId)));

    private void RestoreMentionedAcademicChips(IReadOnlyList<AcademicMentionChip> previousChips)
    {
        if (previousChips.Count == 0 || _mentionedAcademicItems.Count > 0) return;
        foreach (var chip in previousChips) _mentionedAcademicItems.Add(chip);
        NotifyAcademicChatCommands();
        RefreshLocalAiAvailability();
    }

    private async Task ImportToAcademicAsync()
    {
        if (!CanImportToAcademic || _localAiClient is null || _academicFeedback is null) return;
        var rawInput = AiQuestion.Trim();
        var model = SelectedAiModel ?? string.Empty;
        var attached = AttachedDocuments.ToArray();
        var capturedAttachments = attached.Select(item => item.Info).ToArray();
        var questionImages = attached.Where(item => AttachmentWorkspace.IsImageFormat(item.Info.Format)).ToArray();
        var capturedMentionChips = _mentionedAcademicItems.ToArray();
        var mentionedItems = ResolveMentionedItemsSnapshot();
        var recentTurns = CaptureRecentAcademicChatContext();
        var displayQuestion = rawInput.Length > 0
            ? $"[整理为学业事项] {rawInput}"
            : "整理为学业事项";
        if (mentionedItems.Count > 0 && rawInput.Length == 0 && questionImages.Length == 0)
            displayQuestion += "（关联：" + string.Join("、", mentionedItems.Select(i => "@" + (i.Value.DisplayTitle ?? i.Value.Title))) + "）";

        var isDirectCodexModel = !IsQwenProvider && model.Length > 0 && _directCodexClient is not null;
        var client = isDirectCodexModel ? _directCodexClient! : _localAiClient;
        var ensureRuntime = isDirectCodexModel ? null : _ensureAiRuntime;
        var reasoningEffort = CaptureAiReasoningEffort();
        var effort = AiEffortLabel;
        var capturedWorkspace = _attachmentWorkspace;

        AiQuestion = string.Empty;
        _failedAiDraft = string.Empty;
        OnPropertyChanged(nameof(HasRecoverableAiDraft));
        ClearMentionedAcademicItems();
        var detachedAttachments = DetachAttachmentsForSend();
        var attachmentsFinalized = false;

        var token = StartAiOperation(question: true);
        AiPendingQuestion = displayQuestion;
        PendingQuestionImages = questionImages;
        AiAnswer = string.Empty;
        AiCitations = string.Empty;
        AiEvidenceNotice = string.Empty;
        SetAiStage("正在解析为学业事项预览");
        AiLoadingDetail = "只生成待确认预览卡片，点击确认前不会改动日程。";

        try
        {
            if (!await BeginPendingChatTurnAsync(displayQuestion, includeInModelContext: false))
            {
                PreserveAiDraft(rawInput);
                RestoreMentionedAcademicChips(capturedMentionChips);
                RestoreDetachedAttachments(detachedAttachments);
                attachmentsFinalized = true;
                return;
            }
            token.ThrowIfCancellationRequested();
            await RunAcademicImportCoreAsync(rawInput, displayQuestion, capturedAttachments, mentionedItems,
                recentTurns, client, ensureRuntime, model, reasoningEffort, effort, capturedWorkspace, token,
                questionImages: questionImages);
            FinalizeDetachedAttachments(detachedAttachments);
            attachmentsFinalized = true;
        }
        catch (OperationCanceledException)
        {
            PreserveAiDraft(rawInput);
            RestoreMentionedAcademicChips(capturedMentionChips);
            RestoreDetachedAttachments(detachedAttachments);
            attachmentsFinalized = true;
            AiRuntimeStatus = "已取消整理，可恢复输入内容。";
            RecordAiFailure(displayQuestion, AiRuntimeStatus, cancelled: true);
        }
        catch (Exception error)
        {
            PreserveAiDraft(rawInput);
            RestoreMentionedAcademicChips(capturedMentionChips);
            RestoreDetachedAttachments(detachedAttachments);
            attachmentsFinalized = true;
            AiRuntimeStatus = error is LocalAiException or CliProxyRuntimeException
                ? error.Message
                : "未能完成事项解析，可恢复输入后重试。";
            AiEvidenceNotice = AiRuntimeStatus;
            RecordAiFailure(displayQuestion, AiRuntimeStatus, cancelled: false);
            SetWorkspaceNotice(AiRuntimeStatus);
        }
        finally
        {
            if (!attachmentsFinalized) FinalizeDetachedAttachments(detachedAttachments);
            await MarkPendingChatTurnInterruptedAsync();
            await ChatHistorySaveTask;
            FinishAiOperation();
            PendingQuestionImages = [];
        }
    }

    private async Task RunAcademicImportCoreAsync(
        string rawInput,
        string displayQuestion,
        IReadOnlyList<AttachmentDocumentInfo> capturedAttachments,
        IReadOnlyList<AcademicItem> mentionedItems,
        IReadOnlyList<AcademicChatContextTurn> recentTurns,
        ILocalAiClient client,
        Func<CancellationToken, Task>? ensureRuntime,
        string model,
        string? reasoningEffort,
        string effort,
        IAttachmentWorkspace? capturedWorkspace,
        CancellationToken token,
        IReadOnlyList<AiEvidence>? archiveEvidence = null,
        IReadOnlyList<AttachedDocumentViewModel>? questionImages = null)
    {
        var workflow = _academicFeedback ?? throw new InvalidOperationException("Academic workflow is not configured.");
        AiLoadingHeadline = "正在整理学业事项";
        SetAiStage("正在解析为学业事项预览");
        AiLoadingDetail = "只生成待确认预览卡片，点击确认前不会改动日程。";
        if (ensureRuntime is not null) await ensureRuntime(token);

        var attachedImageIds = capturedAttachments.Where(item => AttachmentWorkspace.IsImageFormat(item.Format))
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<HarnessImageAsset> imageAssets = [];
        try
        {
            if (attachedImageIds.Count > 0)
            {
                SetAiStage("正在读取附加图片");
                EnterAiLoadingStep("academic_images", AiLoadingStepKind.Media,
                    $"正在读取 {attachedImageIds.Count} 张附加图片…", $"已读取 {attachedImageIds.Count} 张附加图片");
                if (_prepareHarnessImages is null)
                    throw new LocalAiException("image_reader_unavailable", "图片读取器尚未就绪，附加图片未发送。");
                imageAssets = await _prepareHarnessImages(attachedImageIds.ToArray(), token);
                CompleteAiLoadingStep("academic_images");
            }

            IReadOnlyList<AiEvidence> attachmentEvidence = [];
            if (capturedAttachments.Count > 0 && capturedWorkspace is not null)
            {
                SetAiStage("正在读取附加文档内容");
                EnterAiLoadingStep("academic_docs", AiLoadingStepKind.Media,
                    "正在读取附加文档内容…", "已读取附加文档内容");
                attachmentEvidence = await ReadCapturedAttachmentEvidenceAsync(capturedAttachments, capturedWorkspace, token);
                CompleteAiLoadingStep("academic_docs");
            }
            // Group-chat messages an answer was built on, each with its own citation (group, time, sender).
            if (archiveEvidence is { Count: > 0 }) attachmentEvidence = [.. archiveEvidence, .. attachmentEvidence];

            var workspaceMemory = await Task.Run(ReadWorkspaceMemoryForQuestion, token);
            SetAiStage("正在整理学业事项预览卡片");
            EnterAiLoadingStep("academic_parse", AiLoadingStepKind.Arrange,
                "正在提取并生成待确认预览卡片…", "已生成学业事项预览卡片",
                "点击确认前不会改动日程");
            var parsed = await AcademicChatImportService.ParseAsync(
                client, model, reasoningEffort, rawInput, attachmentEvidence, imageAssets,
                mentionedItems, workspaceMemory, token, recentTurns);

            token.ThrowIfCancellationRequested();
            RecordAdditionalModelUsage(parsed.TokenUsage);

            var referencedChips = new ObservableCollection<AcademicChatReferenceChip>(
                mentionedItems.Select(item => CreateAcademicReferenceChip(item.Id, item.Value.DisplayTitle ?? item.Value.Title)));
            var proposalViewModels = new ObservableCollection<AcademicChatProposalViewModel>(
                parsed.Proposals.Select(p => new AcademicChatProposalViewModel(
                    p,
                    (proposal, targetDisposition) => workflow.ApplyChatImportProposalAsync(
                        proposal, targetDisposition, model, parsed.RawModelOutput, parsed.ContextSummary),
                    saved =>
                    {
                        var title = saved.Value.DisplayTitle ?? saved.Value.Title;
                        if (!referencedChips.Any(chip => chip.ItemId == saved.Id))
                            referencedChips.Add(CreateAcademicReferenceChip(saved.Id, title));
                    })));

            AiAnswer = parsed.Reply;
            AiEvidenceNotice = proposalViewModels.Count > 0
                ? $"对话随手录入 · 已生成 {proposalViewModels.Count} 张预览卡片（请核对后点击确认入账）"
                : "对话随手录入 · 未识别出需入账的学业事项";
            AiRuntimeStatus = "预览卡片已生成，确认后才会写入学业日程。";
            AddChatTurn(displayQuestion, $"{model} · {effort} · 事项录入", null, token,
                includeInModelContext: false, academicProposals: proposalViewModels,
                referencedAcademicItems: referencedChips, isAcademicChatContext: true, questionImages: questionImages);
        }
        finally
        {
            foreach (var image in imageAssets) image.Dispose();
        }
    }

    private const int MaximumArchiveImportSources = 40;
    private const int MaximumArchiveImportCharacters = 24_000;

    /// <summary>
    /// After "把群里说的……记下来" was answered from the group chats, turns the messages the answer was built on into
    /// preview cards, as the advanced option asks. The answer stays even when this step fails.
    /// </summary>
    private async Task RecordFromArchiveAnswerAsync(string question, IReadOnlyList<AiEvidence>? sources,
        IReadOnlyList<AcademicItem> mentionedItems, IReadOnlyList<AcademicChatContextTurn> recentTurns, ILocalAiClient client,
        Func<CancellationToken, Task>? ensureRuntime, string model, string? reasoningEffort, string effort,
        IAttachmentWorkspace? workspace, CancellationToken token)
    {
        var evidence = new List<AiEvidence>();
        var characters = 0;
        foreach (var source in sources ?? Array.Empty<AiEvidence>())
        {
            if (source.MessageId.StartsWith("attachment_", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(source.Text)) continue;
            if (evidence.Count == MaximumArchiveImportSources || characters + source.Text.Length > MaximumArchiveImportCharacters) break;
            evidence.Add(source);
            characters += source.Text.Length;
        }
        if (evidence.Count == 0)
        {
            AiRuntimeStatus += "\n回答没有引用群聊原文，未生成预览卡片。";
            return;
        }
        var displayQuestion = $"[整理为学业事项] {question}";
        try
        {
            if (!await BeginPendingChatTurnAsync(displayQuestion, includeInModelContext: false)) return;
            // The cards count their own model usage; the answer above already recorded its own.
            _answerTokenUsage = null;
            _answerModelRequests = 0;
            _answerUsageRequests = 0;
            await RunAcademicImportCoreAsync(question, displayQuestion, [], mentionedItems, recentTurns, client, ensureRuntime,
                model, reasoningEffort, effort, workspace, token, evidence);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            AiRuntimeStatus = (error is LocalAiException or CliProxyRuntimeException ? error.Message : "未能根据找到的原文生成预览卡片。") +
                " 上面的回答已保留。";
            SetWorkspaceNotice(AiRuntimeStatus);
        }
    }

    private void RecordAdditionalModelUsage(AiTokenUsage? usage)
    {
        _answerModelRequests++;
        if (usage is null) return;
        _answerUsageRequests++;
        if (_answerTokenUsage is null)
        {
            _answerTokenUsage = usage;
            return;
        }
        var prior = _answerTokenUsage;
        var cachedCount = prior.CachedInputReportedRequests + usage.CachedInputReportedRequests;
        _answerTokenUsage = new AiTokenUsage(
            checked(prior.InputTokens + usage.InputTokens),
            checked(prior.OutputTokens + usage.OutputTokens),
            checked(prior.TotalTokens + usage.TotalTokens))
        {
            CachedInputTokens = cachedCount == 0
                ? null
                : checked((prior.CachedInputTokens ?? 0) + (usage.CachedInputTokens ?? 0)),
            CachedInputReportedRequests = cachedCount
        };
    }

    private async Task AskMentionedItemsOnlyAsync(string question, IReadOnlyList<AcademicItem> mentionedItems,
        IReadOnlyList<AttachmentDocumentInfo> capturedAttachments, CancellationToken token)
    {
        var model = SelectedAiModel ?? string.Empty;
        var isDirectCodexModel = !IsQwenProvider && model.Length > 0 && _directCodexClient is not null;
        var client = isDirectCodexModel ? _directCodexClient! : _localAiClient!;
        var ensureRuntime = isDirectCodexModel ? null : _ensureAiRuntime;
        var reasoningEffort = CaptureAiReasoningEffort();
        var effort = AiEffortLabel;
        var version = _aiOperationVersion;

        if (ensureRuntime is not null) await ensureRuntime(token);
        var attachedImageIds = capturedAttachments.Where(item => AttachmentWorkspace.IsImageFormat(item.Format))
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<HarnessImageAsset> imageAssets = [];
        try
        {
            if (attachedImageIds.Count > 0 && _prepareHarnessImages is not null)
                imageAssets = await _prepareHarnessImages(attachedImageIds.ToArray(), token);
            IReadOnlyList<AiEvidence> attachmentEvidence = capturedAttachments.Count > 0 && _attachmentWorkspace is not null
                ? await ReadCapturedAttachmentEvidenceAsync(capturedAttachments, _attachmentWorkspace, token)
                : [];

            var evidence = new List<AiEvidence>
            {
                new("mentioned-items", AcademicChatImportService.BuildMentionContextBlock(mentionedItems), "用户 @ 提及的已有学业事项")
            };
            var seenIds = new HashSet<string>(evidence.Select(e => e.MessageId), StringComparer.Ordinal);
            foreach (var item in attachmentEvidence)
            {
                if (seenIds.Add(item.MessageId)) evidence.Add(item);
            }
            foreach (var img in imageAssets)
            {
                if (seenIds.Add(img.SourceEvidenceId))
                    evidence.Add(new AiEvidence(img.SourceEvidenceId, "用户附加的图片，请结合原图内容回答。", "用户附加图片"));
            }

            var effectiveClient = client is CodexCliAiClient codex && imageAssets.Count > 0
                ? codex.WithImages(imageAssets)
                : client;
            var workspaceMemory = await Task.Run(ReadWorkspaceMemoryForQuestion, token);
            var academicConversation = GetAcademicOnlyConversationContext();
            var request = new AiRequest(model, question, evidence)
            {
                ConversationTurns = academicConversation,
                ReasoningEffort = reasoningEffort,
                WorkspaceMemory = workspaceMemory,
                AcademicImages = imageAssets,
                MaximumOutputTokens = AiQuestionBudgetSettings.DefaultMaximumOutputTokens
            };
            AiLoadingHeadline = "正在结合提及事项回答";
            SetAiStage("正在结合 @ 提及的事项回答");
            EnterAiLoadingStep("mentioned_answer", AiLoadingStepKind.Memory,
                $"正在结合 @ 提及的 {mentionedItems.Count} 条学业事项组织回答…",
                $"已结合 @ 提及的 {mentionedItems.Count} 条事项完成回答");
            var progress = new Progress<AiStreamingProgress>(update =>
            {
                if (_disposed || !_aiBusy || version != _aiOperationVersion || token.IsCancellationRequested) return;
                if (update.HasContent)
                {
                    AiStreamingText = update.Text;
                    UpdateAiLoadingStep(detail: update.ReceivedCharacters > 0 ? $"已接收 {update.ReceivedCharacters:N0} 字符" : null);
                }
                else if (update.Stage is { Length: > 0 } stage)
                {
                    SetAiStage(stage);
                    UpdateAiLoadingStep(activeTitle: stage + "…");
                }
            });
            var response = effectiveClient is IStreamingLocalAiClient streaming
                ? await streaming.CompleteStreamingAsync(request, progress, token)
                : await effectiveClient.CompleteAsync(request, token);
            if (response.Status != AiCompletionStatus.Completed || string.IsNullOrWhiteSpace(response.Answer))
                throw new LocalAiException("incomplete", "回答未完整返回，可恢复问题后重试。");
            RecordAdditionalModelUsage(response.Usage);
            AiAnswer = response.Answer;
            AiEvidenceNotice = $"基于 @ 提及的 {mentionedItems.Count} 条学业事项回答（未读取额外 QQ 归档）。";
            AiRuntimeStatus = "回答已完成。";
            var referencedChips = new ObservableCollection<AcademicChatReferenceChip>(
                mentionedItems.Select(item => CreateAcademicReferenceChip(item.Id, item.Value.DisplayTitle ?? item.Value.Title)));
            AddChatTurn(question, $"{model} · {effort} · @事项问答", null, token,
                includeInModelContext: false, referencedAcademicItems: referencedChips, isAcademicChatContext: true);
        }
        finally
        {
            foreach (var image in imageAssets) image.Dispose();
        }
    }

    internal static string CreateClipboardImageTempPath()
    {
        var tempDir = Path.Combine(@"D:\QQ-AI-Assistant\Temp");
        Directory.CreateDirectory(tempDir);
        return Path.Combine(tempDir, $"clipboard-{Guid.NewGuid():N}.png");
    }
}
