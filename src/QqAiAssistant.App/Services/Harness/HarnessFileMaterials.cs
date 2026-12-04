using System.Collections.Frozen;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.LocalAi;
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
    internal bool TokenLimited { get; init; }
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
    internal int TokenLimitedFiles { get; init; }
    internal int IgnoredGifs { get; init; }
    public string Summary => (CandidateFiles == 0 && ListingIsComplete ? string.Empty :
        $"文件材料：目录{(ListingIsComplete ? "共" : "当前列出")} {CandidateFiles} 个，已获取并解析 {PreparedFiles} 个，已向模型返回 {ReturnedPages} 个分段页面。" +
        "返回过分段不代表文件全文已读；未读取的部分和图表画面不能视为已理解。" +
        (!ListingIsComplete ? "目录未完整列出，请缩小会话或时间范围继续。" : "") +
        (FailedFiles > 0 ? $"{FailedFiles} 个文件读取未完成，未用文件名冒充正文。" : "") +
        (TokenLimitedFiles > 0 ? $"{TokenLimitedFiles} 个文件达到单个文件的读取上限，其余内容未读取。" : "")) +
        (IgnoredGifs > 0 ? $"按当前设置跳过了 {IgnoredGifs} 个 GIF 文件。" : "");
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
    private readonly Dictionary<string, FilePrefix> _prefixes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _tokenLimited = new(StringComparer.Ordinal);
    private string? _modelId;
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
    internal int FileTokenLimit { get; init; }
    internal int IgnoredGifCount { get; init; }

    private sealed class FilePrefix(int limit)
    {
        public AttachmentReadBudget Budget { get; } = new(limit);
        public Dictionary<int, int> Lengths { get; } = [];
        public HashSet<int> ChargedImages { get; } = [];
        public HashSet<int> SuppliedImages { get; } = [];
        public int? NextUnit { get; set; } = 1;
        public int NextOffset { get; set; }
        public bool TextLimited { get; set; }
        public bool TextSupplied { get; set; }
        public bool QueuedFullRead { get; set; }
        public int LastMeasuredUnit { get; set; }
    }

    private FilePrefix PrefixFor(string id)
    {
        if (!_prefixes.TryGetValue(id, out var prefix)) _prefixes[id] = prefix = new(FileTokenLimit);
        return prefix;
    }

    private void RecordTokenLimit(string id)
    {
        lock (_sync) _tokenLimited.Add(id);
    }

    // Called before binding the question's tool set. Already supplied text has one debit,
    // and selected/archived aliases for the same attachment share the remaining page allowance.
    internal void RegisterSuppliedEvidence(IReadOnlyList<AiEvidence> evidence,
        IReadOnlyList<AttachmentDocumentInfo> selected, IReadOnlyList<HarnessImageAsset> images,
        string? modelId, CancellationToken token, IReadOnlyList<AttachmentDocumentInfo>? streamed = null)
    {
        _modelId = modelId;
        if (FileTokenLimit == 0) return;
        var byImageId = images.ToDictionary(image => image.SourceEvidenceId, StringComparer.Ordinal);
        var streamedIds = streamed?.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var textByDocument = evidence.Where(item => item.LocalAttachment is { IsImage: false } &&
            (item.LocalAttachmentHasText == true || item.LocalAttachmentPage is not null && byImageId.ContainsKey(item.MessageId) ||
                streamedIds?.Contains(item.LocalAttachment.DocumentId) == true))
            .GroupBy(item => item.LocalAttachment!.DocumentId);
        var selectedIds = selected.ToDictionary(item => item.Id, LiveDesktopSession.SelectedFullReadFileId, StringComparer.Ordinal);
        foreach (var supplied in textByDocument)
        {
            token.ThrowIfCancellationRequested();
            var aliases = new HashSet<string>(StringComparer.Ordinal);
            if (selectedIds.TryGetValue(supplied.Key, out var selectedId) && _byId.ContainsKey(selectedId))
                aliases.Add(selectedId);
            foreach (var item in supplied)
            {
                if (item is not { FullReadAnchorMessageId: { } anchor, Metadata: { GroupId: { } group } source } ||
                    source.Resources.FirstOrDefault(resource => resource.Kind is "file" or "文件")?.ElementPosition is not { } position)
                    continue;
                foreach (var match in Items.Where(file => !file.IsExplicitAttachment && file.GroupId == group &&
                    file.SourceMessageId == anchor && file.ElementPosition == position))
                    aliases.Add(match.Id);
            }
            if (aliases.Count == 0) continue;
            var prefix = new FilePrefix(FileTokenLimit) { QueuedFullRead = streamedIds?.Contains(supplied.Key) == true };
            foreach (var item in supplied)
            {
                if (item.LocalAttachmentHasText == true)
                {
                    prefix.TextSupplied = true;
                    _ = prefix.Budget.TakeText(item.Text, token);
                }
                if (item.LocalAttachmentPage is { } page && byImageId.TryGetValue(item.MessageId, out var image) &&
                    prefix.SuppliedImages.Add(page) && !prefix.Budget.TryTakeImage(AttachmentReadBudget.EstimateImage(image, modelId)))
                    _ = prefix.Budget.TryTakeImage(prefix.Budget.Remaining);
            }
            foreach (var alias in aliases) _prefixes[alias] = prefix;
        }
    }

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
                PreparedAttachmentItems = _preparedContent.Select(id => _byId[id]).ToArray(),
                TokenLimitedFiles = _tokenLimited.Count,
                IgnoredGifs = IgnoredGifCount + _terminalFailures.Values.Count(code => code == "attachment_gif_disabled")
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
        await _reads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var prefix = FileTokenLimit > 0 ? PrefixFor(id) : null;
            if (prefix?.QueuedFullRead == true)
                throw new HarnessMaterialReadException("file_in_full_read");
            if (prefix?.SuppliedImages.Contains(page) == true)
                throw new HarnessMaterialReadException("file_page_already_supplied");
            var newPage = prefix is not null && !prefix.ChargedImages.Contains(page);
            if (newPage && prefix!.Budget.Remaining == 0)
            {
                RecordTokenLimit(id);
                throw new HarnessMaterialReadException("file_token_limit");
            }
            var image = await _readPageImage(item, page, token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (newPage)
                {
                    if (!prefix!.Budget.TryTakeImage(AttachmentReadBudget.EstimateImage(image, _modelId)))
                    {
                        RecordTokenLimit(id);
                        throw new HarnessMaterialReadException("file_token_limit");
                    }
                    prefix.ChargedImages.Add(page);
                }
                lock (_sync) _prepared.Add(id);
                return image;
            }
            catch { image.Dispose(); throw; }
        }
        finally { _reads.Release(); }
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
            if (FileTokenLimit > 0)
            {
                var prefix = PrefixFor(id);
                if (prefix.QueuedFullRead) throw new HarnessMaterialReadException("file_in_full_read");
                if (prefix.TextSupplied) throw new HarnessMaterialReadException("file_text_already_supplied");
            }
            string? previousFailure;
            lock (_sync) _terminalFailures.TryGetValue(id, out previousFailure);
            if (previousFailure is not null) throw new HarnessMaterialReadException(previousFailure);
            try
            {
                var page = await ReadValidatedPageAsync(item, unit, offset, maxBytes, token).ConfigureAwait(false);
                if (FileTokenLimit > 0)
                    page = await LimitPageAsync(item, page, offset, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    _prepared.Add(id);
                    _failed.Remove(id);
                    if (!string.IsNullOrWhiteSpace(page.Text)) _preparedContent.Add(id);
                }
                return page;
            }
            catch (OperationCanceledException) { throw; }
            catch (HarnessMaterialReadException error) when (error.Code is "invalid_file_page" or "file_page_limit" or "file_token_limit")
            { throw; }
            catch (Exception error)
            {
                token.ThrowIfCancellationRequested();
                var code = SafeFailure(error);
                lock (_sync)
                {
                    if (code != "attachment_gif_disabled") _failed.Add(id);
                    _terminalFailures[id] = code;
                }
                throw new HarnessMaterialReadException(code);
            }
        }
        finally { _reads.Release(); }
    }

    private async Task<HarnessFileMaterialPage> LimitPageAsync(HarnessFileMaterialDescriptor item, HarnessFileMaterialPage requested,
        int offset, CancellationToken token)
    {
        var prefix = PrefixFor(item.Id);
        var end = checked(offset + requested.Text.Length);
        // Always price the same page boundaries from the beginning. A later unit or arbitrary
        // offset can request an existing prefix, but cannot replace skipped bytes in the budget.
        while (!prefix.TextLimited && prefix.NextUnit is { } unit &&
            (unit < requested.UnitNumber || unit == requested.UnitNumber && prefix.NextOffset < end))
        {
            var page = await ReadValidatedPageAsync(item, unit, prefix.NextOffset, MaximumPageBytes, token).ConfigureAwait(false);
            var accepted = prefix.Budget.TakeText(page.Text, token).Length;
            prefix.Lengths[unit] = prefix.NextOffset + accepted;
            prefix.LastMeasuredUnit = unit;
            prefix.TextLimited = accepted < page.Text.Length ||
                prefix.Budget.Remaining == 0 && (page.NextOffset is not null || page.NextUnitNumber is not null);
            if (prefix.TextLimited) RecordTokenLimit(item.Id);
            if (page.NextOffset is { } nextOffset)
                prefix.NextOffset = nextOffset;
            else
            {
                prefix.NextOffset = 0;
                prefix.NextUnit = page.NextUnitNumber;
            }
        }

        if (!prefix.TextLimited)
        {
            if (end > prefix.Lengths.GetValueOrDefault(requested.UnitNumber))
                throw new HarnessMaterialReadException("invalid_file_page_result");
            return requested;
        }
        var length = prefix.Lengths.GetValueOrDefault(requested.UnitNumber);
        if (offset > length || requested.UnitNumber > prefix.LastMeasuredUnit)
            throw new HarnessMaterialReadException("file_token_limit");
        if (end < length || requested.UnitNumber < prefix.LastMeasuredUnit) return requested;
        return requested with
        {
            Text = requested.Text[..Math.Min(requested.Text.Length, length - offset)],
            NextOffset = null, NextUnitNumber = null, TokenLimited = true,
            Notice = AttachmentReadBudget.LimitNotice(FileTokenLimit) + " " + requested.Notice
        };
    }

    private async Task<HarnessFileMaterialPage> ReadValidatedPageAsync(HarnessFileMaterialDescriptor item, int unit, int offset,
        int maxBytes, CancellationToken token)
    {
        var page = await _read(item, unit, offset, maxBytes, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (page.FileId != item.Id || page.SourceMessageId != item.SourceMessageId || page.UnitNumber != unit ||
            page.TotalUnits < unit || page.TotalUnits > 10000 || page.Locator.Length > 256 || page.Notice.Length > 65536 ||
            Encoding.UTF8.GetByteCount(page.Text) > maxBytes ||
            (page.NextOffset.HasValue && (page.NextOffset != offset + page.Text.Length || page.NextOffset <= offset || page.NextUnitNumber.HasValue)) ||
            (page.NextUnitNumber.HasValue && (page.NextUnitNumber != unit + 1 || page.NextUnitNumber > page.TotalUnits)))
            throw new HarnessMaterialReadException("invalid_file_page_result");
        return page;
    }
    // Keep only closed error codes, never an upstream message, URL, file path, or exception object.
    // The source belongs to one question, so a new question may retry a temporarily unavailable file.
    private static string SafeFailure(Exception error) => error switch
    {
        HarnessMaterialReadException material => material.Code switch
        {
            "material_scope_revoked" or "file_source_changed" or "file_content_unavailable" or
                "invalid_file_page_result" or "attachment_gif_disabled" => material.Code,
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
