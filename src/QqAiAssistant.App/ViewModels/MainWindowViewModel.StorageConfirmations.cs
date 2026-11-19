namespace QqAiAssistant.App.ViewModels;

/// <summary>
/// In-app confirmations of 存储管理. Each opens at once; one that needs an exact preview shows "正在计算…" and fills in
/// the counts when the preview arrives. Only the action bound to the shown preview runs, once, and a cancelled or
/// superseded preview is never shown or run. The existing identity gates (plan id, captured names and ids) still apply.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private const string StorageConfirmationStaleText = "预览已失效（选项、当前对话或附件已变化），请关闭后重新操作。";
    private const string StorageConfirmationBusyText = "正在提问、读取资料或补查消息；结束或暂停后才能确认。";
    private StorageConfirmation? _storageConfirmation;

    /// <summary>The open confirmation, shown over the storage page; null when none is open.</summary>
    public StorageConfirmation? StorageConfirmation
    {
        get => _storageConfirmation;
        private set
        {
            if (!SetProperty(ref _storageConfirmation, value)) return;
            OnPropertyChanged(nameof(HasStorageConfirmation)); RefreshCacheProperties();
        }
    }
    public bool HasStorageConfirmation => _storageConfirmation is not null;
    /// <summary>The preview or the confirmed action of the open confirmation.</summary>
    public Task StorageConfirmationTask { get; private set; } = Task.CompletedTask;

    /// <summary>删除缓存文件 / 全部删除 for one conversation: opens now, previews in the background.</summary>
    public StorageConfirmation? BeginConversationCleanup(string conversationId, StorageConversationCleanupKind kind)
    {
        if (_storageConfirmation is not null || !CanStartConversationCleanup ||
            _storageConversationOptions.FirstOrDefault(item => item.Id == conversationId) is not { } option) return null;
        var everything = kind == StorageConversationCleanupKind.Everything;
        var confirmation = OpenStorageConfirmation(new(everything ? "全部删除" : "删除缓存文件", everything ? "全部删除" : "删除缓存文件", true,
            $"正在计算“{option.Name}”可删除的内容…", CancelStorageConfirmation, Confirm) { Declined = ClearConversationCleanupPlan });
        StorageConfirmationTask = CompleteConversationConfirmationAsync(confirmation, option.Id, kind);
        return confirmation;
    }

    private async Task CompleteConversationConfirmationAsync(StorageConfirmation confirmation, string conversationId, StorageConversationCleanupKind kind)
    {
        await PreviewConversationCleanupAsync(conversationId, kind, confirmation.Token);
        if (!IsPendingConfirmation(confirmation))
        {
            // Cancelled or replaced: the preview it produced (if any) can never run.
            if (_conversationCleanupPlan is { } stale && stale.Selection.ConversationIds.SequenceEqual([conversationId])) ClearConversationCleanupPlan();
            return;
        }
        if (_conversationCleanupPlan is not { HasChanges: true } plan || _conversationCleanupKind != kind ||
            !plan.Selection.ConversationIds.SequenceEqual([conversationId]))
        {
            ClearConversationCleanupPlan();
            confirmation.SetUnavailable(StorageStatus, StorageStatusIsError);
            return;
        }
        var planId = plan.Id;
        confirmation.SetReady(ConversationCleanupConfirmationText,
            () => _conversationCleanupPlan?.Id != planId ? StorageConfirmationStaleText : !CanExecuteConversationCleanup ? StorageConfirmationBusyText : null,
            () => ExecuteConversationCleanupAsync(planId));
    }

    /// <summary>清理所选 in 缓存文件: opens now and computes the exact plan for the ticked kinds.</summary>
    public StorageConfirmation? BeginCacheCleanup()
    {
        if (!CanStartCacheCleanup) return null;
        var confirmation = OpenStorageConfirmation(new("清理缓存", "清理", true, "正在核对所选缓存的确切内容…", CancelStorageConfirmation, Confirm)
        {
            Declined = () => { _cacheCleanupPlan = null; _cachePreviewReady = false; RefreshCacheProperties(); }
        });
        StorageConfirmationTask = CompleteCacheConfirmationAsync(confirmation);
        return confirmation;
    }

    private async Task CompleteCacheConfirmationAsync(StorageConfirmation confirmation)
    {
        await PreviewCacheCleanupAsync(confirmation.Token);
        if (!IsPendingConfirmation(confirmation)) { _cacheCleanupPlan = null; _cachePreviewReady = false; RefreshCacheProperties(); return; }
        if (!_cachePreviewReady) { confirmation.SetUnavailable(StorageStatus, StorageStatusIsError); return; }
        var temporary = CacheCleanTemporary && _storageTemporary is { Bytes: > 0 };
        if (!temporary && _cacheCleanupPlan is not { HasChanges: true })
        {
            _cacheCleanupPlan = null; _cachePreviewReady = false; RefreshCacheProperties();
            confirmation.SetUnavailable("所选缓存目前没有可清理的内容；没有删除任何内容。", false);
            return;
        }
        var planId = _cacheCleanupPlan?.Id;
        confirmation.SetReady(CacheCleanupConfirmationText,
            () => !_cachePreviewReady || _cacheCleanupPlan?.Id != planId ? StorageConfirmationStaleText : !CanExecuteCacheCleanup ? StorageConfirmationBusyText : null,
            () => CleanCacheAsync(planId));
    }

    /// <summary>删除所选… in 旧版本程序: nothing to compute; the ticked versions are captured now.</summary>
    public StorageConfirmation? BeginReleaseCleanup()
    {
        if (_storageConfirmation is not null || !CanCleanOldReleases) return null;
        var names = CaptureSelectedReleaseNames();
        if (names.Count == 0) return null;
        var confirmation = OpenStorageConfirmation(new("删除旧版本程序", "删除", true, string.Empty, CancelStorageConfirmation, Confirm));
        confirmation.SetReady(StorageReleaseConfirmationText(names),
            () => !CaptureSelectedReleaseNames().SequenceEqual(names, StringComparer.Ordinal) ? "所选版本已变化，请关闭后重新选择。" :
                !CanCleanOldReleases ? "正在进行其他存储操作，请稍候。" : null,
            () => CleanOldReleasesAsync(names));
        return confirmation;
    }

    /// <summary>确认清理此计划… in 按时间清理: shows the preview already generated on the page.</summary>
    public StorageConfirmation? BeginStorageCleanupConfirmation()
    {
        if (_storageConfirmation is not null || !CanExecuteStorageCleanup || _storageCleanupPlan is not { } plan) return null;
        var planId = plan.Id;
        // Declining keeps the preview on the page, as before; only this identity can run.
        var confirmation = OpenStorageConfirmation(new("确认清理助手存储", "永久删除", true, string.Empty, CancelStorageConfirmation, Confirm));
        confirmation.SetReady(StorageCleanupConfirmationText,
            () => _storageCleanupPlan?.Id != planId ? StorageConfirmationStaleText : !CanExecuteStorageCleanup ? StorageFilterValidationText : null,
            () => ExecuteStorageCleanupAsync(planId));
        return confirmation;
    }

    /// <summary>允许补查已清理区段…: the affected conversations are captured now.</summary>
    public StorageConfirmation? BeginStorageRestoreConfirmation()
    {
        if (_storageConfirmation is not null || !CanRestoreStorageRanges) return null;
        var ids = CaptureStorageRestoreConversationIds();
        if (ids.Count == 0) return null;
        var confirmation = OpenStorageConfirmation(new("允许重新补查已清理区段", "允许补查", false, string.Empty, CancelStorageConfirmation, Confirm)
        { CancelledText = "已取消，没有更改补查设置。" });
        confirmation.SetReady(StorageRestoreConfirmationText(ids),
            () => !CaptureStorageRestoreConversationIds().ToHashSet(StringComparer.Ordinal).SetEquals(ids) ? "会话选择已变化，请关闭后重新操作。" :
                !CanRestoreStorageRanges ? "正在补查消息或进行其他存储操作；结束后才能解除。" : null,
            () => RestoreStorageRangesAsync(ids));
        return confirmation;
    }

    /// <summary>删除助手副本 in 文件库: the selected file is captured now.</summary>
    public StorageConfirmation? BeginFileLibraryDelete()
    {
        if (_storageConfirmation is not null || !CanDeleteFileLibraryItem || SelectedFileLibraryItem is not { } selected) return null;
        var id = selected.Item.Id;
        var confirmation = OpenStorageConfirmation(new("删除助手副本", "删除", true, string.Empty, CancelStorageConfirmation, Confirm)
        { CancelledText = null, Result = () => (FileLibraryStatus, FileLibraryStatusIsError) });
        confirmation.SetReady($"删除“{selected.DisplayName}”在助手中的原件、预览和解析缓存。\n\n" +
            "不会删除你原来的本机来源文件，也不会撤回 QQ 消息。QQ 原件可能无法再次下载，请确认不再需要。\n\n" +
            "数据库中清除的空间供后续复用，数据库文件不一定立即缩小。删除后不能撤销。",
            () => SelectedFileLibraryItem?.Item.Id != id ? "所选文件已变化，请关闭后重新选择。" :
                !CanDeleteFileLibraryItem ? "正在提问、读取资料或进行其他文件操作；结束后才能删除。" : null,
            () => DeleteFileLibraryManagedCopyAsync(id));
        return confirmation;
    }

    /// <summary>Runs the action bound to the shown plan, once. Anything but the open, ready confirmation is ignored.</summary>
    public Task ConfirmStorageConfirmationAsync(StorageConfirmation confirmation)
    {
        if (!ReferenceEquals(confirmation, _storageConfirmation) || confirmation.Run is not { } run ||
            !confirmation.TryBeginExecuting("正在执行已确认的操作…")) return Task.CompletedTask;
        return StorageConfirmationTask = RunStorageConfirmationAsync(confirmation, run);
    }

    private async Task RunStorageConfirmationAsync(StorageConfirmation confirmation, Func<Task> run)
    {
        try { await run(); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            confirmation.SetDone("操作未完成，请刷新查看实际状态后重试。", true);
            return;
        }
        var (text, isError) = confirmation.Result?.Invoke() ?? (StorageStatus, StorageStatusIsError);
        confirmation.SetDone(text, isError);
    }

    /// <summary>Declines (computing or ready: cancels the preview, nothing runs) or closes a finished confirmation.</summary>
    public void CancelStorageConfirmation(StorageConfirmation confirmation)
    {
        if (!ReferenceEquals(confirmation, _storageConfirmation) || !confirmation.CanCancel) return;
        var declined = confirmation.Phase is StorageConfirmationPhase.Computing or StorageConfirmationPhase.Ready;
        confirmation.CancelPending();
        StorageConfirmation = null;
        if (declined)
        {
            confirmation.Declined?.Invoke();
            if (confirmation.CancelledText is { } text) SetStorageStatus(text);
        }
        EnsureCacheEstimate();
    }

    private void Confirm(StorageConfirmation confirmation) => _ = ConfirmStorageConfirmationAsync(confirmation);

    private StorageConfirmation OpenStorageConfirmation(StorageConfirmation confirmation)
    {
        // A preview of its own needs the archive; the background size estimate gives way and runs again afterwards.
        CancelCacheEstimate();
        StorageConfirmation = confirmation;
        return confirmation;
    }

    private bool IsPendingConfirmation(StorageConfirmation confirmation) =>
        ReferenceEquals(confirmation, _storageConfirmation) && confirmation.IsComputing && !confirmation.Token.IsCancellationRequested && !_disposed;

    /// <summary>A replaced service or a disposed window drops the open confirmation; a running action is left to finish.</summary>
    private void DropStorageConfirmation()
    {
        if (_storageConfirmation is not { } confirmation || confirmation.IsExecuting) return;
        confirmation.CancelPending();
        StorageConfirmation = null;
    }
}
