using System.Globalization;
using QqAiAssistant.App.Services;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.ViewModels;

/// <summary>
/// 存储管理 sub-pages (概览与清理 / 文件库 / 搜索原文), old program versions, cache cleanup and the low-space entry.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private const int StorageOverviewSubPage = 0;
    private const int StorageFileLibrarySubPage = 1;
    private const int StorageSearchSubPage = 2;
    private int _storageSubPage;
    private IReadOnlyList<AppReleaseEntry> _storageReleases = [];
    private IReadOnlyList<StorageReleaseOption> _storageReleaseOptions = [];
    private RelayCommand? _selectAllRemovableReleasesCommand;
    private TemporaryFilesSummary? _storageTemporary;
    private StorageCleanupPlan? _cacheCleanupPlan;
    private StorageCacheOption[]? _cacheOptions;
    private bool _cachePreviewReady;
    private bool _isStorageLimitedMode;
    private StorageCacheEstimate? _cacheEstimate;
    private bool _cacheEstimateFailed;
    private CancellationTokenSource? _cacheEstimateCancellation;

    /// <summary>The visible sub-page; a window that cannot manage the workspace starts at 文件库.</summary>
    public int StorageSubPage
    {
        get => !CanManageWorkspace && _storageSubPage == StorageOverviewSubPage ? StorageFileLibrarySubPage : _storageSubPage;
        set
        {
            if (!SetProperty(ref _storageSubPage, Math.Clamp(value, StorageOverviewSubPage, StorageSearchSubPage))) return;
            OnPropertyChanged(nameof(IsStorageOverviewPage)); OnPropertyChanged(nameof(IsStorageFileLibraryPage)); OnPropertyChanged(nameof(IsStorageSearchPage));
            OnPropertyChanged(nameof(IsStorageOverviewTab));
            EnsureStorageManagementLoaded(); EnsureFileLibraryLoaded();
        }
    }
    public bool IsStorageOverviewPage { get => StorageSubPage == StorageOverviewSubPage; set { if (value) StorageSubPage = StorageOverviewSubPage; } }
    public bool IsStorageFileLibraryPage { get => StorageSubPage == StorageFileLibrarySubPage; set { if (value) StorageSubPage = StorageFileLibrarySubPage; } }
    public bool IsStorageSearchPage { get => StorageSubPage == StorageSearchSubPage; set { if (value) StorageSubPage = StorageSearchSubPage; } }
    /// <summary>The 概览与清理 tab stays chosen while its file library (the contents of the originals row) is open.</summary>
    public bool IsStorageOverviewTab
    {
        get => CanManageWorkspace && StorageSubPage is StorageOverviewSubPage or StorageFileLibrarySubPage;
        set { if (value && !IsStorageFileLibraryPage) StorageSubPage = StorageOverviewSubPage; }
    }
    /// <summary>Windows without the overview reach the file library through a tab of its own.</summary>
    public bool ShowsStorageFileLibraryTab => !CanManageWorkspace;
    public RelayCommand OpenFileLibraryFromStorageCommand => _openFileLibraryFromStorageCommand ??= new(() => StorageSubPage = StorageFileLibrarySubPage);
    public RelayCommand BackToStorageOverviewCommand => _backToStorageOverviewCommand ??= new(() => StorageSubPage = StorageOverviewSubPage);
    private RelayCommand? _openFileLibraryFromStorageCommand;
    private RelayCommand? _backToStorageOverviewCommand;
    private bool IsStorageOverviewShown => IsSettingsVisible && SettingsPageIndex == SettingsStoragePage && IsStorageOverviewPage;
    private bool IsFileLibraryShown => IsSettingsVisible && SettingsPageIndex == SettingsStoragePage && IsStorageFileLibraryPage;

    // 搜索原文 and 文件库 now live inside 存储管理 and 会话分组 inside 群组规则; old page numbers open the page that
    // holds them. The page number never rests on a tab the navigation hides (the retired tabs hold an empty page).
    private int RedirectSettingsPage(int page)
    {
        if (page == SettingsSearchPage) { StorageSubPage = StorageSearchSubPage; return SettingsStoragePage; }
        if (page == SettingsFileLibraryPage) { StorageSubPage = StorageFileLibrarySubPage; return SettingsStoragePage; }
        if (page == SettingsRetiredGroupingPage) page = SettingsGroupingPage;
        // QQ 与收件, 群组规则 and 个性化 are hidden in a window that cannot manage the workspace.
        var hidden = !CanManageWorkspace && page is SettingsConnectionPage or SettingsGroupingPage or SettingsPersonalizationPage;
        return hidden ? SettingsTimePage : page;
    }

    public IReadOnlyList<AppReleaseEntry> StorageReleases => _storageReleases;
    /// <summary>Every installed version; only the removable ones can be ticked, and none is ticked at first.</summary>
    public IReadOnlyList<StorageReleaseOption> StorageReleaseOptions => _storageReleaseOptions;
    public bool HasStorageReleaseOptions => _storageReleaseOptions.Count > 0;
    public bool CanCleanOldReleases => CanReadStorageManagement && _storageReleaseOptions.Any(item => item.CanSelect && item.IsSelected);
    public RelayCommand SelectAllRemovableReleasesCommand => _selectAllRemovableReleasesCommand ??= new(
        () => { foreach (var option in _storageReleaseOptions.Where(item => item.CanSelect)) option.IsSelected = true; },
        () => CanReadStorageManagement && _storageReleaseOptions.Any(item => item.CanSelect && !item.IsSelected));
    public string StorageReleaseSummary
    {
        get
        {
            if (_storageReleases.Count == 0) return "刷新统计后显示已安装的程序版本。";
            var removable = _storageReleases.Where(item => item.CanRemove).ToArray();
            return removable.Length == 0
                ? $"已安装 {_storageReleases.Count} 个版本，没有可删除的旧版本。"
                : $"已安装 {_storageReleases.Count} 个版本，其中 {removable.Length} 个旧版本共 {FormatLibraryBytes(removable.Sum(item => item.Bytes))} 可删除。";
        }
    }
    public string StorageReleaseSelectionText
    {
        get
        {
            var selected = _storageReleaseOptions.Where(item => item.CanSelect && item.IsSelected).ToArray();
            return selected.Length == 0 ? "勾选要删除的旧版本。正在运行的、最新的和上一版不能删除。"
                : $"已选 {selected.Length} 个，共 {FormatLibraryBytes(selected.Sum(item => item.Bytes))}。";
        }
    }
    /// <summary>The ticked removable versions, captured before the confirmation dialog.</summary>
    public IReadOnlyList<string> CaptureSelectedReleaseNames() =>
        _storageReleaseOptions.Where(item => item.CanSelect && item.IsSelected).Select(item => item.Name).ToArray();
    public string StorageReleaseConfirmationText(IReadOnlyList<string> names) =>
        StorageReleaseOption.DescribeDeletion(_storageReleaseOptions.Where(item => item.CanSelect && names.Contains(item.Name)).ToArray());

    /// <summary>
    /// The four kinds of the 缓存文件 card, each with its own size. The three regenerable caches start ticked; the local
    /// copies of QQ images and files do not, because an original that expired on QQ cannot be downloaded again.
    /// </summary>
    public IReadOnlyList<StorageCacheOption> StorageCacheOptions => CacheOptions;
    private StorageCacheOption[] CacheOptions => _cacheOptions ??=
    [
        new("临时文件", "引擎临时目录和打开附件时的副本；正在使用的会跳过。", string.Empty, true, OnCacheSelectionChanged),
        new("文件解析缓存", "从文件中解析出的文字（存于数据库），可重新解析。", string.Empty, true, OnCacheSelectionChanged),
        new("引擎续接缓存", "旧任务的断点；清除后旧任务可能无法从原处继续。", string.Empty, true, OnCacheSelectionChanged),
        new("QQ 图片和文件的本机副本", "需要时再从 QQ 获取；同时清除这些文件的解析缓存。",
            "QQ 上已过期的原件可能无法再次下载。", false, OnCacheSelectionChanged)
    ];
    public bool CacheCleanTemporary { get => CacheOptions[0].IsSelected; set => CacheOptions[0].IsSelected = value; }
    public bool CacheCleanParsed { get => CacheOptions[1].IsSelected; set => CacheOptions[1].IsSelected = value; }
    public bool CacheCleanHarness { get => CacheOptions[2].IsSelected; set => CacheOptions[2].IsSelected = value; }
    public bool CacheCleanMedia { get => CacheOptions[3].IsSelected; set => CacheOptions[3].IsSelected = value; }
    private StorageCleanupContent CacheContent =>
        (CacheCleanParsed ? StorageCleanupContent.ParsedCache : 0) |
        (CacheCleanHarness ? StorageCleanupContent.HarnessCache : 0) |
        (CacheCleanMedia ? StorageCleanupContent.ManagedFiles : 0);
    private bool HasCacheSelection => CacheCleanTemporary || CacheContent != StorageCleanupContent.None;
    /// <summary>True while the background size estimate is pending (not yet started after a change, or running).</summary>
    public bool IsCacheEstimatePending => _cacheEstimate is null && !_cacheEstimateFailed;
    /// <summary>
    /// The ticked kinds' total by the same rules as the cleanup: removing local copies also clears their parsed text, so
    /// with that kind ticked the parsed-cache size is part of it. Null while any ticked size is unknown.
    /// </summary>
    public long? CacheSelectedBytes
    {
        get
        {
            long total = 0;
            if (CacheCleanTemporary) { if (_storageTemporary is not { } temporary) return null; total += temporary.Bytes; }
            if (CacheCleanHarness) { if (_cacheEstimate is not { } estimate) return null; total += estimate.HarnessBytes; }
            if (CacheCleanMedia || CacheCleanParsed)
            {
                if (_cacheEstimate?.Library is not { } library) return null;
                total += CacheCleanMedia ? library.MediaFileBytes + library.MediaParsedBytes : library.ParsedBytes;
            }
            return total;
        }
    }
    public string CacheCleanupButtonText => !HasCacheSelection ? "清理所选" :
        CacheSelectedBytes is { } bytes ? $"清理所选 · {FormatLibraryBytes(bytes)}" :
        IsCacheEstimatePending ? "清理所选 · 计算中…" : "清理所选";
    /// <summary>Opens the confirmation; disabled when nothing is ticked or the ticked total is zero or unknown.</summary>
    public bool CanStartCacheCleanup => CanReadStorageManagement && _storageConfirmation is null && HasCacheSelection && CacheSelectedBytes > 0;
    public string CacheCleanupHint => !HasCacheSelection ? "勾选要清理的内容。" :
        CacheSelectedBytes == 0 ? "所选内容目前没有可清理的部分。" :
        CacheSelectedBytes is null && !IsCacheEstimatePending ? "部分大小暂不能统计；取消勾选后可清理其余内容。" :
        "清理前会列出确切内容；消息、问答历史和设置不受影响。";
    public bool CanExecuteCacheCleanup => CanReadStorageManagement && _cachePreviewReady && HasCacheSelection &&
        (CacheContent == StorageCleanupContent.None || (_cacheCleanupPlan is not null && !HasAnyActiveChatQuestion &&
            !HasPendingChatMaterialReads && !HasOtherChatMaterialUsers && !StorageHistoryIsActive));
    public string CacheCleanupPreviewText
    {
        get
        {
            if (!_cachePreviewReady) return "尚未核对所选缓存的确切内容。";
            var lines = new List<string>();
            if (CacheCleanTemporary && _storageTemporary is { } temporary)
                lines.Add($"临时文件 {FormatLibraryBytes(temporary.Bytes)}（正在使用的会跳过）");
            if (_cacheCleanupPlan is { } plan)
                lines.Add($"{StorageContentText(plan.Selection.Content)}：文件 {plan.Files:N0} 个，约 {FormatLibraryBytes(plan.PhysicalFileBytes)}" +
                    (plan.LogicalDatabaseBytes > 0 ? $"，数据库内 {FormatLibraryBytes(plan.LogicalDatabaseBytes)}" : string.Empty));
            if (CacheCleanMedia) lines.Add("QQ 图片和文件需要时再从 QQ 获取；QQ 上已过期的无法再取回。本机添加的文件只删除助手副本，原文件不受影响。当前问题选中的附件保留。");
            return lines.Count == 0 ? "没有可清理的内容。" : string.Join("\n", lines);
        }
    }
    public string? CacheCleanupPlanId => _cacheCleanupPlan?.Id;
    public string CacheCleanupConfirmationText => "将清理以下缓存：\n\n" + CacheCleanupPreviewText + "\n\n删除后不能撤销；消息、问答历史和设置不受影响。确定清理吗？";

    public bool IsStorageLimitedMode { get => _isStorageLimitedMode; private set { if (SetProperty(ref _isStorageLimitedMode, value)) RefreshLowSpaceNotice(); } }
    public bool HasStorageLowSpaceNotice => StorageLowSpaceNotice.Length > 0;
    public string StorageLowSpaceNotice =>
        _storageSnapshot is { } snapshot && snapshot.DriveAvailableBytes < StoragePressurePolicy.InstallationMinimumBytes
            ? $"D 盘可用 {FormatLibraryBytes(snapshot.DriveAvailableBytes)}，低于 5 GiB：附件下载和补查已暂停。清理旧版本程序或缓存后会自动恢复。" +
              (IsStorageLimitedMode ? "本次为受限进入，未连接 QQ；空间足够后可重新连接。" : string.Empty)
            : IsStorageLimitedMode ? "本次为受限进入：未连接 QQ，附件下载和补查暂停。空间足够后可在“QQ 与收件”重新连接。" : string.Empty;

    /// <summary>A startup that was short of space and entered by the user's choice: open storage cleanup directly.</summary>
    public void EnterLimitedStorageMode()
    {
        if (_disposed) return;
        IsStorageLimitedMode = true;
        StorageSubPage = StorageOverviewSubPage;
        SettingsPageIndex = SettingsStoragePage;
        IsSettingsVisible = true;
        SetWorkspaceNotice("D 盘可用空间不足 5 GiB，已受限进入：未连接 QQ，附件下载和补查暂停。可在“设置 → 存储管理”清理旧版本程序、缓存和数据。", isError: false);
    }

    public Task CleanOldReleasesAsync(IReadOnlyList<string> confirmedNames)
    {
        var names = confirmedNames.Distinct(StringComparer.Ordinal).ToArray();
        // Only versions that are both removable and ticked; anything else invalidates the confirmation.
        var selected = CaptureSelectedReleaseNames();
        if (!CanCleanOldReleases || names.Length == 0 || names.Any(name => !selected.Contains(name))) return Task.CompletedTask;
        return RunStorageManagementAsync("正在清理旧版本程序…", false, async (service, token) =>
        {
            var result = await service.DeleteOldReleasesAsync(names, token);
            var text = LowSpaceCleanupWindow.Describe("旧版本程序", result);
            await ReadMaintenanceAsync(service, token);
            await TryReadStorageSnapshotAsync(service, token);
            SetStorageStatus(text, result.Failed > 0);
        });
    }

    /// <summary>
    /// The exact plan for the ticked kinds, behind the cache confirmation. Only the scratch-file size is re-read; the
    /// program versions are not rescanned, so the version list and the page stay as they are.
    /// </summary>
    public Task PreviewCacheCleanupAsync(CancellationToken cancellation = default)
    {
        if (!CanReadStorageManagement || !HasCacheSelection) return Task.CompletedTask;
        InvalidateStorageCleanupPlan(); // The service keeps one preview; the advanced plan is no longer valid.
        var content = CacheContent;
        var temporary = CacheCleanTemporary;
        var selection = content == StorageCleanupContent.None ? null : new StorageCleanupSelection(DateTimeOffset.UtcNow, [], content,
            AttachedDocuments.Select(item => item.Id).ToArray(), CurrentChatSessionId);
        var version = _storageSelectionVersion;
        return RunStorageManagementAsync("正在计算可清理的缓存…", true, async (service, token) =>
        {
            if (temporary) await ReadTemporaryAsync(service, token);
            var plan = selection is null ? null : await Task.Run(() => service.PreviewCleanupAsync(selection, token), token);
            token.ThrowIfCancellationRequested();
            if (_disposed || version != _storageSelectionVersion) { SetStorageStatus("选项或当前对话已变化，请重新计算。", true); return; }
            _cacheCleanupPlan = plan; _cachePreviewReady = true; RefreshCacheProperties();
            SetStorageStatus("已计算可清理的缓存；确认后才会删除。");
        }, cancellation);
    }

    public Task CleanCacheAsync(string? confirmedPlanId)
    {
        if (!CanExecuteCacheCleanup || confirmedPlanId != _cacheCleanupPlan?.Id) return Task.CompletedTask;
        var temporary = CacheCleanTemporary;
        var planId = _cacheCleanupPlan?.Id;
        _cacheCleanupPlan = null; _cachePreviewReady = false; RefreshCacheProperties();
        return RunStorageManagementAsync("正在清理缓存…", false, async (service, token) =>
        {
            var parts = new List<string>();
            if (temporary) parts.Add(LowSpaceCleanupWindow.Describe("临时文件", await service.DeleteTemporaryFilesAsync(token)));
            if (planId is not null)
            {
                var result = await Task.Run(() => service.ExecuteCleanupAsync(planId, token), token);
                SharedMaterialContentChanged?.Invoke(this, EventArgs.Empty);
                parts.Add(StorageCleanupResultText(result));
            }
            // After the deletion, not before the confirmation: the totals shown next are current.
            if (temporary) await ReadTemporaryAsync(service, token);
            await TryReadStorageSnapshotAsync(service, token);
            SetStorageStatus(string.Join("\n", parts));
        });
    }

    private async Task ReadTemporaryAsync(IStorageManagementService service, CancellationToken token)
    {
        var temporary = await service.ReadTemporaryFilesAsync(token);
        token.ThrowIfCancellationRequested();
        if (_disposed || !ReferenceEquals(service, _storageManagementService)) return;
        _storageTemporary = temporary; RefreshCacheProperties();
    }

    /// <summary>
    /// Computes the per-kind sizes of the 缓存文件 card in the background while the overview is shown. It never marks the
    /// page busy and holds no preview, so it neither blocks nor invalidates anything; a user action cancels it and it
    /// runs again afterwards.
    /// </summary>
    private void EnsureCacheEstimate()
    {
        if (_disposed || _storageManagementService is not { } service || _cacheEstimate is not null || _cacheEstimateFailed ||
            _cacheEstimateCancellation is not null || _storageConfirmation is not null || IsStorageManagementBusy || !IsStorageOverviewShown) return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _cacheEstimateCancellation = cancellation;
        var request = new StorageCacheEstimateRequest(DateTimeOffset.UtcNow, AttachedDocuments.Select(item => item.Id).ToArray());
        CacheEstimateTask = RunCacheEstimateAsync(service, request, cancellation);
    }

    /// <summary>The latest background size estimate.</summary>
    public Task CacheEstimateTask { get; private set; } = Task.CompletedTask;

    private async Task RunCacheEstimateAsync(IStorageManagementService service, StorageCacheEstimateRequest request, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            var estimate = await Task.Run(() => service.EstimateCacheAsync(request, token), token);
            token.ThrowIfCancellationRequested();
            // A cancelled or superseded estimate never replaces a newer state.
            if (_disposed || !ReferenceEquals(service, _storageManagementService) || !ReferenceEquals(_cacheEstimateCancellation, cancellation)) return;
            _cacheEstimate = estimate;
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        { if (!token.IsCancellationRequested && ReferenceEquals(_cacheEstimateCancellation, cancellation)) _cacheEstimateFailed = true; }
        finally
        {
            if (ReferenceEquals(_cacheEstimateCancellation, cancellation)) _cacheEstimateCancellation = null;
            cancellation.Dispose();
            if (!_disposed) RefreshCacheProperties();
        }
    }

    private void CancelCacheEstimate()
    {
        if (_cacheEstimateCancellation is not { } running) return;
        _cacheEstimateCancellation = null;
        try { running.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>The sizes are stale (data changed); they are computed again by the next <see cref="EnsureCacheEstimate"/>.</summary>
    private void InvalidateCacheEstimate()
    {
        CancelCacheEstimate();
        _cacheEstimate = null; _cacheEstimateFailed = false;
        RefreshCacheProperties();
    }

    private async Task ReadMaintenanceAsync(IStorageManagementService service, CancellationToken token)
    {
        var releases = await service.ReadReleasesAsync(token);
        var temporary = await service.ReadTemporaryFilesAsync(token);
        token.ThrowIfCancellationRequested();
        if (_disposed || !ReferenceEquals(service, _storageManagementService)) return;
        // A refresh keeps the ticks of versions that are still removable; deleted ones drop out.
        var ticked = _storageReleaseOptions.Where(item => item.IsSelected).Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        _storageReleases = releases; _storageTemporary = temporary;
        _storageReleaseOptions = releases.Select(item => new StorageReleaseOption(item, TimeRange.DisplayTimeZone,
            ticked.Contains(item.Name), RefreshReleaseSelection)).ToArray();
        OnPropertyChanged(nameof(StorageReleases)); OnPropertyChanged(nameof(StorageReleaseOptions)); OnPropertyChanged(nameof(HasStorageReleaseOptions));
        OnPropertyChanged(nameof(StorageReleaseSummary)); RefreshReleaseSelection();
        RefreshCacheProperties();
    }

    private void RefreshReleaseSelection()
    {
        OnPropertyChanged(nameof(CanCleanOldReleases)); OnPropertyChanged(nameof(StorageReleaseSelectionText));
        _selectAllRemovableReleasesCommand?.NotifyCanExecuteChanged();
        _storageConfirmation?.Refresh();
    }

    // Cleanup results stay visible even when the statistics cannot be refreshed afterwards.
    private async Task TryReadStorageSnapshotAsync(IStorageManagementService service, CancellationToken token)
    {
        try { await ReadStorageSnapshotAsync(service, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
    }

    // A changed tick invalidates a computed cache plan, as before; the sizes themselves stay valid.
    private void OnCacheSelectionChanged()
    {
        _cacheCleanupPlan = null; _cachePreviewReady = false;
        foreach (var name in new[] { nameof(CacheCleanTemporary), nameof(CacheCleanParsed), nameof(CacheCleanHarness), nameof(CacheCleanMedia) }) OnPropertyChanged(name);
        RefreshCacheProperties();
    }

    private void RefreshCacheProperties()
    {
        var options = CacheOptions;
        var library = _cacheEstimate?.Library;
        var pending = IsCacheEstimatePending;
        options[0].SetSize(_storageTemporary?.Bytes, pending: _storageTemporary is null && IsStorageManagementBusy);
        options[1].SetSize(library?.ParsedBytes, pending);
        options[2].SetSize(_cacheEstimate?.HarnessBytes, pending);
        options[3].SetSize(library?.MediaFileBytes, pending);
        foreach (var name in new[] { nameof(CacheCleanupPreviewText), nameof(CacheCleanupConfirmationText), nameof(CanExecuteCacheCleanup),
                     nameof(IsCacheEstimatePending), nameof(CacheSelectedBytes), nameof(CacheCleanupButtonText), nameof(CanStartCacheCleanup), nameof(CacheCleanupHint) })
            OnPropertyChanged(name);
        _storageConfirmation?.Refresh();
    }

    private void RefreshLowSpaceNotice() { OnPropertyChanged(nameof(StorageLowSpaceNotice)); OnPropertyChanged(nameof(HasStorageLowSpaceNotice)); }
}

/// <summary>One kind in the 缓存文件 card: a tick, a one-line explanation and its own size.</summary>
public sealed class StorageCacheOption : ObservableObject
{
    private readonly Action _changed; private bool _isSelected;
    private string _sizeText = "计算中…"; private bool _isSizePending = true;
    internal StorageCacheOption(string name, string explanation, string warning, bool selected, Action changed)
    { Name = name; Explanation = explanation; Warning = warning; _isSelected = selected; _changed = changed; }
    public string Name { get; }
    public string Explanation { get; }
    /// <summary>A short caution shown under the explanation; empty for the regenerable caches.</summary>
    public string Warning { get; }
    public bool HasWarning => Warning.Length > 0;
    public bool IsSelected { get => _isSelected; set { if (SetProperty(ref _isSelected, value)) _changed(); } }
    /// <summary>The size, "计算中…" while it is being computed, or "暂不能统计" when it cannot be read.</summary>
    public string SizeText => _sizeText;
    public bool IsSizePending => _isSizePending;
    public string AccessibleName => $"{Name}，{SizeText}";

    internal void SetSize(long? bytes, bool pending)
    {
        var text = bytes is { } value ? MainWindowViewModel.FormatLibraryBytes(value) : pending ? "计算中…" : "暂不能统计";
        var isPending = bytes is null && pending;
        if (text == _sizeText && isPending == _isSizePending) return;
        _sizeText = text; _isSizePending = isPending;
        OnPropertyChanged(nameof(SizeText)); OnPropertyChanged(nameof(IsSizePending)); OnPropertyChanged(nameof(AccessibleName));
    }
}

/// <summary>One installed program version in the deletion list; kept versions show their role and cannot be ticked.</summary>
public sealed class StorageReleaseOption : ObservableObject
{
    private readonly Action _changed; private bool _isSelected;
    internal StorageReleaseOption(AppReleaseEntry entry, TimeZoneInfo zone, bool selected, Action changed)
    {
        Name = entry.Name; Bytes = entry.Bytes; CanSelect = entry.CanRemove; _isSelected = selected && entry.CanRemove; _changed = changed;
        InstalledText = TimeZoneInfo.ConvertTime(entry.InstalledUtc, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        SizeText = (entry.IsComplete ? string.Empty : "至少 ") + MainWindowViewModel.FormatLibraryBytes(entry.Bytes);
        RoleText = entry.Role switch
        {
            AppReleaseRole.Running => "正在运行",
            AppReleaseRole.Newest => "最新",
            AppReleaseRole.Fallback => "上一版",
            _ => string.Empty
        };
    }
    public string Name { get; }
    public long Bytes { get; }
    public bool CanSelect { get; }
    public string InstalledText { get; }
    public string SizeText { get; }
    public string RoleText { get; }
    public bool HasRole => RoleText.Length > 0;
    public string AccessibleName => $"{InstalledText} 安装的版本，{SizeText}" + (HasRole ? $"，{RoleText}，保留" : string.Empty);
    public bool IsSelected
    {
        get => _isSelected;
        set { if (SetProperty(ref _isSelected, value && CanSelect)) _changed(); }
    }

    /// <summary>The confirmation for exactly these versions: count, total size and each one.</summary>
    internal static string DescribeDeletion(IReadOnlyCollection<StorageReleaseOption> selected) =>
        $"将永久删除所选 {selected.Count} 个旧版本程序，共 {MainWindowViewModel.FormatLibraryBytes(selected.Sum(item => item.Bytes))}：\n" +
        string.Join("\n", selected.Select(item => $"{item.InstalledText} 安装 · {item.SizeText}")) +
        "\n\n消息、文件和设置不受影响；正在使用的版本会跳过。\n删除后不能撤销，需要时可重新安装。确定删除吗？";
}
