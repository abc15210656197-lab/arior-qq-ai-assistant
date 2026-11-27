using System.Collections.ObjectModel;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.ViewModels;

/// <summary>
/// A piece of knowledge the user asked chat to remember ("记住：老地方是仙二201"), shown as a card that is saved to
/// memory only when the user says so.
/// </summary>
public sealed class KnowledgeChatProposalViewModel : ObservableObject
{
    private readonly Func<string?, Task> _save;
    private readonly string? _groupId;
    private bool _busy;
    private bool _resolved;
    private string _statusText = string.Empty;

    internal KnowledgeChatProposalViewModel(string text, string kindLabel, string? groupId, string? groupName,
        Func<string?, Task> save)
    {
        Text = text;
        KindLabel = kindLabel;
        _groupId = groupId;
        _save = save;
        ScopeLabel = groupId is null ? "存入整体知识，对所有群适用" : $"存入“{groupName}”的知识";
        SaveLabel = groupId is null ? "存入记忆" : "存入这个群";
        SaveCommand = new AsyncRelayCommand(() => SaveAsync(_groupId, groupId is null ? "✓ 已存入整体知识" : "✓ 已存入这个群的知识"),
            () => !_busy && !_resolved);
        SaveEveryGroupCommand = new AsyncRelayCommand(() => SaveAsync(null, "✓ 已存入整体知识"),
            () => !_busy && !_resolved && _groupId is not null);
        DismissCommand = new RelayCommand(() =>
        {
            if (_busy || _resolved) return;
            _resolved = true;
            StatusText = "已放弃";
            NotifyState();
        }, () => !_busy && !_resolved);
    }

    public string Text { get; }
    public string KindLabel { get; }
    public string ScopeLabel { get; }
    public string SaveLabel { get; }
    public bool HasGroup => _groupId is not null;
    public bool IsPending => !_resolved;
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public AsyncRelayCommand SaveCommand { get; }
    public AsyncRelayCommand SaveEveryGroupCommand { get; }
    public RelayCommand DismissCommand { get; }

    private async Task SaveAsync(string? groupId, string doneText)
    {
        if (_busy || _resolved) return;
        _busy = true;
        StatusText = "正在保存…";
        NotifyState();
        try
        {
            await _save(groupId);
            _resolved = true;
            StatusText = doneText;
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
        SaveCommand.NotifyCanExecuteChanged();
        SaveEveryGroupCommand.NotifyCanExecuteChanged();
        DismissCommand.NotifyCanExecuteChanged();
    }
}

public sealed partial class MainWindowViewModel
{
    public AsyncRelayCommand SaveToMemoryCommand { get; private set; } = null!;

    /// <summary>
    /// Shown directly under the composer when no QQ group is selected on the left and the user typed text,
    /// giving a one-click entry to the memory preview confirmation flow without needing any fixed prefix.
    /// </summary>
    public bool CanSaveToMemoryPrompt => IsAiAvailable && !_disposed && !_historyDraining && !_aiBusy &&
        !IsAttachmentBusy && !IsFileLibraryBusy && !IsStorageManagementBusy && !IsSharedStorageBusy &&
        _academicFeedback is not null && SelectedCount == 0 && !HasAttachments &&
        !string.IsNullOrWhiteSpace(AiQuestion) && AiQuestion.Trim().Length <= AcademicKnowledgeCard.MaximumUserTextLength;

    private void InitializeKnowledgeChat()
    {
        SaveToMemoryCommand = new AsyncRelayCommand(SaveToMemoryAsync, () => CanSaveToMemoryPrompt);
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SelectedCount))
                NotifyKnowledgeChatCommands();
        };
    }

    private void NotifyKnowledgeChatCommands()
    {
        OnPropertyChanged(nameof(CanSaveToMemoryPrompt));
        SaveToMemoryCommand?.NotifyCanExecuteChanged();
    }

    private async Task SaveToMemoryAsync()
    {
        if (!CanSaveToMemoryPrompt || _academicFeedback is null) return;
        var rawInput = AiQuestion.Trim();
        AiQuestion = string.Empty;
        _failedAiDraft = string.Empty;
        OnPropertyChanged(nameof(HasRecoverableAiDraft));
        var token = StartAiOperation(question: true);
        AiPendingQuestion = rawInput;
        AiAnswer = string.Empty;
        AiCitations = string.Empty;
        try
        {
            if (!await BeginPendingChatTurnAsync(rawInput, scope: null, includeInModelContext: false))
            {
                PreserveAiDraft(rawInput);
                return;
            }
            token.ThrowIfCancellationRequested();
            AnswerRememberRequest(rawInput, rawInput, scope: null, token, routedByModel: false);
        }
        catch (OperationCanceledException)
        {
            PreserveAiDraft(rawInput);
            AiRuntimeStatus = "已取消记忆预览，草稿可恢复。";
            RecordAiFailure(rawInput, AiRuntimeStatus, cancelled: true);
        }
        catch (Exception)
        {
            PreserveAiDraft(rawInput);
            AiRuntimeStatus = "未能生成记忆预览卡片，请重试。";
            RecordAiFailure(rawInput, AiRuntimeStatus, cancelled: false);
            SetWorkspaceNotice(AiRuntimeStatus);
        }
        finally
        {
            await MarkPendingChatTurnInterruptedAsync();
            await ChatHistorySaveTask;
            FinishAiOperation();
        }
    }

    // Turns a stated or semantically routed fact into a preview card the user explicitly saves or drops.
    // Never writes silently: with one group chosen (unless explicitly global) it targets that group, otherwise global.
    private void AnswerRememberRequest(string question, string fact, QueryScope? scope, CancellationToken token,
        string? memoryKind = null, string? memoryKey = null, string? memoryScope = null,
        bool routedByModel = false, string? modelLabel = null)
    {
        token.ThrowIfCancellationRequested();
        if (_academicFeedback is not { } workflow) return;
        var forceGlobal = string.Equals(memoryScope, "global", StringComparison.OrdinalIgnoreCase);
        var group = !forceGlobal && scope is { GroupIds.Count: 1 }
            ? Groups.FirstOrDefault(option => option.GroupId == scope.GroupIds.First() && option.IsGroup && !option.IsBulkSelectionIgnored)
            : null;
        var text = MemoryDisplayText.Clean(fact).Trim();
        if (text.Length == 0) text = MemoryDisplayText.Clean(question).Trim();
        if (text.Length > AcademicKnowledgeCard.MaximumUserTextLength)
            text = text[..AcademicKnowledgeCard.MaximumUserTextLength];
        var (inferredKind, inferredKey) = AcademicKnowledgeText.ReadStatement(text);
        var kind = ParseRoutedKnowledgeKind(memoryKind) ?? inferredKind;
        var cleanedKey = string.IsNullOrWhiteSpace(memoryKey) ? null : MemoryDisplayText.Clean(memoryKey).Trim();
        var key = cleanedKey is { Length: > 0 and <= AcademicKnowledgeCard.MaximumKeyLength } && !cleanedKey.Contains('\n')
            ? cleanedKey
            : inferredKey;
        if (kind == AcademicKnowledgeKind.Overview) key = null;
        var proposal = new KnowledgeChatProposalViewModel(text, KnowledgeCardsView.KindLabel(kind), group?.GroupId, group?.DisplayName,
            target => workflow.SaveChatKnowledgeCardAsync(kind, text, key, target));
        AiAnswer = "这句话可以作为知识存入记忆，帮助以后看懂群消息。确认后保存，之后可在记忆管理里修改或删除。";
        AiEvidenceNotice = routedByModel ? "语义识别为记忆 · 未读取 QQ 归档。" : "本地整理 · 未读取 QQ 归档。";
        AiRuntimeStatus = routedByModel ? "已生成记忆预览卡片，请确认后保存。" : "未调用模型，不消耗订阅额度。";
        AddChatTurn(question, modelLabel ?? "记忆预览", null, token, includeInModelContext: false,
            knowledgeProposals: new ObservableCollection<KnowledgeChatProposalViewModel>([proposal]));
    }

    private static AcademicKnowledgeKind? ParseRoutedKnowledgeKind(string? kind) =>
        kind?.Trim().ToLowerInvariant() switch
        {
            "wording" => AcademicKnowledgeKind.Wording,
            "person" => AcademicKnowledgeKind.Person,
            "place" => AcademicKnowledgeKind.Place,
            "convention" => AcademicKnowledgeKind.Convention,
            "my_relation" => AcademicKnowledgeKind.MyRelation,
            "overview" => AcademicKnowledgeKind.Overview,
            _ => null
        };
}
