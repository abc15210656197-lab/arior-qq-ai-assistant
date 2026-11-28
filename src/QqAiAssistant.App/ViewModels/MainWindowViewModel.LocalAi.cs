using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    /// <summary>Part of the whole-request budget kept for everything in a targeted request except the evidence.</summary>
    private const int TargetedRequestNonEvidenceReserveBytes = 256 * 1024;
    private ILocalAiClient? _localAiClient;
    private LocalAiEvidenceBuilder? _localAiEvidence;
    private FullReadAiService? _fullReadAiService;
    private Func<CancellationToken, Task>? _ensureAiRuntime;
    private Func<CancellationToken, Task<bool>>? _loginAiSubscription;
    private Func<string?>? _readWorkspaceMemory;
    private CancellationTokenSource? _aiOperation;
    private TaskCompletionSource? _activeQuestion;
    private bool _nextQuestionScopeChanged;
    private long _aiOperationVersion;
    private bool _aiBusy;
    /// <summary>A question sent from a quick-question button: it reads the selected range in full, without routing.</summary>
    private string? _fullReadQuestion;
    private string _aiQuestion = string.Empty;
    private string? _selectedAiModel;
    private string _aiAnswer = string.Empty;
    private string _aiEvidenceNotice = string.Empty;
    private string _aiCitations = string.Empty;
    private string _aiRuntimeStatus = "尚未连接模型；只查原文不消耗模型额度。";
    private string _failedAiDraft = string.Empty;
    private string _aiStreamingText = string.Empty;
    private string? _activeAppendScopeKey;
    private AiAppendSession? _activeAppendSession;

    public ObservableCollection<string> AiModels { get; } = [];
    public AsyncRelayCommand ConnectAiModelCommand { get; private set; } = null!;
    public AsyncRelayCommand LoginAiSubscriptionCommand { get; private set; } = null!;
    public AsyncRelayCommand AskAiCommand { get; private set; } = null!;
    public RelayCommand CancelAiCommand { get; private set; } = null!;
    public RelayCommand RestoreAiDraftCommand { get; private set; } = null!;
    public bool HasRecoverableAiDraft => !string.IsNullOrEmpty(_failedAiDraft);
    public bool IsAiAvailable => IsLive && _localAiClient is not null && _localAiEvidence is not null;
    public string AiReadModeLabel => _fullReadAiService is null ? "关键词检索" :
        _enableAutomaticChatRouting ? "自动选择阅读范围" : "全量阅读 · 不抽样";
    public bool CanAskAi => CanSubmitAiQuestion(AiQuestion);

    private bool CanSubmitAiQuestion(string question) => IsAiAvailable && !_disposed && !_historyDraining && !_aiBusy && !IsAttachmentBusy &&
        !IsFileLibraryBusy && !IsStorageManagementBusy && !IsSharedStorageBusy &&
        !string.IsNullOrWhiteSpace(question) && question.Trim().Length <= LocalAiEvidenceBuilder.MaximumQuestionCharacters &&
        (PublicWebEnabled ? HasAvailableAiModel
            : ((!HasAttachments && (IsCapabilityQuestion(question) || IsMediaReceiptQuestion(question))) ||
                  (_academicFeedback is not null && HasAvailableAiModel &&
                      (!HasAttachments || _attachmentWorkspace is not null) && RecognizesImportWording(_advancedOptions) &&
                      ChatQuestionRouting.IsExplicitAcademicImportIntent(question, HasMentionedAcademicItems, HasAttachments,
                          _mentionedAcademicItems.Select(chip => chip.Title).ToArray())) ||
                  ((!HasAttachments || (_attachmentWorkspace is not null && _fullReadAiService is not null)) &&
                      HasAvailableAiModel &&
                      (HasMentionedAcademicItems || _chatScopeManager?.GetCurrent() is not null ||
                       (_enableAutomaticChatRouting && (_fullReadAiService is not null || _directCodexFullRead is not null))))));
    private bool CanSubmitArchiveQuickQuestion(string question) => IsAiAvailable && !_disposed && !_historyDraining && !_aiBusy && !IsAttachmentBusy &&
        !IsFileLibraryBusy && !IsStorageManagementBusy && !IsSharedStorageBusy &&
        !string.IsNullOrWhiteSpace(question) && question.Trim().Length <= LocalAiEvidenceBuilder.MaximumQuestionCharacters &&
        !HasAttachments && HasAvailableAiModel && _chatScopeManager?.GetCurrent() is not null;

    private bool HasAvailableAiModel => !string.IsNullOrWhiteSpace(SelectedAiModel) && AiModels.Contains(SelectedAiModel);
    public string AiQuestion
    {
        get => _aiQuestion;
        set
        {
            if (!SetProperty(ref _aiQuestion, value ?? string.Empty)) return;
            // While a captured question is running this is a new draft, not a mutation of that request.
            if (!_aiBusy) InvalidateLocalAiAnswer();
            RefreshLocalAiAvailability();
        }
    }
    public string? SelectedAiModel
    {
        get => _selectedAiModel;
        set
        {
            if (!_aiBusy && SetProperty(ref _selectedAiModel, value))
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    _lastModelByProvider[_selectedAiProvider] = value;
                    if (_selectedAiProvider == CodexProvider && AiModels.Contains(value))
                        _preferredCodexModel = value;
                }
                InvalidateLocalAiAnswer(clearHistory: true);
                RefreshLocalAiAvailability();
            }
        }
    }
    public string AiAnswer { get => _aiAnswer; private set => SetProperty(ref _aiAnswer, value); }
    public string AiCitations { get => _aiCitations; private set => SetProperty(ref _aiCitations, value); }
    public string AiEvidenceNotice { get => _aiEvidenceNotice; private set => SetProperty(ref _aiEvidenceNotice, value); }
    public string AiRuntimeStatus { get => _aiRuntimeStatus; private set => SetProperty(ref _aiRuntimeStatus, value); }
    public string AiStreamingText { get => _aiStreamingText; private set => SetProperty(ref _aiStreamingText, value); }

    public void ConfigureWorkspaceMemory(Func<string?> readMemory) =>
        _readWorkspaceMemory = readMemory ?? throw new ArgumentNullException(nameof(readMemory));

    private void InitializeLocalAi(ILocalAiClient? client, LocalAiEvidenceBuilder? evidence,
        Func<CancellationToken, Task>? ensureRuntime, Func<CancellationToken, Task<bool>>? loginSubscription,
        FullReadAiService? fullReadAiService)
    {
        InitializeAcademicChat();
        InitializeKnowledgeChat();
        InitializeAttachments();
        _localAiClient = client;
        _localAiEvidence = evidence;
        _fullReadAiService = fullReadAiService;
        _ensureAiRuntime = ensureRuntime;
        _loginAiSubscription = loginSubscription;
        ConnectAiModelCommand = new AsyncRelayCommand(ConnectAiModelAsync, () => IsAiAvailable && !_aiBusy && !_disposed);
        LoginAiSubscriptionCommand = new AsyncRelayCommand(LoginAiSubscriptionAsync,
            () => IsAiAvailable && !IsQwenProvider && _loginAiSubscription is not null && !_aiBusy && !_disposed);
        AskAiCommand = new AsyncRelayCommand(AskAiAsync, () => CanAskAi);
        CancelAiCommand = new RelayCommand(() =>
        {
            _aiOperation?.Cancel();
            AiStreamingText = string.Empty;
            SetAiStage("已取消，正在收尾");
            EnterAiLoadingStep("cancel", AiLoadingStepKind.General, "已取消，正在收尾…", "已取消本次提问");
        }, () => _aiBusy);
        RestoreAiDraftCommand = new RelayCommand(() =>
        {
            if (_aiBusy || !string.IsNullOrEmpty(AiQuestion) || !HasRecoverableAiDraft) return;
            AiQuestion = _failedAiDraft;
            _failedAiDraft = string.Empty;
            OnPropertyChanged(nameof(HasRecoverableAiDraft));
            RefreshLocalAiAvailability();
        }, () => !_disposed && !_aiBusy && string.IsNullOrEmpty(AiQuestion) && HasRecoverableAiDraft);
    }

    private void RefreshLocalAiAvailability()
    {
        if (AskAiCommand is null) return;
        OnPropertyChanged(nameof(CanAskAi));
        AskAiCommand.NotifyCanExecuteChanged();
        ConnectAiModelCommand.NotifyCanExecuteChanged();
        LoginAiSubscriptionCommand.NotifyCanExecuteChanged();
        CancelAiCommand.NotifyCanExecuteChanged();
        RestoreAiDraftCommand?.NotifyCanExecuteChanged();
        ConfigureQwenKeyCommand?.NotifyCanExecuteChanged();
        RefreshMessagesCommand?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanChangeAiProvider));
        OnPropertyChanged(nameof(CanAuthorize));
        AuthorizeCommand.NotifyCanExecuteChanged();
        _saveAiBudgetPreferenceCommand?.NotifyCanExecuteChanged();
        NotifyAcademicChatCommands();
        NotifyKnowledgeChatCommands();
        RefreshChatProperties();
    }

    private CancellationToken StartAiOperation(bool question = false)
    {
        if (question)
        {
            ClearLastAiFailure();
            Volatile.Write(ref _activeQuestion, new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        ClearAiBudgetPreview();
        AiLoadingDetail = string.Empty;
        _aiOperation?.Dispose();
        _aiOperation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _aiOperationVersion++;
        _aiStopwatch = System.Diagnostics.Stopwatch.StartNew();
        _answerTokenUsage = null;
        _answerModelRequests = _answerUsageRequests = 0;
        AiStreamingText = string.Empty;
        ResetAiLoadingTrail(question ? "正在整理回答" : "正在处理", "正在准备本次请求");
        SetAiStage("准备中");
        var wasBusy = _aiBusy;
        _aiBusy = true;
        RefreshLocalAiAvailability();
        if (!wasBusy) OnPropertyChanged(nameof(IsAiBusy));
        return _aiOperation.Token;
    }

    private void FinishAiOperation()
    {
        _aiStopwatch?.Stop();
        AiStreamingText = string.Empty;
        ClearAiLoadingTrail();
        var wasBusy = _aiBusy;
        _aiBusy = false;
        _aiOperation?.Dispose();
        _aiOperation = null;
        if (_nextQuestionScopeChanged && !_disposed)
        {
            _nextQuestionScopeChanged = false;
            RevokeScope(preserveAnswer: true);
            ApplyAutomaticAuthorization();
            RefreshSearchAvailability();
        }
        Interlocked.Exchange(ref _activeQuestion, null)?.TrySetResult();
        AiPendingQuestion = string.Empty;
        ApplyAiProviderAfterOperation();
        RefreshLocalAiAvailability();
        if (wasBusy) OnPropertyChanged(nameof(IsAiBusy));
        NotifyLastAiFailureChanged();
        RefreshWorkspaceStatus();
    }

    internal async Task WaitForActiveQuestionAsync(CancellationToken token)
    {
        while (Volatile.Read(ref _activeQuestion) is { } question)
            await question.Task.WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

    internal bool HasActiveQuestion => Volatile.Read(ref _activeQuestion) is not null;

    internal void ReportCloseWhileAnswering() => SetWorkspaceNotice(
        HasActiveQuestion ? "当前对话仍在回答。可以等回答结束后再退出，也可以停止当前回答。" :
            "历史记录里还有对话正在回答。可以等回答结束后再退出，或切到那段对话停止回答。", isError: false);

    private Task ConnectAiModelAsync() => StartAiModelCatalogLoad();

    private async Task LoginAiSubscriptionAsync()
    {
        if (_loginAiSubscription is null || _disposed) return;
        var token = StartAiOperation();
        var succeeded = false;
        try
        {
            AiRuntimeStatus = "等待你本人完成 ChatGPT / Codex 设备授权。不要把设备码或凭据发到聊天。";
            var result = await _loginAiSubscription(token);
            token.ThrowIfCancellationRequested();
            succeeded = result;
            AiRuntimeStatus = succeeded ? "订阅授权已完成，正在读取模型。" : "未完成订阅授权；本地查询仍可用。";
        }
        catch (OperationCanceledException) { succeeded = false; AiRuntimeStatus = "订阅登录已取消。"; }
        catch (Exception) { succeeded = false; AiRuntimeStatus = "订阅授权未完成，请检查网络或稍后重试；没有创建付费 API Key。"; SetWorkspaceNotice(AiRuntimeStatus); }
        finally { FinishAiOperation(); }
        if (succeeded && !_disposed) await ConnectAiModelAsync();
    }

    private async Task AskAiAsync()
    {
        if (!CanAskAi || _localAiClient is null || _localAiEvidence is null || _liveSession is null) return;
        var question = AiQuestion.Trim();
        var quickFullRead = string.Equals(Interlocked.Exchange(ref _fullReadQuestion, null), question, StringComparison.Ordinal);
        var capabilitiesOnly = !HasAttachments && IsCapabilityQuestion(question);
        var mediaReceiptOnly = !HasAttachments && IsMediaReceiptQuestion(question);
        var localOnly = capabilitiesOnly || mediaReceiptOnly;
        var hasModelRouter = _enableAutomaticChatRouting && (_fullReadAiService is not null || _directCodexFullRead is not null);
        var mentionedTitlesForRouting = _mentionedAcademicItems.Select(chip => chip.Title).ToArray();
        // When automatic model routing is active, only explicit quick-action buttons bypass the LLM router;
        // keyword/regex import detection is kept solely as fallback when model routing is disabled.
        var earlyAcademicImport = !localOnly && !hasModelRouter && _academicFeedback is not null &&
            RecognizesImportWording(_advancedOptions) &&
            ChatQuestionRouting.IsExplicitAcademicImportIntent(question, HasMentionedAcademicItems, HasAttachments, mentionedTitlesForRouting);
        var onDemandPublicWeb = PublicWebEnabled &&
            (hasModelRouter || earlyAcademicImport || HasMentionedAcademicItems);
        if (PublicWebEnabled && !onDemandPublicWeb)
        {
            var direct = !IsQwenProvider ? _directCodexClient : null;
            await AskPublicWebAsync(question, SelectedAiModel!, direct ?? _localAiClient,
                direct is null ? _ensureAiRuntime : null);
            return;
        }
        if (!localOnly)
        {
            var hadScope = _chatScopeManager!.GetCurrent() is not null;
            PrepareQuestionRange();
            if (!CanAskAi) ReconfirmMovedQuestionRange(hadScope);
        }
        if (!CanAskAi) return;
        var model = SelectedAiModel ?? string.Empty;
        // The advanced options decide whether chat recognizes recording requests, whether it follows the model's
        // judgement that a question is one, and whether "把群里说的……记下来" looks the content up first.
        var chatOptions = ReadChatAdvancedOptions();
        var attachedViewModels = AttachedDocuments.ToArray();
        var capturedAttachments = attachedViewModels.Select(item => item.Info).ToArray();
        var questionImages = attachedViewModels.Where(item => AttachmentWorkspace.IsImageFormat(item.Info.Format)).ToArray();
        var capturedMentionChips = _mentionedAcademicItems.ToArray();
        var mentionedItems = ResolveMentionedItemsSnapshot();
        var recentAcademicTurns = CaptureRecentAcademicChatContext();
        var explicitAcademicImport = !localOnly && !hasModelRouter && _academicFeedback is not null &&
            RecognizesImportWording(chatOptions) &&
            ChatQuestionRouting.IsExplicitAcademicImportIntent(question, mentionedItems.Count > 0, capturedAttachments.Length > 0,
                mentionedItems.Select(item => item.Value.DisplayTitle ?? item.Value.Title).ToArray());
        var archiveAcademicImport = !localOnly && !explicitAcademicImport && _academicFeedback is not null &&
            _chatScopeManager?.GetCurrent() is not null &&
            RecordsFromArchive(chatOptions) && ChatQuestionRouting.IsArchiveAcademicImportIntent(question);
        var importClient = !IsQwenProvider && model.Length > 0 && _directCodexClient is not null ? _directCodexClient : _localAiClient;
        var importEnsureRuntime = !IsQwenProvider && model.Length > 0 && _directCodexClient is not null ? null : _ensureAiRuntime;
        ObservableCollection<AcademicChatReferenceChip>? BuildReferencedAcademicChips() =>
            mentionedItems.Count == 0
                ? null
                : new ObservableCollection<AcademicChatReferenceChip>(
                    mentionedItems.Select(item => CreateAcademicReferenceChip(item.Id, item.Value.DisplayTitle ?? item.Value.Title)));
        var selectedPdfs = capturedAttachments.Where(item => item.Format == "pdf").ToArray();
        // Images and files are read only from the selected conversations that give them to the model (sidebar icon).
        var mediaGroupIds = SelectedMediaGroupIds;
        // 全部附上 conversations are attached with the question; 按需读取 ones are offered through material tools.
        var attachAllGroupIds = SelectedAttachAllGroupIds;
        var onDemandGroupIds = mediaGroupIds.Except(attachAllGroupIds, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var includeScopedImages = mediaGroupIds.Count > 0;
        var includeScopedFiles = includeScopedImages;
        var evidenceReview = EvidenceReviewEnabled;
        var questionAfterMaterial = QuestionAfterMaterials;
        var selectedAttachmentIds = capturedAttachments.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mediaScope = new ChatHistoryMediaScope(selectedAttachmentIds.ToArray(), includeScopedImages, includeScopedFiles)
        {
            // Which conversations' images and files this answer could use; written only when there were some.
            MediaGroupIds = mediaGroupIds.Count > 0 ? mediaGroupIds.Order(StringComparer.Ordinal).ToArray() : null
        };
        // Every Codex model is answered by the installed Codex CLI; its catalog is the model list.
        var isDirectCodexModel = !IsQwenProvider && model.Length > 0 &&
            _directCodexClient is not null && _directCodexFullRead is not null;
        var attachedImageIds = capturedAttachments.Where(item => AttachmentWorkspace.IsImageFormat(item.Format))
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var usesMedia = includeScopedImages || includeScopedFiles || selectedPdfs.Length > 0 || attachedImageIds.Count > 0;
        var useDirectCodex = isDirectCodexModel && (!usesMedia || _directCodexClient is CodexCliAiClient);
        // Consume the accepted draft before creating its token: the public setter invalidates old requests.
        AiQuestion = string.Empty;
        ClearMentionedAcademicItems();
        var detachedAttachments = DetachAttachmentsForSend();
        var attachmentsHandled = false;
        _failedAiDraft = string.Empty;
        OnPropertyChanged(nameof(HasRecoverableAiDraft));
        var client = useDirectCodex ? _directCodexClient! : _localAiClient;
        var fullReadService = useDirectCodex ? _directCodexFullRead : _fullReadAiService;
        var ensureRuntime = useDirectCodex ? null : _ensureAiRuntime;
        var reasoningEffort = model.Length == 0 ? null : CaptureAiReasoningEffort();
        var effort = AiEffortLabel;
        var recipient = AiRecipient;
        var questionBudgetSettings = IsAiBudgetConfigured ? CaptureAiBudgetSettings() : null;
        var baseClient = client;
        var baseFullReadService = fullReadService;
        var allowPublicWebRoute = onDemandPublicWeb && capturedAttachments.Length == 0 &&
            !explicitAcademicImport && !archiveAcademicImport;
        // Pure LLM semantic routing: when automatic routing is enabled, every natural-language prompt
        // (with or without selected chats, @ mentions, or attachments) goes through the lightweight router first;
        // only explicit quick-action buttons (quickFullRead / ImportToAcademicCommand) bypass the router.
        var autoRoute = !localOnly && !quickFullRead && _enableAutomaticChatRouting &&
            fullReadService is not null &&
            (allowPublicWebRoute || !usesMedia || client is not IHarnessQuestionLifecycle || capturedAttachments.Length > 0);
        var capturedAttachmentWorkspace = _attachmentWorkspace;
        var token = StartAiOperation(question: true);
        var questionStartedUtc = DateTimeOffset.UtcNow;
        AiPendingQuestion = question;
        PendingQuestionImages = questionImages;
        var operationVersion = _aiOperationVersion;
        AiAnswer = string.Empty;
        AiCitations = string.Empty;
        IHarnessQuestionSession? harnessQuestion = null;
        IReadOnlyList<HarnessImageAsset> imageAssets = [];
        CodexCliAiClient? directImageClient = null;
        CodexCliScopedMedia? scopedMedia = null;
        CodexCliMaterialSession? codexMaterials = null;
        IReadOnlyList<AiConversationTurn>? harnessConversation = null;
        AiQuestionBudgetLedger? routingBudget = null;
        var route = ChatQuestionRoute.Full;
        IReadOnlyList<string>? searchTerms = null;
        DateTimeOffset? fullReadStartedUtc = null;
        string? fullReadScopeTitle = null;
        string? fullReadScopeSummary = null;
        var fullReadMessageCount = 0;
        var fullReadBatchCount = 0;
        var fullReadTriggerReason = "对话全量总结";
        var fullReadRecorded = false;
        long routingMs = 0;
        var ranAutoRoute = false;
        long archiveSyncMs = 0;
        var ranArchiveSync = false;
        var reusedRecentSync = false;
        CancellationTokenSource? routingArchiveCancellation = null;
        Task<ArchiveRangeReadiness>? routingArchiveCheck = null;
        long routingArchiveVersion = 0;
        long mediaPrepMs = 0;
        long planningMs = 0;
        try
        {
            var capturedScope = _chatScopeManager!.GetCurrent();
            var unscopedAutoRoute = !localOnly && !explicitAcademicImport && capturedScope is null && autoRoute;
            var mentionedOnly = !localOnly && !explicitAcademicImport && !unscopedAutoRoute &&
                capturedScope is null && mentionedItems.Count > 0;
            if (!localOnly && !mentionedOnly && !explicitAcademicImport && !unscopedAutoRoute && capturedScope is null)
                throw new NoActiveScopeException();
            token.ThrowIfCancellationRequested();
            if (!localOnly && !mentionedOnly && !explicitAcademicImport && !unscopedAutoRoute)
                _chatScopeManager!.GetActive(capturedScope!.Generation);
            if (!await BeginPendingChatTurnAsync(question, capturedScope?.Scope,
                includeInModelContext: !mentionedOnly && !explicitAcademicImport && !unscopedAutoRoute))
            {
                PreserveAiDraft(question);
                RestoreMentionedAcademicChips(capturedMentionChips);
                RestoreDetachedAttachments(detachedAttachments);
                attachmentsHandled = true;
                return;
            }
            token.ThrowIfCancellationRequested();
            if (capabilitiesOnly)
            {
                await AnswerCapabilitiesAsync(question, token);
                return;
            }
            if (mediaReceiptOnly)
            {
                AnswerMediaReceipt(question, token);
                return;
            }
            if (explicitAcademicImport)
            {
                await RunAcademicImportCoreAsync(question, question, capturedAttachments, mentionedItems,
                    recentAcademicTurns, importClient, importEnsureRuntime, model, reasoningEffort, effort,
                    capturedAttachmentWorkspace, token, questionImages: questionImages, sourceScope: capturedScope?.Scope);
                return;
            }
            if (mentionedOnly)
            {
                await AskMentionedItemsOnlyAsync(question, mentionedItems, capturedAttachments, token, questionImages);
                return;
            }
            var generation = capturedScope?.Generation ?? Guid.Empty;
            // Read once, before routing: a direct answer is final and must follow the profile and confirmed context.
            var workspaceMemory = await Task.Run(ReadWorkspaceMemoryForQuestion, token);
            var mentionedSourceDetails = mentionedItems.Count > 0
                ? await Task.Run(() => ResolveMentionedSourceDetails(mentionedItems, capturedScope?.Scope), token)
                : new Dictionary<string, Services.AcademicWorkflow.MentionedSourceDetail>(StringComparer.Ordinal);
            var mentionContext = Services.AcademicWorkflow.AcademicChatImportService.BuildMentionContextBlock(mentionedItems, mentionedSourceDetails, capturedScope?.Scope);
            var dynamicContextMemory = capturedScope is null
                ? null
                : await Task.Run(() => _academicFeedback?.ReadDynamicMemoryPrompt(capturedScope.Scope, question), token);
            if (mentionContext.Length > 0)
                dynamicContextMemory = string.IsNullOrWhiteSpace(dynamicContextMemory)
                    ? mentionContext
                    : mentionContext + "\n\n" + dynamicContextMemory;
            dynamicContextMemory = ClampDynamicMemoryForRequest(dynamicContextMemory);
            if (!string.IsNullOrWhiteSpace(workspaceMemory) || !string.IsNullOrWhiteSpace(dynamicContextMemory))
            {
                var memoryNote = (!string.IsNullOrWhiteSpace(workspaceMemory), !string.IsNullOrWhiteSpace(dynamicContextMemory)) switch
                {
                    (true, true) => "已载入个人资料与群聊知识背景",
                    (true, false) => "已载入个人资料与回答偏好",
                    _ => "已载入相关群聊知识与提及背景"
                };
                EnterAiLoadingStep("memory", AiLoadingStepKind.Memory, memoryNote, memoryNote);
                CompleteAiLoadingStep("memory", memoryNote, elapsedOverride: TimeSpan.Zero);
            }
            if (!unscopedAutoRoute) _chatScopeManager!.GetActive(generation);
            if (autoRoute)
            {
                // The router answers "explain point 2" itself, so it gets the same history as any other request;
                // two turns within 6 KiB left it without any long answer to explain.
                var context = capturedScope is null
                    ? GetCurrentChatConversationContext()
                    : GetRoutingConversationContext(capturedScope.Scope, selectedAttachmentIds,
                        mediaScope.QqImages, mediaScope.QqFiles, allowPublicWebRoute);
                var routeNotes = new List<string>();
                if (capturedScope is null)
                    routeNotes.Add("【当前界面状态】左侧尚未勾选任何 QQ 会话。");
                if (capturedAttachments.Length > 0)
                {
                    var imgCount = attachedImageIds.Count;
                    var fileCount = capturedAttachments.Length - imgCount;
                    routeNotes.Add($"【当前附带材料】用户本轮附加了 {imgCount} 张图片、{fileCount} 个文件（路由阶段未提供附件内容；严禁返回 direct 或 web，若用于新增/修改学业事项请返回 academic_import，若用于看图/看文件普通问答请返回 full）。");
                }
                var urlTurns = capturedScope is null ? GetCurrentEligibleHistoryTurns() :
                    GetEligibleScopedHistoryTurns(capturedScope.Scope, selectedAttachmentIds, mediaScope.QqImages,
                        mediaScope.QqFiles, includeWeb: true, mediaGroupIds);
                if (allowPublicWebRoute && BuildRecentPublicUrlsNote(urlTurns, accountId: null) is { Length: > 0 } recentUrlsNote)
                    routeNotes.Add(recentUrlsNote);
                if (!string.IsNullOrWhiteSpace(dynamicContextMemory))
                    routeNotes.Add(dynamicContextMemory);
                var routeDynamicContext = routeNotes.Count == 0
                    ? null
                    : ClampDynamicMemoryForRequest(string.Join("\n\n", routeNotes));
                // Resolve dedicated semantic-routing model & effort (default: gpt-6.1-terra with thinking off,
                // configurable per role in Settings for future multi-provider / API setups).
                var useRoleOverrideClient = client is not IHarnessQuestionLifecycle ||
                    _chatRoutingModelSetting.Provider != AiRoleModelSetting.FollowProvider;
                var resolvedRoute = useRoleOverrideClient
                    ? ResolveChatRoleTarget(_chatRoutingModelSetting, client, model, reasoningEffort, isRouting: true)
                    : (Client: client, ModelId: model, ReasoningEffort: reasoningEffort, EffortLabel: effort, IsApiProvider: IsQwenProvider);
                var routingClient = resolvedRoute.Client;
                var routingModel = resolvedRoute.ModelId;
                var routingEffort = resolvedRoute.ReasoningEffort;
                var routeRequest = new AiRequest(routingModel, question, [])
                {
                    IsChatRouting = true, AllowPublicWebRoute = allowPublicWebRoute, ReasoningEffort = routingEffort,
                    MaximumOutputTokens = questionBudgetSettings?.MaximumOutputTokens ?? AiQuestionBudgetSettings.DefaultMaximumOutputTokens,
                    ConversationTurns = context, WorkspaceMemory = workspaceMemory, DynamicContextMemory = routeDynamicContext
                };
                SetAiStage("判断需要哪些材料");
                AiLoadingDetail = "正在根据问题语义选择处理方式，尚未读取新的群聊原文。";
                EnterAiLoadingStep("route", AiLoadingStepKind.Route, "正在根据问题语义分流…", "已完成语义分流", "尚未读取新的群聊原文");
                if (routingClient is IHarnessQuestionLifecycle routingLifecycle)
                {
                    if (ensureRuntime is not null) await ensureRuntime(token);
                    harnessQuestion = await routingLifecycle.BeginQuestionAsync(new(
                        unscopedAutoRoute ? Guid.NewGuid() : generation, routingModel, routingEffort,
                        questionBudgetSettings?.TokenLimit ?? AiQuestionBudgetSettings.DefaultTokenLimit,
                        CurrentChatSessionId), token);
                    routingClient = harnessQuestion;
                    client = harnessQuestion;
                    fullReadService = fullReadService!.WithClient(harnessQuestion);
                }
                else
                {
                    var sizingClient = routingClient;
                    routingBudget = new(questionBudgetSettings ?? new(), request => sizingClient is ILocalAiRequestInputSizer sizer
                        ? sizer.GetInputUtf8ByteUpperBound(request) : LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request));
                }
                var routingSw = System.Diagnostics.Stopwatch.StartNew();
                var routingTask = CompleteChatRouteRequestAsync(routingClient, routeRequest, routingBudget,
                    unscopedAutoRoute ? null : generation, token);
                if (!routingTask.IsCompleted && capturedScope is not null && SyncBeforeAsk &&
                    _liveSession is IArchiveReadinessSession readiness && IsCurrentGeneration(generation))
                {
                    routingArchiveCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                    routingArchiveVersion = _readinessVersion;
                    routingArchiveCheck = CheckQuestionHistoryAsync(readiness, capturedScope.Scope,
                        routingArchiveCancellation.Token, retryFromCheckpoint: false, reportSyncStatus: false);
                    AiLoadingDetail = "正在根据问题语义选择处理方式，同时在本机补查所选归档。";
                    UpdateAiLoadingStep(detail: "同时在本机补查所选归档");
                }
                var routingResponse = await routingTask;
                routingSw.Stop();
                ranAutoRoute = true;
                routingMs = routingSw.ElapsedMilliseconds;
                DiagnosticEvents.Record(DiagnosticOperation.AskAiRouting, DiagnosticOutcome.Succeeded,
                    milliseconds: routingMs, tokens: routingResponse.Usage?.TotalTokens ?? 0);
                var decision = ChatQuestionRouting.Parse(routingResponse, allowWeb: allowPublicWebRoute);
                route = decision.Route;
                searchTerms = decision.SearchTerms;
                // Never answer without inspecting attached images/files even if the router returns direct.
                if (route == ChatQuestionRoute.Direct && capturedAttachments.Length > 0)
                    route = ChatQuestionRoute.Full;
                // Only the full-range path reads QQ images and files; a targeted search would silently drop them.
                if (route == ChatQuestionRoute.Search && usesMedia) route = ChatQuestionRoute.Full;
                // Recording what the group chats said needs them read first; the preview cards follow the answer.
                if (archiveAcademicImport && route is ChatQuestionRoute.AcademicImport or ChatQuestionRoute.Direct or ChatQuestionRoute.Web or ChatQuestionRoute.Remember)
                    route = ChatQuestionRoute.Full;
                if (route == ChatQuestionRoute.Web)
                {
                    routingArchiveCancellation?.Cancel();
                    CompleteAiLoadingStep("route", "已确定路径：按需联网检索公开网页",
                        elapsedOverride: TimeSpan.FromMilliseconds(routingMs));
                    AiTokenUsage? routingHarnessUsage = null;
                    var routingHarnessRequests = 0;
                    var routingHarnessUsageRequests = 0;
                    if (harnessQuestion is not null)
                    {
                        var status = harnessQuestion.BudgetStatus;
                        routingHarnessUsage = status.ActualUsage;
                        routingHarnessRequests = status.StartedRequests;
                        routingHarnessUsageRequests = status.UsageReportedRequests;
                        try { await harnessQuestion.DisposeAsync(); }
                        catch { SetWorkspaceNotice("本次路由会话的结束清理未能确认。"); }
                        harnessQuestion = null;
                    }
                    var webClient = !IsQwenProvider && _directCodexClient is not null ? _directCodexClient : baseClient;
                    var webEnsureRuntime = !IsQwenProvider && _directCodexClient is not null ? null : ensureRuntime;
                    var (webSession, _) = await ExecuteIsolatedPublicWebCoreAsync(question, model, webClient, webEnsureRuntime,
                        reasoningEffort, effort, questionBudgetSettings ?? new(), operationVersion, token,
                        routedOnDemand: true, existingBudget: routingBudget,
                        priorUsage: routingHarnessUsage, priorRequests: routingHarnessRequests,
                        priorUsageRequests: routingHarnessUsageRequests,
                        resolvedWebQuestion: decision.WebQuery, allowScopedHistory: mentionedItems.Count == 0);
                    harnessQuestion = webSession;
                    DiagnosticEvents.Record(DiagnosticOperation.AskAi, DiagnosticOutcome.Succeeded,
                        milliseconds: _aiStopwatch?.ElapsedMilliseconds ?? 0, tokens: _answerTokenUsage?.TotalTokens ?? 0);
                    return;
                }
                if (route == ChatQuestionRoute.AcademicImport)
                {
                    if (_academicFeedback is not null && FollowsImportRoute(chatOptions))
                    {
                        routingArchiveCancellation?.Cancel();
                        CompleteAiLoadingStep("route", "已确定路径：整理为学业事项预览卡片",
                            elapsedOverride: TimeSpan.FromMilliseconds(routingMs));
                        CaptureRoutingUsage(routingBudget);
                        CaptureHarnessUsage(harnessQuestion);
                        if (harnessQuestion is not null)
                        {
                            try { await harnessQuestion.DisposeAsync(); }
                            catch { SetWorkspaceNotice("本次路由会话的结束清理未能确认。"); }
                            harnessQuestion = null;
                        }
                        await RunAcademicImportCoreAsync(question, question, capturedAttachments, mentionedItems,
                            recentAcademicTurns, importClient, importEnsureRuntime, model, reasoningEffort, effort,
                            capturedAttachmentWorkspace, token, questionImages: questionImages, sourceScope: capturedScope?.Scope);
                        return;
                    }
                    if (unscopedAutoRoute)
                    {
                        CompleteAiLoadingStep("route", "学业日程模块尚未就绪",
                            elapsedOverride: TimeSpan.FromMilliseconds(routingMs));
                        AiAnswer = "当前窗口未启用学业日程录入功能，无法直接生成日程预览卡片。";
                        AiEvidenceNotice = "未发送至联网检索。";
                        AiRuntimeStatus = "学业日程录入尚未就绪。";
                        CaptureRoutingUsage(routingBudget);
                        CaptureHarnessUsage(harnessQuestion);
                        AddChatTurn(question, $"{model} · {effort} · 提示", null, token, includeInModelContext: false);
                        return;
                    }
                    route = ChatQuestionRoute.Full;
                }
                if (route == ChatQuestionRoute.Remember)
                {
                    if (_academicFeedback is not null)
                    {
                        routingArchiveCancellation?.Cancel();
                        CompleteAiLoadingStep("route", "已确定路径：生成记忆预览卡片",
                            elapsedOverride: TimeSpan.FromMilliseconds(routingMs));
                        CaptureRoutingUsage(routingBudget);
                        CaptureHarnessUsage(harnessQuestion);
                        if (harnessQuestion is not null)
                        {
                            try { await harnessQuestion.DisposeAsync(); }
                            catch { SetWorkspaceNotice("本次路由会话的结束清理未能确认。"); }
                            harnessQuestion = null;
                        }
                        AnswerRememberRequest(
                            question,
                            string.IsNullOrWhiteSpace(decision.MemoryFact) ? question : decision.MemoryFact,
                            capturedScope?.Scope,
                            token,
                            decision.MemoryKind,
                            decision.MemoryKey,
                            decision.MemoryScope,
                            routedByModel: true,
                            modelLabel: $"{model} · {effort} · 记忆预览");
                        return;
                    }
                    if (unscopedAutoRoute)
                    {
                        CompleteAiLoadingStep("route", "记忆模块尚未就绪",
                            elapsedOverride: TimeSpan.FromMilliseconds(routingMs));
                        AiAnswer = "当前窗口未启用记忆保存功能，无法生成记忆预览卡片。";
                        AiEvidenceNotice = "未发送至联网检索。";
                        AiRuntimeStatus = "记忆保存功能尚未就绪。";
                        CaptureRoutingUsage(routingBudget);
                        CaptureHarnessUsage(harnessQuestion);
                        AddChatTurn(question, $"{model} · {effort} · 提示", null, token, includeInModelContext: false);
                        return;
                    }
                    route = ChatQuestionRoute.Full;
                }
                if (route == ChatQuestionRoute.Direct)
                {
                    routingArchiveCancellation?.Cancel();
                    CompleteAiLoadingStep("route", "已确定路径：直接回答",
                        elapsedOverride: TimeSpan.FromMilliseconds(routingMs));
                    AiAnswer = decision.Answer!;
                    AiEvidenceNotice = unscopedAutoRoute
                        ? "直接回答 · 本轮未读取 QQ 归档，也未联网检索。"
                        : "直接回答 · 本轮未读取新的 QQ 归档和附件。";
                    AiRuntimeStatus = "已直接回答。";
                    CaptureRoutingUsage(routingBudget);
                    CaptureHarnessUsage(harnessQuestion);
                    var directSources = mentionedItems.Count > 0
                        ? BuildMentionedItemEvidence(mentionedItems, mentionedSourceDetails, capturedScope?.Scope)
                        : null;
                    AddChatTurn(question, $"{model} · {effort} · 直接回答",
                        unscopedAutoRoute ? null : generation, token,
                        sources: directSources,
                        includeInModelContext: !unscopedAutoRoute,
                        isAcademicChatContext: unscopedAutoRoute,
                        mediaScope: unscopedAutoRoute ? null : mediaScope,
                        mediaReceipt: unscopedAutoRoute ? null : CaptureMediaReceipt(harnessQuestion, imageAssets, mediaScope),
                        referencedAcademicItems: BuildReferencedAcademicChips());
                    return;
                }
                // Pure LLM decision returned Full/Search while no QQ chat is selected:
                // if the user attached images/files or @-mentioned items, answer directly from those;
                // otherwise tell the user to pick QQ chats on the left rather than misrouting to public web.
                if (unscopedAutoRoute)
                {
                    if (mentionedItems.Count > 0 || capturedAttachments.Length > 0)
                    {
                        CompleteAiLoadingStep("route", "已确定路径：结合所附材料与提及事项回答",
                            elapsedOverride: TimeSpan.FromMilliseconds(routingMs));
                        CaptureRoutingUsage(routingBudget);
                        CaptureHarnessUsage(harnessQuestion);
                        if (harnessQuestion is not null)
                        {
                            try { await harnessQuestion.DisposeAsync(); }
                            catch { SetWorkspaceNotice("本次路由会话的结束清理未能确认。"); }
                            harnessQuestion = null;
                        }
                        await AskMentionedItemsOnlyAsync(question, mentionedItems, capturedAttachments, token, questionImages);
                        return;
                    }
                    CompleteAiLoadingStep("route", "需要查阅本地 QQ 群聊归档",
                        elapsedOverride: TimeSpan.FromMilliseconds(routingMs));
                    AiAnswer = "这个问题需要查阅本地 QQ 群聊归档。当前尚未勾选任何会话，请先在左侧选择要查阅的群聊或联系人及时间范围，再发送一次。";
                    AiEvidenceNotice = "未选择本地会话，未发送至联网检索。";
                    AiRuntimeStatus = "请先选择本地会话后再提问。";
                    CaptureRoutingUsage(routingBudget);
                    CaptureHarnessUsage(harnessQuestion);
                    AddChatTurn(question, $"{model} · {effort} · 需选择会话", null, token, includeInModelContext: false);
                    return;
                }
                if (harnessQuestion is not null && usesMedia)
                {
                    // Reopen a media-equipped harness session when full-range reading needs QQ images/files.
                    try { await harnessQuestion.DisposeAsync(); }
                    catch { SetWorkspaceNotice("本次路由会话的结束清理未能确认。"); }
                    harnessQuestion = null;
                    client = baseClient;
                    fullReadService = baseFullReadService;
                }
                AiLoadingDetail = route == ChatQuestionRoute.Search ? "路径 · 定向查找" : "阅读所选范围内的全部已归档文本";
                CompleteAiLoadingStep("route",
                    route == ChatQuestionRoute.Search ? "已确定路径：定向查找相关原文" : "已确定路径：全量通读所选范围",
                    elapsedOverride: TimeSpan.FromMilliseconds(routingMs));
            }
            else AiLoadingDetail = fullReadService is null ? "路径 · 定向查找" : "阅读所选范围内的全部已归档文本";
            var archiveSyncSw = System.Diagnostics.Stopwatch.StartNew();
            var initialArchiveCheck = SyncBeforeAsk && routingArchiveVersion == _readinessVersion ? routingArchiveCheck : null;
            if (initialArchiveCheck is null) routingArchiveCancellation?.Cancel();
            if (!await EnsureArchiveReadyForQuestionAsync(token, generation, initialArchiveCheck))
            {
                PreserveAiDraft(question);
                RestoreMentionedAcademicChips(capturedMentionChips);
                return;
            }
            archiveSyncSw.Stop();
            archiveSyncMs = archiveSyncSw.ElapsedMilliseconds;
            ranArchiveSync = SyncBeforeAsk;
            reusedRecentSync = LastQuestionSyncReusedRecent;
            if (ranArchiveSync)
                DiagnosticEvents.Record(DiagnosticOperation.AskAiArchiveSync, DiagnosticOutcome.Succeeded,
                    milliseconds: archiveSyncMs, count: reusedRecentSync ? 1 : 0);
            token.ThrowIfCancellationRequested();
            _chatScopeManager!.GetActive(generation);
            SetAiStage(QuestionUsedArchivedOnly ? "使用已有归档 · 准备回答" : "准备材料");
            if (attachedImageIds.Count > 0)
            {
                var attachImageSw = System.Diagnostics.Stopwatch.StartNew();
                SetAiStage("准备附加图片");
                EnterAiLoadingStep("attach_images", AiLoadingStepKind.Media,
                    $"正在读取 {attachedImageIds.Count} 张附加图片…", $"已读取 {attachedImageIds.Count} 张附加图片");
                if (_prepareHarnessImages is null)
                    throw new LocalAiException("image_reader_unavailable", "图片读取器尚未就绪，附加图片未发送。");
                imageAssets = await _prepareHarnessImages(attachedImageIds.ToArray(), token);
                if (imageAssets.Count != attachedImageIds.Count || !attachedImageIds.SetEquals(imageAssets.Select(image => image.Id)))
                    throw new LocalAiException("image_reader_unavailable", "附加图片未能全部读取，本次问题未发送。");
                attachImageSw.Stop();
                mediaPrepMs += attachImageSw.ElapsedMilliseconds;
                CompleteAiLoadingStep("attach_images", $"已读取 {imageAssets.Count} 张附加图片",
                    elapsedOverride: attachImageSw.Elapsed);
            }
            if (client is IHarnessQuestionLifecycle lifecycle)
            {
                if (ensureRuntime is not null) await ensureRuntime(token);
                if (isDirectCodexModel)
                {
                    // Startup only loaded the direct CLI catalog. The native media tools have a separate catalog.
                    var proxyModels = await ReadProviderModelsAsync(client, token);
                    if (!proxyModels.Any(item => item.Id == model))
                        throw new LocalAiException("model_not_listed", "当前订阅代理未提供所选模型的图片和文件工具。");
                }
                var scopedImages = includeScopedImages && _prepareHarnessImageMaterials is not null
                    ? await _prepareHarnessImageMaterials(generation, mediaGroupIds, token) : null;
                if (selectedPdfs.Length > 0 && _prepareHarnessFileMaterials is null)
                    throw new LocalAiException("attachment_unavailable", "所选 PDF 的逐页读取服务不可用。");
                var fileMaterials = (includeScopedFiles || selectedPdfs.Length > 0) && _prepareHarnessFileMaterials is not null
                    ? await _prepareHarnessFileMaterials(generation, mediaGroupIds, selectedPdfs, token) : null;
                harnessQuestion = await lifecycle.BeginQuestionAsync(new(generation, model, reasoningEffort,
                    questionBudgetSettings?.TokenLimit ?? AiQuestionBudgetSettings.DefaultTokenLimit, CurrentChatSessionId, imageAssets,
                    questionBudgetSettings?.MaximumOutputTokens ?? AiQuestionBudgetSettings.DefaultMaximumOutputTokens)
                    { ImageMaterials = scopedImages, FileMaterials = fileMaterials }, token);
                client = harnessQuestion;
                fullReadService = fullReadService?.WithClient(harnessQuestion);
            }
            if (harnessQuestion is not null)
                harnessConversation = await PrepareHarnessHistoryAsync(harnessQuestion, _chatScopeManager!.GetActive(generation).Scope,
                    selectedAttachmentIds, mediaScope.QqImages, mediaScope.QqFiles, token, compactOlder: route != ChatQuestionRoute.Search, mediaGroups: mediaGroupIds);
            _chatScopeManager!.GetActive(generation);
            LocalAiEvidence? targetedEvidence = null;
            if (route == ChatQuestionRoute.Search || fullReadService is null)
            {
                SetAiStage("查找相关原文");
                EnterAiLoadingStep("search", AiLoadingStepKind.Read, "正在本机检索相关原文片段…", "已完成相关原文检索");
                // InputByteBudget covers the whole request. Leave room for the instruction, workspace and dynamic
                // memory and the conversation turns; evidence that does not fit falls back to the full read.
                var evidenceBytes = fullReadService is null ? LocalAiEvidenceBuilder.DefaultEvidenceBytes :
                    Math.Max(1, Math.Min(LocalAiEvidenceBuilder.DefaultEvidenceBytes,
                        fullReadService.InputByteBudget - TargetedRequestNonEvidenceReserveBytes));
                targetedEvidence = await Task.Run(() => _localAiEvidence.Build(generation, question, token, evidenceBytes, searchTerms), token);
                targetedEvidence.EnsureScopeStillActive();
                if ((targetedEvidence.HasNoMatches || targetedEvidence.ExceedsBudget) && fullReadService is not null)
                {
                    route = ChatQuestionRoute.Full;
                    AiLoadingDetail = targetedEvidence.ExceedsBudget
                        ? "相关原文较多，一次请求放不下；改为逐段读取所选范围内的全部归档文本。"
                        : "未找到相关片段，改为逐段读取所选范围内的归档文本。";
                    CompleteAiLoadingStep("search", targetedEvidence.ExceedsBudget
                        ? "命中片段较多，自动转为全量通读"
                        : "未命中关键词片段，自动转为全量通读");
                }
                else
                {
                    CompleteAiLoadingStep("search", $"已检索到 {targetedEvidence.Entries.Count} 条相关原文片段");
                }
            }
            if (fullReadService is not null && route != ChatQuestionRoute.Search)
            {
                fullReadStartedUtc = questionStartedUtc;
                fullReadTriggerReason = autoRoute ? "对话自动转全量总结" : "对话全量总结";
                var activeScope = _chatScopeManager!.GetActive(generation).Scope;
                var scopeGroupNames = Groups.Where(group => activeScope.GroupIds.Contains(group.GroupId))
                    .Select(group => group.DisplayName).Distinct(StringComparer.Ordinal).ToArray();
                fullReadScopeTitle = scopeGroupNames.Length switch
                {
                    0 => "对话全量总结",
                    1 => scopeGroupNames[0],
                    _ => $"{scopeGroupNames[0]} 等 {scopeGroupNames.Length} 个群"
                };
                var beijing = TimeSpan.FromHours(8);
                fullReadScopeSummary = $"范围：{string.Join("、", scopeGroupNames.DefaultIfEmpty("当前所选会话"))}\n" +
                    $"时间：{activeScope.StartUtcInclusive.ToOffset(beijing):yyyy-MM-dd HH:mm} 至 {activeScope.EndUtcExclusive.ToOffset(beijing):yyyy-MM-dd HH:mm}";
                var mediaPrepSw = System.Diagnostics.Stopwatch.StartNew();
                var attachedEvidence = await ReadCapturedAttachmentEvidenceAsync(capturedAttachments, capturedAttachmentWorkspace, token);
                var attachmentEvidence = attachedEvidence;
                if (client is CodexCliAiClient direct)
                {
                    var attachScoped = attachAllGroupIds.Count > 0;
                    if (attachScoped || selectedPdfs.Any(pdf => pdf.IsStatusOnly))
                    {
                        SetAiStage("准备所选群聊的图片和文件");
                        EnterAiLoadingStep("media", AiLoadingStepKind.Media,
                            "正在准备所选群聊的图片和文件…", "已准备所选群聊的图片和文件");
                        var scopedImages = attachScoped && _prepareHarnessImageMaterials is { } readImages
                            ? await readImages(generation, attachAllGroupIds, token) : null;
                        var scannedPdfs = selectedPdfs.Where(pdf => pdf.IsStatusOnly).ToArray();
                        var scopedFiles = (attachScoped || scannedPdfs.Length > 0) && _prepareHarnessFileMaterials is { } readFiles
                            ? await readFiles(generation, attachAllGroupIds, scannedPdfs, token) : null;
                        if (attachScoped && (scopedImages is null || scopedFiles is null))
                            throw new LocalAiException("attachment_unavailable", "所选群聊的媒体读取服务不可用，请重新连接后重试。");
                        scopedMedia = await CodexCliScopedMedia.PrepareAsync(generation, scopedImages, scopedFiles, imageAssets,
                            attachedEvidence, token, question);
                        attachmentEvidence = scopedMedia.Evidence;
                        var mediaSummaryParts = new List<string>();
                        var scopedImageCount = scopedMedia.Images.Count - imageAssets.Count;
                        if (scopedImageCount > 0) mediaSummaryParts.Add($"{scopedImageCount} 张图片");
                        if (scopedMedia.FileUnits > 0) mediaSummaryParts.Add($"{scopedMedia.FileUnits} 段文件文字");
                        CompleteAiLoadingStep("media", mediaSummaryParts.Count > 0
                            ? $"已准备所选群聊的 {string.Join("、", mediaSummaryParts)}"
                            : "已检查所选群聊媒体（范围内暂无额外图片或文件）");
                    }
                    var directImages = scopedMedia?.Images ?? imageAssets;
                    if (directImages.Count > 0)
                    {
                        directImageClient = direct.WithImages(directImages);
                        fullReadService = fullReadService.WithClient(directImageClient);
                    }
                    if (onDemandGroupIds.Count > 0 && _openCodexMaterials is { } openMaterials &&
                        _prepareHarnessImageMaterials is { } listImages && _prepareHarnessFileMaterials is { } listFiles)
                    {
                        SetAiStage("准备按需读取的图片和文件");
                        EnterAiLoadingStep("media_tools", AiLoadingStepKind.Media,
                            "正在准备按需读取的图片和文件目录…", "已准备按需读取的媒体目录");
                        var onDemandImages = await listImages(generation, onDemandGroupIds, token);
                        var onDemandFiles = await listFiles(generation, onDemandGroupIds, [], token);
                        if (onDemandImages.Items.Count > 0 || onDemandFiles.Items.Count > 0)
                        {
                            codexMaterials = await openMaterials(generation, onDemandImages.Items.Count > 0 ? onDemandImages : null,
                                onDemandFiles.Items.Count > 0 ? onDemandFiles : null, token);
                            directImageClient = (directImageClient ?? direct).WithMaterialTools(codexMaterials.Tools);
                            fullReadService = fullReadService.WithClient(directImageClient);
                            var catalogParts = new List<string>();
                            if (onDemandImages.Items.Count > 0) catalogParts.Add($"{onDemandImages.Items.Count} 张图片");
                            if (onDemandFiles.Items.Count > 0) catalogParts.Add($"{onDemandFiles.Items.Count} 份文件");
                            CompleteAiLoadingStep("media_tools", $"已挂载按需媒体目录（{string.Join("、", catalogParts)}）");
                        }
                        else
                        {
                            CompleteAiLoadingStep("media_tools", "已检查按需媒体目录（范围内暂无图片或文件）");
                        }
                    }
                }
                mediaPrepSw.Stop();
                mediaPrepMs += mediaPrepSw.ElapsedMilliseconds;
                if (mediaPrepMs >= 100 || usesMedia)
                    DiagnosticEvents.Record(DiagnosticOperation.AskAiMediaPrep, DiagnosticOutcome.Succeeded,
                        milliseconds: mediaPrepMs, count: (scopedMedia?.Images.Count ?? imageAssets.Count) + (scopedMedia?.FileUnits ?? 0));
                _chatScopeManager!.GetActive(generation);
                var unitLabel = attachmentEvidence.Count > 0 ? "条消息/附件分段" : "条归档消息";
                // What the model was actually given, not just the ticked boxes (vision, empty scope).
                var offered = harnessQuestion?.MediaOffer ?? default;
                AiRuntimeStatus = (offered.Images, includeScopedFiles && offered.Files) switch
                {
                    (true, true) => "正在准备所选范围的完整归档文本与图片、文件目录；媒体内容由模型按需读取。",
                    (true, false) => "正在准备所选范围的完整归档文本与图片目录；图片由模型按需读取。",
                    (false, true) => "正在准备所选范围的完整归档文本与文件目录；文件由模型按需读取，本题不读取QQ图片。",
                    _ => "正在准备所选范围的完整归档文本。"
                } + (selectedPdfs.Length == 0 ? string.Empty : offered.PageImages
                    ? " 本题手动选择的 PDF 可按需逐页查看。"
                    : selectedPdfs.Any(pdf => pdf.IsStatusOnly) && scopedMedia is not null
                        ? " 所选 PDF 提供可提取的文字，扫描件逐页提供页面画面。"
                        : " 本题只提供所选 PDF 中可提取的文字。") +
                    (includeScopedImages && !offered.Images && harnessQuestion?.ImageReadStatus.CandidateImages > 0
                    ? "当前模型不支持看图，图片未提供给模型。" : string.Empty);
                var progressGate = new Lock();
                var acceptingProgress = true;
                var progress = new Progress<FullReadProgress>(update =>
                {
                    lock (progressGate)
                    {
                        if (!acceptingProgress) return;
                        if (_disposed || !_aiBusy || operationVersion != _aiOperationVersion || token.IsCancellationRequested) return;
                        try { _chatScopeManager!.GetActive(generation); }
                        catch (Exception exception) when (exception is NoActiveScopeException or StaleScopeException) { return; }
                        CaptureHarnessContextUsage(harnessQuestion);
                        AiLoadingDetail = $"所选范围 · 已处理 {update.ProcessedMessages:N0}/{update.TotalMessages:N0} {unitLabel}";
                        if (harnessQuestion?.MediaOffer.Any == true)
                            AiLoadingDetail += $" · 已返回图片 {harnessQuestion.ImageReadStatus.DeliveredImages} 张、PDF 画面 {harnessQuestion.ImageReadStatus.DeliveredFilePages} 页、文件文字 {harnessQuestion.FileReadStatus.ReturnedPages} 段";
                        AiEvidenceNotice = $"全量阅读进度：已处理 {update.ProcessedMessages} / {update.TotalMessages} {unitLabel}。";
                        AiRuntimeStatus = update.Stage switch
                        {
                            "loading" => "正在核对所选范围全部归档，尚未调用模型。",
                            "reducing" => $"已读 {update.ProcessedMessages} / {update.TotalMessages} 条；正在整理主题，保留已提取的每项内容和出处。",
                            "complete" => $"已处理 {update.ProcessedMessages} / {update.TotalMessages} 条；正在整理最终回答。",
                            "connecting" => "正在连接模型服务；尚未收到本段回答。",
                            "waiting_model" => $"等待模型响应：本段 {update.BatchIndex}/{update.BatchCount}，范围 {update.TotalMessages} 条。整段返回后才计入已完成，不是实时阅读百分比。",
                            "waiting_review" => $"正在对照同批原文复核遗漏、证据和主题：第 {update.BatchIndex}/{update.BatchCount} 段。复核完成后才显示回答。",
                            "review_streaming" => $"正在接收文字复核结果：已接收 {update.ReceivedCharacters} 字符，尚未完成。",
                            "repairing_quote" => "正在重新核对引文是否与原文一致。",
                            "retrying_citation" => $"第 {update.BatchIndex}/{update.BatchCount} 段引用编号未通过校验，正在单段重试 1 次。",
                            "retrying_empty_summary" => $"第 {update.BatchIndex}/{update.BatchCount} 段返回了空结果，正在同一会话内追问 1 次。",
                            "streaming" => $"正在生成：本段 {update.BatchIndex}/{update.BatchCount}，已接收 {update.ReceivedCharacters} 字符；完成后核对引用。",
                            _ => $"正在全量阅读：已处理 {update.ProcessedMessages} / {update.TotalMessages} 条，第 {update.BatchIndex} / {update.BatchCount} 段。"
                        };
                        SetAiStage(update.Stage switch
                        {
                            "loading" => "准备材料",
                            "connecting" => "连接模型",
                            "waiting_model" => $"等待模型响应 · 提取 {update.BatchIndex}/{update.BatchCount} 段",
                            "waiting_review" => $"复核原文与初稿 · {update.BatchIndex}/{update.BatchCount} 段",
                            "review_streaming" => $"正在复核 · 已接收 {update.ReceivedCharacters} 字符",
                            "repairing_quote" => $"核对逐字引文 · {update.BatchIndex}/{update.BatchCount} 段",
                            "retrying_citation" => $"单段重试引用校验 · {update.BatchIndex}/{update.BatchCount} 段",
                            "retrying_empty_summary" => $"追问空结果 · {update.BatchIndex}/{update.BatchCount} 段",
                            "streaming" => $"正在生成 · 已接收 {update.ReceivedCharacters} 字符",
                            "reducing" => "整理主题",
                            "complete" => "整理最终回答",
                            _ => $"准备第 {update.BatchIndex}/{update.BatchCount} 段"
                        });
                        if (update.Stage == "connecting")
                        {
                            EnterAiLoadingStep("connect", AiLoadingStepKind.General, "正在连接模型服务…", "已连接模型服务");
                        }
                        else if (update.Stage == "reducing")
                        {
                            EnterAiLoadingStep("arrange", AiLoadingStepKind.Arrange,
                                "正在跨段归类主题并排序…", "已完成跨段主题归类与排序",
                                $"已读 {update.ProcessedMessages:N0}/{update.TotalMessages:N0} {unitLabel}");
                        }
                        else if (update.Stage == "complete")
                        {
                            EnterAiLoadingStep("render", AiLoadingStepKind.Render,
                                "正在整理并核对最终回答…", "已完成最终回答整理");
                        }
                        else if (update.BatchCount > 1)
                        {
                            var liveAction = update.Stage switch
                            {
                                "waiting_review" => $"复核第 {update.BatchIndex}/{update.BatchCount} 段",
                                "review_streaming" => $"接收复核 · 已收 {update.ReceivedCharacters:N0} 字符",
                                "repairing_quote" => $"核对第 {update.BatchIndex}/{update.BatchCount} 段逐字引文",
                                "retrying_citation" => $"重试第 {update.BatchIndex}/{update.BatchCount} 段引用校验",
                                "retrying_empty_summary" => $"追问第 {update.BatchIndex}/{update.BatchCount} 段空结果",
                                "streaming" => $"接收提取 · 已收 {update.ReceivedCharacters:N0} 字符",
                                "waiting_model" => $"提取第 {update.BatchIndex}/{update.BatchCount} 段",
                                _ => $"处理第 {update.BatchIndex}/{update.BatchCount} 段"
                            };
                            EnterAiLoadingStep("read_parallel", AiLoadingStepKind.Read,
                                evidenceReview
                                    ? $"正在并发阅读与复核 {update.BatchCount} 个原文分段…"
                                    : $"正在并发阅读 {update.BatchCount} 个原文分段…",
                                evidenceReview
                                    ? $"已完成 {update.BatchCount} 个分段阅读与复核（{update.TotalMessages:N0} 条）"
                                    : $"已完成 {update.BatchCount} 个分段阅读（{update.TotalMessages:N0} 条）",
                                $"已处理 {update.ProcessedMessages:N0}/{update.TotalMessages:N0} · {liveAction}");
                        }
                        else if (update.Stage is "waiting_review" or "review_streaming")
                        {
                            EnterAiLoadingStep("review", AiLoadingStepKind.Review,
                                "正在对照原文复核遗漏与引文…", "已完成同范围文字复核",
                                update.ReceivedCharacters > 0
                                    ? $"已接收复核 {update.ReceivedCharacters:N0} 字符"
                                    : "逐项核查遗漏、引文与主题");
                        }
                        else if (update.Stage == "repairing_quote")
                        {
                            EnterAiLoadingStep("repair", AiLoadingStepKind.Repair,
                                "正在核对并修正逐字引文…", "已完成逐字引文核对");
                        }
                        else if (update.Stage != "loading")
                        {
                            EnterAiLoadingStep("extract", AiLoadingStepKind.Read,
                                "正在通读所选原文并提取要点…", "已完成原文要点提取",
                                update.ReceivedCharacters > 0
                                    ? $"已接收 {update.ReceivedCharacters:N0} 字符"
                                    : $"范围 {update.TotalMessages:N0} {unitLabel}");
                        }
                        if (update.Stage is "waiting_model" or "waiting_review" or "review_streaming" or
                            "repairing_quote" or "reducing") AiStreamingText = string.Empty;
                        else if (update.Stage == "streaming")
                            AiStreamingText = Presentation.StreamingPreviewText.Format(update.PreviewText);
                    }
                });
                var conversation = harnessConversation ?? GetConversationContext(_chatScopeManager!.GetActive(generation).Scope,
                    selectedAttachmentIds, mediaScope.QqImages, mediaScope.QqFiles);
                var planningSw = System.Diagnostics.Stopwatch.StartNew();
                EnterAiLoadingStep("plan", AiLoadingStepKind.Plan,
                    "正在整理所选范围的归档与分段…", "已完成原文分段规划");
                var prepared = await fullReadService.PrepareWithBudgetAsync(generation, model, question, token, conversation,
                    questionBudgetSettings, reasoningEffort, attachmentEvidence, workspaceMemory, dynamicContextMemory, routingBudget,
                    evidenceReview: evidenceReview, questionAfterMaterial: questionAfterMaterial);
                planningSw.Stop();
                planningMs = planningSw.ElapsedMilliseconds;
                CompleteAiLoadingStep("plan",
                    prepared.Plan.Batches.Count > 1
                        ? $"已归集 {prepared.Plan.EvidenceUnitCount:N0} {unitLabel}，分为 {prepared.Plan.Batches.Count} 段并发阅读"
                        : $"已归集 {prepared.Plan.EvidenceUnitCount:N0} {unitLabel}，整段通读",
                    elapsedOverride: planningSw.Elapsed);
                DiagnosticEvents.Record(DiagnosticOperation.AskAiPlanning, DiagnosticOutcome.Succeeded,
                    milliseconds: planningMs, count: prepared.Plan.EvidenceUnitCount, pages: prepared.Plan.Batches.Count);
                prepared.EvidenceReview = evidenceReview;
                if (prepared.Plan.Batches.Count == 1 && !usesMedia)
                {
                    var appendScopeKey = $"{generation:N}|{SelectedAiProvider}|{model}|{reasoningEffort ?? ""}|{evidenceReview}|{questionAfterMaterial}|{string.Join(",", selectedAttachmentIds.Order(StringComparer.Ordinal))}|{prepared.Plan.EvidenceUnitCount}";
                    prepared.ScopeAppendSession = GetOrCreateScopeAppendSession(appendScopeKey);
                }
                else
                {
                    ResetScopeAppendSession();
                }
                fullReadMessageCount = prepared.Plan.EvidenceUnitCount;
                fullReadBatchCount = prepared.Plan.Batches.Count;
                token.ThrowIfCancellationRequested();
                _chatScopeManager!.GetActive(generation);
                if (IsAiBudgetConfigured) ReportAiBudgetPreview(prepared.Preview);
                FullReadAiResult full;
                try { full = await fullReadService.ExecutePreparedAsync(prepared, progress, token); }
                finally
                {
                    // Queued progress must finish before final notices are captured or saved.
                    lock (progressGate) acceptingProgress = false;
                }
                token.ThrowIfCancellationRequested();
                _chatScopeManager!.GetActive(generation);
                _answerTokenUsage = full.TokenUsage;
                _answerModelRequests = full.RequestCount;
                _answerUsageRequests = full.UsageReportedRequests;
                CaptureRoutingUsage(routingBudget);
                var (answer, sourceEvidence) = scopedMedia is null
                    ? (full.Completion.Answer, full.SourceEvidence)
                    : scopedMedia.RestoreSourceIds(full.Completion.Answer, full.SourceEvidence);
                if (full.RequestCount > 0 && fullReadStartedUtc is { } startedUtc)
                {
                    fullReadRecorded = true;
                    var effectiveBatches = full.OriginalReadParts > 0 ? full.OriginalReadParts : fullReadBatchCount;
                    var timingSummary = FormatChatSummaryStageTimings(routingMs, ranAutoRoute, archiveSyncMs, ranArchiveSync,
                        reusedRecentSync, mediaPrepMs, planningMs, full.StageTimings, effectiveBatches);
                    var emptySummary = full.FindingCount == 0 && ChatQuestionRouting.IsStandaloneSummary(question);
                    _academicFeedback?.RecordExternalLedgerRun(Services.AcademicWorkflow.AcademicProcessingLedgerBuilder.BuildChatSummary(
                        startedUtc,
                        DateTimeOffset.UtcNow,
                        fullReadScopeTitle ?? "对话全量总结",
                        model,
                        reasoningEffort ?? ReasoningEffortPolicy.DefaultEffort(IsQwenProvider, model),
                        fullReadTriggerReason,
                        question,
                        full.TotalMessages,
                        effectiveBatches,
                        full.FindingCount ?? 0,
                        _answerModelRequests,
                        full.ReviewRequestCount,
                        _answerTokenUsage,
                        _answerUsageRequests,
                        emptySummary ? Services.AcademicWorkflow.AcademicProcessingRunStatus.Failed :
                            Services.AcademicWorkflow.AcademicProcessingRunStatus.Succeeded,
                        errorSummary: emptySummary ? "模型未能生成摘要。" : null,
                        answerPreview: answer,
                        scopeSummary: fullReadScopeSummary,
                        plannedBatchCount: fullReadBatchCount,
                        stageTimingSummary: timingSummary));
                }
                if (useDirectCodex && full.RequestCount > 0)
                {
                    await RevealBufferedCodexAnswerAsync(answer, generation, token);
                    AiStreamingText = string.Empty;
                }
                AiAnswer = answer;
                AiEvidenceNotice = full.RequestCount == 0 && autoRoute
                    ? "模型已选择回答路径，本机核对后没有发送原文。"
                    : full.Notice;
                AppendHarnessPersistenceNotice(harnessQuestion);
                AppendHarnessImageNotices(imageAssets);
                if (scopedMedia is not null)
                {
                    var directIdSet = directImageClient?.ReadVisualSourceIds ?? System.Collections.Frozen.FrozenSet<string>.Empty;
                    var mediaNotice = string.Join("\n", new[] { scopedMedia.ImageNotice(directIdSet), scopedMedia.FileNotice }
                        .Where(notice => !string.IsNullOrWhiteSpace(notice)));
                    if (mediaNotice.Length > 0) AiEvidenceNotice += "\n" + mediaNotice;
                }
                if (useDirectCodex && selectedPdfs.Length > 0)
                    AiEvidenceNotice += "\n附加 PDF 提供可提取的文字，图片和排版仅以已发送的页面画面为准。";
                if (QuestionUsedArchivedOnly) AiEvidenceNotice += "\n本题按已有归档回答；部分历史未核对，不能代表截至此刻的完整情况。";
                AiCitations = full.Citations;
                CaptureHarnessUsage(harnessQuestion);
                AiRuntimeStatus = full.RequestCount == 0 ? _answerModelRequests == 0 ? "未调用模型，不消耗模型额度。" :
                    "模型已选择路径；本机没有可总结的原文，未发起正文请求。" :
                    attachmentEvidence.Count > 0
                        ? $"已完成 {full.ProcessedMessages} / {full.TotalMessages} {unitLabel}的全文处理；共 {_answerModelRequests} 次模型请求。请核对引用及未解析内容提示。"
                        : $"已完成所选归档 {full.ProcessedMessages} / {full.TotalMessages} 条的全量处理；共 {_answerModelRequests} 次模型请求。请核对引用，QQ 历史仍可能缺失。";
                var attachedTextUnits = capturedAttachments.Where(item =>
                    !AttachmentWorkspace.IsImageFormat(item.Format) && !item.IsStatusOnly).Sum(item => item.UnitCount);
                AddChatTurn(question, full.RequestCount == 0 ? "本地范围检查" : $"{model} · {effort} · 全量",
                    generation, token, sourceEvidence, mediaScope,
                    full.RequestCount > 0 ? CaptureMediaReceipt(harnessQuestion, imageAssets, mediaScope, attachedTextUnits,
                        directImageClient?.ReadVisualSourceIds, scopedMedia) : null,
                    referencedAcademicItems: BuildReferencedAcademicChips(), questionImages: questionImages);
                if (archiveAcademicImport)
                    await RecordFromArchiveAnswerAsync(question, sourceEvidence, mentionedItems, recentAcademicTurns, importClient,
                        importEnsureRuntime, model, reasoningEffort, effort, capturedAttachmentWorkspace, token, capturedScope?.Scope);
                return;
            }
            AiRuntimeStatus = "正在本地筛选当前范围的证据…";
            var evidence = targetedEvidence!;
            token.ThrowIfCancellationRequested();
            evidence.EnsureScopeStillActive();
            AiEvidenceNotice = evidence.Notice;
            if (QuestionUsedArchivedOnly) AiEvidenceNotice += "\n本题按已有归档回答；部分历史未核对。";
            if (evidence.ExceedsBudget)
            {
                AiAnswer = "所选范围内与问题相关的原文较多，超过单次请求容量；当前服务没有逐段阅读通道，没有只发送其中一部分。" +
                    "请缩小时间范围、减少会话或把问题写得更具体后重试。";
                AiRuntimeStatus = "未调用模型，不消耗订阅额度。";
                AddChatTurn(question, "本地检索", generation, token, referencedAcademicItems: BuildReferencedAcademicChips());
                return;
            }
            if (evidence.HasNoMatches)
            {
                AiAnswer = evidence.ScopedMessagesScanned == 0
                    ? "当前所选群和时间内没有已归档消息，不是模型故障。请在左侧调整参考时间，或连接 QQ 后同步该区段；不会自动扩大范围。"
                    : "当前授权群和时间内有归档，但没有找到与问题匹配的证据。请换关键词或缩小问题；这不代表群里从未提到。";
                AiRuntimeStatus = "未调用模型，不消耗订阅额度。";
                AddChatTurn(question, "本地检索", generation, token, referencedAcademicItems: BuildReferencedAcademicChips());
                return;
            }
            _ = evidence.GetSourceContextForSend();
            var request = new AiRequest(model, question + "\n只回答当前问题。以下是定向检索片段，不能据此断定群史完整。若证据不足，请指出缺少什么。\n检索限制：" + evidence.Notice,
                evidence.Entries.Select(entry => new AiEvidence(entry.MessageId, entry.OriginalText, entry.Citation)).ToArray())
            {
                QuestionAfterMaterial = questionAfterMaterial,
                ConversationTurns = harnessConversation ?? GetConversationContext(_chatScopeManager!.GetActive(generation).Scope,
                    selectedAttachmentIds, mediaScope.QqImages, mediaScope.QqFiles),
                ReasoningEffort = reasoningEffort, WorkspaceMemory = workspaceMemory,
                DynamicContextMemory = dynamicContextMemory
            };
            token.ThrowIfCancellationRequested();
            evidence.EnsureScopeStillActive();
            if (ensureRuntime is not null) await ensureRuntime(token);
            token.ThrowIfCancellationRequested();
            evidence.EnsureScopeStillActive();
            AiRuntimeStatus = $"正在请求{recipient}回答；仅发送当前检索片段。";
            SetAiStage("正在回答 · 定向查找");
            AiLoadingDetail = $"已找到 {evidence.Entries.Count} 条参考片段 · 仅核对当前问题";
            EnterAiLoadingStep("answer", AiLoadingStepKind.Render,
                "正在结合相关原文组织回答…", "已生成回答",
                $"参考 {evidence.Entries.Count} 条命中片段");
            var response = await CompleteChatRouteRequestAsync(client, request, routingBudget, generation, token);
            token.ThrowIfCancellationRequested();
            evidence.EnsureScopeStillActive();
            if (response.Status != AiCompletionStatus.Completed)
                throw new LocalAiException("incomplete", "本次回答未完整生成或被模型拒绝；未保存为完成回答，可恢复问题后重试。");
            // Removing out-of-range citation markers can leave nothing; never save that as a completed answer.
            if (string.IsNullOrWhiteSpace(response.Answer))
                throw new LocalAiException("citations_only", "本次回答只有不属于本次材料的引用编号，没有可用正文；未保存为完成回答，可恢复问题后重试。");
            AiAnswer = response.Answer;
            _answerTokenUsage = response.Usage;
            _answerModelRequests = 1;
            _answerUsageRequests = response.Usage is null ? 0 : 1;
            CaptureRoutingUsage(routingBudget);
            CaptureHarnessUsage(harnessQuestion);
            AppendHarnessPersistenceNotice(harnessQuestion);
            AppendHarnessImageNotices(imageAssets);
            AiEvidenceNotice += FullReadAiService.DroppedCitationNotice(response.DroppedCitations);
            AiCitations = string.Join("\n", evidence.Entries.Select(entry => entry.Citation));
            AiRuntimeStatus = response.Status switch
            {
                AiCompletionStatus.Completed => "回答已返回。AI 可能出错，请核对下方原文出处；不是完整群历史结论。",
                AiCompletionStatus.Incomplete => "回答被服务截断，未完成；请缩小问题后重试。",
                _ => "模型未能完成回答，请根据原文核对或调整问题。"
            };
            if (response.Status != AiCompletionStatus.Completed) SetWorkspaceNotice(AiRuntimeStatus);
            AddChatTurn(question, $"{model} · {effort} · 定向查找", generation, token, request.Evidence, mediaScope,
                CaptureMediaReceipt(harnessQuestion, imageAssets, mediaScope),
                referencedAcademicItems: BuildReferencedAcademicChips());
            if (archiveAcademicImport)
                await RecordFromArchiveAnswerAsync(question, request.Evidence, mentionedItems, recentAcademicTurns, importClient,
                    importEnsureRuntime, model, reasoningEffort, effort, capturedAttachmentWorkspace, token, capturedScope?.Scope);
        }
        catch (OperationCanceledException exception) { var budgetFailure = (IAiQuestionBudgetFailure?)CaptureHarnessBudgetFailure(harnessQuestion) ?? exception as IAiQuestionBudgetFailure;
            if (budgetFailure is not null) ReportAiBudgetFailure(budgetFailure);
            if (!fullReadRecorded && fullReadStartedUtc is { } canceledStart &&
                (budgetFailure?.BudgetStatus.StartedRequests > 0 || routingBudget?.Snapshot.StartedRequests > 0 || fullReadBatchCount > 0))
            {
                fullReadRecorded = true;
                var status = budgetFailure?.BudgetStatus ?? routingBudget?.Snapshot;
                _academicFeedback?.RecordExternalLedgerRun(Services.AcademicWorkflow.AcademicProcessingLedgerBuilder.BuildChatSummary(
                    canceledStart, DateTimeOffset.UtcNow, fullReadScopeTitle ?? "对话全量总结", model,
                    reasoningEffort ?? ReasoningEffortPolicy.DefaultEffort(IsQwenProvider, model),
                    fullReadTriggerReason, question, fullReadMessageCount, fullReadBatchCount, 0,
                    status?.StartedRequests ?? 0, 0, status?.ActualUsage, status?.UsageReportedRequests ?? 0,
                    Services.AcademicWorkflow.AcademicProcessingRunStatus.Failed,
                    errorSummary: "已取消或范围变更，本次全量总结未完成。", scopeSummary: fullReadScopeSummary,
                    stageTimingSummary: FormatChatSummaryStageTimings(routingMs, ranAutoRoute, archiveSyncMs, ranArchiveSync,
                        reusedRecentSync, mediaPrepMs, planningMs, null, fullReadBatchCount)));
            }
            PreserveAiDraft(question); RestoreMentionedAcademicChips(capturedMentionChips); RestoreDetachedAttachments(detachedAttachments); attachmentsHandled = true; AiRuntimeStatus = "问题已取消或范围已改变；未展示旧范围回答，可恢复草稿。";
            RecordAiFailure(question, AiRuntimeStatus, cancelled: true);
            DiagnosticEvents.Record(DiagnosticOperation.AskAi, DiagnosticOutcome.Cancelled, DiagnosticFailure.Cancelled); }
        catch (Exception exception) when (exception is NoActiveScopeException or StaleScopeException)
        { PreserveAiDraft(question); RestoreMentionedAcademicChips(capturedMentionChips); RestoreDetachedAttachments(detachedAttachments); attachmentsHandled = true; AiRuntimeStatus = "授权范围已变化，请按当前群和时间重新提问，可恢复草稿。"; RecordAiFailure(question, AiRuntimeStatus, cancelled: true); }
        catch (Exception exception)
        {
            var harnessFailure = CaptureHarnessBudgetFailure(harnessQuestion);
            var budgetFailure = (IAiQuestionBudgetFailure?)harnessFailure ?? exception as IAiQuestionBudgetFailure;
            if (budgetFailure is not null) ReportAiBudgetFailure(budgetFailure);
            PreserveAiDraft(question);
            RestoreMentionedAcademicChips(capturedMentionChips);
            RestoreDetachedAttachments(detachedAttachments);
            attachmentsHandled = true;
            AiRuntimeStatus = harnessFailure?.Message ?? (exception switch
            {
                AttachmentReadException => AttachmentFailureMessage(exception) + " 本次问题未发送，草稿可恢复。",
                LocalAiException or CliProxyRuntimeException or AiQuestionBudgetException => exception.Message,
                _ => "本次 AI 请求未完成，未把失败当作成功。请在「模型」设置里检测连接。"
            });
            // Persist the same error shown in the popup, with usage reported only once.
            if (budgetFailure is not null && !AiRuntimeStatus.Contains(budgetFailure.BudgetStatus.Summary, StringComparison.Ordinal))
                AiRuntimeStatus += "\n" + budgetFailure.BudgetStatus.Summary;
            if (!fullReadRecorded && fullReadStartedUtc is { } failedStart &&
                (budgetFailure?.BudgetStatus.StartedRequests > 0 || routingBudget?.Snapshot.StartedRequests > 0 || fullReadBatchCount > 0))
            {
                fullReadRecorded = true;
                var status = budgetFailure?.BudgetStatus ?? routingBudget?.Snapshot;
                _academicFeedback?.RecordExternalLedgerRun(Services.AcademicWorkflow.AcademicProcessingLedgerBuilder.BuildChatSummary(
                    failedStart, DateTimeOffset.UtcNow, fullReadScopeTitle ?? "对话全量总结", model,
                    reasoningEffort ?? ReasoningEffortPolicy.DefaultEffort(IsQwenProvider, model),
                    fullReadTriggerReason, question, fullReadMessageCount, fullReadBatchCount, 0,
                    status?.StartedRequests ?? 0, 0, status?.ActualUsage, status?.UsageReportedRequests ?? 0,
                    Services.AcademicWorkflow.AcademicProcessingRunStatus.Failed,
                    errorSummary: AiRuntimeStatus, scopeSummary: fullReadScopeSummary,
                    stageTimingSummary: FormatChatSummaryStageTimings(routingMs, ranAutoRoute, archiveSyncMs, ranArchiveSync,
                        reusedRecentSync, mediaPrepMs, planningMs, null, fullReadBatchCount)));
            }
            AiEvidenceNotice = AiRuntimeStatus;
            RecordAiFailure(question, AiRuntimeStatus, cancelled: false);
            SetWorkspaceNotice(AiRuntimeStatus);
            DiagnosticEvents.Record(DiagnosticOperation.AskAi, DiagnosticOutcome.Failed, DiagnosticEvents.ForAskAi(exception));
        }
        finally
        {
            if (routingArchiveCancellation is not null)
            {
                routingArchiveCancellation.Cancel();
                try { await routingArchiveCheck!; }
                catch (OperationCanceledException) when (routingArchiveCancellation.IsCancellationRequested) { }
                catch (Exception exception)
                {
                    // This is speculative work when the router does not use it. Its failure cannot replace the answer.
                    DiagnosticEvents.Record(DiagnosticOperation.AskAiArchiveSync, DiagnosticOutcome.Failed,
                        DiagnosticEvents.ForHistory(HistoryFailureClassifier.Classify(exception)));
                }
                finally { routingArchiveCancellation.Dispose(); }
            }
            CaptureRoutingUsage(routingBudget);
            CaptureHarnessUsage(harnessQuestion);
            if (harnessQuestion is not null)
            {
                try { await harnessQuestion.DisposeAsync(); }
                catch { SetWorkspaceNotice("本次模型任务的结束清理未能确认；回答和本机历史保留，请重试连接模型。"); }
            }
            scopedMedia?.Dispose();
            codexMaterials?.Dispose();
            foreach (var image in imageAssets) image.Dispose();
            await MarkPendingChatTurnInterruptedAsync();
            await ChatHistorySaveTask;
            DiagnosticEvents.Record(DiagnosticOperation.SaveHistory,
                ChatHistoryLastSaveSucceeded ? DiagnosticOutcome.Succeeded : DiagnosticOutcome.Failed,
                ChatHistoryLastSaveSucceeded ? DiagnosticFailure.None : DiagnosticFailure.StorageDenied);
            if (!string.IsNullOrWhiteSpace(AiAnswer))
                DiagnosticEvents.Record(DiagnosticOperation.AskAi, DiagnosticOutcome.Succeeded,
                    milliseconds: _aiStopwatch?.ElapsedMilliseconds ?? 0, tokens: _answerTokenUsage?.TotalTokens ?? 0);
            if (!attachmentsHandled) FinalizeDetachedAttachments(detachedAttachments);
            PendingQuestionImages = [];
            FinishAiOperation();
        }
    }

    internal static string? FormatChatSummaryStageTimings(long routingMs, bool ranAutoRoute, long archiveSyncMs,
        bool ranArchiveSync, bool reusedRecentSync, long mediaPrepMs, long planningMs,
        FullReadStageTimings? fullTimings, int batchCount)
    {
        static string FormatMs(long ms) =>
            Presentation.AcademicDrawer.FormatDuration(TimeSpan.FromMilliseconds(Math.Max(0, ms)));
        var parts = new List<string>();
        if (ranAutoRoute) parts.Add($"路由 {FormatMs(routingMs)}");
        if (ranArchiveSync)
            parts.Add(reusedRecentSync ? $"补查 {FormatMs(archiveSyncMs)}(复用)" : $"补查 {FormatMs(archiveSyncMs)}");
        if (mediaPrepMs >= 100) parts.Add($"媒体准备 {FormatMs(mediaPrepMs)}");
        if (planningMs >= 100) parts.Add($"规划 {FormatMs(planningMs)}");
        if (fullTimings is not null)
        {
            var inner = new List<string>();
            if (fullTimings.ExtractionRequests > 0) inner.Add($"提取 {FormatMs(fullTimings.CriticalExtractionMs)}");
            if (fullTimings.QuoteRepairRequests > 0)
                inner.Add($"引文修复({fullTimings.QuoteRepairRequests}次) {FormatMs(fullTimings.CriticalQuoteRepairMs)}");
            if (fullTimings.ReviewRequests > 0) inner.Add($"复核 {FormatMs(fullTimings.CriticalReviewMs)}");
            if (fullTimings.UsedParallelBatches && batchCount > 1)
            {
                var detail = inner.Count > 0 ? $"（关键段：{string.Join(" · ", inner)}）" : "";
                parts.Add($"{batchCount}段并发阅读 {FormatMs(fullTimings.ReadPhaseMs)}{detail}");
            }
            else
            {
                parts.AddRange(inner);
            }
            if (fullTimings.ArrangementRequests > 0) parts.Add($"编排 {FormatMs(fullTimings.ArrangementMs)}");
        }
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static readonly Regex RecentPublicUrlPattern = new(
        "https?://[^\\s<>\"'\\[\\]{}。．，；：！？、（）《》〈〉【】「」『』“”‘’]+",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    internal static string? ClampDynamicMemoryForRequest(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.IndexOf('\0') >= 0) text = text.Replace("\0", string.Empty, StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(text)) return null;
        var maxBytes = WorkspaceMemoryPrompt.MaximumDynamicUtf8Bytes - 128;
        if (text.Length <= maxBytes && Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        const string suffix = "\n…（背景内容过长已截断）";
        var budget = Math.Max(0, maxBytes - Encoding.UTF8.GetByteCount(suffix));
        var low = 0;
        var high = Math.Min(text.Length, budget);
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (Encoding.UTF8.GetByteCount(text.AsSpan(0, mid)) <= budget) low = mid;
            else high = mid - 1;
        }
        if (low > 0 && char.IsHighSurrogate(text[low - 1])) low--;
        return text[..low] + suffix;
    }

    internal static string? BuildRecentPublicUrlsNote(IEnumerable<ChatTurnViewModel> turns, string? accountId)
    {
        var recentTurns = turns.Where(turn => turn.HistoryStatus == ChatHistoryTurnStatus.Completed &&
            (turn.ScopeSnapshot is not { } saved || accountId is null ||
             string.Equals(saved.AccountId, accountId, StringComparison.Ordinal)))
            .TakeLast(2)
            .ToArray();
        if (recentTurns.Length == 0) return null;

        var ordered = new List<(string Identity, string Url, string? Title)>();
        foreach (var turn in recentTurns)
        {
            var turnEntries = new List<(string Identity, string Url, string? Title)>();
            var turnSeen = new HashSet<string>(StringComparer.Ordinal);
            void AddCandidate(string? raw, string? title = null)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                var trimmed = raw.Trim().TrimEnd('.', ',', ';', ':', '!', '?', '。', '，', '；', '：', '！', '？', '、', ')', '）');
                if (!AnswerLinkPolicy.TryGetWebUri(trimmed, out var uri) || uri is null || AnswerLinkPolicy.IsQqAttachmentHost(uri))
                    return;
                var absolute = uri.AbsoluteUri;
                var identity = AnswerLinkPolicy.PublicSourceIdentity(absolute);
                if (!turnSeen.Add(identity)) return;
                var cleanTitle = string.IsNullOrWhiteSpace(title) ? null
                    : string.Concat(title.Where(ch => !char.IsControl(ch))).Trim();
                if (cleanTitle is { Length: > 48 })
                    cleanTitle = cleanTitle[..(char.IsHighSurrogate(cleanTitle[47]) ? 47 : 48)] + "…";
                if (string.Equals(cleanTitle, uri.IdnHost, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cleanTitle, absolute, StringComparison.OrdinalIgnoreCase))
                    cleanTitle = null;
                turnEntries.Add((identity, absolute, cleanTitle));
            }

            void AddUrlsFromText(string? text)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                try
                {
                    foreach (Match match in RecentPublicUrlPattern.Matches(text))
                        AddCandidate(match.Value);
                }
                catch (RegexMatchTimeoutException) { }
            }

            AddUrlsFromText(turn.Question);
            var presentation = turn.Presentation;
            foreach (var section in presentation.Sections)
            {
                if (section.HeadingInlines is { } headingInlines)
                    foreach (var inline in headingInlines) AddCandidate(inline.Url, inline.Text);
                foreach (var block in section.Blocks)
                {
                    foreach (var inline in block.Inlines) AddCandidate(inline.Url, inline.Text);
                    if (block.TableRows is { } rows)
                        foreach (var row in rows)
                            foreach (var cell in row)
                                foreach (var inline in cell) AddCandidate(inline.Url, inline.Text);
                }
                foreach (var resource in section.Resources)
                    if (resource.Attachment is null) AddCandidate(resource.Url, resource.Title);
            }
            AddUrlsFromText(turn.Answer);
            if (turn.PublicWebSources is { Length: > 0 } webSources)
                foreach (var source in webSources) AddCandidate(source.Url, source.Title);
            // If a very large answer hit the per-section card cap, also recover URLs from cited sources in citation order.
            if (turn.Sources is { Count: > 0 } && presentation.Sections.Any(section => section.ResourceNotice.Length > 0))
            {
                var sourceById = new Dictionary<string, AiEvidence>(StringComparer.Ordinal);
                foreach (var source in turn.Sources)
                    if (source is not null && !string.IsNullOrEmpty(source.MessageId))
                        sourceById.TryAdd(source.MessageId, source);
                foreach (var citation in presentation.Citations)
                {
                    if (!sourceById.TryGetValue(citation.MessageId, out var source)) continue;
                    if (source.Metadata?.Resources is { } resources)
                        foreach (var resource in resources)
                            if (resource is not null && resource.Kind?.ToLowerInvariant() is not ("file" or "文件" or "群文件" or "image" or "图片"))
                                AddCandidate(resource.Url, resource.Title);
                    AddUrlsFromText(source.Text);
                }
            }

            // A URL appearing again in a newer turn moves to the newer turn's position so "最后那个网页" stays accurate.
            if (turnEntries.Count > 0)
            {
                for (var i = ordered.Count - 1; i >= 0; i--)
                {
                    if (turnSeen.Contains(ordered[i].Identity))
                        ordered.RemoveAt(i);
                }
                ordered.AddRange(turnEntries);
            }
        }

        if (ordered.Count == 0) return null;
        var sb = new StringBuilder();
        sb.AppendLine("【最近回答中出现的公开网页链接（按页面从上到下顺序；若用户指代「最后那个网页」「刚才那个链接」「第N个链接」等，请在 route=\"web\" 时把对应完整网址写入 web_query）】");
        if (ordered.Count <= 24)
        {
            for (var i = 0; i < ordered.Count; i++)
                AppendEntry(sb, i + 1, ordered[i]);
        }
        else
        {
            // Keep both the earliest links ("第一个") and the latest 20 links ("最后那个").
            for (var i = 0; i < 4; i++)
                AppendEntry(sb, i + 1, ordered[i]);
            var omitted = ordered.Count - 24;
            sb.AppendLine($"…（中间省略 {omitted} 个链接）…");
            for (var i = ordered.Count - 20; i < ordered.Count; i++)
                AppendEntry(sb, i + 1, ordered[i]);
        }
        return sb.ToString().TrimEnd();

        static void AppendEntry(StringBuilder target, int index, (string Identity, string Url, string? Title) item)
        {
            target.Append(index).Append(". ").Append(item.Url);
            if (!string.IsNullOrWhiteSpace(item.Title))
                target.Append("（").Append(item.Title).Append('）');
            target.AppendLine();
        }
    }

    private static string? ReadWorkspaceMemory(Func<string?> readMemory)
    {
        try { return WorkspaceMemoryPrompt.Capture(readMemory(), _ => MemoryReadFailure()); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or System.Security.SecurityException)
        { throw MemoryReadFailure(); }
    }

    private static LocalAiException MemoryReadFailure() => new("workspace_memory_unreadable",
        "记忆文档暂时无法读取。请在设置中检查文件内容和权限后重试，本题未发送给模型。");

    private async Task RevealBufferedCodexAnswerAsync(string answer, Guid generation, CancellationToken token)
    {
        if (!System.Windows.SystemParameters.ClientAreaAnimation) return;
        // Some CLI versions only send a completed message. Unfold the already validated text
        // through the same Markdown preview without making another model request.
        var count = Math.Min(answer.Length, Presentation.StreamingPreviewText.MaximumCharacters);
        if (count > 0 && char.IsHighSurrogate(answer[count - 1])) count--;
        var preview = Presentation.StreamingPreviewText.Format(answer[..count]);
        var elements = StringInfo.ParseCombiningCharacters(preview);
        var shown = preview.StartsWith(AiStreamingText, StringComparison.Ordinal) ? AiStreamingText.Length : 0;
        var first = Array.BinarySearch(elements, shown);
        if (first < 0) first = ~first;
        var remaining = elements.Length - first;
        if (remaining < 2 || shown > 0 && remaining < 12) return;

        AiRuntimeStatus = "模型已返回，正在显示回答。";
        SetAiStage("显示回答");
        EnterAiLoadingStep("render", AiLoadingStepKind.Render, "正在呈现最终回答…", "已完成回答");
        var steps = Math.Min(remaining, Math.Clamp(remaining / 45, 3, 12));
        for (var step = 1; step <= steps; step++)
        {
            token.ThrowIfCancellationRequested();
            _chatScopeManager!.GetActive(generation);
            var next = first + remaining * step / steps;
            var end = next == elements.Length ? preview.Length : elements[next];
            AiStreamingText = Presentation.StreamingPreviewText.Format(preview[..end]);
            await Task.Delay(52, token);
        }
        _chatScopeManager!.GetActive(generation);
    }

    private void PreserveAiDraft(string question)
    {
        _failedAiDraft = question;
        OnPropertyChanged(nameof(HasRecoverableAiDraft));
    }

    private AiAppendSession GetOrCreateScopeAppendSession(string scopeKey)
    {
        if (string.Equals(_activeAppendScopeKey, scopeKey, StringComparison.Ordinal) && _activeAppendSession is not null)
            return _activeAppendSession;
        ResetScopeAppendSession();
        _activeAppendScopeKey = scopeKey;
        _activeAppendSession = new AiAppendSession("scope:" + Guid.NewGuid().ToString("N"), keepAliveForFollowUps: true);
        return _activeAppendSession;
    }

    private void ResetScopeAppendSession()
    {
        var previous = _activeAppendSession;
        _activeAppendSession = null;
        _activeAppendScopeKey = null;
        if (previous is not null)
        {
            previous.Reset();
            _ = CodexCliAppServerPool.Shared.CloseSessionAsync(previous.SessionKey);
        }
    }

    private void InvalidateLocalAiAnswer(bool clearHistory = false)
    {
        _aiOperation?.Cancel();
        ResetScopeAppendSession();
        AiStreamingText = string.Empty;
        AiAnswer = string.Empty;
        AiCitations = string.Empty;
        AiEvidenceNotice = string.Empty;
        // Revoking send permission never deletes a completed conversation.
        // Only the explicit New Chat/history actions change displayed history.
    }

    private void DisposeLocalAiOperation()
    {
        _aiOperation?.Cancel();
        _aiModelCatalogCancellation?.Cancel();
        ResetScopeAppendSession();
    }
}
