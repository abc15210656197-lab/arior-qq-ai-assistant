using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

/// <summary>What a single-conversation action in 存储管理 removes.</summary>
public enum StorageConversationCleanupKind
{
    /// <summary>The conversation's local copies of QQ images and files and their parsed text; messages stay.</summary>
    Cache,
    /// <summary>The conversation's archived messages as well as its files.</summary>
    Everything
}

/// <summary>
/// Per-conversation cleanup (删除缓存文件 / 全部删除). Each action goes through the same exact preview as the
/// time-range plan and runs only with the identity of that preview after an explicit confirmation.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private StorageCleanupPlan? _conversationCleanupPlan;
    private StorageConversationCleanupKind _conversationCleanupKind;
    private string _conversationCleanupName = string.Empty;

    public bool HasStorageConversations => _storageConversationOptions.Count > 0;
    public bool CanStartConversationCleanup => CanReadStorageManagement;
    public StorageCleanupPlan? ConversationCleanupPreview => _conversationCleanupPlan;
    public StorageConversationCleanupKind ConversationCleanupKind => _conversationCleanupKind;
    private bool ConversationCleanupBlocked => HasAnyActiveChatQuestion || HasPendingChatMaterialReads || HasOtherChatMaterialUsers || StorageHistoryIsActive;
    public bool CanExecuteConversationCleanup => CanReadStorageManagement && !ConversationCleanupBlocked && _conversationCleanupPlan is { HasChanges: true };

    internal static StorageCleanupContent ConversationCleanupContent(StorageConversationCleanupKind kind) => kind == StorageConversationCleanupKind.Everything
        ? StorageCleanupContent.Messages | StorageCleanupContent.ManagedFiles | StorageCleanupContent.ParsedCache
        : StorageCleanupContent.ManagedFiles | StorageCleanupContent.ParsedCache;

    public string ConversationCleanupTitle => _conversationCleanupKind == StorageConversationCleanupKind.Everything ? "全部删除" : "删除缓存文件";

    public string ConversationCleanupConfirmationText
    {
        get
        {
            if (_conversationCleanupPlan is not { } plan) return string.Empty;
            var lines = new List<string>();
            if (_conversationCleanupKind == StorageConversationCleanupKind.Everything)
            {
                lines.Add($"全部删除“{_conversationCleanupName}”在本机的记录：");
                lines.Add(string.Empty);
                lines.Add($"消息 {plan.Messages:N0} 条 · 文件 {plan.Files:N0} 个");
            }
            else
            {
                lines.Add($"删除“{_conversationCleanupName}”的缓存文件：");
                lines.Add(string.Empty);
                lines.Add($"文件 {plan.Files:N0} 个（QQ 图片、文件的本机副本和解析缓存）");
            }
            lines.Add($"预计释放文件 {FormatLibraryBytes(plan.PhysicalFileBytes)}，数据库内容 {FormatLibraryBytes(plan.LogicalDatabaseBytes)}");
            lines.AddRange(plan.Notices);
            lines.Add(string.Empty);
            if (_conversationCleanupKind == StorageConversationCleanupKind.Everything)
            {
                lines.Add("只删除本机记录，QQ 中的消息不受影响。");
                lines.Add("删除的时段以后不会自动补查；需要时可在“按时间清理”中重新允许。");
            }
            else
            {
                lines.Add("消息保留。需要时可再从 QQ 获取文件，QQ 上已过期的无法取回。");
            }
            lines.Add("当前对话和正在使用的附件不会删除。删除后不能撤销，确定删除吗？");
            return string.Join("\n", lines);
        }
    }

    /// <summary>
    /// Builds the exact preview for one conversation. Nothing is deleted here, and nothing else is read: no storage
    /// statistics, program versions or scratch files; those are refreshed only after a confirmed deletion.
    /// </summary>
    /// <param name="cancellation">Cancelled when the confirmation showing this preview is cancelled; the preview is then dropped.</param>
    public Task PreviewConversationCleanupAsync(string conversationId, StorageConversationCleanupKind kind, CancellationToken cancellation = default)
    {
        if (!CanStartConversationCleanup || _storageConversationOptions.FirstOrDefault(item => item.Id == conversationId) is not { } option)
            return Task.CompletedTask;
        // The service keeps one preview; any earlier plan is no longer valid.
        InvalidateStorageCleanupPlan();
        var selection = new StorageCleanupSelection(DateTimeOffset.UtcNow, [option.Id], ConversationCleanupContent(kind),
            AttachedDocuments.Select(item => item.Id).ToArray(), CurrentChatSessionId, ConversationScopedOnly: true);
        var version = _storageSelectionVersion;
        return RunStorageManagementAsync($"正在计算“{option.Name}”可删除的内容…", true, async (service, token) =>
        {
            var plan = await Task.Run(() => service.PreviewCleanupAsync(selection, token), token);
            token.ThrowIfCancellationRequested();
            if (_disposed || version != _storageSelectionVersion) { SetStorageStatus("选项或当前对话已变化，请重新操作。", true); return; }
            RequireMatchingPlan(plan, selection);
            _conversationCleanupPlan = plan; _conversationCleanupKind = kind; _conversationCleanupName = option.Name;
            RefreshConversationCleanupProperties();
            SetStorageStatus(!plan.HasChanges ? $"“{option.Name}”没有可删除的内容。" :
                ConversationCleanupBlocked ? "正在提问、读取资料或补查消息；结束后再删除。" : "已计算可删除的内容；确认后才会删除。",
                plan.HasChanges && ConversationCleanupBlocked);
        }, cancellation);
    }

    // Only the view's confirmation handler passes this exact preview identity.
    public Task ExecuteConversationCleanupAsync(string confirmedPlanId)
    {
        if (!CanExecuteConversationCleanup || _conversationCleanupPlan is not { } plan || plan.Id != confirmedPlanId) return Task.CompletedTask;
        ClearConversationCleanupPlan();
        return RunConfirmedStorageCleanupAsync(confirmedPlanId);
    }

    /// <summary>The user declined the confirmation: the preview can no longer run.</summary>
    public void CancelConversationCleanup()
    {
        if (_conversationCleanupPlan is null) return;
        ClearConversationCleanupPlan();
        SetStorageStatus("已取消，没有删除任何内容。");
    }

    private void ClearConversationCleanupPlan()
    {
        if (_conversationCleanupPlan is null) return;
        _conversationCleanupPlan = null; RefreshConversationCleanupProperties();
    }

    private void RefreshConversationCleanupProperties()
    {
        foreach (var name in new[] { nameof(ConversationCleanupPreview), nameof(ConversationCleanupKind), nameof(ConversationCleanupTitle),
            nameof(ConversationCleanupConfirmationText), nameof(CanExecuteConversationCleanup) }) OnPropertyChanged(name);
        _storageConfirmation?.Refresh();
    }
}
