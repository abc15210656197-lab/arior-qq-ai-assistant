using System.Collections.ObjectModel;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private ILocalAiClient? _localAiClient;
    private LocalAiEvidenceBuilder? _localAiEvidence;
    private FullReadAiService? _fullReadAiService;
    private Func<CancellationToken, Task>? _ensureAiRuntime;
    private Func<CancellationToken, Task<bool>>? _loginAiSubscription;
    private CancellationTokenSource? _aiOperation;
    private long _aiOperationVersion;
    private bool _aiBusy;
    private string _aiQuestion = string.Empty;
    private string? _selectedAiModel;
    private string _aiAnswer = string.Empty;
    private string _aiEvidenceNotice = string.Empty;
    private string _aiCitations = string.Empty;
    private string _aiRuntimeStatus = "尚未连接模型；只查原文不消耗模型额度。";
    private string _failedAiDraft = string.Empty;
    private string _aiStreamingText = string.Empty;

    public ObservableCollection<string> AiModels { get; } = [];
    public AsyncRelayCommand ConnectAiModelCommand { get; private set; } = null!;
    public AsyncRelayCommand LoginAiSubscriptionCommand { get; private set; } = null!;
    public AsyncRelayCommand AskAiCommand { get; private set; } = null!;
    public RelayCommand CancelAiCommand { get; private set; } = null!;
    public RelayCommand RestoreAiDraftCommand { get; private set; } = null!;
    public bool HasRecoverableAiDraft => !string.IsNullOrEmpty(_failedAiDraft);
    public bool IsAiAvailable => IsLive && _localAiClient is not null && _localAiEvidence is not null;
    public string AiReadModeLabel => _fullReadAiService is null ? "关键词检索" : "全量阅读 · 不抽样";
    public bool CanAskAi => IsAiAvailable && !_disposed && !_aiBusy && !IsAttachmentBusy && !IsFileLibraryBusy && !IsStorageManagementBusy &&
        (!HasAttachments || (_attachmentWorkspace is not null && _fullReadAiService is not null)) &&
        !string.IsNullOrWhiteSpace(AiQuestion) && AiQuestion.Trim().Length <= LocalAiEvidenceBuilder.MaximumQuestionCharacters &&
        ((!HasAttachments && IsCapabilityQuestion(AiQuestion)) || (_liveSession?.ScopeManager.GetCurrent() is not null &&
            !string.IsNullOrWhiteSpace(SelectedAiModel) && AiModels.Contains(SelectedAiModel)));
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
        set { if (SetProperty(ref _selectedAiModel, value)) { InvalidateLocalAiAnswer(clearHistory: true); RefreshLocalAiAvailability(); } }
    }
    public string AiAnswer { get => _aiAnswer; private set => SetProperty(ref _aiAnswer, value); }
    public string AiCitations { get => _aiCitations; private set => SetProperty(ref _aiCitations, value); }
    public string AiEvidenceNotice { get => _aiEvidenceNotice; private set => SetProperty(ref _aiEvidenceNotice, value); }
    public string AiRuntimeStatus { get => _aiRuntimeStatus; private set => SetProperty(ref _aiRuntimeStatus, value); }
    public string AiStreamingText { get => _aiStreamingText; private set => SetProperty(ref _aiStreamingText, value); }

    private void InitializeLocalAi(ILocalAiClient? client, LocalAiEvidenceBuilder? evidence,
        Func<CancellationToken, Task>? ensureRuntime, Func<CancellationToken, Task<bool>>? loginSubscription,
        FullReadAiService? fullReadAiService)
    {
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
        _saveAiBudgetPreferenceCommand?.NotifyCanExecuteChanged();
        RefreshChatProperties();
    }

    private CancellationToken StartAiOperation()
    {
        ClearAiBudgetPreview();
        _aiOperation?.Dispose();
        _aiOperation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _aiOperationVersion++;
        _aiStopwatch = System.Diagnostics.Stopwatch.StartNew();
        _answerTokenUsage = null;
        _answerModelRequests = _answerUsageRequests = 0;
        AiStreamingText = string.Empty;
        SetAiStage("准备中");
        _aiBusy = true;
        RefreshLocalAiAvailability();
        return _aiOperation.Token;
    }

    private void FinishAiOperation()
    {
        _aiStopwatch?.Stop();
        AiStreamingText = string.Empty;
        _aiBusy = false;
        _aiOperation?.Dispose();
        _aiOperation = null;
        AiPendingQuestion = string.Empty;
        RefreshLocalAiAvailability();
        RefreshWorkspaceStatus();
    }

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
        if (HasAttachments || !IsCapabilityQuestion(question))
        {
            var hadScope = _liveSession.ScopeManager.GetCurrent() is not null;
            PrepareQuestionRange();
            if (!CanAskAi) ReconfirmMovedQuestionRange(hadScope);
        }
        if (!CanAskAi) return;
        // Consume the accepted draft before creating its token: the public setter invalidates old requests.
        AiQuestion = string.Empty;
        _failedAiDraft = string.Empty;
        OnPropertyChanged(nameof(HasRecoverableAiDraft));
        var client = _localAiClient;
        var fullReadService = _fullReadAiService;
        var ensureRuntime = _ensureAiRuntime;
        var model = SelectedAiModel ?? string.Empty;
        var reasoningEffort = model.Length == 0 ? null : CaptureAiReasoningEffort();
        var effort = AiEffortLabel;
        var recipient = AiRecipient;
        var questionBudgetSettings = IsAiBudgetConfigured ? CaptureAiBudgetSettings() : null;
        var capturedAttachments = AttachedDocuments.Select(item => item.Info).ToArray();
        var capturedAttachmentWorkspace = _attachmentWorkspace;
        var includeImages = IncludeScopedImages;
        var includeFiles = IncludeScopedFiles;
        var token = StartAiOperation();
        AiPendingQuestion = question;
        var operationVersion = _aiOperationVersion;
        AiAnswer = string.Empty;
        AiCitations = string.Empty;
        IHarnessQuestionSession? harnessQuestion = null;
        IReadOnlyList<HarnessImageAsset> imageAssets = [];
        IReadOnlyList<AiConversationTurn>? harnessConversation = null;
        try
        {
            var currentScope = _liveSession.ScopeManager.GetCurrent()?.Scope;
            if (!await BeginPendingChatTurnAsync(question, currentScope))
            {
                PreserveAiDraft(question);
                return;
            }
            token.ThrowIfCancellationRequested();
            if (capturedAttachments.Length == 0 && IsCapabilityQuestion(question))
            {
                await AnswerCapabilitiesAsync(question, token);
                return;
            }
            var generation = _liveSession.ScopeManager.GetCurrent()!.Generation;
            if (!await EnsureArchiveReadyForQuestionAsync(token)) { PreserveAiDraft(question); return; }
            token.ThrowIfCancellationRequested();
            _liveSession.ScopeManager.GetActive(generation);
            if (client is IHarnessQuestionLifecycle lifecycle)
            {
                if (ensureRuntime is not null) await ensureRuntime(token);
                if (_prepareHarnessImages is not null)
                    imageAssets = await _prepareHarnessImages(capturedAttachments.Select(item => item.Id).ToArray(), token);
                else if (capturedAttachments.Any(item => AttachmentWorkspace.IsImageFormat(item.Format)))
                    throw new LocalAiException("image_reader_unavailable", "图片读取器尚未就绪；未将图片当成已读文字发送。");
                var scopedImages = includeImages && SelectedCount > 0 && _prepareHarnessImageMaterials is not null
                    ? await _prepareHarnessImageMaterials(generation, token) : null;
                var scopedFiles = includeFiles && SelectedCount > 0 && _prepareHarnessFileMaterials is not null
                    ? await _prepareHarnessFileMaterials(generation, token) : null;
                harnessQuestion = await lifecycle.BeginQuestionAsync(new(generation, model, reasoningEffort,
                    questionBudgetSettings?.TokenLimit ?? AiQuestionBudgetSettings.DefaultTokenLimit, CurrentChatSessionId, imageAssets,
                    questionBudgetSettings?.MaximumOutputTokens ?? AiQuestionBudgetSettings.DefaultMaximumOutputTokens)
                    { ImageMaterials = scopedImages, FileMaterials = scopedFiles }, token);
                harnessConversation = await PrepareHarnessHistoryAsync(harnessQuestion, _liveSession.ScopeManager.GetActive(generation).Scope,
                    capturedAttachments.Select(item => item.Id).ToHashSet(StringComparer.Ordinal), token);
                client = harnessQuestion;
                fullReadService = fullReadService?.WithClient(harnessQuestion);
            }
            if (fullReadService is not null)
            {
                var attachmentEvidence = await ReadCapturedAttachmentEvidenceAsync(capturedAttachments, capturedAttachmentWorkspace, token);
                _liveSession.ScopeManager.GetActive(generation);
                var unitLabel = attachmentEvidence.Count > 0 ? "条消息/附件分段" : "条归档消息";
                // What the model was actually given, not just the ticked boxes (vision, empty scope).
                var offered = harnessQuestion?.MediaOffer ?? default;
                AiRuntimeStatus = (offered.Images, offered.Files) switch
                {
                    (true, true) => "正在准备所选范围的完整归档文本与图片、文件目录；媒体内容由模型按需读取。",
                    (true, false) => "正在准备所选范围的完整归档文本与图片目录；图片由模型按需读取，本题不读取QQ文件。",
                    (false, true) => "正在准备所选范围的完整归档文本与文件目录；文件由模型按需读取，本题不读取QQ图片。",
                    _ => "正在准备所选范围的完整归档文本；本题不读取QQ图片和文件。"
                } + (includeImages && !offered.Images && harnessQuestion?.ImageReadStatus.CandidateImages > 0
                    ? "当前模型不支持看图，图片未提供给模型。" : string.Empty);
                var progressGate = new Lock();
                var acceptingProgress = true;
                var progress = new Progress<FullReadProgress>(update =>
                {
                    lock (progressGate)
                    {
                        if (!acceptingProgress) return;
                        if (_disposed || !_aiBusy || operationVersion != _aiOperationVersion || token.IsCancellationRequested) return;
                        try { _liveSession.ScopeManager.GetActive(generation); }
                        catch (Exception exception) when (exception is NoActiveScopeException or StaleScopeException) { return; }
                        CaptureHarnessContextUsage(harnessQuestion);
                        AiEvidenceNotice = $"全量阅读进度：已处理 {update.ProcessedMessages} / {update.TotalMessages} {unitLabel}。";
                        AiRuntimeStatus = update.Stage switch
                        {
                            "loading" => "正在核对所选范围全部归档，尚未调用模型。",
                            "reducing" => $"已读 {update.ProcessedMessages} / {update.TotalMessages} 条；正在合并所有分段发现，不是重新抽样。",
                            "complete" => $"已处理 {update.ProcessedMessages} / {update.TotalMessages} 条；正在整理最终回答。",
                            "connecting" => "正在连接模型服务；尚未收到本段回答。",
                            "waiting_model" => $"等待模型响应：本段 {update.BatchIndex}/{update.BatchCount}，范围 {update.TotalMessages} 条。整段返回后才计入已完成，不是实时阅读百分比。",
                            "streaming" => $"正在生成：本段 {update.BatchIndex}/{update.BatchCount}，已接收 {update.ReceivedCharacters} 字符；完成后核对引用。",
                            _ => $"正在全量阅读：已处理 {update.ProcessedMessages} / {update.TotalMessages} 条，第 {update.BatchIndex} / {update.BatchCount} 段。"
                        };
                        SetAiStage(update.Stage switch
                        {
                            "loading" => "准备材料",
                            "connecting" => "连接模型",
                            "waiting_model" => $"等待模型响应 · {update.BatchIndex}/{update.BatchCount} 段",
                            "streaming" => $"正在生成 · 已接收 {update.ReceivedCharacters} 字符",
                            "reducing" => "合并结果",
                            "complete" => "整理回答",
                            _ => $"准备第 {update.BatchIndex}/{update.BatchCount} 段"
                        });
                        if (update.Stage == "waiting_model") AiStreamingText = string.Empty;
                        else if (update.Stage == "streaming")
                            AiStreamingText = Presentation.StreamingPreviewText.Format(update.PreviewText);
                    }
                });
                var conversation = harnessConversation ?? GetConversationContext(_liveSession.ScopeManager.GetActive(generation).Scope);
                var prepared = await fullReadService.PrepareAsync(generation, model, question, token, conversation,
                    questionBudgetSettings, reasoningEffort, attachmentEvidence);
                token.ThrowIfCancellationRequested();
                _liveSession.ScopeManager.GetActive(generation);
                if (IsAiBudgetConfigured) ReportAiBudgetPreview(prepared.Preview);
                FullReadAiResult full;
                try { full = await fullReadService.ExecutePreparedAsync(prepared, progress, token); }
                finally
                {
                    // Queued progress must finish before final notices are captured or saved.
                    lock (progressGate) acceptingProgress = false;
                }
                token.ThrowIfCancellationRequested();
                _liveSession.ScopeManager.GetActive(generation);
                AiAnswer = full.Completion.Answer;
                AiEvidenceNotice = full.Notice;
                AppendHarnessPersistenceNotice(harnessQuestion);
                AppendHarnessImageNotices(imageAssets);
                if (QuestionUsedArchivedOnly) AiEvidenceNotice += "\n本题按已有归档回答；部分历史未核对，不能代表截至此刻的完整情况。";
                AiCitations = full.Citations;
                _answerTokenUsage = full.TokenUsage;
                _answerModelRequests = full.RequestCount;
                _answerUsageRequests = full.UsageReportedRequests;
                CaptureHarnessUsage(harnessQuestion);
                AiRuntimeStatus = full.RequestCount == 0 ? "未调用模型，不消耗模型额度。" :
                    attachmentEvidence.Count > 0
                        ? $"已完成 {full.ProcessedMessages} / {full.TotalMessages} {unitLabel}的全文处理；共 {_answerModelRequests} 次模型请求。请核对引用及未解析内容提示。"
                        : $"已完成所选归档 {full.ProcessedMessages} / {full.TotalMessages} 条的全量处理；共 {_answerModelRequests} 次模型请求。请核对引用，QQ 历史仍可能缺失。";
                AddChatTurn(question, full.RequestCount == 0 ? "本地范围检查" : $"{model} · {effort} · 全量", generation, token, full.SourceEvidence);
                return;
            }
            AiRuntimeStatus = "正在本地筛选当前范围的证据…";
            var evidence = await Task.Run(() => _localAiEvidence.Build(generation, question, token), token);
            token.ThrowIfCancellationRequested();
            evidence.EnsureScopeStillActive();
            AiEvidenceNotice = evidence.Notice;
            if (QuestionUsedArchivedOnly) AiEvidenceNotice += "\n本题按已有归档回答；部分历史未核对。";
            if (evidence.HasNoMatches)
            {
                AiAnswer = evidence.ScopedMessagesScanned == 0
                    ? "当前所选群和时间内没有已归档消息，不是模型故障。请在左侧调整参考时间，或连接 QQ 后同步该区段；不会自动扩大范围。"
                    : "当前授权群和时间内有归档，但没有找到与问题匹配的证据。请换关键词或缩小问题；这不代表群里从未提到。";
                AiRuntimeStatus = "未调用模型，不消耗订阅额度。";
                AddChatTurn(question, "本地检索", generation, token);
                return;
            }
            _ = evidence.GetSourceContextForSend();
            var request = new AiRequest(model, question + "\n检索限制：" + evidence.Notice,
                evidence.Entries.Select(entry => new AiEvidence(entry.MessageId, entry.OriginalText, entry.Citation)).ToArray())
            { ConversationTurns = harnessConversation ?? GetConversationContext(_liveSession.ScopeManager.GetActive(generation).Scope), ReasoningEffort = reasoningEffort };
            token.ThrowIfCancellationRequested();
            evidence.EnsureScopeStillActive();
            if (ensureRuntime is not null) await ensureRuntime(token);
            token.ThrowIfCancellationRequested();
            evidence.EnsureScopeStillActive();
            AiRuntimeStatus = $"正在请求{recipient}回答；仅发送当前检索片段。";
            SetAiStage("等待模型响应");
            var response = await client.CompleteAsync(request, token);
            token.ThrowIfCancellationRequested();
            evidence.EnsureScopeStillActive();
            if (response.Status != AiCompletionStatus.Completed)
                throw new LocalAiException("incomplete", "本次回答未完整生成或被模型拒绝；未保存为完成回答，可恢复问题后重试。");
            AiAnswer = response.Answer;
            _answerTokenUsage = response.Usage;
            _answerModelRequests = 1;
            _answerUsageRequests = response.Usage is null ? 0 : 1;
            CaptureHarnessUsage(harnessQuestion);
            AppendHarnessPersistenceNotice(harnessQuestion);
            AppendHarnessImageNotices(imageAssets);
            AiCitations = string.Join("\n", evidence.Entries.Select(entry => entry.Citation));
            AiRuntimeStatus = response.Status switch
            {
                AiCompletionStatus.Completed => "回答已返回。AI 可能出错，请核对下方原文出处；不是完整群历史结论。",
                AiCompletionStatus.Incomplete => "回答被服务截断，未完成；请缩小问题后重试。",
                _ => "模型未能完成回答，请根据原文核对或调整问题。"
            };
            if (response.Status != AiCompletionStatus.Completed) SetWorkspaceNotice(AiRuntimeStatus);
            AddChatTurn(question, $"{model} · {effort}", generation, token, request.Evidence);
        }
        catch (OperationCanceledException exception) { var budgetFailure = (IAiQuestionBudgetFailure?)CaptureHarnessBudgetFailure(harnessQuestion) ?? exception as IAiQuestionBudgetFailure;
            if (budgetFailure is not null) ReportAiBudgetFailure(budgetFailure);
            PreserveAiDraft(question); AiRuntimeStatus = "问题已取消或范围已改变；未展示旧范围回答，可恢复草稿。";
            DiagnosticEvents.Record(DiagnosticOperation.AskAi, DiagnosticOutcome.Cancelled, DiagnosticFailure.Cancelled); }
        catch (Exception exception) when (exception is NoActiveScopeException or StaleScopeException)
        { PreserveAiDraft(question); AiRuntimeStatus = "授权范围已变化，请按当前群和时间重新提问，可恢复草稿。"; }
        catch (Exception exception)
        {
            var harnessFailure = CaptureHarnessBudgetFailure(harnessQuestion);
            var budgetFailure = (IAiQuestionBudgetFailure?)harnessFailure ?? exception as IAiQuestionBudgetFailure;
            if (budgetFailure is not null) ReportAiBudgetFailure(budgetFailure);
            PreserveAiDraft(question);
            AiRuntimeStatus = harnessFailure?.Message ?? (exception is LocalAiException or CliProxyRuntimeException or AiQuestionBudgetException ? exception.Message : "本次 AI 请求未完成，未把失败当作成功。请检查订阅登录与模型状态。");
            if (_fullReadAiService is not null && !token.IsCancellationRequested)
                AiEvidenceNotice = "本次全量处理未完成；不展示部分结果冒充完整总结。" +
                    (budgetFailure is not null ? "\n" + budgetFailure.BudgetStatus.Summary : string.Empty);
            SetWorkspaceNotice(AiRuntimeStatus + (AiEvidenceNotice.Length == 0 ? string.Empty : "\n" + AiEvidenceNotice));
            DiagnosticEvents.Record(DiagnosticOperation.AskAi, DiagnosticOutcome.Failed,
                exception is LocalAiException { Code: "unauthorized" } ? DiagnosticFailure.Authentication : DiagnosticFailure.Unexpected);
        }
        finally
        {
            CaptureHarnessUsage(harnessQuestion);
            if (harnessQuestion is not null)
            {
                try { await harnessQuestion.DisposeAsync(); }
                catch { SetWorkspaceNotice("本次模型任务的结束清理未能确认；回答和本机历史保留，请重试连接模型。"); }
            }
            foreach (var image in imageAssets) image.Dispose();
            await MarkPendingChatTurnInterruptedAsync();
            await ChatHistorySaveTask;
            DiagnosticEvents.Record(DiagnosticOperation.SaveHistory,
                ChatHistoryLastSaveSucceeded ? DiagnosticOutcome.Succeeded : DiagnosticOutcome.Failed,
                ChatHistoryLastSaveSucceeded ? DiagnosticFailure.None : DiagnosticFailure.StorageDenied);
            if (!string.IsNullOrWhiteSpace(AiAnswer))
                DiagnosticEvents.Record(DiagnosticOperation.AskAi, DiagnosticOutcome.Succeeded,
                    milliseconds: _aiStopwatch?.ElapsedMilliseconds ?? 0, tokens: _answerTokenUsage?.TotalTokens ?? 0);
            FinishAiOperation();
        }
    }

    private void PreserveAiDraft(string question)
    {
        _failedAiDraft = question;
        OnPropertyChanged(nameof(HasRecoverableAiDraft));
    }

    private void InvalidateLocalAiAnswer(bool clearHistory = false)
    {
        _aiOperation?.Cancel();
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
    }
}
