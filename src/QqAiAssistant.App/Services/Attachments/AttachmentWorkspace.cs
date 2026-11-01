using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services.Attachments;

/// <summary>Local-only parsing and encrypted, account-bound chunks. Import never invokes a model.</summary>
public sealed class AttachmentWorkspace(EncryptedMessageArchive archive, ActiveQueryScopeManager scopes,
    ILocalAttachmentParser parser, ProtectedArtifactStore? originals = null) : IAttachmentWorkspace, IExplicitAttachmentGrantStore
{
    public const long MaximumFileBytes = 100L * 1024 * 1024;
    public const string ParserVersion = "local-reader-v1";
    public const int MaximumSelected = 16;
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly SemaphoreSlim _imports = new(1, 1);
    internal IDisposable AcquireStorageMaintenance()
    {
        if (!_imports.Wait(0)) throw new ArchiveStoragePlanException("正在读取或导入文件，请结束后再清理。", "busy");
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
    public void ClearLibrarySelections() => _librarySelections.Clear();
    internal long CacheQuotaBytes
    {
        get
        {
            var saved = archive.GetState("file-library-quota-v1");
            if (saved is null) return 512L * 1024 * 1024;
            return long.TryParse(saved, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var quota) && quota is >= 0 and <= 64L * 1024 * 1024 * 1024
                ? quota : throw Error("storage_quota", "文件库配额配置无效，请在文件库中重新保存限额。");
        }
    }

    public async Task<AttachmentDocumentInfo> ImportLocalAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw Error("file_unavailable", "无法读取这个文件，请重新选择本机普通文件。");
        await _imports.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
                if (source.Length is < 1 or > MaximumFileBytes) throw Error("file_size", "单个附件须大于 0 且不超过 100 MiB。");
                using var bytes = new MemoryStream(checked((int)source.Length));
                await CopyBoundedAsync(source, bytes, cancellationToken).ConfigureAwait(false);
                return await ImportSnapshotAsync(bytes, Path.GetFileName(path), null, null, cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _imports.Release(); }
    }

    internal async Task<AttachmentDocumentInfo> ImportQqSnapshotAsync(MemoryStream bytes, string displayName,
        string messageId, Guid generation, CancellationToken token, int? sourcePosition = null)
    {
        await _imports.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => ImportSnapshotAsync(bytes, displayName, messageId, generation, token, sourcePosition), token).ConfigureAwait(false); }
        finally { _imports.Release(); }
    }

    private async Task<AttachmentDocumentInfo> ImportSnapshotAsync(MemoryStream bytes, string displayName,
        string? sourceId, Guid? generation, CancellationToken token, int? sourcePosition = null)
    {
        token.ThrowIfCancellationRequested();
        var account = Account();
        if (generation is { } captured) CheckSource(sourceId!, captured);
        var name = new string(displayName.Where(c => !char.IsControl(c)).Take(180).ToArray());
        if (string.IsNullOrWhiteSpace(name)) name = "附件";
        bytes.Position = 0;
        var contentHash = Convert.ToHexString(await SHA256.HashDataAsync(bytes, token).ConfigureAwait(false));
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            account + "\n" + (sourceId ?? "local") + "\n" + name + "\n" + ParserVersion + "\n" + contentHash +
            (sourcePosition is { } position ? "\nposition:" + position.ToString(System.Globalization.CultureInfo.InvariantCulture) : ""))));
        var cached = archive.ReadAttachmentInfo(account, id);
        if (cached is not null)
        {
            if (generation is { } previous) CheckSource(sourceId!, previous);
            var cachedInfo = DecodeManifest(cached);
            await RetainOriginalAsync(bytes, contentHash, cachedInfo, 0, token, sourcePosition).ConfigureAwait(false);
            return cachedInfo;
        }
        bytes.Position = 0;
        var result = await parser.ParseAsync(bytes, name, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var chunks = BoundedAttachmentReader.Chunk(result.Units, token);
        if (chunks.Count == 0 && IsImageFormat(result.Format))
            chunks = [new(1, "图片 1", "[图片素材：未提取到文字，需由支持视觉的模型读取原图。]", HasUnreadVisuals: true)];
        var statusOnly = chunks.Count == 0 && IsVisualDocumentFormat(result.Format) && result.HasUnreadVisuals &&
            (result.Units.Count == 0 || result.Units.Any(unit => unit.HasUnreadVisuals));
        if (statusOnly)
            chunks = [new(1, "视觉内容状态（非正文）", string.Empty, HasUnreadVisuals: true, IsStatusOnly: true)];
        if (chunks.Count == 0) throw Error("no_text", "未提取到可读文字；图片文字识别不能代替看图，未将此附件算作已读。");
        var characters = chunks.Sum(u => (long)u.Text.Length);
        var info = new AttachmentDocumentInfo(id, name, result.Format, chunks.Count, characters,
            result.HasUnreadVisuals || chunks.Any(u => u.HasUnreadVisuals),
            string.Join("；", (statusOnly ? new[] { "未提取到文字，视觉内容待读取；本记录仅表示解析状态，不是文件原文。" }.Concat(result.Notices) : result.Notices).Distinct()),
            sourceId, IsStatusOnly: statusOnly);
        var manifest = JsonSerializer.Serialize(info, JsonOptions);
        if (generation is { } current) CheckSource(sourceId!, current);
        var startOffset = 0;
        var storedUnits = chunks.Select(unit =>
        {
            var stored = new ArchiveAttachmentUnit(unit.Number, JsonSerializer.Serialize(unit, JsonOptions), startOffset, unit.Text.Length, unit.IsStatusOnly);
            startOffset += unit.Text.Length;
            return stored;
        }).ToArray();
        await RetainOriginalAsync(bytes, contentHash, info, storedUnits.Sum(u => (long)Encoding.UTF8.GetByteCount(u.Payload)), token, sourcePosition).ConfigureAwait(false);
        archive.SaveAttachment(account, id, sourceId, manifest, storedUnits);
        var saved = archive.ReadAttachmentInfo(account, id) ?? throw Error("cache_unavailable", "附件解析缓存未保存，未将其算作可读。");
        var readback = DecodeManifest(saved);
        if (readback != info) throw Error("cache_mismatch", "附件缓存核对未通过，请重新读取。");
        if (generation is { } final) CheckSource(sourceId!, final);
        return readback;
    }

    public IReadOnlyList<AiEvidence> ReadEvidence(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count > MaximumSelected || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
            throw Error("selection_limit", "每个问题最多选择 16 个不同附件。");
        var evidence = new List<AiEvidence>();
        long totalBytes = 0;
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = RequireInfo(id);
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
                    if (unit.IsStatusOnly != info.IsStatusOnly) throw new InvalidDataException("Attachment status does not match its document.");
                    totalBytes = checked(totalBytes + Encoding.UTF8.GetByteCount(unit.Text));
                    if (totalBytes > FullReadPlanner.MaximumFullReadTextBytes) throw Error("selection_limit", "附件文字总量过大，请分成多道问题读取。");
                    var origin = info.SourceMessageId is null ? "用户附件" : "QQ 附件";
                    var label = $"{origin} · {info.DisplayName} · {unit.Locator}" + (unit.IsOcr ? " · 文字识别" : "");
                    var text = unit.Text + (unit.Number == 1 && !string.IsNullOrWhiteSpace(info.Notice)
                        ? "\n[附件解析说明：" + info.Notice + "]" : "") + (unit.HasUnreadVisuals || info.HasUnreadVisuals
                        ? unit.IsStatusOnly ? "\n[附件读取限制：未提取到文字；图片、图表和页面画面尚待读取。]" :
                            "\n[附件读取限制：本段仅提取文字，图片、图表、版式等视觉内容未被完整审阅。]" : "");
                    evidence.Add(new AiEvidence($"attachment_{info.Id}_{unit.Number}", text, label));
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
        if (result.IsStatusOnly != info.IsStatusOnly) throw new InvalidDataException("Attachment status does not match its document.");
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

    private void CheckSource(string sourceId, Guid generation)
    {
        var active = scopes.GetActive(generation);
        if (archive.ReadScopedMessage(active.Scope, sourceId) is null)
            throw Error("outside_scope", "这个 QQ 附件不在当前授权会话和时段内，请重新选择范围。");
        scopes.GetActive(generation);
    }

    private string Account() => archive.BoundAccountId ?? throw Error("account_required", "本机归档尚未绑定账号，暂不能保存附件。");
    internal static bool IsImageFormat(string format) => format is "png" or "jpg" or "jpeg" or "bmp" or "webp" or "gif" or "tif" or "tiff";
    private static bool IsVisualDocumentFormat(string format) => format is "pdf" or "docx" or "pptx" or "xlsx";

    internal async Task<AttachmentDocumentInfo?> TryReadPreparedQqAsync(string sourceId, int sourcePosition, Guid generation, CancellationToken token)
    {
        CheckSource(sourceId, generation);
        foreach (var asset in archive.ReadLibraryAssets(Account()).Where(item => item.SourcePosition == sourcePosition))
        {
            token.ThrowIfCancellationRequested();
            var info = JsonSerializer.Deserialize<AttachmentDocumentInfo>(asset.Manifest) ?? throw new InvalidDataException();
            if (info.SourceMessageId != sourceId) continue;
            var prepared = asset.ParsedUnits == 0 ? await ReparseLibraryAsync(asset, token, explicitSelection: false).ConfigureAwait(false) : RequireInfo(asset.Id);
            CheckSource(sourceId, generation);
            return prepared;
        }
        return null;
    }

    internal async Task<AttachmentDocumentInfo> ReparseLibraryAsync(ArchiveLibraryAsset asset, CancellationToken token, bool explicitSelection = true)
    {
        if (originals is null || asset.BlobId is null || !originals.Contains(asset.BlobId))
            throw Error("original_unavailable", "没有保留这份文件的原件，请从原始来源重新添加。");
        var info = JsonSerializer.Deserialize<AttachmentDocumentInfo>(asset.Manifest) ?? throw new InvalidDataException();
        var plaintext = await originals.ReadAsync(asset.BlobId, token).ConfigureAwait(false);
        try
        {
            using var bytes = new MemoryStream(plaintext, writable: false);
            await _imports.WaitAsync(token).ConfigureAwait(false);
            try
            {
                // The user selected this exact account-bound asset in the local library.
                var prepared = await ImportSnapshotAsync(bytes, info.DisplayName, info.SourceMessageId, null, token, asset.SourcePosition).ConfigureAwait(false);
                if (explicitSelection) GrantLibrarySelection(prepared.Id);
                return prepared;
            }
            finally { _imports.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
    private async Task RetainOriginalAsync(MemoryStream bytes, string contentHash, AttachmentDocumentInfo info,
        long newParsedBytes, CancellationToken token, int? sourcePosition = null)
    {
        if (originals is null) return;
        var account = Account();
        var blobId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account + "\nraw\n" + contentHash)));
        // Reading an already retained copy needs no new storage allowance.
        if (newParsedBytes == 0 && originals.Contains(blobId) &&
            archive.ReadLibraryAssets(account).Any(item => item.Id == info.Id && item.BlobId == blobId)) return;
        var currentParsed = archive.ReadLibraryAssets(account).Sum(item => item.ParsedPayloadBytes);
        var extraOriginal = originals.Contains(blobId) ? 0 : bytes.Length + 65536;
        if (originals.TotalStoredBytes() + currentParsed + newParsedBytes + extraOriginal > CacheQuotaBytes ||
            originals.AvailableBytes - extraOriginal - newParsedBytes * 3 - 1024 * 1024 < ProtectedArtifactStore.StartupReserveBytes + ProtectedArtifactStore.WorkingReserveBytes)
            throw Error("storage_quota", "文件库限额或启动保留空间不足；请清理助手缓存或调整限额，没有删除来源文件。");
        try
        {
            if (!originals.Contains(blobId))
            {
                if (bytes.TryGetBuffer(out var content))
                    await originals.WriteAsync(blobId, content.AsMemory(0, checked((int)bytes.Length)), quotaBytes: Math.Max(0, CacheQuotaBytes - currentParsed - newParsedBytes), token: token).ConfigureAwait(false);
                else
                {
                    var snapshot = bytes.ToArray();
                    try { await originals.WriteAsync(blobId, snapshot, quotaBytes: Math.Max(0, CacheQuotaBytes - currentParsed - newParsedBytes), token: token).ConfigureAwait(false); }
                    finally { CryptographicOperations.ZeroMemory(snapshot); }
                }
            }
            archive.SaveLibraryAsset(account, info.Id, blobId, bytes.Length, JsonSerializer.Serialize(info, JsonOptions), sourcePosition);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        { throw Error("storage_quota", "附件副本未能加密保存，请检查配额和 D 盘保留空间后重试。"); }
    }
    private static AttachmentDocumentInfo DecodeManifest(ArchiveAttachmentInfo entry)
    {
        var value = JsonSerializer.Deserialize<AttachmentDocumentInfo>(entry.Manifest) ?? throw new InvalidDataException();
        if (value.Id != entry.Id || value.UnitCount != entry.UnitCount || value.SourceMessageId != entry.SourceMessageId || value.UnitCount is < 1 or > 10000 ||
            (value.IsStatusOnly ? value.TextCharacters != 0 || value.UnitCount != 1 || !value.HasUnreadVisuals || !IsVisualDocumentFormat(value.Format) ||
                string.IsNullOrWhiteSpace(value.Notice) : value.TextCharacters < 1))
            throw new InvalidDataException("Invalid attachment manifest.");
        return value;
    }
    private static AttachmentTextUnit DecodeUnit(ArchiveAttachmentUnit row)
    {
        var unit = JsonSerializer.Deserialize<AttachmentTextUnit>(row.Payload) ?? throw new InvalidDataException();
        if (unit.Number != row.Number || unit.Text.Length > BoundedAttachmentReader.MaximumCharacters || unit.Locator.Length > 256 ||
            unit.IsStatusOnly != row.IsStatusOnly || row.TextLength != unit.Text.Length ||
            (unit.IsStatusOnly ? unit.Number != 1 || unit.Text.Length != 0 || !unit.HasUnreadVisuals || unit.IsOcr : unit.Text.Length < 1))
            throw new InvalidDataException("Invalid attachment unit.");
        return unit;
    }
    internal static async Task CopyBoundedAsync(Stream source, Stream target, CancellationToken token)
    {
        var buffer = new byte[65536];
        long copied = 0;
        while (await source.ReadAsync(buffer, token).ConfigureAwait(false) is var count && count != 0)
        {
            copied += count;
            if (copied > MaximumFileBytes) throw Error("file_size", "附件实际大小超过 100 MiB，已停止读取。");
            await target.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
        }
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
