using System.IO;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private AriorMemoryDocument? _memoryDocument;
    private Action? _onMemoryDocumentChanged;
    private string? _memoryDocumentSnapshot;
    private string _memoryDocumentDisplaySnapshot = string.Empty;
    private string _memoryDocumentDraft = string.Empty;
    private string _memoryDocumentStatus = string.Empty;
    private Func<bool, PersonalMemoryMigrationResult>? _mergePersonalMemory;
    private AcademicWorkflowController? _academicFeedback;
    private string _academicFeedbackText = "暂无学业反馈。";
    private string _academicFeedbackStatus = string.Empty;
    private bool _hasAcademicFeedback;
    private long _academicFeedbackReadVersion;

    public string MemoryDocumentFilePath => AriorMemoryDocument.FilePath;
    public bool CanEditMemoryDocument => _memoryDocumentSnapshot is not null;
    internal bool HasUnsavedMemoryDocumentDraft => _memoryDocumentSnapshot is not null &&
        !string.Equals(MemoryDocumentDraft, _memoryDocumentDisplaySnapshot, StringComparison.Ordinal);
    public RelayCommand? ReloadMemoryDocumentCommand { get; private set; }
    public RelayCommand? SaveMemoryDocumentCommand { get; private set; }
    public AsyncRelayCommand? ClearAcademicFeedbackCommand { get; private set; }
    public string AcademicFeedbackText
    {
        get => _academicFeedbackText;
        private set => SetProperty(ref _academicFeedbackText, value);
    }
    public string AcademicFeedbackStatus
    {
        get => _academicFeedbackStatus;
        private set => SetProperty(ref _academicFeedbackStatus, value);
    }
    public string MemoryDocumentDraft
    {
        get => _memoryDocumentDraft;
        set
        {
            if (!SetProperty(ref _memoryDocumentDraft, value)) return;
            MemoryDocumentStatus = string.Empty;
            SaveMemoryDocumentCommand?.NotifyCanExecuteChanged();
        }
    }
    public string MemoryDocumentStatus
    {
        get => _memoryDocumentStatus;
        private set => SetProperty(ref _memoryDocumentStatus, value);
    }

    public void ConfigureMemoryDocument(AriorMemoryDocument document, Action? onMemoryDocumentChanged = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        _memoryDocument = document;
        _onMemoryDocumentChanged = onMemoryDocumentChanged;
        ReloadMemoryDocumentCommand = new RelayCommand(() => LoadMemoryDocument(showStatus: true));
        SaveMemoryDocumentCommand = new RelayCommand(SaveMemoryDocument, () =>
            HasUnsavedMemoryDocumentDraft);
        OnPropertyChanged(nameof(ReloadMemoryDocumentCommand));
        OnPropertyChanged(nameof(SaveMemoryDocumentCommand));
        LoadMemoryDocument(showStatus: false);
    }

    internal void ConfigureAcademicFeedback(AcademicWorkflowController workflow)
    {
        DisposeLearningSettings();
        _academicFeedback = workflow;
        UseRuleGroupReviewDefaults(workflow);
        ClearAcademicFeedbackCommand = new AsyncRelayCommand(ClearAcademicFeedbackAsync, () => _hasAcademicFeedback);
        ConfigureLearningSettings();
        SubscribeLearningChanges(workflow);
        OnPropertyChanged(nameof(ClearAcademicFeedbackCommand));
        NotifyAcademicChatCommands();
        PropertyChanged += OnMemorySettingsVisibilityChanged;
    }

    private void OnMemorySettingsVisibilityChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
    {
        if (change.PropertyName != nameof(IsMemoryDataVisible) || !IsMemoryDataVisible) return;
        if (_memoryDocumentSnapshot is null || !HasUnsavedMemoryDocumentDraft)
            LoadMemoryDocument(showStatus: false);
        TryMergePersonalMemory();
        _ = RefreshAcademicFeedbackAsync();
        _ = RefreshLearningAsync(loadModels: true);
    }

    internal void ConfigurePersonalMemoryMigration(Func<bool, PersonalMemoryMigrationResult> merge)
    {
        _mergePersonalMemory = merge;
        TryMergePersonalMemory();
    }

    private void TryMergePersonalMemory()
    {
        if (_disposed || !CanEditMemoryDocument || _mergePersonalMemory is not { } merge) return;
        try
        {
            // Runs synchronously on the editor's dispatcher. No user keystroke can race between
            // this dirty check and its short local CAS; an external editor is handled by the CAS.
            var result = merge(HasUnsavedMemoryDocumentDraft);
            if (result == PersonalMemoryMigrationResult.Completed)
            {
                LoadMemoryDocument(showStatus: false);
                MemoryDocumentStatus = "已合并原个人资料，以这里的内容为准。";
                QueueSelectionCostRefresh(inputsChanged: true);
            }
            else if (result == PersonalMemoryMigrationResult.DeferredForDraft)
                MemoryDocumentStatus = "当前草稿已保留，保存后再补全原个人资料。";
            else if (result == PersonalMemoryMigrationResult.RetryNeeded)
                MemoryDocumentStatus = "文档正在被其他程序修改，当前草稿已保留，下次打开时重试合并。";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            MemoryDocumentStatus = "个人资料合并尚未完成，当前草稿已保留，下次打开时重试。";
        }
    }

    private string? ReadWorkspaceMemoryForQuestion() => _readWorkspaceMemory is { } read && ReadWorkspaceMemory(read) is { } memory
        ? MemoryDisplayText.Clean(memory) : null;

    private async Task RefreshAcademicFeedbackAsync()
    {
        if (_disposed || _academicFeedback is not { } workflow) return;
        var version = ++_academicFeedbackReadVersion;
        try
        {
            var entries = (await Task.Run(workflow.ReadFeedback)).Where(entry => entry.WasPendingReview).ToArray();
            if (_disposed || version != _academicFeedbackReadVersion) return;
            _hasAcademicFeedback = entries.Length > 0;
            AcademicFeedbackText = _hasAcademicFeedback ? string.Join("\n\n", entries.Select(entry =>
                $"{entry.AtUtc.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm} · {AcademicWorkflowStore.FeedbackActionLabel(entry.Action)}\n" +
                DescribeFeedbackValue(entry.Before) + (entry.After is { } after ? "\n修改为 " + DescribeFeedbackValue(after) : "") +
                (entry.Reason is { } reason ? "\n理由 " + reason : ""))) : "暂无学业反馈。";
            ClearAcademicFeedbackCommand?.NotifyCanExecuteChanged();
        }
        catch (Exception) { if (!_disposed && version == _academicFeedbackReadVersion) AcademicFeedbackStatus = "暂时无法读取学业反馈。"; }
    }

    private async Task ClearAcademicFeedbackAsync()
    {
        if (_academicFeedback is not { } workflow || _disposed) return;
        try
        {
            await workflow.ClearFeedbackAsync();
            if (_disposed) return;
            AcademicFeedbackStatus = "已清除本机学业反馈。";
            QueueSelectionCostRefresh(inputsChanged: true);
            await RefreshAcademicFeedbackAsync();
        }
        catch (Exception) { if (!_disposed) AcademicFeedbackStatus = "未能清除学业反馈，请重试。"; }
    }

    private static string DescribeFeedbackValue(AcademicFeedbackValue value) => string.Join(" · ", new[]
    {
        value.Title, value.Kind switch
        {
            AcademicItemKind.Task => "待办",
            AcademicItemKind.Notice => "通知",
            _ => "日程"
        }, value.Course,
        value.Date?.ToString("yyyy-MM-dd"), value.Time?.ToString("HH:mm"), value.EndTime?.ToString("HH:mm"),
        value.Location, value.Details
    }.Where(text => !string.IsNullOrWhiteSpace(text)));

    private void LoadMemoryDocument(bool showStatus)
    {
        if (_memoryDocument is not { } document) return;
        try
        {
            _memoryDocumentSnapshot = document.Read();
            _memoryDocumentDisplaySnapshot = MemoryDisplayText.Clean(_memoryDocumentSnapshot);
            MemoryDocumentDraft = _memoryDocumentDisplaySnapshot;
            MemoryDocumentStatus = showStatus ? "已读取本机文档。" : string.Empty;
            if (showStatus)
            {
                QueueSelectionCostRefresh(inputsChanged: true);
                _onMemoryDocumentChanged?.Invoke();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            _memoryDocumentSnapshot = null;
            MemoryDocumentStatus = "无法读取记忆文档，请检查 D 盘、文件权限和 UTF-8 格式后重新读取。";
        }
        OnPropertyChanged(nameof(CanEditMemoryDocument));
        SaveMemoryDocumentCommand?.NotifyCanExecuteChanged();
    }

    private void SaveMemoryDocument()
    {
        if (_memoryDocument is not { } document || _memoryDocumentSnapshot is not { } snapshot) return;
        try
        {
            var markdown = MemoryDisplayText.Clean(PersonalMemoryPolicy.CompleteLegacyProfile(MemoryDocumentDraft, null));
            if (!document.SaveIfUnchanged(markdown, snapshot))
            {
                MemoryDocumentStatus = "本机文档已有外部修改。可先复制当前草稿，再重新读取和合并。";
                return;
            }
            LoadMemoryDocument(showStatus: false);
            if (CanEditMemoryDocument)
            {
                MemoryDocumentStatus = "已保存。下次提问和下一批后台整理会读取新内容。";
                QueueSelectionCostRefresh(inputsChanged: true);
                _onMemoryDocumentChanged?.Invoke();
                TryMergePersonalMemory();
            }
        }
        catch (InvalidDataException)
        {
            MemoryDocumentStatus = "未能保存。请确认内容是 48 KiB 以内的 UTF-8 文本，并检查文件权限。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            MemoryDocumentStatus = "无法保存记忆文档，请检查文件权限后重试。";
        }
    }
}
