using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal LiveDesktopSession? AnswerAttachmentSession => _liveSession as LiveDesktopSession;
    public const int MaximumAttachedDocuments = 16;
    private static readonly HashSet<string> AttachmentExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".docx", ".pptx", ".xlsx", ".txt", ".md", ".csv", ".json", ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".webp" };
    internal static bool IsSupportedLocalAttachmentPath(string path) =>
        !string.IsNullOrWhiteSpace(path) && AttachmentExtensions.Contains(Path.GetExtension(path));
    private readonly ObservableCollection<AttachedDocumentViewModel> _attachedDocuments = [];
    private IAttachmentWorkspace? _attachmentWorkspace;
    private CancellationTokenSource? _attachmentImportCancellation;
    private bool _isAttachmentBusy;
    private string _attachmentStatus = string.Empty;

    public ReadOnlyObservableCollection<AttachedDocumentViewModel> AttachedDocuments { get; private set; } = null!;
    public RelayCommand CancelAttachmentImportCommand { get; private set; } = null!;
    public bool HasAttachments => _attachedDocuments.Count != 0;
    public bool HasAttachmentStrip => HasAttachments || HasMentionedAcademicItems || IsAttachmentBusy || !string.IsNullOrWhiteSpace(AttachmentStatus);
    public bool CanAddLocalAttachments => !_disposed && !_aiBusy && !IsAttachmentBusy && !IsFileLibraryBusy && !IsStorageManagementBusy && !IsSharedStorageBusy &&
        _attachmentWorkspace is not null && _attachedDocuments.Count < MaximumAttachedDocuments;
    public bool IsAttachmentBusy
    {
        get => _isAttachmentBusy;
        private set
        {
            if (!SetProperty(ref _isAttachmentBusy, value)) return;
            OnPropertyChanged(nameof(HasAttachmentNotice));
            RefreshAttachmentAvailability();
            RefreshLocalAiAvailability();
        }
    }
    public string AttachmentStatus
    {
        get => _attachmentStatus;
        private set
        {
            if (SetProperty(ref _attachmentStatus, value))
            {
                OnPropertyChanged(nameof(HasAttachmentStrip));
                OnPropertyChanged(nameof(HasAttachmentNotice));
            }
        }
    }
    public string AttachmentDisclosure => $"所选附件随问题发送至{AiRecipient}；添加和预览只在本机读取。";
    internal void ReportComposerImageFailure() => AttachmentStatus = "未能添加这张图片，请重试。";

    private void InitializeAttachments()
    {
        AttachedDocuments = new(_attachedDocuments);
        CancelAttachmentImportCommand = new RelayCommand(() =>
        {
            _attachmentImportCancellation?.Cancel();
            AttachmentStatus = "正在取消附件读取…";
        }, () => !_disposed && IsAttachmentBusy);
        PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(CanChangeAiProvider)) RefreshAttachmentAvailability();
            else if (change.PropertyName == nameof(SelectedAiProvider)) OnPropertyChanged(nameof(AttachmentDisclosure));
        };
        _lifetime.Token.Register(() => _attachmentImportCancellation?.Cancel());
        InitializeImagePreviews();
        InitializeContextUsage();
    }

    public void ConfigureAttachmentWorkspace(IAttachmentWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (_disposed) return;
        if ((HasAttachments || IsAttachmentBusy || _aiBusy) && _attachmentWorkspace is not null &&
            !ReferenceEquals(_attachmentWorkspace, workspace))
        {
            AttachmentStatus = "请先完成当前操作并移除已选附件，再更换附件服务。";
            return;
        }
        _attachmentWorkspace = workspace;
        RefreshAttachmentAvailability();
        RefreshLocalAiAvailability();
    }

    public async Task AddLocalAttachmentsAsync(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (_disposed || _aiBusy || IsAttachmentBusy || IsFileLibraryBusy || IsStorageManagementBusy || IsSharedStorageBusy || paths.Count == 0) return;
        if (_attachmentWorkspace is not { } workspace)
        {
            AttachmentStatus = "附件读取服务尚未就绪，请稍后重试。";
            return;
        }
        var readGif = CaptureAttachmentReadingOptions().ReadGif;
        var capturedPaths = paths.Where(path => readGif || !AttachmentReadBudget.IsGif(path)).ToArray();
        var skippedGif = paths.Count - capturedPaths.Length;
        var gifStatus = skippedGif > 0 ? $"已按设置跳过 {skippedGif} 个 GIF。" : string.Empty;
        if (capturedPaths.Length == 0)
        {
            AttachmentStatus = gifStatus;
            return;
        }
        if (capturedPaths.Length > MaximumAttachedDocuments - _attachedDocuments.Count)
        {
            AttachmentStatus = "每道问题最多选择 16 个附件，请减少文件数量后重试。";
            return;
        }
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _attachmentImportCancellation = cancellation;
        IsAttachmentBusy = true;
        var added = 0;
        var failed = 0;
        var failure = string.Empty;
        try
        {
            for (var index = 0; index < capturedPaths.Length; index++)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                AttachmentStatus = $"正在读取附件 {index + 1}/{capturedPaths.Length}…";
                try
                {
                    if (!IsSupportedLocalAttachmentPath(capturedPaths[index]))
                        throw new AttachmentReadException("unsupported_format", "不支持这个文件格式。");
                    var info = await workspace.ImportLocalAsync(capturedPaths[index], cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (_disposed || !ReferenceEquals(_attachmentWorkspace, workspace)) return;
                    if (AddPreparedAttachmentCore(info)) added++;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    failed++;
                    failure = AttachmentFailureMessage(exception);
                }
            }
            AttachmentStatus = (failed == 0 ? $"已选 {_attachedDocuments.Count} 个附件，随问题发送。" :
                $"已添加 {added} 个，{failed} 个未读取。{failure}") + gifStatus;
        }
        catch (OperationCanceledException)
        {
            if (!_disposed) AttachmentStatus = "附件读取已取消；此前成功添加的附件保留。";
        }
        finally
        {
            if (ReferenceEquals(_attachmentImportCancellation, cancellation)) _attachmentImportCancellation = null;
            cancellation.Dispose();
            IsAttachmentBusy = false;
        }
    }

    public bool AddPreparedAttachment(AttachmentDocumentInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (_disposed || _aiBusy || IsAttachmentBusy || IsStorageManagementBusy || IsSharedStorageBusy) return false;
        var added = AddPreparedAttachmentCore(info);
        if (added) AttachmentStatus = $"已选 {_attachedDocuments.Count} 个附件；随问题发送。";
        return added;
    }

    public void ClearSelectedAttachments()
    {
        if (_attachmentWorkspace is IExplicitAttachmentGrantStore grants) grants.ClearLibrarySelections();
        _attachmentImportCancellation?.Cancel();
        if (_attachedDocuments.Count > 0) ResetScopeAppendForSettingsChange();
        _attachedDocuments.Clear();
        AttachmentStatus = string.Empty;
        AttachmentsChanged();
    }

    /// <summary>
    /// Clears attachments from the composer input immediately on send while keeping workspace grants alive
    /// until the in-flight send finishes reading them (or restores them on cancel/error).
    /// </summary>
    private AttachedDocumentViewModel[] DetachAttachmentsForSend()
    {
        var detached = _attachedDocuments.ToArray();
        if (detached.Length == 0 && string.IsNullOrWhiteSpace(AttachmentStatus)) return detached;
        _attachedDocuments.Clear();
        AttachmentStatus = string.Empty;
        AttachmentsChanged();
        return detached;
    }

    private void FinalizeDetachedAttachments(IReadOnlyList<AttachedDocumentViewModel> detached)
    {
        if (detached.Count == 0 || _attachmentWorkspace is not IExplicitAttachmentGrantStore grants) return;
        foreach (var item in detached)
        {
            if (!_attachedDocuments.Any(current => current.Info.Id == item.Info.Id))
                grants.RevokeLibrarySelection(item.Info.Id);
        }
    }

    private void RestoreDetachedAttachments(IReadOnlyList<AttachedDocumentViewModel> detached)
    {
        if (_disposed || detached.Count == 0 || _attachedDocuments.Count > 0) return;
        foreach (var item in detached) _attachedDocuments.Add(item);
        AttachmentStatus = $"已选 {_attachedDocuments.Count} 个附件；随问题发送。";
        AttachmentsChanged();
    }

    public async Task PrepareQqAttachmentAsync(InboxAttachmentOption option)
    {
        if (!CanAddLocalAttachments || _liveSession is not Services.IDesktopQqAttachmentSession session) return;
        if (!CaptureAttachmentReadingOptions().ReadGif && AttachmentReadBudget.IsGif(option.DisplayName))
        {
            AttachmentStatus = "已按设置跳过 GIF。";
            return;
        }
        var active = _chatScopeManager!.GetCurrent();
        if (active is null) { AttachmentStatus = "请先勾选并授权附件所在会话和时间范围，再读取附件。"; return; }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _attachmentImportCancellation = cancellation;
        IsAttachmentBusy = true;
        AttachmentStatus = "正在获取并解析 QQ 附件…";
        try
        {
            var info = await session.PrepareQqAttachmentAsync(active.Generation, option.MessageId, option.Position, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            _chatScopeManager!.GetActive(active.Generation);
            if (!_disposed && (AddPreparedAttachmentCore(info) || _attachedDocuments.Any(item => item.Id == info.Id)))
                AttachmentStatus = $"已选 {_attachedDocuments.Count} 个附件；发送问题时使用。";
        }
        catch (OperationCanceledException) { if (!_disposed) AttachmentStatus = "附件读取已取消或超时，请重试。"; }
        catch (Exception exception) { if (!_disposed) AttachmentStatus = AttachmentFailureMessage(exception); }
        finally
        {
            if (ReferenceEquals(_attachmentImportCancellation, cancellation)) _attachmentImportCancellation = null;
            IsAttachmentBusy = false;
        }
    }

    private bool AddPreparedAttachmentCore(AttachmentDocumentInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.Id) || info.Id.Length > 160 || info.Id.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(info.DisplayName) || info.UnitCount < 1 ||
            info.TextCharacters < 1 && !(info.IsStatusOnly && (info.HasUnreadVisuals || info.IsStreamingText) &&
                info.TextCharacters == 0 && info.UnitCount == 1))
            throw new AttachmentReadException("invalid_result", "附件读取结果无效，请重新读取。");
        if (_attachedDocuments.Any(item => item.Id == info.Id)) return false;
        if (_attachedDocuments.Count >= MaximumAttachedDocuments)
        {
            AttachmentStatus = "每道问题最多选择 16 个附件，请先移除不需要的附件。";
            return false;
        }
        var document = new AttachedDocumentViewModel(info, () => RemoveAttachedDocument(info.Id), () => !_disposed && !_aiBusy && !IsAttachmentBusy);
        ResetScopeAppendForSettingsChange();
        _attachedDocuments.Add(document);
        if (AttachmentWorkspace.IsImageFormat(info.Format) && _fileLibraryService is { } library)
            _ = LoadAttachedImageThumbnailAsync(document, library);
        AttachmentsChanged();
        return true;
    }

    private async Task LoadAttachedImageThumbnailAsync(AttachedDocumentViewModel document, IFileLibraryService library)
    {
        try
        {
            var image = await library.ReadThumbnailAsync(document.Id, _lifetime.Token);
            if (!_disposed && ReferenceEquals(library, _fileLibraryService))
                document.Thumbnail = image;
        }
        catch (OperationCanceledException) { }
        catch { /* A missing local preview leaves the file name and removal action available. */ }
    }

    public void RemoveAttachedDocument(string id)
    {
        if (_disposed || _aiBusy || IsAttachmentBusy) return;
        var item = _attachedDocuments.FirstOrDefault(value => value.Id == id);
        if (item is null) return;
        ResetScopeAppendForSettingsChange();
        _attachedDocuments.Remove(item);
        if (_attachmentWorkspace is IExplicitAttachmentGrantStore grants) grants.RevokeLibrarySelection(id);
        AttachmentStatus = HasAttachments ? $"已选 {_attachedDocuments.Count} 个附件；随问题发送。" : string.Empty;
        AttachmentsChanged();
    }

    private void AttachmentsChanged()
    {
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(HasAttachmentStrip));
        RefreshAttachmentAvailability();
        RefreshLocalAiAvailability();
        QueueSelectionCostRefresh(true);
    }

    private void RefreshAttachmentAvailability()
    {
        OnPropertyChanged(nameof(CanAddLocalAttachments));
        OnPropertyChanged(nameof(HasAttachmentStrip));
        CancelAttachmentImportCommand?.NotifyCanExecuteChanged();
        foreach (var item in _attachedDocuments) item.RemoveCommand.NotifyCanExecuteChanged();
    }

    public Task<IReadOnlyList<AiEvidence>> ReadSelectedAttachmentEvidenceAsync(CancellationToken cancellationToken = default) =>
        ReadCapturedAttachmentEvidenceAsync(_attachedDocuments.Select(item => item.Info).ToArray(), _attachmentWorkspace, cancellationToken);

    private async Task<IReadOnlyList<AiEvidence>> ReadCapturedAttachmentEvidenceAsync(
        IReadOnlyList<AttachmentDocumentInfo> documents, IAttachmentWorkspace? workspace, CancellationToken token,
        bool waitForOcr = false)
    {
        if (documents.Count == 0) return [];
        if (workspace is null) throw new LocalAiException("attachment_unavailable", "所选附件的读取服务不可用；未忽略附件发送问题。");
        try
        {
            var ids = documents.Select(item => item.Id).ToArray();
            var evidence = workspace is AttachmentWorkspace retained
                ? await retained.ReadCurrentEvidenceAsync(ids, waitForOcr, token)
                : await Task.Run(() => workspace.ReadEvidence(ids, token).ToArray(), token);
            token.ThrowIfCancellationRequested();
            if ((workspace is not AttachmentWorkspace && evidence.Count != documents.Sum(item => (long)item.UnitCount)) ||
                evidence.Any(item => item is null || string.IsNullOrWhiteSpace(item.Text)) ||
                evidence.Select(item => item.MessageId).Distinct(StringComparer.Ordinal).Count() != evidence.Count)
                throw new AttachmentReadException("cache_incomplete", "附件分段不完整。");
            return evidence;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            var message = AttachmentFailureMessage(exception) + " 本次问题未发送，请重新读取附件后再试。";
            if (!_disposed) AttachmentStatus = message;
            throw new LocalAiException("attachment_unavailable", message);
        }
    }

    public async Task<AttachmentTextUnit> ReadAttachedUnitAsync(string id, int unit, CancellationToken cancellationToken = default)
    {
        if (_disposed || _attachmentWorkspace is not { } workspace || !_attachedDocuments.Any(item => item.Id == id))
            throw new AttachmentReadException("attachment_unavailable", "附件不可用，请重新选择或读取。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        try { return await Task.Run(() => workspace.ReadUnit(id, unit), linked.Token); }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) { throw new AttachmentReadException("read_failed", AttachmentFailureMessage(exception)); }
    }

    internal static string AttachmentFailureMessage(Exception exception) => exception is AttachmentReadException error ?
        QqAttachmentFailures.Explain(error.Code) ?? (error.Code switch
    {
        "unsupported_format" or "attachment_unsupported" => "不支持这个文件格式，请选择 PDF、现代 Office 文档、文本或常见图片。",
        "attachment_encoding" => "文件文字编码不受支持，请转为 UTF-8 或带 BOM 的 UTF-16 后重试。",
        "attachment_invalid_format" => "文件损坏、被加密或结构无法安全解析，请检查文件后重试。",
        "attachment_resource_limit" or "text_limit" or "unit_limit" => "文件解析内容过大，请拆分文件后重试；没有静默截断正文。",
        "qq_attachment_unavailable" => "QQ 附件获取未完成：请检查 QQ 连接和附件链接是否过期，然后重试。",
        "source_changed" => "QQ 当前返回的图片与已保存消息不一致；没有读取其他图片，请重新核对来源。",
        "file_size" => "附件没有可读取的内容，请重试。",
        "image_dimensions" => "这张图片太大，本机无法解码，请缩小图片后重新添加。原件仍保留。",
        "image_size" => "视觉副本超过单次接收上限，请缩小图片或分批添加。原件仍保留。",
        "image_unavailable" => "无法读取这张图片的画面，请检查图片是否能打开并重新添加。原件仍保留。",
        "no_text" => "未识别到可读文字；未把图片或附件标为已读。",
        "scope_required" or "outside_scope" => "这个 QQ 附件不在当前授权会话和时间内，请重新选择范围。",
        "cache_incomplete" or "cache_unavailable" or "cache_mismatch" => "附件解析缓存不完整或不可用，请重新读取。",
        "selection_limit" => "附件数量或文字总量过大，请减少附件后重试。",
        "storage_quota" => "文件库限额或 D 盘启动保留空间不足，请到文件库清理缓存或调整限额。来源文件未删除。",
        "original_unavailable" => "未保留这份文件原件，请从 QQ 或本机重新添加。",
        _ => "附件未能安全读取，请检查文件后重新选择。"
    }) : "附件未能安全读取，请检查文件和 D 盘后重试。";
}

public sealed class AttachedDocumentViewModel : ObservableObject
{
    private BitmapSource? _thumbnail;
    internal AttachedDocumentViewModel(AttachmentDocumentInfo info, Action remove, Func<bool> canRemove)
    { Info = info; RemoveCommand = new(remove, canRemove); }
    public AttachmentDocumentInfo Info { get; }
    public string Id => Info.Id;
    public string DisplayName => Path.GetFileName(Info.DisplayName);
    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        internal set
        {
            if (SetProperty(ref _thumbnail, value)) OnPropertyChanged(nameof(HasThumbnail));
        }
    }
    public bool HasThumbnail => Thumbnail is not null;
    public string ToolTip => $"{DisplayName} · {Info.UnitCount} 段 · {Info.TextCharacters:N0} 字符\n" +
        (Info.SourceMessageId is null ? "来源：本机选择的文件。" : "来源：QQ 消息附件。") +
        (Info.HasUnreadVisuals ? "仅提取文字，图片、图表和版式等视觉内容尚未完整审阅。" : "") +
        (string.IsNullOrWhiteSpace(Info.Notice) ? string.Empty : "\n" + Info.Notice);
    public RelayCommand RemoveCommand { get; }
}
