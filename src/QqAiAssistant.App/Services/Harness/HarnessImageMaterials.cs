using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.Harness;

public sealed record HarnessImageMaterialDescriptor(string Id, string SourceMessageId, string SourceLabel,
    DateTimeOffset SentAtUtc, int ElementPosition)
{
    internal string? GroupId { get; init; }
}

/// <summary>Only metadata is captured up front. The loader is an account/scope-bound parent capability.</summary>
public sealed class HarnessImageMaterialSource
{
    private readonly Func<HarnessImageMaterialDescriptor, CancellationToken, Task<HarnessImageAsset>> _load;
    private readonly IReadOnlyDictionary<string, HarnessImageMaterialDescriptor> _byId;
    public HarnessImageMaterialSource(Guid scopeGeneration, IReadOnlyList<HarnessImageMaterialDescriptor> items,
        bool listingIsComplete, Func<HarnessImageMaterialDescriptor, CancellationToken, Task<HarnessImageAsset>> load)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (scopeGeneration == Guid.Empty || items.Any(item => item is null ||
            item.Id is not { Length: 64 } || !item.Id.All(char.IsAsciiHexDigit) || !HarnessQuestionBinding.Identifier(item.SourceMessageId) ||
            item.SourceMessageId.Length > 160 || item.SourceMessageId.Any(c => c is '[' or ']') ||
            item.SourceLabel is not { Length: <= 1024 } || item.ElementPosition < 0 || item.SentAtUtc == default))
            throw new ArgumentException("Invalid scope-bound image metadata.");
        var captured = items.OrderByDescending(item => item.SentAtUtc).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        if (captured.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != captured.Length)
            throw new ArgumentException("Duplicate scope-bound image metadata.");
        ScopeGeneration = scopeGeneration; Items = Array.AsReadOnly(captured); ListingIsComplete = listingIsComplete;
        _byId = captured.ToFrozenDictionary(item => item.Id, StringComparer.Ordinal); _load = load ?? throw new ArgumentNullException(nameof(load));
    }
    public Guid ScopeGeneration { get; }
    public IReadOnlyList<HarnessImageMaterialDescriptor> Items { get; }
    public bool ListingIsComplete { get; }
    internal Func<ProtectedReadMediaSpool>? OpenMediaSpool { get; init; }
    internal int IgnoredGifCount { get; init; }
    internal bool Contains(string id) => _byId.ContainsKey(id);
    internal Task<HarnessImageAsset> ReadAsync(string id, CancellationToken token) =>
        _byId.TryGetValue(id, out var item) ? _load(item, token) : throw new HarnessMaterialReadException("image_not_in_selected_scope");
    public override string ToString() => "Authorized QQ image metadata";
}

public sealed record HarnessImageReadStatus(int CandidateImages, bool ListingIsComplete, int PreparedImages,
    int DeliveredImages, int FailedImages, bool LimitReached, bool VisionSupported, IReadOnlySet<string> DeliveredSourceIds)
{
    public static HarnessImageReadStatus Empty { get; } = new(0, true, 0, 0, 0, false, true, Array.Empty<string>().ToFrozenSet());
    internal IReadOnlyList<HarnessImageMaterialDescriptor> PreparedAttachmentItems { get; init; } = [];
    public int PreparedFilePages { get; init; }
    public int DeliveredFilePages { get; init; }
    public int FailedFilePages { get; init; }
    internal int IgnoredGifs { get; init; }
    public string Summary => (CandidateImages == 0 && ListingIsComplete ? string.Empty :
        $"QQ 图片：已向模型发送 {DeliveredImages} 张；候选目录{(ListingIsComplete ? "共" : "当前列出")} {CandidateImages} 张。" +
        (!ListingIsComplete ? "目录达到保护上限，仍可能有更多图片；请缩小时间或会话范围。" : "") +
        (CandidateImages > DeliveredImages ? $"尚有 {CandidateImages - DeliveredImages} 张候选未发送，不能视作已看过。" : "") +
        (FailedImages > 0 ? $"{FailedImages} 张读取未完成，未用占位文字冒充画面。" : "") +
        (LimitReached ? "本题图片读取达到大小保护上限（5 MiB）；可缩小范围继续。" : "") +
        (!VisionSupported ? "当前模型未验证视觉输入，未下载或发送图片。" : "")) +
        (PreparedFilePages + FailedFilePages > 0 ? $"PDF 视觉页：已向模型发送 {DeliveredFilePages} 页；仅这些页的画面已提供，其他页未读。" +
            (FailedFilePages > 0 ? $"{FailedFilePages} 页读取未完成。" : "") : "") +
        (IgnoredGifs > 0 ? $"按当前设置跳过了 {IgnoredGifs} 个 GIF。" : "");
}

internal sealed record HarnessScopedImageInjection(string ImageId, string SourceEvidenceId, int ElementPosition,
    HarnessImageAsset Asset, string? VisualNotice = null);

internal sealed class HarnessImageMaterialView(HarnessQuestionImageMaterials owner, Func<string, string> alias,
    IReadOnlySet<string>? excludedSourceIds = null, IReadOnlySet<string>? allowedGroupIds = null)
{
    private readonly Lock _sync = new();
    private readonly HashSet<string> _requested = new(StringComparer.Ordinal);
    internal IReadOnlyList<HarnessImageMaterialDescriptor> Items { get; } = allowedGroupIds is null && excludedSourceIds is not { Count: > 0 }
        ? owner.Items : owner.Items.Where(item => IsInGroup(item, allowedGroupIds) &&
            excludedSourceIds?.Contains(item.SourceMessageId) != true).ToArray();
    internal static bool IsInGroup(HarnessImageMaterialDescriptor item, IReadOnlySet<string>? allowedGroupIds) =>
        allowedGroupIds is null || item.GroupId is { } group && allowedGroupIds.Contains(group);
    internal HarnessImageReadStatus Status => owner.Status;
    internal string SourceAlias(string id) => alias(id);
    internal async Task ReadAsync(string id, CancellationToken token)
    {
        EnsureVisible(id);
        _ = await owner.ReadAsync(id, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested(); owner.EnsureActive();
        lock (_sync) _requested.Add(id);
    }
    /// <summary>For a Codex CLI turn: the picture goes back in the tool result, so it counts as delivered at once.</summary>
    internal async Task<HarnessImageAsset> ReadInlineAsync(string id, CancellationToken token)
    {
        EnsureVisible(id);
        var asset = await owner.ReadAsync(id, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested(); owner.EnsureActive();
        owner.MarkDelivered([id]);
        return asset;
    }
    internal void MarkRequestedDelivered()
    {
        string[] requested;
        lock (_sync) requested = _requested.ToArray();
        owner.MarkDelivered(requested);
    }
    internal async Task<HarnessImageAsset> ReadFilePageAsync(HarnessFileMaterialSource source, string id, int page, CancellationToken token)
    {
        var (key, image) = await owner.ReadFilePageAsync(source, id, page, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested(); owner.EnsureActive();
        lock (_sync) _requested.Add(key);
        return image;
    }
    internal HarnessScopedImageInjection[] Capture()
    { lock (_sync) return owner.Capture(_requested, alias); }
    internal void MarkDelivered(IEnumerable<string> ids) => owner.MarkDelivered(ids);
    private void EnsureVisible(string id)
    {
        if ((allowedGroupIds is not null || excludedSourceIds is { Count: > 0 }) && !Items.Any(item => item.Id == id))
            throw new HarnessMaterialReadException("image_not_in_selected_scope");
    }
}

/// <summary>One question's bounded, RAM-only visual cache. A new native batch must request a cached image again to inject it.</summary>
internal sealed class HarnessQuestionImageMaterials : IDisposable
{
    internal const int MaximumAttempts = 64;
    internal const long MaximumBytes = 5 * 1024 * 1024;
    private readonly HarnessImageMaterialSource _source;
    private readonly Func<bool> _isActive;
    private readonly bool _visionSupported;
    private readonly long _manualBytes;
    private readonly SemaphoreSlim _loads = new(1, 1);
    private readonly Lock _sync = new();
    private readonly Dictionary<string, HarnessImageAsset> _images = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _failures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HarnessImageMaterialDescriptor> _filePages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _delivered = new(StringComparer.Ordinal);
    private long _bytes;
    private bool _limited, _disposed;
    internal HarnessQuestionImageMaterials(HarnessImageMaterialSource source, bool visionSupported, long manualBytes, Func<bool> isActive)
    { _source = source; _visionSupported = visionSupported; _manualBytes = manualBytes; _isActive = isActive; }
    internal IReadOnlyList<HarnessImageMaterialDescriptor> Items => _source.Items;
    internal HarnessImageReadStatus Status
    {
        get
        {
            lock (_sync)
            {
                var prepared = _source.Items.Where(item => _images.ContainsKey(item.Id)).ToArray();
                return new(_source.Items.Count, _source.ListingIsComplete,
                    prepared.Length, _source.Items.Count(item => _delivered.Contains(item.Id)),
                    _source.Items.Count(item => _failures.TryGetValue(item.Id, out var code) && code != "attachment_gif_disabled"),
                    _limited, _visionSupported,
                    _source.Items.Concat(_filePages.Values).Where(item => _delivered.Contains(item.Id))
                        .Select(item => item.SourceMessageId).ToFrozenSet(StringComparer.Ordinal))
                {
                    PreparedAttachmentItems = prepared,
                    PreparedFilePages = _filePages.Keys.Count(_images.ContainsKey),
                    DeliveredFilePages = _filePages.Keys.Count(_delivered.Contains),
                    FailedFilePages = _filePages.Keys.Count(key => _failures.TryGetValue(key, out var code) && code != "file_token_limit"),
                    IgnoredGifs = _source.IgnoredGifCount + _failures.Values.Count(code => code == "attachment_gif_disabled")
                };
            }
        }
    }
    internal void EnsureActive()
    {
        bool active;
        try { active = !_disposed && _isActive(); } catch { active = false; }
        if (!active) throw new HarnessMaterialReadException("material_scope_revoked");
    }
    internal Task<HarnessImageAsset> ReadAsync(string id, CancellationToken token)
    {
        EnsureActive(); token.ThrowIfCancellationRequested();
        if (!_source.Contains(id)) throw new HarnessMaterialReadException("image_not_in_selected_scope");
        return ReadCoreAsync(id, cancellation => _source.ReadAsync(id, cancellation), token);
    }
    internal async Task<(string Key, HarnessImageAsset Image)> ReadFilePageAsync(HarnessFileMaterialSource source,
        string id, int page, CancellationToken token)
    {
        EnsureActive(); token.ThrowIfCancellationRequested();
        if (source.ScopeGeneration != _source.ScopeGeneration) throw new HarnessMaterialReadException("material_scope_revoked");
        var file = source.Items.SingleOrDefault(item => item.Id == id) ?? throw new HarnessMaterialReadException("file_not_in_selected_scope");
        if (page is < 1 or > 10000) throw new HarnessMaterialReadException("invalid_file_page");
        if (!source.SupportsPageImages || !file.DisplayName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new HarnessMaterialReadException("file_page_image_unsupported");
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("file-page:" + id + ":" + page.ToString(CultureInfo.InvariantCulture))));
        // A descriptor is created only from this question's immutable file capability, never from model-supplied source IDs.
        lock (_sync)
        {
            if (!_filePages.ContainsKey(key))
            {
                if (_filePages.Count >= MaximumAttempts) { _limited = true; throw new HarnessMaterialReadException("image_question_limit"); }
                _filePages.Add(key, new(key, file.SourceMessageId, file.SourceLabel, file.SentAtUtc, file.ElementPosition));
            }
        }
        var image = await ReadCoreAsync(key, cancellation => source.ReadPageImageAsync(id, page, cancellation), token).ConfigureAwait(false);
        source.RecordPreparedPageImage(id);
        return (key, image);
    }
    private async Task<HarnessImageAsset> ReadCoreAsync(string id, Func<CancellationToken, Task<HarnessImageAsset>> load, CancellationToken token)
    {
        if (!_visionSupported) throw new HarnessMaterialReadException("image_model_not_supported");
        await _loads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            EnsureActive(); token.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (_images.TryGetValue(id, out var cached)) return cached;
                if (_failures.TryGetValue(id, out var failure)) throw new HarnessMaterialReadException(failure);
                if (_images.Count + _failures.Count >= MaximumAttempts || _bytes + _manualBytes >= MaximumBytes)
                { _limited = true; throw new HarnessMaterialReadException("image_question_limit"); }
            }
            HarnessImageAsset? image = null;
            try
            {
                image = await load(token).ConfigureAwait(false);
                EnsureActive(); token.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    if (_bytes + _manualBytes + image.EncodedBytes.Length > MaximumBytes)
                    { _limited = true; throw new HarnessMaterialReadException("image_question_limit"); }
                    _images.Add(id, image); _bytes += image.EncodedBytes.Length; _failures.Remove(id);
                    var retained = image; image = null; return retained;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (AttachmentReadException error) when (error.Code == "invalid_file_page")
            { throw new HarnessMaterialReadException("invalid_file_page"); }
            catch (HarnessMaterialReadException error) when (error.Code == "invalid_file_page") { throw; }
            catch (Exception error)
            {
                var code = error is HarnessMaterialReadException material ? material.Code :
                    error is AttachmentReadException attachment ? SafeFailure(attachment.Code) : "image_read_failed";
                lock (_sync) _failures[id] = code;
                throw new HarnessMaterialReadException(code);
            }
            finally { image?.Dispose(); }
        }
        finally { _loads.Release(); }
    }
    internal HarnessScopedImageInjection[] Capture(IReadOnlySet<string> requested, Func<string, string> alias)
    {
        EnsureActive();
        lock (_sync) return _source.Items.Concat(_filePages.Values).Where(item => requested.Contains(item.Id) && _images.ContainsKey(item.Id))
            .Select(item => new HarnessScopedImageInjection(item.Id, alias(item.SourceMessageId), item.ElementPosition,
                _images[item.Id], _filePages.ContainsKey(item.Id) ? _images[item.Id].Notice : null)).ToArray();
    }
    internal void MarkDelivered(IEnumerable<string> ids)
    { EnsureActive(); lock (_sync) foreach (var id in ids) if (_images.ContainsKey(id)) _delivered.Add(id); }
    private static string SafeFailure(string code) => code switch
    {
        "source_changed" => "image_source_changed", "outside_scope" or "scope_required" => "material_scope_revoked",
        "qq_source_timeout" => "image_source_timeout", "qq_not_connected" => "image_qq_not_connected",
        "qq_source_rejected" => "image_source_rejected", "qq_download_address_rejected" => "image_download_address_rejected",
        "file_size" or "image_size" or "image_dimensions" => "image_size_limit",
        "pdf_page_limit" or "pdf_page_unavailable" or "pdf_page_timeout" or "pdf_format_unsupported" or "original_unavailable" => code,
        _ => "image_read_failed"
    };
    public void Dispose()
    {
        lock (_sync)
        { if (_disposed) return; _disposed = true; foreach (var image in _images.Values) image.Dispose(); _images.Clear(); _failures.Clear(); _filePages.Clear(); _delivered.Clear(); }
    }
}
