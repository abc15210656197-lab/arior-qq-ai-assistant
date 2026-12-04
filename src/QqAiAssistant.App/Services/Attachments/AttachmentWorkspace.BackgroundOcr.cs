using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services.Attachments;

public sealed partial class AttachmentWorkspace
{
    private const string LegacyImagePlaceholder = "[图片素材：未提取到文字，需由支持视觉的模型读取原图。]";
    private const string PendingOcrNotice = "原件已保存，本机文字识别待完成。";
    private readonly Guid _ocrBackfillOwner = Guid.NewGuid();

    private async Task<PreparedAttachmentCache> PrepareInitialCacheAsync(Stream bytes, string id, string name,
        string? sourceId, bool allowDeferredDocument, CancellationToken token)
    {
        bytes.Position = 0;
        var streamText = originals is not null && bytes.Length > LocalAttachmentParser.MaximumExtractedTextBytes &&
            FullReadPlainTextFile.Supports(name);
        var canStream = allowDeferredDocument && originals is not null && LocalAttachmentParser.SupportsFullReadDocument(name);
        if (!streamText)
        {
            try
            {
                var result = originals is not null && parser is IDeferredVisualAttachmentParser preview &&
                    preview.CanDeferVisualOcr(name)
                    ? await preview.ParseWithoutOcrAsync(bytes, name, token).ConfigureAwait(false)
                    : await parser.ParseAsync(bytes, name, token).ConfigureAwait(false);
                return PrepareCache(id, name, sourceId, result, false, result.HasPendingOcr, token);
            }
            catch (AttachmentReadException error) when (canStream &&
                error.Code is "attachment_resource_limit" or "text_limit" or "unit_limit") { }
        }
        var deferred = new AttachmentParseResult(Path.GetExtension(name).TrimStart('.').ToLowerInvariant(),
            [], ["附件正文将在全量阅读时逐段读取。"]);
        return PrepareCache(id, name, sourceId, deferred, true, false, token);
    }

    private static PreparedAttachmentCache PrepareCache(string id, string name, string? sourceId,
        AttachmentParseResult result, bool streamText, bool imageStatus, CancellationToken token,
        IReadOnlyList<AttachmentTextUnit>? existingText = null)
    {
        var chunks = BoundedAttachmentReader.Chunk(result.Units, token);
        if (existingText is { Count: > 0 })
        {
            // Keep original unit numbers and offsets so references sent before OCR still resolve.
            if (!chunks.Where(unit => !unit.IsOcr).Select(unit => unit with { Number = 0 })
                    .SequenceEqual(existingText.Select(unit => unit with { Number = 0 })))
                throw Error("cache_mismatch", "识别前后的正文分段不一致，已保留现有附件内容。");
            chunks = existingText.Concat(chunks.Where(unit => unit.IsOcr))
                .Select((unit, index) => unit with { Number = index + 1 }).ToArray();
        }

        var visualStatusOnly = chunks.Count == 0 && (IsVisualDocumentFormat(result.Format) ||
            imageStatus && IsImageFormat(result.Format)) && result.HasUnreadVisuals &&
            (result.Units.Count == 0 || result.Units.Any(unit => unit.HasUnreadVisuals));
        if (visualStatusOnly)
            chunks = [new(1, "视觉内容状态（非正文）", string.Empty, HasUnreadVisuals: true, IsStatusOnly: true)];
        else if (streamText)
            chunks = [new AttachmentTextUnit(1, "附件读取状态", string.Empty, IsStatusOnly: true) { IsStreamingText = true }];
        else if (chunks.Count == 0 && IsImageFormat(result.Format))
            chunks = [new(1, "图片 1", LegacyImagePlaceholder, HasUnreadVisuals: true)];
        if (chunks.Count == 0)
            throw Error("no_text", "未提取到可读文字；图片文字识别不能代替看图，未将此附件算作已读。");

        var notices = result.Notices.AsEnumerable();
        if (visualStatusOnly) notices = notices.Prepend("未提取到文字，视觉内容待读取；本记录仅表示解析状态，不是文件原文。");
        if (result.HasPendingOcr) notices = notices.Prepend(PendingOcrNotice);
        var info = new AttachmentDocumentInfo(id, name, result.Format, chunks.Count, chunks.Sum(u => (long)u.Text.Length),
            result.HasUnreadVisuals || chunks.Any(u => u.HasUnreadVisuals), string.Join("；", notices.Distinct()),
            sourceId, IsStatusOnly: visualStatusOnly || streamText)
        {
            IsStreamingText = streamText,
            PendingOcrId = result.HasPendingOcr ? Guid.NewGuid() : null,
            PdfPageCount = result.PdfPageCount
        };
        var offset = 0;
        var storedUnits = chunks.Select(unit =>
        {
            var stored = new ArchiveAttachmentUnit(unit.Number, JsonSerializer.Serialize(unit, JsonOptions), offset, unit.Text.Length, unit.IsStatusOnly);
            offset += unit.Text.Length;
            return stored;
        }).ToArray();
        return new(info, storedUnits);
    }

    private sealed record PreparedAttachmentCache(AttachmentDocumentInfo Info, IReadOnlyList<ArchiveAttachmentUnit> Units)
    {
        internal long Bytes => Units.Sum(unit => (long)Encoding.UTF8.GetByteCount(unit.Payload));
    }

    internal static bool SameSource(AttachmentDocumentInfo left, AttachmentDocumentInfo right) =>
        left.Id == right.Id && left.DisplayName == right.DisplayName && left.Format == right.Format &&
        left.SourceMessageId == right.SourceMessageId && left.IsStreamingText == right.IsStreamingText;

    private Action VerifyAttachmentSource(string account, string? sourceId, int? sourcePosition, Guid? generation)
    {
        if (sourceId is not { } scopedSourceId || generation is not { } scopeGeneration) return VerifyAccount;
        var captured = ReadSource();
        var conversation = captured.Conversation;
        var group = captured.GroupId;
        var timestamp = captured.ServerTimestampUtc;
        var expected = sourcePosition is { } position
            ? captured.Elements.SingleOrDefault(item => item.Position == position && item.Kind is MessageElementKind.Image or MessageElementKind.File) ??
                throw Error("source_changed", "这个位置的 QQ 附件已变化。")
            : null;
        return () =>
        {
            var current = ReadSource();
            if (conversation != current.Conversation || group != current.GroupId || timestamp != current.ServerTimestampUtc ||
                expected is not null && !current.Elements.Any(item => item.Position == expected.Position &&
                    item.Kind == expected.Kind && item.Text == expected.Text && item.Attributes.Count == expected.Attributes.Count &&
                    expected.Attributes.All(pair => item.Attributes.GetValueOrDefault(pair.Key) == pair.Value)))
                throw Error("source_changed", "这个位置的 QQ 附件已变化。");
            scopes.GetActive(scopeGeneration);
        };

        CanonicalMessage ReadSource()
        {
            VerifyAccount();
            var active = scopes.GetActive(scopeGeneration);
            return archive.ReadScopedMessage(active.Scope, scopedSourceId) ??
                throw Error("outside_scope", "这个 QQ 附件不在当前授权会话和时段内，请重新选择范围。");
        }

        void VerifyAccount()
        {
            if (Account() != account) throw Error("outside_scope", "当前归档账号已切换。");
        }
    }

    private void QueuePendingOcr(string account, ArchiveAttachmentInfo? pending, AttachmentDocumentInfo info,
        string blobId, Action verifySource, int? sourcePosition = null, Guid? generation = null)
    {
        if (originals is null || pending is null || info.PendingOcrId is not { } attempt) return;
        if (_ocrWork.TrySchedule(attempt, token => EnrichOcrAsync(account, pending, info, blobId, verifySource, token)) is not null)
            return;
        try
        {
            verifySource();
            var sourceProof = GetScopedSourceProof(info.SourceMessageId, sourcePosition, generation);
            verifySource();
            var authorization = JsonSerializer.Serialize(new OcrBackfillAuthorization(attempt, blobId, sourcePosition,
                generation, sourceProof), JsonOptions);
            if (archive.QueueAttachmentOcrBackfill(account, pending, _ocrBackfillOwner, authorization))
                _ocrWork.SignalBackfill(_ocrBackfillOwner, token => DrainOcrBackfillAsync(account, token));
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or AttachmentReadException)
        {
            // A revoked scope or unavailable archive leaves the readable attachment intact.
        }
    }

    private async Task<bool> DrainOcrBackfillAsync(string account, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Account() != account || archive.TakeAttachmentOcrBackfill(account, _ocrBackfillOwner) is not { } row)
            return false;
        try
        {
            var approval = JsonSerializer.Deserialize<OcrBackfillAuthorization>(row.Authorization) ?? throw new InvalidDataException();
            var pending = archive.ReadAttachmentInfo(account, row.Id);
            if (pending is null) return true;
            var info = DecodeManifest(pending);
            if (info.PendingOcrId != approval.Attempt) return true;

            var verify = VerifyAttachmentSource(account, info.SourceMessageId, approval.SourcePosition, approval.Generation);
            await EnrichOcrAsync(account, pending, info, approval.BlobId, () =>
            {
                verify();
                if (approval.SourceProof != GetScopedSourceProof(info.SourceMessageId, approval.SourcePosition, approval.Generation))
                    throw Error("source_changed", "这个位置的 QQ 附件已变化。");
            }, token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            BackgroundAttachmentOcr.NoteFailure(error);
        }
        return true;
    }

    private string? GetScopedSourceProof(string? sourceId, int? sourcePosition, Guid? generation)
    {
        if (sourceId is null || generation is not { } expected) return null;
        var active = scopes.GetActive(expected);
        var message = archive.ReadScopedMessage(active.Scope, sourceId) ??
            throw Error("outside_scope", "这个 QQ 附件不在当前授权会话和时段内，请重新选择范围。");
        var element = message.Elements.SingleOrDefault(item => item.Position == sourcePosition);
        // Only the hash of the active message identity and attachment provenance goes into the queue.
        var provenance = JsonSerializer.SerializeToUtf8Bytes(new
        {
            message.GroupId,
            message.Conversation,
            message.ServerTimestampUtc,
            Position = element?.Position,
            Kind = element?.Kind,
            Text = element?.Text,
            Attributes = element?.Attributes.OrderBy(pair => pair.Key, StringComparer.Ordinal)
        }, JsonOptions);
        try { return Convert.ToHexString(SHA256.HashData(provenance)); }
        finally { CryptographicOperations.ZeroMemory(provenance); }
    }

    private sealed record OcrBackfillAuthorization(Guid Attempt, string BlobId, int? SourcePosition,
        Guid? Generation, string? SourceProof);

    internal void QueueLibraryOcr(AttachmentDocumentInfo info, ArchiveLibraryAsset asset)
    {
        if (!info.IsOcrPending || asset.BlobId is not { } blobId) return;
        var account = Account();
        QueuePendingOcr(account, archive.ReadAttachmentInfo(account, info.Id), info, blobId,
            VerifyAttachmentSource(account, info.SourceMessageId, asset.SourcePosition, null), asset.SourcePosition);
    }

    internal async Task<AttachmentDocumentInfo> EnsureOcrAsync(string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var info = RequireInfo(id);
        if (originals is null || info.PendingOcrId is not { } attempt) return info;
        var account = Account();
        var pending = archive.ReadAttachmentInfo(account, id);
        var asset = archive.ReadLibraryAsset(account, id);
        if (pending is null || DecodeManifest(pending) != info || asset?.BlobId is not { } blobId)
            return RequireInfo(id);
        var needsScope = info.SourceMessageId is not null && !_librarySelections.ContainsKey(id);
        var generation = needsScope ? scopes.GetCurrent()?.Generation ??
            throw Error("scope_required", "请先授权附件所属会话和时间范围。") : (Guid?)null;
        var verifySource = VerifyAttachmentSource(account, info.SourceMessageId, asset.SourcePosition, generation);
        var sharedAttempt = await _ocrWork.ScheduleAndWaitAsync(attempt, Work, token).ConfigureAwait(false);
        var current = RequireInfo(id);
        // A queued job may have been started under a prior scope generation. Retry once under this caller's authority.
        if (sharedAttempt && current.PendingOcrId == attempt)
        {
            VerifyAuthority();
            await _ocrWork.ScheduleAndWaitAsync(attempt, Work, token).ConfigureAwait(false);
            current = RequireInfo(id);
        }
        return current;

        Task Work(CancellationToken ct) => EnrichOcrAsync(account, pending, info, blobId, VerifyAuthority, ct);

        void VerifyAuthority()
        {
            verifySource();
            if (!needsScope && info.SourceMessageId is not null && !_librarySelections.ContainsKey(id))
                throw Error("outside_scope", "这个 QQ 附件已解除选择，请重新选择。");
        }
    }

    internal async Task<IReadOnlyList<AiEvidence>> ReadCurrentEvidenceAsync(IReadOnlyList<string> ids,
        bool waitForOcr, CancellationToken token)
    {
        ValidateSelection(ids);
        if (waitForOcr)
            foreach (var id in ids)
                await EnsureOcrAsync(id, token).ConfigureAwait(false);
        return await Task.Run(() => ReadEvidence(ids, token), token).ConfigureAwait(false);
    }

    private async Task EnrichOcrAsync(string account, ArchiveAttachmentInfo pending, AttachmentDocumentInfo info,
        string blobId, Action verifySource, CancellationToken token)
    {
        if (originals is null) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var cancellation = deadline.Token;
        verifySource();
        var snapshot = archive.ReadAttachmentSnapshot(account, info.Id);
        if (snapshot is null || snapshot.Value.Info != pending || DecodeManifest(pending) != info ||
            archive.ReadLibraryAsset(account, info.Id)?.BlobId != blobId ||
            originals.ReadCleanupMetadata(blobId) is not { } stamp) return;

        AttachmentParseResult result;
        using (var original = originals.OpenOriginal(blobId, cancellation))
            result = await parser.ParseAsync(original, info.DisplayName, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (result.Format != info.Format || result.HasPendingOcr || result.PdfPageCount != info.PdfPageCount) return;
        var existingText = snapshot.Value.Units.Where(unit => !unit.IsStatusOnly).Select(DecodeUnit).ToArray();
        var enriched = PrepareCache(info.Id, info.DisplayName, info.SourceMessageId, result, false, true, cancellation, existingText);
        var replacementBytes = enriched.Bytes;
        var oldBytes = snapshot.Value.Units.Sum(unit => (long)Encoding.UTF8.GetByteCount(unit.Payload));
        await _imports.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            verifySource();
            if (originals.ReadCleanupMetadata(blobId) != stamp) return;
            if (originals.TotalStoredBytes() + archive.GetParsedAttachmentBytes(account) - oldBytes + replacementBytes > CacheQuotaBytes ||
                originals.AvailableBytes - replacementBytes * 3 - 1024 * 1024 <
                ProtectedArtifactStore.StartupReserveBytes + ProtectedArtifactStore.WorkingReserveBytes) return;
            cancellation.ThrowIfCancellationRequested();
            verifySource();
            archive.TryPromotePendingAttachment(account, pending, blobId,
                JsonSerializer.Serialize(enriched.Info, JsonOptions), enriched.Units);
        }
        finally { _imports.Release(); }
    }

    private static int? PhysicalPdfPage(string locator)
    {
        if (!locator.StartsWith("第 ", StringComparison.Ordinal)) return null;
        var end = locator.IndexOf(" 页", StringComparison.Ordinal);
        return end > 2 && int.TryParse(locator.AsSpan(2, end - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var page) &&
            page > 0 ? page : null;
    }
}

/// <summary>A single coalescing worker. Optional submits beyond the bound leave the durable pending manifest available for retry.</summary>
internal sealed class BackgroundAttachmentOcr : IAsyncDisposable
{
    private const int Capacity = 16;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly LinkedList<Job> _queue = new();
    private readonly Dictionary<Guid, Task> _pending = new();
    private readonly Dictionary<Guid, Backfill> _backfills = new();
    private TaskCompletionSource _slotAvailable = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _worker;
    private bool _backfillActive;
    private bool _disposed;

    internal Task? TrySchedule(Guid attempt, Func<CancellationToken, Task> work)
    {
        lock (_gate) return TryScheduleUnderLock(attempt, work, prioritize: false);
    }

    private Task? TryScheduleUnderLock(Guid attempt, Func<CancellationToken, Task> work, bool prioritize)
    {
        if (_disposed) return null;
        if (_pending.TryGetValue(attempt, out var existing))
        {
            if (prioritize && _queue.FirstOrDefault(job => job.Attempt == attempt) is { } queued)
            {
                _queue.Remove(queued);
                _queue.AddFirst(queued);
            }
            return existing;
        }
        if (_pending.Count + (_backfillActive ? 1 : 0) >= Capacity) return null;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Add(attempt, completion.Task);
        var job = new Job(attempt, work, completion);
        if (prioritize) _queue.AddFirst(job);
        else _queue.AddLast(job);
        _worker ??= Task.Run(DrainAsync);
        return completion.Task;
    }

    internal void SignalBackfill(Guid owner, Func<CancellationToken, Task<bool>> drain)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _backfills[owner] = new(owner, drain);
            _worker ??= Task.Run(DrainAsync);
        }
    }

    internal async Task<bool> ScheduleAndWaitAsync(Guid attempt, Func<CancellationToken, Task> work, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task? queued;
            Task slotAvailable;
            bool sharedAttempt;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                slotAvailable = _slotAvailable.Task;
                sharedAttempt = _pending.ContainsKey(attempt);
                queued = TryScheduleUnderLock(attempt, work, prioritize: true);
            }
            if (queued is not null)
            {
                await queued.WaitAsync(token).ConfigureAwait(false);
                return sharedAttempt;
            }
            await slotAvailable.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            Job? job = null;
            Backfill? backfill = null;
            lock (_gate)
            {
                if (_queue.First is { } next)
                {
                    job = next.Value;
                    _queue.RemoveFirst();
                }
                else if (_backfills.Count > 0)
                {
                    backfill = _backfills.Values.First();
                    _backfillActive = true;
                }
                else
                {
                    _worker = null;
                    return;
                }
            }
            var moreBackfill = false;
            try
            {
                _lifetime.Token.ThrowIfCancellationRequested();
                if (job is not null) await job.Work(_lifetime.Token).ConfigureAwait(false);
                else moreBackfill = await backfill!.Drain(_lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                NoteFailure(error);
            }
            finally
            {
                lock (_gate)
                {
                    if (job is not null)
                    {
                        _pending.Remove(job.Attempt);
                        job.Completion.TrySetResult();
                    }
                    else
                    {
                        _backfillActive = false;
                        if (!moreBackfill && _backfills.TryGetValue(backfill!.Owner, out var current) && ReferenceEquals(current, backfill))
                            _backfills.Remove(backfill.Owner);
                    }
                    _slotAvailable.TrySetResult();
                    _slotAvailable = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }
    }

    internal static void NoteFailure(Exception error)
    {
        // Diagnostics contain only the exception type, never names, text, paths or authorization data.
        if (error is not (OperationCanceledException or StaleScopeException or NoActiveScopeException))
            System.Diagnostics.Trace.TraceWarning("Background attachment OCR did not finish ({0}).", error.GetType().Name);
    }

    public async ValueTask DisposeAsync()
    {
        Task? worker;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            worker = _worker;
            foreach (var abandoned in _queue)
            {
                _pending.Remove(abandoned.Attempt);
                abandoned.Completion.TrySetResult();
            }
            _queue.Clear();
            _backfills.Clear();
            _slotAvailable.TrySetResult();
        }
        await _lifetime.CancelAsync().ConfigureAwait(false);
        if (worker is not null) await worker.ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private sealed record Job(Guid Attempt, Func<CancellationToken, Task> Work, TaskCompletionSource Completion);
    private sealed record Backfill(Guid Owner, Func<CancellationToken, Task<bool>> Drain);
}
