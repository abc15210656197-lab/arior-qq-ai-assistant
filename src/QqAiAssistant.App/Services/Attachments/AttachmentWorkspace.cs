using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services.Attachments;

/// <summary>Local-only parsing and encrypted, account-bound chunks. Import never invokes a model.</summary>
public sealed class AttachmentWorkspace(EncryptedMessageArchive archive, ActiveQueryScopeManager scopes,
    ILocalAttachmentParser parser, ProtectedArtifactStore? originals = null) : IAttachmentWorkspace, IExplicitAttachmentGrantStore
{
    public const string ParserVersion = "local-reader-v1";
    public const int MaximumSelected = 16;
    // A prefetched file can hold one decoded cache snapshot. Larger files use the original reader.
    private const int MaximumFullReadCacheCharacters = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly SemaphoreSlim _imports = new(1, 1);
    private int _activeImports;

    internal AttachmentWorkspace(EncryptedMessageArchive archive, ActiveQueryScopeManager scopes,
        ILocalAttachmentParser parser, ProtectedArtifactStore originals, SemaphoreSlim imports)
        : this(archive, scopes, parser, originals) => _imports = imports;

    internal IDisposable AcquireStorageMaintenance()
    {
        if (Volatile.Read(ref _activeImports) > 0 || !_imports.Wait(0))
            throw new ArchiveStoragePlanException("正在读取或导入文件，请结束后再清理。", "busy");
        if (Volatile.Read(ref _activeImports) > 0)
        {
            _imports.Release();
            throw new ArchiveStoragePlanException("正在读取或导入文件，请结束后再清理。", "busy");
        }
        return new StorageImportLease(_imports);
    }
    private sealed class StorageImportLease(SemaphoreSlim gate) : IDisposable
    {
        private bool _disposed;
        public void Dispose() { if (_disposed) return; _disposed = true; gate.Release(); }
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _librarySelections = new(StringComparer.Ordinal);
    public void GrantLibrarySelection(string id) { _ = archive.ReadAttachmentInfo(Account(), id) ?? throw Error("attachment_unavailable", "附件缓存不可用。"); _librarySelections[id] = 0; }
    public void RevokeLibrarySelection(string id) => _librarySelections.TryRemove(id, out _);
    internal bool IsLibrarySelected(string id) => _librarySelections.ContainsKey(id);
    public void ClearLibrarySelections() => _librarySelections.Clear();
    internal long CacheQuotaBytes
    {
        get
        {
            var saved = archive.GetState("file-library-quota-v1");
            if (saved is null or "unlimited") return long.MaxValue;
            return long.TryParse(saved, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var quota) && quota is >= 0 and <= 64L * 1024 * 1024 * 1024
                ? quota : throw Error("storage_quota", "文件库配额配置无效，请在文件库中重新保存限额。");
        }
    }

    internal const string OtherMediaRollingStateKey = "other-media-rolling-v1";
    /// <summary>Default rolling limit for QQ images and files of conversations outside "通知与学业": 5 GiB.</summary>
    internal const long DefaultOtherMediaRollingBytes = 5L * 1024 * 1024 * 1024;
    internal const long MaximumOtherMediaRollingBytes = 1024L * 1024 * 1024 * 1024;

    /// <summary>
    /// Saved QQ originals of non-official conversations beyond this total are removed oldest message first.
    /// Official groups and files the user chose from this computer are never removed by it.
    /// </summary>
    internal long OtherMediaRollingBytes
    {
        get
        {
            var saved = archive.GetState(OtherMediaRollingStateKey);
            if (saved is null) return DefaultOtherMediaRollingBytes;
            return long.TryParse(saved, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bytes) &&
                bytes is >= 0 and <= MaximumOtherMediaRollingBytes
                ? bytes : throw Error("storage_quota", "其他会话的滚动保存上限配置无效，请在文件库中重新保存。");
        }
    }

    public async Task<AttachmentDocumentInfo> ImportLocalAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw Error("file_unavailable", "无法读取这个文件，请重新选择本机普通文件。");
        Interlocked.Increment(ref _activeImports);
        try
        {
            return await Task.Run(async () =>
            {
                using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
                if (source.Length < 1) throw Error("file_empty", "这个文件是空的。");
                return await ImportSnapshotAsync(source, Path.GetFileName(path), null, null, cancellationToken,
                    allowDeferredDocument: true).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref _activeImports); }
    }

    internal async Task<AttachmentDocumentInfo> ImportQqSnapshotAsync(Stream bytes, string displayName,
        string messageId, Guid generation, CancellationToken token, int? sourcePosition = null, bool allowDeferredDocument = false)
    {
        Interlocked.Increment(ref _activeImports);
        try { return await Task.Run(() => ImportSnapshotAsync(bytes, displayName, messageId, generation, token,
            sourcePosition, allowDeferredDocument), token).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _activeImports); }
    }

    internal async Task<(string AssetId, string BlobId, bool IsIntact)?> InspectRetainedQqOriginalAsync(
        QueryScope exactScope, string messageId, int position, Action verifySource, CancellationToken token)
    {
        if (originals is null) return null;
        verifySource();
        var account = Account();
        var location = archive.ReadScopedQqLibraryOriginalLocation(account, exactScope, messageId, position);
        if (location is not { } cached || originals.ReadCleanupMetadata(cached.BlobId) is not { } stamp) return null;
        var intact = false;
        try
        {
            using var retained = originals.OpenOriginal(cached.BlobId, token);
            intact = retained.Length == cached.OriginalBytes &&
                OriginalFingerprint(account, await ReadContentHashAsync(retained, token).ConfigureAwait(false)) == cached.BlobId;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException or CryptographicException or OverflowException)
        {
            // An authorized original with damaged ciphertext can be downloaded again.
        }

        verifySource();
        if (archive.ReadScopedQqLibraryOriginalLocation(account, exactScope, messageId, position) != cached)
            return null;
        return (cached.AssetId, cached.BlobId, intact && originals.ReadCleanupMetadata(cached.BlobId) == stamp);
    }

    internal async Task<string> RetainQqOriginalAsync(Stream bytes, string displayName, PendingQqAttachmentDownload item,
        Action verifySource, CancellationToken token, (string AssetId, string BlobId)? damagedOriginal = null)
    {
        await _imports.WaitAsync(token).ConfigureAwait(false);
        try
        {
            verifySource();
            var account = Account();
            var name = NormalizeDisplayName(displayName);
            bytes.Position = 0;
            var hash = await ReadContentHashAsync(bytes, token).ConfigureAwait(false);
            var id = AttachmentId(account, item.MessageId, name, hash, item.Position);
            Action? verifyReplacementSource = null;
            if (damagedOriginal is { } damaged && damaged.BlobId == OriginalFingerprint(account, hash) &&
                item.SentAtUtc != DateTimeOffset.MaxValue)
            {
                var exact = new QueryScope([item.ScopeKey], item.SentAtUtc, item.SentAtUtc.AddTicks(1));
                verifyReplacementSource = () =>
                {
                    verifySource();
                    var location = archive.ReadScopedQqLibraryOriginalLocation(account, exact, item.MessageId, item.Position);
                    if (location is not { } current || current.AssetId != damaged.AssetId || current.BlobId != damaged.BlobId)
                        throw Error("source_changed", "缓存原件的来源已变化，请重新读取 QQ 附件。");
                };
                verifyReplacementSource();
                id = damaged.AssetId;
            }
            var cached = archive.ReadAttachmentInfo(account, id);
            var info = cached is null
                ? new AttachmentDocumentInfo(id, name, Path.GetExtension(name).TrimStart('.').ToLowerInvariant(), 0, 0, false,
                    "QQ 原件已保存在本机。", item.MessageId)
                : DecodeManifest(cached);
            verifySource();
            await RetainOriginalAsync(bytes, hash, info, 0, token, item.Position,
                verifyReplacementSource).ConfigureAwait(false);
            return id;
        }
        finally { _imports.Release(); }
    }

    private async Task<AttachmentDocumentInfo> ImportSnapshotAsync(Stream bytes, string displayName,
        string? sourceId, Guid? generation, CancellationToken token, int? sourcePosition = null, bool allowDeferredDocument = false)
    {
        token.ThrowIfCancellationRequested();
        var account = Account();
        if (generation is { } captured) CheckSource(sourceId!, captured);
        var name = NormalizeDisplayName(displayName);
        bytes.Position = 0;
        var contentHash = Convert.ToHexString(await SHA256.HashDataAsync(bytes, token).ConfigureAwait(false));
        var id = AttachmentId(account, sourceId, name, contentHash, sourcePosition);
        var cached = archive.ReadAttachmentInfo(account, id);
        if (cached is not null)
        {
            await _imports.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (generation is { } previous) CheckSource(sourceId!, previous);
                var cachedInfo = DecodeManifest(cached);
                await RetainOriginalAsync(bytes, contentHash, cachedInfo, 0, token, sourcePosition).ConfigureAwait(false);
                return cachedInfo;
            }
            finally { _imports.Release(); }
        }
        bytes.Position = 0;
        // Parse/OCR outside the storage lock so interactive screenshot pastes never block behind background QQ sync.
        var streamText = originals is not null && bytes.Length > LocalAttachmentParser.MaximumExtractedTextBytes &&
            FullReadPlainTextFile.Supports(name);
        var canDeferDocument = allowDeferredDocument && originals is not null && LocalAttachmentParser.SupportsFullReadDocument(name);
        AttachmentParseResult result;
        IReadOnlyList<AttachmentTextUnit> chunks;
        try
        {
            result = streamText ? DeferredResult() : await parser.ParseAsync(bytes, name, token).ConfigureAwait(false);
            chunks = BoundedAttachmentReader.Chunk(result.Units, token);
        }
        catch (AttachmentReadException error) when (canDeferDocument &&
            error.Code is "attachment_resource_limit" or "text_limit" or "unit_limit")
        {
            streamText = true;
            result = DeferredResult();
            chunks = [];
        }
        token.ThrowIfCancellationRequested();
        if (chunks.Count == 0 && IsImageFormat(result.Format))
            chunks = [new(1, "图片 1", "[图片素材：未提取到文字，需由支持视觉的模型读取原图。]", HasUnreadVisuals: true)];
        var visualStatusOnly = chunks.Count == 0 && IsVisualDocumentFormat(result.Format) && result.HasUnreadVisuals &&
            (result.Units.Count == 0 || result.Units.Any(unit => unit.HasUnreadVisuals));
        if (visualStatusOnly)
            chunks = [new(1, "视觉内容状态（非正文）", string.Empty, HasUnreadVisuals: true, IsStatusOnly: true)];
        if (streamText)
            chunks = [new AttachmentTextUnit(1, "附件读取状态", string.Empty, IsStatusOnly: true) { IsStreamingText = true }];
        if (chunks.Count == 0) throw Error("no_text", "未提取到可读文字；图片文字识别不能代替看图，未将此附件算作已读。");
        var characters = chunks.Sum(u => (long)u.Text.Length);
        var info = new AttachmentDocumentInfo(id, name, result.Format, chunks.Count, characters,
            result.HasUnreadVisuals || chunks.Any(u => u.HasUnreadVisuals),
            string.Join("；", (visualStatusOnly ? new[] { "未提取到文字，视觉内容待读取；本记录仅表示解析状态，不是文件原文。" }.Concat(result.Notices) : result.Notices).Distinct()),
            sourceId, IsStatusOnly: visualStatusOnly || streamText) { IsStreamingText = streamText };
        var manifest = JsonSerializer.Serialize(info, JsonOptions);
        if (generation is { } current) CheckSource(sourceId!, current);
        var startOffset = 0;
        var storedUnits = chunks.Select(unit =>
        {
            var stored = new ArchiveAttachmentUnit(unit.Number, JsonSerializer.Serialize(unit, JsonOptions), startOffset, unit.Text.Length, unit.IsStatusOnly);
            startOffset += unit.Text.Length;
            return stored;
        }).ToArray();
        await _imports.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await RetainOriginalAsync(bytes, contentHash, info, storedUnits.Sum(u => (long)Encoding.UTF8.GetByteCount(u.Payload)), token, sourcePosition).ConfigureAwait(false);
            archive.SaveAttachment(account, id, sourceId, manifest, storedUnits);
            var saved = archive.ReadAttachmentInfo(account, id) ?? throw Error("cache_unavailable", "附件解析缓存未保存，未将其算作可读。");
            var readback = DecodeManifest(saved);
            if (readback != info) throw Error("cache_mismatch", "附件缓存核对未通过，请重新读取。");
            if (generation is { } final) CheckSource(sourceId!, final);
            return readback;
        }
        finally { _imports.Release(); }

        AttachmentParseResult DeferredResult() =>
            new(Path.GetExtension(name).TrimStart('.').ToLowerInvariant(), [], ["附件正文将在全量阅读时逐段读取。"]);
    }

    public IReadOnlyList<AiEvidence> ReadEvidence(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count > MaximumSelected || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
            throw Error("selection_limit", "每个问题最多选择 16 个不同附件。");
        var evidence = new List<AiEvidence>();
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = RequireInfo(id);
            var anchor = info.SourceMessageId is { } sourceId && scopes.GetCurrent() is { } active
                ? archive.ReadScopedMessage(active.Scope, sourceId) : null;
            AiSourceMetadata? metadata = null;
            if (anchor is not null)
            {
                IReadOnlyList<AiSourceResource> resources = [];
                var isImage = IsImageFormat(info.Format);
                if (archive.ReadLibraryAsset(Account(), id)?.SourcePosition is { } position &&
                    anchor.Elements.Any(element => element.Position == position &&
                        element.Kind == (isImage ? MessageElementKind.Image : MessageElementKind.File)))
                    resources = [new(info.DisplayName, null, isImage ? "图片" : "文件", position)];
                metadata = AiSourceMetadataFactory.Create(anchor) with { Resources = resources };
            }
            for (var offset = 0; offset < info.UnitCount;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequireInfo(id);
                var page = archive.ReadAttachmentUnits(Account(), id, offset, 50);
                if (page.Count == 0) throw Error("cache_incomplete", "附件的解析分段缺失，请重新读取；未使用残缺正文。");
                foreach (var row in page)
                {
                    if (row.Number != offset + 1) throw Error("cache_incomplete", "附件解析分段顺序不完整，请重新读取。");
                    var unit = DecodeUnit(row);
                    if (unit.IsStatusOnly != info.IsStatusOnly || unit.IsStreamingText != info.IsStreamingText)
                        throw new InvalidDataException("Attachment status does not match its document.");
                    var origin = info.SourceMessageId is null ? "用户附件" : "QQ 附件";
                    var label = $"{origin} · {info.DisplayName} · {unit.Locator}" + (unit.IsOcr ? " · 文字识别" : "");
                    var text = unit.Text + (unit.Number == 1 && !string.IsNullOrWhiteSpace(info.Notice)
                        ? "\n[附件解析说明：" + info.Notice + "]" : "") + (unit.HasUnreadVisuals || info.HasUnreadVisuals
                        ? unit.IsStatusOnly ? "\n[附件读取限制：未提取到文字；图片、图表和页面画面尚待读取。]" :
                            "\n[附件读取限制：本段仅提取文字，图片、图表、版式等视觉内容未被完整审阅。]" : "");
                    evidence.Add(new AiEvidence($"attachment_{info.Id}_{unit.Number}", text, label, metadata)
                    {
                        LocalAttachment = new AiLocalAttachmentSource(info.Id, info.DisplayName, IsImageFormat(info.Format)),
                        FullReadAnchorMessageId = anchor?.MessageId
                    });
                    offset++;
                }
            }
            RequireInfo(id);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return evidence.ToArray();
    }

    public AttachmentTextUnit ReadUnit(string id, int unit)
    {
        var info = RequireInfo(id);
        if (unit < 1 || unit > info.UnitCount) throw Error("unit_unavailable", "附件位置不存在。");
        var row = archive.ReadAttachmentUnits(Account(), id, unit - 1, 1).Single();
        RequireInfo(id);
        var result = DecodeUnit(row);
        if (result.IsStatusOnly != info.IsStatusOnly || result.IsStreamingText != info.IsStreamingText)
            throw new InvalidDataException("Attachment status does not match its document.");
        return result;
    }

    internal AttachmentDocumentInfo RequireInfo(string id)
    {
        var info = DecodeManifest(archive.ReadAttachmentInfo(Account(), id) ??
            throw Error("attachment_unavailable", "附件解析缓存不可用，请重新选择或读取。") );
        if (info.SourceMessageId is not null && !_librarySelections.ContainsKey(id))
        {
            var current = scopes.GetCurrent() ?? throw Error("scope_required", "请先授权附件所属会话和时间范围。");
            CheckSource(info.SourceMessageId, current.Generation);
        }
        return info;
    }

    internal AttachmentDocumentInfo RequireOriginalInfo(string id, Guid generation)
    {
        scopes.GetActive(generation);
        var account = Account();
        var asset = archive.ReadLibraryAsset(account, id);
        if (asset?.BlobId is null)
            throw Error("original_unavailable", "原件副本不存在，请从来源重新添加。");
        var info = JsonSerializer.Deserialize<AttachmentDocumentInfo>(asset.Manifest) ?? throw new InvalidDataException();
        if (info.Id != id || string.IsNullOrWhiteSpace(info.DisplayName) || info.UnitCount is < 1 or > 10000)
            throw new InvalidDataException("Invalid original attachment manifest.");
        if (info.SourceMessageId is { } sourceId && !_librarySelections.ContainsKey(id))
            CheckSource(sourceId, generation);
        scopes.GetActive(generation);
        if (Account() != account) throw Error("outside_scope", "当前归档账号已切换。");
        return info;
    }

    private QueryScope CheckSource(string sourceId, Guid generation)
    {
        var active = scopes.GetActive(generation);
        if (archive.ReadScopedMessage(active.Scope, sourceId) is null)
            throw Error("outside_scope", "这个 QQ 附件不在当前授权会话和时段内，请重新选择范围。");
        return scopes.GetActive(generation).Scope;
    }

    private string Account() => archive.BoundAccountId ?? throw Error("account_required", "本机归档尚未绑定账号，暂不能保存附件。");
    internal static bool IsImageFormat(string format) => format is "png" or "jpg" or "jpeg" or "bmp" or "webp" or "gif" or "tif" or "tiff";
    private static bool IsVisualDocumentFormat(string format) => format is "pdf" or "docx" or "pptx" or "xlsx";

    internal (AttachmentDocumentInfo Info, IReadOnlyList<AttachmentTextUnit> Units)? TryReadCompleteQqTextCache(
        string sourceId, int sourcePosition, string displayName,
        string originalFingerprint, Guid generation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var scope = CheckSource(sourceId, generation);
        var account = Account();
        AttachmentDocumentInfo info;
        AttachmentTextUnit[] units;
        try
        {
            var asset = archive.ReadRetainedQqAttachment(account, sourceId, sourcePosition);
            if (asset is null || asset.BlobId != originalFingerprint || asset.ParsedUnits == 0)
                asset = archive.ReadScopedPreparedQqAttachment(account, scope, sourceId, sourcePosition);
            if (asset is null || asset.BlobId != originalFingerprint || asset.SourcePosition != sourcePosition || asset.ParsedUnits == 0)
                return null;
            var cached = archive.ReadAttachmentInfo(account, asset.Id);
            if (cached is null || cached.UnitCount != asset.ParsedUnits) return null;
            info = DecodeManifest(cached);
            if (info.IsStatusOnly || info.IsStreamingText || info.Format is null || IsImageFormat(info.Format) ||
                info.Notice is null || info.SourceMessageId != sourceId ||
                !string.Equals(info.DisplayName, displayName, StringComparison.Ordinal) ||
                info.TextCharacters > MaximumFullReadCacheCharacters) return null;

            // Validate every unit before yielding any. The file library can clear this optional cache
            // after a file is prefetched, so the lease uses this bounded snapshot instead of re-querying it.
            units = new AttachmentTextUnit[info.UnitCount];
            var textCharacters = 0;
            var snapshotCharacters = info.Notice.Length;
            for (var next = 0; next < units.Length;)
            {
                token.ThrowIfCancellationRequested();
                var page = archive.ReadAttachmentUnits(account, info.Id, next, Math.Min(50, units.Length - next));
                if (page.Count == 0) return null;
                foreach (var row in page)
                {
                    token.ThrowIfCancellationRequested();
                    if (row.Number != next + 1 || row.StartOffset != textCharacters || row.IsStatusOnly) return null;
                    var unit = DecodeUnit(row);
                    textCharacters += unit.Text.Length;
                    snapshotCharacters += unit.Text.Length + unit.Locator.Length;
                    if (textCharacters > info.TextCharacters || snapshotCharacters > MaximumFullReadCacheCharacters)
                        return null;
                    units[next++] = unit;
                }
            }
            if (textCharacters != info.TextCharacters) return null;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or FormatException or OverflowException)
        {
            return null;
        }

        token.ThrowIfCancellationRequested();
        CheckSource(sourceId, generation);
        if (Account() != account) throw Error("outside_scope", "当前归档账号已切换。");
        return (info, units);
    }

    internal async Task<AttachmentDocumentInfo?> TryReadPreparedQqAsync(string sourceId, int sourcePosition, Guid generation,
        CancellationToken token, bool allowDeferredDocument = false)
    {
        token.ThrowIfCancellationRequested();
        var scope = CheckSource(sourceId, generation);
        var account = Account();
        var asset = archive.ReadRetainedQqAttachment(account, sourceId, sourcePosition);
        if (asset?.BlobId is not { } blobId || originals?.Contains(blobId) != true)
            asset = archive.ReadScopedPreparedQqAttachment(account, scope, sourceId, sourcePosition);
        if (asset is null) return null;
        var source = JsonSerializer.Deserialize<AttachmentDocumentInfo>(asset.Manifest);
        if (source?.SourceMessageId != sourceId) throw Error("outside_scope", "附件来源与本题选定的消息不符。");
        CheckSource(sourceId, generation);
        var prepared = asset.ParsedUnits == 0
            ? await ReparseLibraryAsync(asset, token, explicitSelection: false, generation, allowDeferredDocument).ConfigureAwait(false)
            : RequireInfo(asset.Id);
        CheckSource(sourceId, generation);
        return prepared;
    }

    internal async Task<AttachmentDocumentInfo> ReparseLibraryAsync(ArchiveLibraryAsset asset, CancellationToken token, bool explicitSelection = true,
        Guid? generation = null, bool allowDeferredDocument = true)
    {
        if (originals is null || asset.BlobId is null || !originals.Contains(asset.BlobId))
            throw Error("original_unavailable", "没有保留这份文件的原件，请从原始来源重新添加。");
        var info = JsonSerializer.Deserialize<AttachmentDocumentInfo>(asset.Manifest) ?? throw new InvalidDataException();
        Interlocked.Increment(ref _activeImports);
        try
        {
            using var bytes = originals.OpenOriginal(asset.BlobId, token);
            // The user selected this exact account-bound asset in the local library.
            var prepared = await ImportSnapshotAsync(bytes, info.DisplayName, info.SourceMessageId, generation, token,
                asset.SourcePosition, allowDeferredDocument).ConfigureAwait(false);
            if (explicitSelection) GrantLibrarySelection(prepared.Id);
            return prepared;
        }
        finally { Interlocked.Decrement(ref _activeImports); }
    }
    private async Task RetainOriginalAsync(Stream bytes, string contentHash, AttachmentDocumentInfo info,
        long newParsedBytes, CancellationToken token, int? sourcePosition = null, Action? verifyReplacementSource = null)
    {
        if (originals is null) return;
        var account = Account();
        var blobId = OriginalFingerprint(account, contentHash);
        var existing = originals.ReadCleanupMetadata(blobId);
        var replace = verifyReplacementSource is not null;
        // Reading an already retained copy needs no new storage allowance.
        if (!replace && newParsedBytes == 0 && existing is not null && archive.HasLibraryBlob(account, info.Id, blobId)) return;
        var currentParsed = archive.GetParsedAttachmentBytes(account);
        var plannedOriginal = replace || existing is null ? checked(bytes.Length + 65536) : 0;
        var replacedBytes = replace ? existing?.Bytes ?? 0 : 0;
        if (originals.TotalStoredBytes() + currentParsed + newParsedBytes + plannedOriginal - replacedBytes > CacheQuotaBytes ||
            originals.AvailableBytes - plannedOriginal - newParsedBytes * 3 - 1024 * 1024 < ProtectedArtifactStore.StartupReserveBytes + ProtectedArtifactStore.WorkingReserveBytes)
            throw Error("storage_quota", "文件库限额或启动保留空间不足；请清理助手缓存或调整限额，没有删除来源文件。");
        try
        {
            if (plannedOriginal > 0)
            {
                bytes.Position = 0;
                var originalQuota = Math.Max(0, CacheQuotaBytes - currentParsed - newParsedBytes);
                if (verifyReplacementSource is not null)
                    await originals.ReplaceOriginalAsync(blobId, bytes, bytes.Length, originalQuota, verifyReplacementSource, token).ConfigureAwait(false);
                else
                    await originals.WriteOriginalAsync(blobId, bytes, bytes.Length, originalQuota, token).ConfigureAwait(false);
            }
            archive.SaveLibraryAsset(account, info.Id, blobId, bytes.Length, JsonSerializer.Serialize(info, JsonOptions), sourcePosition);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        { throw Error("storage_quota", "附件副本未能加密保存，请检查配额和 D 盘保留空间后重试。"); }
    }

    private static string NormalizeDisplayName(string displayName)
    {
        var name = new string(displayName.Where(character => !char.IsControl(character)).Take(180).ToArray());
        return string.IsNullOrWhiteSpace(name) ? "附件" : name;
    }

    internal static string OriginalFingerprint(string account, string contentHash) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account + "\nraw\n" + contentHash)));

    private static async Task<string> ReadContentHashAsync(Stream content, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (true)
            {
                var count = await content.ReadAsync(buffer.AsMemory(0, 64 * 1024), token).ConfigureAwait(false);
                if (count == 0) break;
                hash.AppendData(buffer, 0, count);
            }
            var digest = hash.GetHashAndReset();
            try { return Convert.ToHexString(digest); }
            finally { CryptographicOperations.ZeroMemory(digest); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string AttachmentId(string account, string? sourceId, string name, string contentHash, int? sourcePosition) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account + "\n" + (sourceId ?? "local") + "\n" + name +
            "\n" + ParserVersion + "\n" + contentHash + (sourcePosition is { } position
                ? "\nposition:" + position.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty))));
    private static AttachmentDocumentInfo DecodeManifest(ArchiveAttachmentInfo entry)
    {
        var value = JsonSerializer.Deserialize<AttachmentDocumentInfo>(entry.Manifest) ?? throw new InvalidDataException();
        if (value.Id != entry.Id || value.UnitCount != entry.UnitCount || value.SourceMessageId != entry.SourceMessageId || value.UnitCount is < 1 or > 10000 ||
            (value.IsStatusOnly ? value.TextCharacters != 0 || value.UnitCount != 1 || string.IsNullOrWhiteSpace(value.Notice) ||
                (value.IsStreamingText ? value.HasUnreadVisuals ||
                    !(FullReadPlainTextFile.Supports(value.DisplayName) || LocalAttachmentParser.SupportsFullReadDocument(value.DisplayName))
                    : !value.HasUnreadVisuals || !IsVisualDocumentFormat(value.Format))
                : value.TextCharacters < 1 || value.IsStreamingText))
            throw new InvalidDataException("Invalid attachment manifest.");
        return value;
    }
    private static AttachmentTextUnit DecodeUnit(ArchiveAttachmentUnit row)
    {
        var unit = JsonSerializer.Deserialize<AttachmentTextUnit>(row.Payload) ?? throw new InvalidDataException();
        if (unit.Number != row.Number || unit.Text is null || unit.Locator is null ||
            unit.Text.Length > BoundedAttachmentReader.MaximumCharacters || unit.Locator.Length > 256 ||
            unit.IsStatusOnly != row.IsStatusOnly || row.TextLength != unit.Text.Length ||
            (unit.IsStatusOnly ? unit.Number != 1 || unit.Text.Length != 0 || unit.HasUnreadVisuals == unit.IsStreamingText || unit.IsOcr
                : unit.Text.Length < 1 || unit.IsStreamingText))
            throw new InvalidDataException("Invalid attachment unit.");
        return unit;
    }
    private static AttachmentReadException Error(string code, string message) => new(code, message);
}

/// <summary>Bounded read pattern adapted from OpenCode's MIT read-filesystem tool; long lines continue without data loss.</summary>
public static class BoundedAttachmentReader
{
    public const int MaximumCharacters = 8000;
    public static IReadOnlyList<AttachmentTextUnit> Chunk(IReadOnlyList<AttachmentTextUnit> units, CancellationToken token = default)
    {
        var result = new List<AttachmentTextUnit>();
        long bytes = 0;
        foreach (var unit in units)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(unit.Text)) continue;
            bytes += Encoding.UTF8.GetByteCount(unit.Text);
            if (bytes > 32L * 1024 * 1024) throw new AttachmentReadException("text_limit", "附件提取文字超过 32 MiB，请拆分文件后读取。");
            for (var offset = 0; offset < unit.Text.Length;)
            {
                var count = Math.Min(MaximumCharacters, unit.Text.Length - offset);
                if (count > 1 && offset + count < unit.Text.Length && char.IsHighSurrogate(unit.Text[offset + count - 1])) count--;
                var locator = unit.Locator + (unit.Text.Length > MaximumCharacters ? $" · 字符 {offset + 1}–{offset + count}" : "");
                if (locator.Length > 256) throw new AttachmentReadException("locator_limit", "附件位置名称过长，未创建不准确的来源。");
                result.Add(new(result.Count + 1, locator, unit.Text.Substring(offset, count), unit.IsOcr, unit.HasUnreadVisuals));
                if (result.Count > 10000) throw new AttachmentReadException("unit_limit", "附件分段超过读取上限，请拆分文件。");
                offset += count;
            }
        }
        return result;
    }
}
