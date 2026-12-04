using System.Collections.Frozen;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.Harness;

public sealed record HarnessFileMaterialDescriptor(string Id, string SourceMessageId, string DisplayName,
    string SourceLabel, DateTimeOffset SentAtUtc, int ElementPosition, long? DeclaredBytes = null)
{
    public bool IsExplicitAttachment { get; init; }
    internal string? GroupId { get; init; }
    internal bool IsStreamingText { get; init; }
}
public sealed record HarnessFileMaterialPage(string FileId, string SourceMessageId, int UnitNumber, string Locator,
    string Text, int? NextOffset, int? NextUnitNumber, int TotalUnits, bool HasUnreadVisuals, string Notice)
{
    internal int? VisualPageNumber { get; init; }
}

internal sealed class HarnessFileReadLease(
    Func<int, int, int, CancellationToken, Task<HarnessFileMaterialPage>> read,
    Func<int, CancellationToken, Task<HarnessImageAsset>> readPageImage,
    IDisposable? owner = null, int unitCount = 1) : IDisposable
{
    internal int UnitCount { get; } = unitCount;
    internal int? PdfPageCount { get; init; }
    internal Func<int, CancellationToken, Task<string?>>? ReadPdfPageTextFallback { get; init; }
    internal Task<HarnessFileMaterialPage> ReadAsync(int unit, int offset, int maxBytes, CancellationToken token) =>
        read(unit, offset, maxBytes, token);

    internal Task<HarnessImageAsset> ReadPageImageAsync(int page, CancellationToken token) => readPageImage(page, token);

    public void Dispose() => owner?.Dispose();
}
public sealed record HarnessFileReadStatus(int CandidateFiles, bool ListingIsComplete, int PreparedFiles, int ReturnedPages, int FailedFiles)
{
    public static HarnessFileReadStatus Empty { get; } = new(0, true, 0, 0, 0);
    internal IReadOnlyList<HarnessFileMaterialDescriptor> PreparedAttachmentItems { get; init; } = [];
    public string Summary => CandidateFiles == 0 && ListingIsComplete ? string.Empty :
        $"文件材料：目录{(ListingIsComplete ? "共" : "当前列出")} {CandidateFiles} 个，已获取并解析 {PreparedFiles} 个，已向模型返回 {ReturnedPages} 个分段页面。" +
        "返回过分段不代表文件全文已读；未读取的部分和图表画面不能视为已理解。" +
        (!ListingIsComplete ? "目录未完整列出，请缩小会话或时间范围继续。" : "") +
        (FailedFiles > 0 ? $"{FailedFiles} 个文件读取未完成，未用文件名冒充正文。" : "");
}

/// <summary>An immutable selected-scope catalog; listing never calls its account-bound file reader.</summary>
public sealed class HarnessFileMaterialSource
{
    public const int MaximumPageBytes = 7000;
    private readonly IReadOnlyDictionary<string, HarnessFileMaterialDescriptor> _byId;
    private readonly Func<HarnessFileMaterialDescriptor, int, int, int, CancellationToken, Task<HarnessFileMaterialPage>> _read;
    private readonly Func<HarnessFileMaterialDescriptor, int, CancellationToken, Task<HarnessImageAsset>>? _readPageImage;
    private readonly Lock _sync = new();
    private readonly SemaphoreSlim _reads = new(1, 1);
    private readonly HashSet<string> _prepared = new(StringComparer.Ordinal), _failed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _terminalFailures = new(StringComparer.Ordinal);
    private readonly HashSet<string> _returnedSources = new(StringComparer.Ordinal);
    private readonly HashSet<string> _preparedContent = new(StringComparer.Ordinal);
    private int _returnedPages;
    public HarnessFileMaterialSource(Guid scopeGeneration, IReadOnlyList<HarnessFileMaterialDescriptor> items,
        bool listingIsComplete, Func<HarnessFileMaterialDescriptor, int, int, int, CancellationToken, Task<HarnessFileMaterialPage>> read,
        Func<HarnessFileMaterialDescriptor, int, CancellationToken, Task<HarnessImageAsset>>? readPageImage = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (scopeGeneration == Guid.Empty || items.Any(item => item is null ||
            item.Id is not { Length: 64 } || !item.Id.All(char.IsAsciiHexDigit) || !HarnessQuestionBinding.Identifier(item.SourceMessageId) ||
            item.SourceMessageId.Length > 160 || item.SourceMessageId.Any(c => c is '[' or ']') ||
            string.IsNullOrWhiteSpace(item.DisplayName) || item.DisplayName.Length > 256 || item.DisplayName.Any(char.IsControl) ||
            item.SourceLabel.Length > 1024 || item.SourceLabel.Any(char.IsControl) || item.ElementPosition < 0 ||
            item.SentAtUtc == default || item.DeclaredBytes < 0)) throw new ArgumentException("Invalid selected-scope file metadata.");
        var captured = items.OrderByDescending(item => item.SentAtUtc).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        if (captured.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != captured.Length)
            throw new ArgumentException("Duplicate selected-scope file metadata.");
        ScopeGeneration = scopeGeneration; Items = Array.AsReadOnly(captured); ListingIsComplete = listingIsComplete;
        _byId = captured.ToFrozenDictionary(item => item.Id, StringComparer.Ordinal); _read = read ?? throw new ArgumentNullException(nameof(read));
        _readPageImage = readPageImage;
    }
    public Guid ScopeGeneration { get; }
    public IReadOnlyList<HarnessFileMaterialDescriptor> Items { get; }
    public bool ListingIsComplete { get; }
    public bool SupportsPageImages => _readPageImage is not null;
    internal Func<ProtectedReadMediaSpool>? OpenMediaSpool { get; init; }
    internal Func<HarnessFileMaterialDescriptor, bool, CancellationToken, Task<HarnessFileReadLease>>? OpenFullReadFile { get; init; }

    internal Task<HarnessFileReadLease> OpenFullReadAsync(string id, CancellationToken token, bool preferPdfPageImages = false)
    {
        token.ThrowIfCancellationRequested();
        if (!_byId.TryGetValue(id, out var item)) throw new HarnessMaterialReadException("file_not_in_selected_scope");
        return OpenFullReadFile?.Invoke(item, preferPdfPageImages && SupportsPageImages, token) ?? Task.FromResult(new HarnessFileReadLease(
            (unit, offset, maxBytes, cancellation) => ReadAsync(id, unit, offset, maxBytes, cancellation),
            (page, cancellation) => ReadPageImageAsync(id, page, cancellation)));
    }
    public HarnessFileReadStatus ReadStatus
    {
        get
        {
            lock (_sync) return new(Items.Count, ListingIsComplete, _prepared.Count, _returnedPages, _failed.Count)
            {
                PreparedAttachmentItems = _preparedContent.Select(id => _byId[id]).ToArray()
            };
        }
    }

    internal async Task<HarnessImageAsset> ReadPageImageAsync(string id, int page, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_byId.TryGetValue(id, out var item)) throw new HarnessMaterialReadException("file_not_in_selected_scope");
        if (page is < 1 or > 10000) throw new HarnessMaterialReadException("invalid_file_page");
        if (_readPageImage is null || !item.DisplayName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new HarnessMaterialReadException("file_page_image_unsupported");
        var image = await _readPageImage(item, page, token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            lock (_sync) _prepared.Add(id);
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    internal void RecordPreparedPageImage(string id)
    {
        lock (_sync) _preparedContent.Add(id);
    }

    internal async Task<HarnessFileMaterialPage> ReadAsync(string id, int unit, int offset, int maxBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_byId.TryGetValue(id, out var item)) throw new HarnessMaterialReadException("file_not_in_selected_scope");
        if (unit is < 1 or > 10000 || offset is < 0 or > 32 * 1024 * 1024 || maxBytes is < 1 or > MaximumPageBytes)
            throw new HarnessMaterialReadException("invalid_file_page");
        await _reads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            string? previousFailure;
            lock (_sync) _terminalFailures.TryGetValue(id, out previousFailure);
            if (previousFailure is not null) throw new HarnessMaterialReadException(previousFailure);
            try
            {
                var page = await _read(item, unit, offset, maxBytes, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (page.FileId != item.Id || page.SourceMessageId != item.SourceMessageId || page.UnitNumber != unit ||
                    page.TotalUnits < unit || page.TotalUnits > 10000 || page.Locator.Length > 256 || page.Notice.Length > 65536 ||
                    Encoding.UTF8.GetByteCount(page.Text) > maxBytes ||
                    (page.NextOffset.HasValue && (page.NextOffset != offset + page.Text.Length || page.NextOffset <= offset || page.NextUnitNumber.HasValue)) ||
                    (page.NextUnitNumber.HasValue && (page.NextUnitNumber != unit + 1 || page.NextUnitNumber > page.TotalUnits)))
                    throw new HarnessMaterialReadException("invalid_file_page_result");
                lock (_sync)
                {
                    _prepared.Add(id);
                    _failed.Remove(id);
                    if (!string.IsNullOrWhiteSpace(page.Text)) _preparedContent.Add(id);
                }
                return page;
            }
            catch (OperationCanceledException) { throw; }
            catch (HarnessMaterialReadException error) when (error.Code is "invalid_file_page" or "file_page_limit")
            { throw; }
            catch (Exception error)
            {
                token.ThrowIfCancellationRequested();
                var code = SafeFailure(error);
                lock (_sync) { _failed.Add(id); _terminalFailures[id] = code; }
                throw new HarnessMaterialReadException(code);
            }
        }
        finally { _reads.Release(); }
    }
    // Keep only closed error codes, never an upstream message, URL, file path, or exception object.
    // The source belongs to one question, so a new question may retry a temporarily unavailable file.
    private static string SafeFailure(Exception error) => error switch
    {
        HarnessMaterialReadException material => material.Code switch
        {
            "material_scope_revoked" or "file_source_changed" or "file_content_unavailable" or
                "invalid_file_page_result" => material.Code,
            _ => "file_read_failed"
        },
        AttachmentReadException attachment => attachment.Code switch
        {
            "source_changed" => "file_source_changed",
            "outside_scope" or "scope_required" => "material_scope_revoked",
            "qq_source_timeout" => "file_source_timeout", "qq_not_connected" => "file_qq_not_connected",
            "qq_source_rejected" => "file_source_rejected", "qq_download_address_rejected" => "file_download_address_rejected",
            "file_size" => "file_size_limit", "attachment_unsupported" => "file_format_unsupported",
            "attachment_encoding" or "attachment_invalid_format" or "text_limit" or "locator_limit" or "unit_limit" => "file_parse_failed",
            _ => "file_read_failed"
        },
        _ => "file_read_failed"
    };
    internal IReadOnlySet<string> ReturnedSourceMessageIds
    { get { lock (_sync) return _returnedSources.ToFrozenSet(StringComparer.Ordinal); } }
    internal void MarkPageReturned(string fileId)
    {
        if (!_byId.TryGetValue(fileId, out var item)) throw new HarnessMaterialReadException("file_not_in_selected_scope");
        lock (_sync)
        {
            if (!_prepared.Contains(fileId)) throw new HarnessMaterialReadException("file_page_not_prepared");
            _returnedSources.Add(item.SourceMessageId); _returnedPages++;
        }
    }
    public override string ToString() => "Authorized QQ file metadata";
}

internal static class HarnessFileMaterialPageBuilder
{
    internal static HarnessFileMaterialPage Build(HarnessFileMaterialDescriptor source, AttachmentDocumentInfo info,
        AttachmentTextUnit unit, int offset, int maxBytes)
    {
        if (info.SourceMessageId != source.SourceMessageId || unit.Number < 1 || unit.Number > info.UnitCount ||
            offset < 0 || offset > unit.Text.Length || (offset < unit.Text.Length && char.IsLowSurrogate(unit.Text[offset])) ||
            maxBytes is < 1 or > HarnessFileMaterialSource.MaximumPageBytes) throw new HarnessMaterialReadException("invalid_file_page");
        var end = offset; var bytes = 0;
        while (end < unit.Text.Length)
        {
            if (!Rune.TryGetRuneAt(unit.Text, end, out var rune)) throw new HarnessMaterialReadException("file_content_unavailable");
            if (bytes + rune.Utf8SequenceLength > maxBytes) break;
            bytes += rune.Utf8SequenceLength; end += rune.Utf16SequenceLength;
        }
        if (end == offset && end < unit.Text.Length) throw new HarnessMaterialReadException("file_page_limit");
        return new(source.Id, source.SourceMessageId, unit.Number, unit.Locator, unit.Text[offset..end],
            end < unit.Text.Length ? end : null, end == unit.Text.Length && unit.Number < info.UnitCount ? unit.Number + 1 : null,
            info.UnitCount, info.HasUnreadVisuals || unit.HasUnreadVisuals,
            info.Notice + (unit.IsOcr ? " 本段为文字识别结果，未代表图片或版式已完整读取。" : ""));
    }
}
