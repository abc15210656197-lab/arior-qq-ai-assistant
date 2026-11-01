using System.Globalization;
using QqAiAssistant.App.Services.Attachments;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private IFileLibraryService? _fileLibraryService;
    private FileLibrarySnapshot? _fileLibrarySnapshot;
    private IReadOnlyList<FileLibraryItemViewModel> _fileLibraryItems = [];
    private FileLibraryItemViewModel? _selectedFileLibraryItem;
    private CancellationTokenSource? _fileLibraryCancellation;
    private bool _fileLibraryInitialized;
    private bool _isFileLibraryBusy;
    private bool _fileLibraryReadCanCancel;
    private bool _fileLibraryStatusIsError;
    private string _fileLibraryStatus = "刷新后可查看已保存在助手中的文件。";
    private string _fileLibrarySearchText = string.Empty;
    private string _fileLibraryQuotaMbText = "512";

    public RelayCommand OpenFileLibraryCommand { get; private set; } = null!;
    public AsyncRelayCommand RefreshFileLibraryCommand { get; private set; } = null!;
    public AsyncRelayCommand AddFileLibraryToQuestionCommand { get; private set; } = null!;
    public AsyncRelayCommand ClearFileLibraryParsedCacheCommand { get; private set; } = null!;
    public AsyncRelayCommand SaveFileLibraryQuotaCommand { get; private set; } = null!;
    public RelayCommand CancelFileLibraryReadCommand { get; private set; } = null!;
    public Task FileLibraryTask { get; private set; } = Task.CompletedTask;
    public IReadOnlyList<FileLibraryItemViewModel> FileLibraryItems => _fileLibraryItems;
    public FileLibraryItemViewModel? SelectedFileLibraryItem
    {
        get => _selectedFileLibraryItem;
        set
        {
            if (value is not null && !_fileLibraryItems.Contains(value)) return;
            if (SetProperty(ref _selectedFileLibraryItem, value)) RefreshFileLibraryAvailability();
        }
    }
    public string FileLibrarySearchText
    {
        get => _fileLibrarySearchText;
        set
        {
            var bounded = (value ?? string.Empty).TrimStart();
            if (bounded.Length > 200) bounded = bounded[..200];
            if (SetProperty(ref _fileLibrarySearchText, bounded)) FilterFileLibraryItems();
        }
    }
    public string FileLibraryQuotaMbText
    {
        get => _fileLibraryQuotaMbText;
        set => SetProperty(ref _fileLibraryQuotaMbText, value ?? string.Empty);
    }
    public bool IsFileLibraryBusy
    {
        get => _isFileLibraryBusy;
        private set
        {
            if (!SetProperty(ref _isFileLibraryBusy, value)) return;
            RefreshFileLibraryAvailability();
            RefreshAttachmentAvailability();
            RefreshLocalAiAvailability();
        }
    }
    public string FileLibraryStatus { get => _fileLibraryStatus; private set => SetProperty(ref _fileLibraryStatus, value); }
    public bool FileLibraryStatusIsError { get => _fileLibraryStatusIsError; private set => SetProperty(ref _fileLibraryStatusIsError, value); }
    public bool CanReadFileLibrary => !_disposed && _fileLibraryService is not null && !IsFileLibraryBusy && !IsStorageManagementBusy;
    public bool CanChangeFileLibrary => CanReadFileLibrary && !_aiBusy && !IsAttachmentBusy;
    public bool CanAddFileLibraryItem => CanChangeFileLibrary && SelectedFileLibraryItem is not null &&
        AttachedDocuments.Count < MaximumAttachedDocuments;
    public bool CanClearFileLibraryParsedCache => CanChangeFileLibrary && SelectedFileLibraryItem?.Item is { HasOriginal: true, HasParsedText: true };
    public bool CanDeleteFileLibraryItem => CanChangeFileLibrary && SelectedFileLibraryItem is not null;
    public bool CanCancelFileLibraryRead => !_disposed && IsFileLibraryBusy && _fileLibraryReadCanCancel;
    public string FileLibraryCountText => _fileLibrarySnapshot is null ? "尚未读取" :
        $"{_fileLibraryItems.Count} / {_fileLibrarySnapshot.Files.Count} 个文件";
    public string FileLibraryDiskSummary => _fileLibrarySnapshot is not { } snapshot ? "磁盘信息待刷新" :
        $"D 盘可用 {FormatLibraryBytes(snapshot.DriveAvailableBytes)} · 启动保留 {FormatLibraryBytes(snapshot.StartupReserveBytes)} · 工作保留 {FormatLibraryBytes(snapshot.WorkingReserveBytes)}";
    public string FileLibraryCacheSummary => _fileLibrarySnapshot is not { } snapshot ? "缓存信息待刷新" :
        $"缓存上限 {FormatLibraryBytes(snapshot.CacheQuotaBytes)} · 当前还能缓存 {FormatLibraryBytes(snapshot.AvailableCacheBytes)}";
    public string FileLibraryUsageSummary => _fileLibrarySnapshot is not { } snapshot ? string.Empty :
        $"原件 {FormatLibraryBytes(snapshot.OriginalFileBytes)} · 预览 {FormatLibraryBytes(snapshot.PreviewFileBytes)} · 解析文字（逻辑量）{FormatLibraryBytes(snapshot.ParsedTextBytes)}\n数据库文件（实际占用）{FormatLibraryBytes(snapshot.DatabasePhysicalBytes)} · 会话引擎文件 {FormatLibraryBytes(snapshot.HarnessStateBytes)}";

    public void ConfigureFileLibrary(IFileLibraryService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        if (_disposed) return;
        if (IsFileLibraryBusy)
        {
            SetFileLibraryStatus("请先等待当前文件库操作完成。", true);
            return;
        }
        _fileLibraryService = service;
        if (!_fileLibraryInitialized)
        {
            _fileLibraryInitialized = true;
            OpenFileLibraryCommand = new RelayCommand(() =>
            {
                SettingsPageIndex = 6;
                IsSettingsVisible = true;
                FileLibraryTask = RefreshFileLibraryAsync();
            }, () => !_disposed);
            RefreshFileLibraryCommand = new AsyncRelayCommand(RefreshFileLibraryAsync, () => CanReadFileLibrary);
            AddFileLibraryToQuestionCommand = new AsyncRelayCommand(AddSelectedFileLibraryToQuestionAsync, () => CanAddFileLibraryItem);
            ClearFileLibraryParsedCacheCommand = new AsyncRelayCommand(ClearSelectedFileLibraryParsedCacheAsync, () => CanClearFileLibraryParsedCache);
            SaveFileLibraryQuotaCommand = new AsyncRelayCommand(SaveFileLibraryQuotaAsync, () => CanChangeFileLibrary);
            CancelFileLibraryReadCommand = new RelayCommand(() =>
            {
                _fileLibraryCancellation?.Cancel();
                SetFileLibraryStatus("正在取消文件读取…");
            }, () => CanCancelFileLibraryRead);
            PropertyChanged += (_, change) =>
            {
                if (change.PropertyName is nameof(IsAiBusy) or nameof(CanChangeAiProvider) or
                    nameof(IsAttachmentBusy) or nameof(HasAttachments)) RefreshFileLibraryAvailability();
            };
            _lifetime.Token.Register(() => _fileLibraryCancellation?.Cancel());
            foreach (var name in new[] { nameof(OpenFileLibraryCommand), nameof(RefreshFileLibraryCommand),
                nameof(AddFileLibraryToQuestionCommand), nameof(ClearFileLibraryParsedCacheCommand),
                nameof(SaveFileLibraryQuotaCommand), nameof(CancelFileLibraryReadCommand) }) OnPropertyChanged(name);
        }
        _fileLibrarySnapshot = null;
        FilterFileLibraryItems();
        RefreshFileLibrarySummaries();
        RefreshFileLibraryAvailability();
    }

    public Task RefreshFileLibraryAsync() => RunFileLibraryOperationAsync("正在读取文件库…", true, async (service, token) =>
    {
        await RefreshFileLibrarySnapshotAsync(service, token);
        SetFileLibraryStatus(_fileLibrarySnapshot?.Files.Count == 0 ? "文件库还没有文件；可从输入框的 + 添加。" : "文件库已刷新；查看文件列表不会发送给模型。");
    });

    public Task AddSelectedFileLibraryToQuestionAsync()
    {
        if (!CanAddFileLibraryItem || SelectedFileLibraryItem is not { } selected) return Task.CompletedTask;
        var capturedHistoryVersion = _historyReadVersion;
        return RunFileLibraryOperationAsync("正在准备所选文件…", true, async (service, token) =>
        {
            var prepared = await Task.Run(() => service.PrepareForQuestionAsync(selected.Item.Id, token), token);
            token.ThrowIfCancellationRequested();
            if (_disposed) return;
            if (!string.Equals(prepared.Id, selected.Item.Id, StringComparison.Ordinal))
                throw new AttachmentReadException("invalid_result", "文件读取结果与所选文件不一致。");
            if (capturedHistoryVersion != _historyReadVersion)
            {
                SetFileLibraryStatus("对话已切换；未把此前选择的文件加入新对话。请重新选择。", true);
                return;
            }
            if (AddPreparedAttachment(prepared))
            {
                SetFileLibraryStatus("已加入当前对话；发送问题时才交给所选模型。");
                ShowAiCommand.Execute(null);
                IsSettingsVisible = false;
            }
            else SetFileLibraryStatus(AttachedDocuments.Any(item => item.Id == prepared.Id) ?
                "这个文件已在当前问题的附件中。" : "当前操作尚未结束或附件已达上限，请稍后再加入。", true);
        });
    }

    public Task ClearSelectedFileLibraryParsedCacheAsync()
    {
        if (!CanClearFileLibraryParsedCache || SelectedFileLibraryItem is not { } selected) return Task.CompletedTask;
        return RunFileLibraryOperationAsync("正在清除解析缓存…", false, async (service, token) =>
        {
            await Task.Run(() => service.ClearParsedCacheAsync(selected.Item.Id, token), token);
            RemoveAttachedDocument(selected.Item.Id);
            await RefreshFileLibrarySnapshotAsync(service, token);
            SetFileLibraryStatus("解析缓存已清除，并从当前问题移除。数据库空间可复用，数据库文件不一定立即缩小；保留的原件可重新解析。");
        });
    }

    // The view confirms this exact identity. A selection change while the dialog is open cannot delete another row.
    public Task DeleteFileLibraryManagedCopyAsync(string confirmedId)
    {
        if (!CanDeleteFileLibraryItem || SelectedFileLibraryItem is not { } selected ||
            !string.Equals(confirmedId, selected.Item.Id, StringComparison.Ordinal)) return Task.CompletedTask;
        return RunFileLibraryOperationAsync("正在删除助手副本…", false, async (service, token) =>
        {
            var result = await Task.Run(() => service.DeleteManagedCopyAsync(confirmedId, token), token);
            RemoveAttachedDocument(confirmedId);
            await RefreshFileLibrarySnapshotAsync(service, token);
            SetFileLibraryStatus(result.RemovedFileBytes > 0 ?
                $"助手副本已删除，移除原件或预览 {FormatLibraryBytes(result.RemovedFileBytes)}。用户来源文件不变；数据库空页供后续复用。" :
                "助手副本已删除。用户来源文件不变；已清除的解析数据供数据库复用，不代表数据库文件立即缩小。");
        });
    }

    public Task SaveFileLibraryQuotaAsync()
    {
        if (!CanChangeFileLibrary) return Task.CompletedTask;
        if (!long.TryParse(FileLibraryQuotaMbText, NumberStyles.None, CultureInfo.InvariantCulture, out var quota) ||
            quota is < 0 or > 65536)
        {
            SetFileLibraryStatus("请输入 0–65536 之间的整数 MiB 缓存上限。", true);
            return Task.CompletedTask;
        }
        return RunFileLibraryOperationAsync("正在保存缓存上限…", false, async (service, token) =>
        {
            await Task.Run(() => service.SetCacheQuotaAsync(quota * 1024 * 1024, token), token);
            await RefreshFileLibrarySnapshotAsync(service, token);
            SetFileLibraryStatus("缓存上限已保存；已有文件不会因此自动删除。实际可缓存量同时受磁盘保留空间限制。");
        });
    }

    private async Task RunFileLibraryOperationAsync(string loading, bool canCancel,
        Func<IFileLibraryService, CancellationToken, Task> operation)
    {
        if (_disposed || IsFileLibraryBusy) return;
        if (_fileLibraryService is not { } service)
        {
            SetFileLibraryStatus("文件库服务尚未就绪，请稍后重试。", true);
            return;
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _fileLibraryCancellation = cancellation;
        _fileLibraryReadCanCancel = canCancel;
        IsFileLibraryBusy = true;
        SetFileLibraryStatus(loading);
        try { await operation(service, cancellation.Token); }
        catch (OperationCanceledException) { if (!_disposed) SetFileLibraryStatus("文件库操作已取消；可刷新查看当前状态。"); }
        catch (AttachmentReadException exception)
        {
            if (!_disposed) SetFileLibraryStatus(exception.Code switch
            {
                "account_required" => "文件库尚未绑定 QQ 账号；请先连接 QQ 后重试。",
                "original_unavailable" => "未保留可重建的原件；请从来源重新添加。唯一的解析副本不能作为缓存清除。",
                "storage_quota" => "缓存上限须为 0–65536 MiB；空间不足时请减少缓存或删除不需要的助手副本。",
                "attachment_unavailable" or "cache_unavailable" => "这份文件的缓存不可用；请刷新文件库或从来源重新添加。",
                _ => "文件读取未完成；请重试或从来源重新添加。"
            }, true);
        }
        catch (Exception) { if (!_disposed) SetFileLibraryStatus("文件库操作未完成；请刷新后重试。磁盘空间不足时，可先删除不需要的助手副本。", true); }
        finally
        {
            if (ReferenceEquals(_fileLibraryCancellation, cancellation)) _fileLibraryCancellation = null;
            _fileLibraryReadCanCancel = false;
            IsFileLibraryBusy = false;
        }
    }

    private async Task RefreshFileLibrarySnapshotAsync(IFileLibraryService service, CancellationToken token)
    {
        var snapshot = await Task.Run(() => service.ReadSnapshotAsync(token), token);
        token.ThrowIfCancellationRequested();
        if (_disposed || !ReferenceEquals(_fileLibraryService, service)) return;
        _fileLibrarySnapshot = snapshot;
        FileLibraryQuotaMbText = (snapshot.CacheQuotaBytes / (1024 * 1024)).ToString(CultureInfo.InvariantCulture);
        FilterFileLibraryItems();
        RefreshFileLibrarySummaries();
    }

    private void FilterFileLibraryItems()
    {
        var selectedId = SelectedFileLibraryItem?.Item.Id;
        var query = FileLibrarySearchText.Trim();
        _fileLibraryItems = (_fileLibrarySnapshot?.Files ?? []).Where(item => query.Length == 0 ||
            item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            item.Format.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            item.SourceLabel.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(item => new FileLibraryItemViewModel(item)).ToArray();
        OnPropertyChanged(nameof(FileLibraryItems));
        SelectedFileLibraryItem = _fileLibraryItems.FirstOrDefault(item => item.Item.Id == selectedId);
        OnPropertyChanged(nameof(FileLibraryCountText));
    }

    private void RefreshFileLibrarySummaries()
    {
        OnPropertyChanged(nameof(FileLibraryDiskSummary));
        OnPropertyChanged(nameof(FileLibraryCacheSummary));
        OnPropertyChanged(nameof(FileLibraryUsageSummary));
    }

    private void RefreshFileLibraryAvailability()
    {
        foreach (var name in new[] { nameof(CanReadFileLibrary), nameof(CanChangeFileLibrary), nameof(CanAddFileLibraryItem),
            nameof(CanClearFileLibraryParsedCache), nameof(CanDeleteFileLibraryItem), nameof(CanCancelFileLibraryRead) }) OnPropertyChanged(name);
        RefreshFileLibraryCommand?.NotifyCanExecuteChanged();
        AddFileLibraryToQuestionCommand?.NotifyCanExecuteChanged();
        ClearFileLibraryParsedCacheCommand?.NotifyCanExecuteChanged();
        SaveFileLibraryQuotaCommand?.NotifyCanExecuteChanged();
        CancelFileLibraryReadCommand?.NotifyCanExecuteChanged();
    }

    private void SetFileLibraryStatus(string text, bool isError = false)
    {
        FileLibraryStatus = text;
        FileLibraryStatusIsError = isError;
    }

    internal static string FormatLibraryBytes(long bytes)
    {
        var value = Math.Max(0, bytes);
        if (value >= 1024L * 1024 * 1024) return (value / (1024d * 1024 * 1024)).ToString("0.##", CultureInfo.CurrentCulture) + " GiB";
        if (value >= 1024L * 1024) return (value / (1024d * 1024)).ToString("0.##", CultureInfo.CurrentCulture) + " MiB";
        if (value >= 1024) return (value / 1024d).ToString("0.##", CultureInfo.CurrentCulture) + " KiB";
        return value.ToString(CultureInfo.CurrentCulture) + " B";
    }
}

public sealed class FileLibraryItemViewModel(FileLibraryItem item)
{
    public FileLibraryItem Item { get; } = item;
    public string DisplayName => Item.DisplayName;
    public string SourceAndFormat => $"{Item.SourceLabel} · {Item.Format.ToUpperInvariant()}";
    public string StorageSummary => $"原件 {(Item.HasOriginal ? MainWindowViewModel.FormatLibraryBytes(Item.OriginalBytes) : "未保留")} · 解析 {(Item.HasParsedText ? MainWindowViewModel.FormatLibraryBytes(Item.ParsedTextBytes) : "无缓存")} · {Item.UnitCount} 段";
    public string ReadNotice => string.Join(" · ", new[] { Item.HasUnreadVisuals ? "含尚未识别的图形内容" : string.Empty, Item.Notice }.Where(value => !string.IsNullOrWhiteSpace(value)));
}
