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
    // Answered on this computer without a model: the stated fact becomes a card the user saves or drops. With one
    // group chosen for the chat it is offered for that group, otherwise for every group.
    private void AnswerRememberRequest(string question, string fact, QueryScope? scope, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_academicFeedback is not { } workflow) return;
        var group = scope is { GroupIds.Count: 1 }
            ? Groups.FirstOrDefault(option => option.GroupId == scope.GroupIds.First() && option.IsGroup && !option.IsBulkSelectionIgnored)
            : null;
        var text = MemoryDisplayText.Clean(fact).Trim();
        var (kind, key) = AcademicKnowledgeText.ReadStatement(text);
        var proposal = new KnowledgeChatProposalViewModel(text, KnowledgeCardsView.KindLabel(kind), group?.GroupId, group?.DisplayName,
            target => workflow.SaveChatKnowledgeCardAsync(kind, text, key, target));
        AiAnswer = "这句话可以作为知识存入记忆，帮助以后看懂群消息。确认后保存，之后可在记忆管理里修改或删除。";
        AiEvidenceNotice = "本地整理 · 未读取 QQ 归档。";
        AiRuntimeStatus = "未调用模型，不消耗订阅额度。";
        AddChatTurn(question, "记忆预览", null, token, includeInModelContext: false,
            knowledgeProposals: new ObservableCollection<KnowledgeChatProposalViewModel>([proposal]));
    }
}
