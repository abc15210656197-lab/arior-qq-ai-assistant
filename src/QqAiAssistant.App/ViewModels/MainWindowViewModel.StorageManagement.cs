using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private IStorageManagementService? _storageManagementService;
    private StorageSnapshot? _storageSnapshot;
    private StorageCleanupPlan? _storageCleanupPlan;
    private CancellationTokenSource? _storageManagementCancellation;
    // Updated in place on every refresh: the rows are never removed and re-added, so the page does not jump.
    private readonly ObservableCollection<StorageUsageRow> _storagePhysicalRows = [];
    private readonly ObservableCollection<StorageUsageRow> _storageLogicalRows = [];
    private IReadOnlyList<StorageConversationOption> _storageConversationOptions = [];
    private bool _storageManagementInitialized;
    private bool _isStorageManagementBusy;
    private bool _storageReadCanCancel;
    private bool _storageStatusIsError;
    private string _storageStatus = "刷新后可查看助手的存储占用；不会自动清理。";
    private string _storageCutoffLocalText = string.Empty;
    private bool _storageAllConversations = true;
    private bool _storageCleanMessages;
    private bool _storageCleanQuestionHistory;
    private bool _storageCleanParsedCache = true;
    private bool _storageCleanManagedFiles;
    private bool _storageCleanHarnessCache;
    private bool _storageCleanLogs;
    private long _storageSelectionVersion;
    private Func<bool>? _hasOtherChatMaterialUsers;
    private Func<bool>? _hasOtherRetainedChatHistory;

    private bool HasOtherChatMaterialUsers => _hasOtherChatMaterialUsers?.Invoke() ?? HasOtherChatWindows;
    private bool HasOtherRetainedChatHistory => _hasOtherRetainedChatHistory?.Invoke() ?? HasOtherChatWindows;
    private bool HasPendingChatMaterialReads => !SearchTask.IsCompleted || !InboxRefreshTask.IsCompleted ||
        !ArchiveAvailabilityRefreshTask.IsCompleted || !SelectionCostRefreshTask.IsCompleted ||
        !CoverageTimelineRefreshTask.IsCompleted || !AutomaticArchiveSyncTask.IsCompleted;
    internal bool HasSharedChatMaterialUse => HasActiveQuestion || IsAiBusy || HasAttachments || IsAttachmentBusy ||
        IsFileLibraryBusy || IsStorageManagementBusy || HasPendingChatMaterialReads;
    internal IEnumerable<Task> CapturePendingChatMaterialReads() => new[] { SearchTask, InboxRefreshTask,
        ArchiveAvailabilityRefreshTask, SelectionCostRefreshTask, CoverageTimelineRefreshTask, AutomaticArchiveSyncTask }
        .Where(task => !task.IsCompleted);

    internal void ConfigureSharedMaterialAccess(Func<bool> hasOtherMaterialUsers, Func<bool> hasOtherRetainedHistory)
    {
        _hasOtherChatMaterialUsers = hasOtherMaterialUsers;
        _hasOtherRetainedChatHistory = hasOtherRetainedHistory;
        NotifyOtherChatWindowsChanged();
    }

    public RelayCommand OpenStorageManagementCommand { get; private set; } = null!;
    public AsyncRelayCommand RefreshStorageManagementCommand { get; private set; } = null!;
    public AsyncRelayCommand PreviewStorageCleanupCommand { get; private set; } = null!;
    public RelayCommand CancelStorageManagementReadCommand { get; private set; } = null!;
    public Task StorageManagementTask { get; private set; } = Task.CompletedTask;
    public IReadOnlyList<StorageUsageRow> StoragePhysicalRows => _storagePhysicalRows;
    public IReadOnlyList<StorageUsageRow> StorageLogicalRows => _storageLogicalRows;
    public IReadOnlyList<StorageConversationOption> StorageConversationOptions => _storageConversationOptions;
    public StorageCleanupPlan? StorageCleanupPreview => _storageCleanupPlan;
    public bool HasStorageCleanupPreview => _storageCleanupPlan is not null;
    public bool StorageStatusIsError { get => _storageStatusIsError; private set => SetProperty(ref _storageStatusIsError, value); }
    public string StorageStatus { get => _storageStatus; private set => SetProperty(ref _storageStatus, value); }
    public bool IsStorageManagementBusy
    {
        get => _isStorageManagementBusy;
        private set
        {
            if (!SetProperty(ref _isStorageManagementBusy, value)) return;
            RefreshStorageManagementAvailability(); RefreshCacheProperties();
            RefreshLocalAiAvailability(); RefreshAttachmentAvailability(); RefreshFileLibraryAvailability();
            RefreshHistoryCommands(); RefreshSearchAvailability(); RefreshWorkspaceStatus();
            NotifyManualHistoryCommandAvailability(); RetrySyncFromNoticeCommand?.NotifyCanExecuteChanged();
        }
    }
    public bool CanReadStorageManagement => !_disposed && _storageManagementService is not null && !IsStorageManagementBusy && !IsSharedStorageBusy &&
        !IsAiBusy && !IsAttachmentBusy && !IsFileLibraryBusy;
    public bool CanChangeStorageFilters => CanReadStorageManagement;
    public bool CanSelectStorageConversations => CanChangeStorageFilters && !StorageAllConversations;
    public bool CanPreviewStorageCleanup => CanReadStorageManagement && StorageSelectedContent != StorageCleanupContent.None &&
        TryStorageCutoff(out _) && (StorageAllConversations || StorageConversationOptions.Any(item => item.IsSelected));
    private bool StorageHistoryIsActive => HistoryProgress.Phase is DesktopHistoryPhase.Starting or DesktopHistoryPhase.Reading;
    public bool CanExecuteStorageCleanup => CanReadStorageManagement && !HasAnyActiveChatQuestion && !HasPendingChatMaterialReads && !HasOtherChatMaterialUsers &&
        !StorageHistoryIsActive && _storageCleanupPlan is { HasChanges: true } plan &&
        (!plan.Selection.Content.HasFlag(StorageCleanupContent.QuestionHistory) || !HasOtherRetainedChatHistory);
    public bool CanCancelStorageManagementRead => !_disposed && IsStorageManagementBusy && _storageReadCanCancel;
    public bool CanRestoreStorageRanges => CanReadStorageManagement && !StorageHistoryIsActive && CaptureStorageRestoreConversationIds().Count != 0;
    public string StorageFilterValidationText => !TryStorageCutoff(out _) ? "请输入有效的过去时间，例如 2026-07-01 00:00。" :
        StorageSelectedContent == StorageCleanupContent.None ? "请选择至少一种内容类型。" :
        !StorageAllConversations && !StorageConversationOptions.Any(item => item.IsSelected) ? "请选择会话，或勾选“全部会话”。" :
        HasOtherChatMaterialUsers ? "其他对话正在读取资料或保留所选附件；等待操作结束并移除附件后可确认清理。" :
        StorageCleanQuestionHistory && HasOtherRetainedChatHistory ? "其他已打开的对话历史仍受保护。可取消勾选“问答历史”清理其他内容；如需清理历史，请重启后只保留当前对话。" :
        StorageHistoryIsActive ? "正在补查消息；可查看和预览，补查结束或暂停后才能确认清理。" :
        "只处理截止时间之前的内容；预览后仍需确认才会删除。";
    public string StorageDiskSummary => _storageSnapshot is not { } snapshot ? "存储占用待刷新" :
        $"助手文件{(snapshot.PhysicalCategories.Any(item => !item.IsComplete) ? "已统计占用至少" : "实际占用")} {FormatLibraryBytes(snapshot.PhysicalTotalBytes)} · D 盘可用 {FormatLibraryBytes(snapshot.DriveAvailableBytes)}";
    public bool HasStorageSnapshot => _storageSnapshot is not null;
    public string StorageUsedCaption => _storageSnapshot?.PhysicalCategories.Any(item => !item.IsComplete) == true
        ? "Arior 已统计占用至少" : "Arior 文件占用";
    public string StorageUsedSize => _storageSnapshot is { } snapshot
        ? FormatLibraryBytes(snapshot.PhysicalTotalBytes) : "待统计";
    public string StorageDriveFree => _storageSnapshot is { } snapshot
        ? $"D 盘可用 {FormatLibraryBytes(snapshot.DriveAvailableBytes)}" : string.Empty;
    public string StorageDatabaseSummary => _storageSnapshot is not { } snapshot ? string.Empty :
        $"数据库内部可复用页 {FormatLibraryBytes(snapshot.DatabaseFreePageBytes)}。逻辑数据量单独统计，不能与文件占用相加。";
    public string StorageCapturedAt => _storageSnapshot is not { } snapshot ? string.Empty :
        $"统计于 {TimeZoneInfo.ConvertTime(snapshot.CapturedAtUtc, TimeRange.DisplayTimeZone):yyyy-MM-dd HH:mm:ss}";
    public string StorageSnapshotNotices => string.Join("\n", _storageSnapshot?.Notices ?? []);
    public string StorageConversationSelectionText => StorageAllConversations ? "全部会话" :
        $"已选 {StorageConversationOptions.Count(item => item.IsSelected)} 个会话";
    public string StorageCutoffLocalText
    {
        get => _storageCutoffLocalText;
        set { var bounded = value ?? string.Empty; if (SetProperty(ref _storageCutoffLocalText, bounded[..Math.Min(bounded.Length, 40)])) InvalidateStorageCleanupPlan(); }
    }
    public bool StorageAllConversations
    {
        get => _storageAllConversations;
        set { if (SetProperty(ref _storageAllConversations, value)) { OnPropertyChanged(nameof(CanSelectStorageConversations)); InvalidateStorageCleanupPlan(); } }
    }
    public bool StorageCleanMessages { get => _storageCleanMessages; set => SetStorageContent(ref _storageCleanMessages, value); }
    public bool StorageCleanQuestionHistory { get => _storageCleanQuestionHistory; set => SetStorageContent(ref _storageCleanQuestionHistory, value); }
    public bool StorageCleanParsedCache { get => _storageCleanParsedCache; set => SetStorageContent(ref _storageCleanParsedCache, value); }
    public bool StorageCleanManagedFiles { get => _storageCleanManagedFiles; set => SetStorageContent(ref _storageCleanManagedFiles, value); }
    public bool StorageCleanHarnessCache { get => _storageCleanHarnessCache; set => SetStorageContent(ref _storageCleanHarnessCache, value); }
    public bool StorageCleanLogs { get => _storageCleanLogs; set => SetStorageContent(ref _storageCleanLogs, value); }
    private StorageCleanupContent StorageSelectedContent =>
        (StorageCleanMessages ? StorageCleanupContent.Messages : 0) |
        (StorageCleanQuestionHistory ? StorageCleanupContent.QuestionHistory : 0) |
        (StorageCleanParsedCache ? StorageCleanupContent.ParsedCache : 0) |
        (StorageCleanManagedFiles ? StorageCleanupContent.ManagedFiles : 0) |
        (StorageCleanHarnessCache ? StorageCleanupContent.HarnessCache : 0) |
        (StorageCleanLogs ? StorageCleanupContent.Logs : 0);
    public string StorageCleanupPreviewText => _storageCleanupPlan is not { } plan ? "尚未预览。先选择截止时间、会话和内容类型。" :
        $"截止 {TimeZoneInfo.ConvertTime(plan.Selection.CutoffUtc, TimeRange.DisplayTimeZone):yyyy-MM-dd HH:mm} 之前（不含）\n" +
        $"{StoragePlanConversationText(plan)} · {StorageContentText(plan.Selection.Content)}\n" +
        $"消息 {plan.Messages:N0} 条 · 历史回答 {plan.ChatTurns:N0} 条 · 文件 {plan.Files:N0} 个\n" +
        $"受保护消息 {plan.ProtectedMessages:N0} 条保留\n" +
        $"预计移除文件 {FormatLibraryBytes(plan.PhysicalFileBytes)}；数据库逻辑量 {FormatLibraryBytes(plan.LogicalDatabaseBytes)}\n" +
        "数据库删除后通常产生可复用页，不表示文件立即缩小。" +
        (plan.Notices.Count == 0 ? string.Empty : "\n" + string.Join("\n", plan.Notices));
    public string StorageCleanupConfirmationText => "将按以下精确预览永久删除助手管理的内容：\n\n" + StorageCleanupPreviewText +
        "\n\n删除后不能直接撤销；QQ 来源消息和你原来的本地文件不在此删除计划中。\n确认执行此计划吗？";

    public void ConfigureStorageManagement(IStorageManagementService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        if (_disposed || IsStorageManagementBusy) return;
        _storageManagementService = service;
        if (!_storageManagementInitialized)
        {
            _storageManagementInitialized = true;
            _storageCutoffLocalText = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow.AddDays(-90), TimeRange.DisplayTimeZone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            OpenStorageManagementCommand = new RelayCommand(() =>
            { StorageSubPage = StorageOverviewSubPage; SettingsPageIndex = SettingsStoragePage; IsSettingsVisible = true; EnsureStorageManagementLoaded(); }, () => !_disposed);
            RefreshStorageManagementCommand = new AsyncRelayCommand(() => StorageManagementTask = RefreshStorageManagementAsync(), () => CanReadStorageManagement);
            PreviewStorageCleanupCommand = new AsyncRelayCommand(() => StorageManagementTask = PreviewStorageCleanupAsync(), () => CanPreviewStorageCleanup);
            CancelStorageManagementReadCommand = new RelayCommand(() => _storageManagementCancellation?.Cancel(), () => CanCancelStorageManagementRead);
            PropertyChanged += (_, change) =>
            {
                if (change.PropertyName is nameof(IsSettingsVisible) or nameof(SettingsPageIndex)) EnsureStorageManagementLoaded();
                if (change.PropertyName is nameof(CurrentChatSessionId) or nameof(HasAttachments))
                {
                    InvalidateStorageCleanupPlan();
                    // The protected attachments changed, so the cache sizes are recomputed without them.
                    InvalidateCacheEstimate(); EnsureCacheEstimate();
                }
                if (change.PropertyName is nameof(IsAiBusy) or nameof(CanChangeAiProvider) or nameof(IsAttachmentBusy) or nameof(IsFileLibraryBusy) or nameof(HistoryProgress))
                    RefreshStorageManagementAvailability();
            };
            _lifetime.Token.Register(() => _storageManagementCancellation?.Cancel());
            foreach (var name in new[] { nameof(OpenStorageManagementCommand), nameof(RefreshStorageManagementCommand),
                nameof(PreviewStorageCleanupCommand), nameof(CancelStorageManagementReadCommand) }) OnPropertyChanged(name);
        }
        DropStorageConfirmation();
        _storageSnapshot = null;
        _storagePhysicalRows.Clear();
        _storageLogicalRows.Clear();
        InvalidateCacheEstimate();
        InvalidateStorageCleanupPlan();
        RefreshStorageSummaries();
    }

    public void EnsureStorageManagementLoaded()
    {
        // The statistics first; the cache sizes follow once they are read (see RunStorageManagementAsync).
        if (IsStorageOverviewShown && _storageSnapshot is null && CanReadStorageManagement) StorageManagementTask = RefreshStorageManagementAsync();
        else EnsureCacheEstimate();
    }

    public Task RefreshStorageManagementAsync()
    {
        if (!CanReadStorageManagement) return Task.CompletedTask;
        InvalidateStorageCleanupPlan();
        return RunStorageManagementAsync("正在统计助手存储…", true, async (service, token) =>
        {
            // Program versions and scratch files need no QQ account, so they show even if the archive statistics cannot.
            // A version folder that cannot be read must not hide the archive statistics either.
            var maintenanceRead = true;
            try { await ReadMaintenanceAsync(service, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception) when (exception is not OutOfMemoryException) { maintenanceRead = false; }
            await ReadStorageSnapshotAsync(service, token);
            SetStorageStatus(maintenanceRead ? "存储占用已刷新。" : "存储占用已刷新；旧版本程序和临时文件暂不能读取。", !maintenanceRead);
        });
    }

    public Task PreviewStorageCleanupAsync()
    {
        if (!CanPreviewStorageCleanup || !TryStorageCutoff(out var cutoff)) return Task.CompletedTask;
        var selection = new StorageCleanupSelection(cutoff,
            StorageAllConversations ? [] : StorageConversationOptions.Where(item => item.IsSelected).Select(item => item.Id).ToArray(),
            StorageSelectedContent, AttachedDocuments.Select(item => item.Id).ToArray(), CurrentChatSessionId);
        var version = _storageSelectionVersion;
        _storageCleanupPlan = null; RefreshStoragePlanProperties();
        _cacheCleanupPlan = null; _cachePreviewReady = false; RefreshCacheProperties(); // One preview at a time in the service.
        ClearConversationCleanupPlan();
        return RunStorageManagementAsync("正在生成清理预览…", true, async (service, token) =>
        {
            var plan = await Task.Run(() => service.PreviewCleanupAsync(selection, token), token);
            token.ThrowIfCancellationRequested();
            if (_disposed || version != _storageSelectionVersion) { SetStorageStatus("筛选或当前对话已变化，请重新预览。", true); return; }
            RequireMatchingPlan(plan, selection);
            _storageCleanupPlan = plan; RefreshStoragePlanProperties();
            SetStorageStatus(plan.HasChanges ? "清理预览已生成；确认后才会删除。" : "这个范围没有可清理的内容；没有执行删除。" );
        });
    }

    // A plan returned for any other selection fails closed.
    private static void RequireMatchingPlan(StorageCleanupPlan plan, StorageCleanupSelection selection)
    {
        if (string.IsNullOrWhiteSpace(plan.Id) || plan.Id.Length > 160 || plan.Id.Any(char.IsControl) ||
            plan.Selection.CutoffUtc != selection.CutoffUtc || plan.Selection.Content != selection.Content ||
            plan.Selection.ConversationScopedOnly != selection.ConversationScopedOnly ||
            !plan.Selection.ConversationIds.ToHashSet(StringComparer.Ordinal).SetEquals(selection.ConversationIds) ||
            !((plan.Selection.ProtectedAssetIds ?? []).ToHashSet(StringComparer.Ordinal).SetEquals(selection.ProtectedAssetIds ?? [])) ||
            plan.Selection.ProtectedChatSessionId != selection.ProtectedChatSessionId)
            throw new StorageManagementException("invalid_plan", "Invalid cleanup plan.");
    }

    // Only the view's confirmation handler passes this exact preview identity.
    public Task ExecuteStorageCleanupAsync(string confirmedPlanId)
    {
        if (!CanExecuteStorageCleanup || _storageCleanupPlan is not { } plan || plan.Id != confirmedPlanId) return Task.CompletedTask;
        _storageCleanupPlan = null; RefreshStoragePlanProperties();
        return RunConfirmedStorageCleanupAsync(confirmedPlanId);
    }

    // Shared by the time-range plan and the single-conversation actions; both pass an exact, confirmed preview.
    private Task RunConfirmedStorageCleanupAsync(string confirmedPlanId)
    {
        return RunStorageManagementAsync("正在执行已确认的清理计划…", false, async (service, token) =>
        {
            var result = await Task.Run(() => service.ExecuteCleanupAsync(confirmedPlanId, token), token);
            SharedMaterialContentChanged?.Invoke(this, EventArgs.Empty);
            token.ThrowIfCancellationRequested();
            var resultText = StorageCleanupResultText(result);
            SetStorageStatus(resultText, result.Cancelled || result.IsPartial);
            ClearResults(); RevokeScope(); ApplyAutomaticAuthorization();
            RefreshArchiveAvailability(force: true); _inboxRefreshPending = true;
            try { await ReadStorageSnapshotAsync(service, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch
            {
                if (!_disposed) SetStorageStatus(resultText + "\n存储统计尚未刷新；以上为本次已完成的清理结果，请点击刷新统计核实当前占用。", true);
            }
        });
    }

    public IReadOnlyList<string> CaptureStorageRestoreConversationIds() => _storageConversationOptions
        .Where(item => item.HasClearedRange && (StorageAllConversations || item.IsSelected)).Select(item => item.Id).ToArray();
    public string StorageRestoreConfirmationText(IReadOnlyList<string> ids) =>
        $"重新允许补查以下 {ids.Count} 个会话的已清理区段：\n" + string.Join("\n", _storageConversationOptions.Where(item => ids.Contains(item.Id)).Select(item => item.Name)) +
        "\n\n这只解除“已清理，不再自动补查”的标记，不会直接恢复已删除的内容；之后同步可能重新下载。确认解除吗？";
    public Task RestoreStorageRangesAsync(IReadOnlyList<string> confirmedConversationIds)
    {
        if (!CanRestoreStorageRanges || confirmedConversationIds.Count == 0 ||
            !CaptureStorageRestoreConversationIds().ToHashSet(StringComparer.Ordinal).SetEquals(confirmedConversationIds)) return Task.CompletedTask;
        var ids = confirmedConversationIds.ToArray(); InvalidateStorageCleanupPlan();
        return RunStorageManagementAsync("正在解除已确认的清理区段标记…", false, async (service, token) =>
        {
            await Task.Run(() => service.RestoreClearedRangesAsync(ids, token), token);
            token.ThrowIfCancellationRequested(); await ReadStorageSnapshotAsync(service, token);
            SetStorageStatus("已允许这些会话的已清理区段再次补查；没有自动发起同步，也没有直接恢复已删除内容。" );
        });
    }

    /// <param name="external">Cancels the operation too; set by a confirmation that computes its preview.</param>
    private async Task RunStorageManagementAsync(string loading, bool canCancel, Func<IStorageManagementService, CancellationToken, Task> action,
        CancellationToken external = default)
    {
        if (!CanReadStorageManagement || _storageManagementService is not { } service) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, external);
        _storageManagementCancellation = cancellation; _storageReadCanCancel = canCancel; IsStorageManagementBusy = true; SetStorageStatus(loading);
        try { await action(service, cancellation.Token); }
        catch (OperationCanceledException)
        {
            if (!_disposed) SetStorageStatus(external.IsCancellationRequested ? "已取消，没有删除任何内容。" : "操作已取消；请刷新查看当前存储状态。");
        }
        catch (StorageManagementException error)
        {
            if (!_disposed) SetStorageStatus(error.Code switch
            { "account_required" => "请先连接并确认 QQ 账号，再读取存储统计。", "stale_plan" or "plan_expired" or "preview_expired" or "account_changed" => "预览已失效或账号已变化，请重新刷新并预览。", "busy" => "正在读取、导入文件或补查消息，请结束或暂停后再清理。", _ => "存储操作未完成，请刷新查看实际状态后重试。" }, true);
        }
        catch { if (!_disposed) SetStorageStatus("存储操作未完成，请刷新查看实际状态后重试。", true); }
        finally
        {
            if (ReferenceEquals(_storageManagementCancellation, cancellation)) _storageManagementCancellation = null;
            _storageReadCanCancel = false; IsStorageManagementBusy = false;
            EnsureCacheEstimate();
        }
    }

    private async Task ReadStorageSnapshotAsync(IStorageManagementService service, CancellationToken token)
    {
        var snapshot = await Task.Run(() => service.ReadSnapshotAsync(token), token); token.ThrowIfCancellationRequested();
        if (_disposed || !ReferenceEquals(service, _storageManagementService)) return;
        var selected = _storageConversationOptions.Where(item => item.IsSelected).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        _storageSnapshot = snapshot;
        var total = snapshot.PhysicalTotalBytes;
        StorageUsageRow.Synchronize(_storagePhysicalRows, snapshot.PhysicalCategories.OrderByDescending(item => item.Bytes).ToArray(), total,
            item => item.Id == "originals" ? OpenFileLibraryFromStorageCommand : null);
        StorageUsageRow.Synchronize(_storageLogicalRows, snapshot.LogicalCategories.OrderByDescending(item => item.Bytes).ToArray(), 0, _ => null);
        // What was just read may differ from what the cache sizes were computed on (for instance after a cleanup).
        InvalidateCacheEstimate();
        // Largest first, so the conversations worth cleaning are at the top.
        _storageConversationOptions = snapshot.Conversations.OrderByDescending(item => item.EstimatedBytes).ThenByDescending(item => item.Messages)
            .Select(item => new StorageConversationOption(item,
            TimeRange.DisplayTimeZone, selected.Contains(item.Id), InvalidateStorageCleanupPlan)).ToArray();
        RefreshStorageSummaries(); OnPropertyChanged(nameof(StorageConversationOptions)); OnPropertyChanged(nameof(HasStorageConversations));
    }
    private bool TryStorageCutoff(out DateTimeOffset cutoff)
    {
        cutoff = default;
        if (!DateTime.TryParseExact(StorageCutoffLocalText.Trim(), ["yyyy-MM-dd HH:mm", "yyyy-MM-dd"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsed)) return false;
        var local = DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified); var zone = TimeRange.DisplayTimeZone;
        if (zone.IsInvalidTime(local)) return false;
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        cutoff = new DateTimeOffset(local, offset).ToUniversalTime();
        return cutoff > DateTimeOffset.UnixEpoch && cutoff <= DateTimeOffset.UtcNow;
    }
    private void SetStorageContent(ref bool field, bool value, [CallerMemberName] string? name = null)
    { if (SetProperty(ref field, value, name)) InvalidateStorageCleanupPlan(); }
    private void InvalidateStorageCleanupPlan()
    {
        _storageSelectionVersion++; _storageCleanupPlan = null;
        _cacheCleanupPlan = null; _cachePreviewReady = false; RefreshCacheProperties(); ClearConversationCleanupPlan();
        RefreshStoragePlanProperties(); OnPropertyChanged(nameof(StorageConversationSelectionText)); RefreshStorageManagementAvailability();
    }
    private void RefreshStoragePlanProperties()
    {
        foreach (var name in new[] { nameof(StorageCleanupPreview), nameof(HasStorageCleanupPreview), nameof(StorageCleanupPreviewText), nameof(StorageCleanupConfirmationText) }) OnPropertyChanged(name);
        _storageConfirmation?.Refresh();
    }
    private void RefreshStorageSummaries()
    {
        foreach (var name in new[] { nameof(StoragePhysicalRows), nameof(StorageLogicalRows), nameof(StorageDiskSummary),
                     nameof(HasStorageSnapshot), nameof(StorageUsedCaption), nameof(StorageUsedSize), nameof(StorageDriveFree),
                     nameof(StorageDatabaseSummary), nameof(StorageCapturedAt), nameof(StorageSnapshotNotices),
                     nameof(StorageConversationSelectionText) })
            OnPropertyChanged(name);
        RefreshLowSpaceNotice();
    }
    private void RefreshStorageManagementAvailability()
    {
        foreach (var name in new[] { nameof(CanReadStorageManagement), nameof(CanChangeStorageFilters), nameof(CanSelectStorageConversations),
            nameof(CanPreviewStorageCleanup), nameof(CanExecuteStorageCleanup), nameof(CanCancelStorageManagementRead), nameof(CanRestoreStorageRanges), nameof(StorageFilterValidationText),
            nameof(CanCleanOldReleases), nameof(CanExecuteCacheCleanup), nameof(CanStartCacheCleanup), nameof(CanStartConversationCleanup),
            nameof(CanExecuteConversationCleanup), nameof(CanRunArchiveBackup) }) OnPropertyChanged(name);
        _selectAllRemovableReleasesCommand?.NotifyCanExecuteChanged();
        RefreshStorageManagementCommand?.NotifyCanExecuteChanged(); PreviewStorageCleanupCommand?.NotifyCanExecuteChanged(); CancelStorageManagementReadCommand?.NotifyCanExecuteChanged();
        _storageConfirmation?.Refresh();
    }
    private void SetStorageStatus(string text, bool error = false) { StorageStatus = text; StorageStatusIsError = error; }
    private static string StorageCleanupResultText(StorageCleanupResult result) =>
        (result.Cancelled ? "清理已中止。" : result.IsPartial ? "清理仅完成一部分。" : "清理已完成。") +
        $"移除消息 {result.Messages:N0} 条、历史回答 {result.ChatTurns:N0} 条、文件 {result.Files:N0} 个；" +
        $"实际移除文件 {FormatLibraryBytes(result.RemovedFileBytes)}，移除数据库逻辑内容 {FormatLibraryBytes(result.RemovedLogicalDatabaseBytes)}。" +
        "逻辑内容减少不表示数据库文件已经缩小；当前可复用页请看刷新后的统计。" +
        (string.IsNullOrWhiteSpace(result.Notice) ? string.Empty : "\n" + result.Notice);
    private string StoragePlanConversationText(StorageCleanupPlan plan) => plan.Selection.ConversationIds.Count == 0 ? "全部会话" :
        string.Join("、", _storageConversationOptions.Where(item => plan.Selection.ConversationIds.Contains(item.Id)).Select(item => item.Name));
    private static string StorageContentText(StorageCleanupContent content) => string.Join("、", new[]
    { (StorageCleanupContent.Messages, "聊天记录"), (StorageCleanupContent.QuestionHistory, "问答历史"), (StorageCleanupContent.ParsedCache, "解析缓存"),
      (StorageCleanupContent.ManagedFiles, "附件副本"), (StorageCleanupContent.HarnessCache, "会话引擎缓存"), (StorageCleanupContent.Logs, "诊断日志") }
        .Where(item => content.HasFlag(item.Item1)).Select(item => item.Item2));
}

/// <summary>One category row. A refresh updates the row in place (see <see cref="Synchronize"/>), so the list keeps its items.</summary>
public sealed class StorageUsageRow : ObservableObject
{
    private StorageUsageCategory _category;
    private long _physicalTotal;
    private System.Windows.Input.ICommand? _open;

    public StorageUsageRow(StorageUsageCategory category, long physicalTotal, System.Windows.Input.ICommand? open = null)
    { _category = category; _physicalTotal = physicalTotal; _open = open; }

    public string Id => _category.Id;

    /// <summary>
    /// Brings <paramref name="rows"/> to <paramref name="ordered"/>: existing rows are updated and moved, never replaced;
    /// only a category that appears or disappears adds or removes a row.
    /// </summary>
    internal static void Synchronize(ObservableCollection<StorageUsageRow> rows, IReadOnlyList<StorageUsageCategory> ordered, long total,
        Func<StorageUsageCategory, System.Windows.Input.ICommand?> command)
    {
        var wanted = ordered.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        for (var index = rows.Count - 1; index >= 0; index--)
            if (!wanted.Contains(rows[index].Id)) rows.RemoveAt(index);
        for (var index = 0; index < ordered.Count; index++)
        {
            var item = ordered[index];
            var at = -1;
            for (var probe = index; probe < rows.Count; probe++)
                if (rows[probe].Id == item.Id) { at = probe; break; }
            if (at < 0) { rows.Insert(index, new StorageUsageRow(item, total, command(item))); continue; }
            if (at != index) rows.Move(at, index);
            rows[index].Update(item, total, command(item));
        }
        while (rows.Count > ordered.Count) rows.RemoveAt(rows.Count - 1);
    }

    private void Update(StorageUsageCategory value, long total, System.Windows.Input.ICommand? command)
    {
        if (value == _category && total == _physicalTotal && ReferenceEquals(command, _open)) return;
        _category = value; _physicalTotal = total; _open = command;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Set on the originals row: the file library is its contents.</summary>
    public System.Windows.Input.ICommand? OpenCommand => _open;
    public bool CanOpen => _open is not null;
    public string OpenLabel => CanOpen ? $"{_category.Name}，查看文件库" : _category.Name;
    public string Name => _category.Name;
    public string AccentColor => _category.Id switch
    {
        "app" => "#8662A7",
        "database" => "#C85D63",
        "originals" or "files" => "#C9853F",
        "harness" => "#478B78",
        "state" => "#6487BA",
        "logs" => "#9E7866",
        "tools" => "#5268A0",
        "toolchain" => "#7D6AA6",
        "build" => "#548D9D",
        "backups" => "#9D8454",
        _ => "#8A8595"
    };
    public string BytesText => _category.IsComplete ? MainWindowViewModel.FormatLibraryBytes(_category.Bytes) :
        _category.Bytes == 0 ? "待统计" : "至少 " + MainWindowViewModel.FormatLibraryBytes(_category.Bytes);
    public string CountText => _category.Count > 0 ? $"{_category.Count:N0} 项" : string.Empty;
    public double SharePercent => _physicalTotal > 0 ? Math.Clamp(_category.Bytes * 100d / _physicalTotal, 0, 100) : 0;
    public string ShareText => _physicalTotal > 0 && (_category.IsComplete || _category.Bytes > 0) ? $"{SharePercent:0.#}%" : string.Empty;
    public string Notice => _category.IsComplete ? string.Empty : "统计未完全完成";
    public string RowDetail => string.Join(" · ", new[] { CountText, ShareText, Notice }
        .Where(value => value.Length > 0));
}

public sealed class StorageConversationOption : ObservableObject
{
    private readonly Action _changed; private bool _isSelected;
    internal StorageConversationOption(StorageConversation conversation, TimeZoneInfo zone, bool selected, Action changed)
    { Id = conversation.Id; Name = conversation.Name; HasClearedRange = conversation.ClearedBeforeUtc is not null; _isSelected = selected; _changed = changed;
      Detail = $"{conversation.Messages:N0} 条" + (conversation.NewestUtc is { } latest ? $" · 最近 {TimeZoneInfo.ConvertTime(latest, zone):yyyy-MM-dd}" : " · 暂无归档") +
          (conversation.ClearedBeforeUtc is { } cleared ? $" · 已清理 {TimeZoneInfo.ConvertTime(cleared, zone):yyyy-MM-dd} 之前" : string.Empty);
      Bytes = conversation.EstimatedBytes; FileBytes = conversation.FileBytes;
      SizeText = MainWindowViewModel.FormatLibraryBytes(Bytes);
      SizeDetail = $"消息约 {MainWindowViewModel.FormatLibraryBytes(conversation.MessageBytes)} · QQ 图片和文件 {MainWindowViewModel.FormatLibraryBytes(conversation.FileBytes)}（估算）"; }
    public string Id { get; }
    public string Name { get; }
    public string Detail { get; }
    /// <summary>Estimated local space: sampled message size plus retained QQ originals.</summary>
    public long Bytes { get; }
    public long FileBytes { get; }
    public string SizeText { get; }
    public string SizeDetail { get; }
    public string AccessibleName => $"{Name}，约 {SizeText}";
    public string CacheActionName => $"删除“{Name}”的缓存文件";
    public string DeleteAllActionName => $"全部删除“{Name}”在本机的记录";
    public bool HasClearedRange { get; }
    public bool IsSelected { get => _isSelected; set { if (SetProperty(ref _isSelected, value)) _changed(); } }
}
