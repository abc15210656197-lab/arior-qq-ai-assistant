using System.IO;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    private readonly SemaphoreSlim _attachmentDownloadWake = new(0, 1);
    private readonly Task _attachmentDownloadTask;
    private volatile LoopbackOneBotClient? _attachmentDownloadClient;
    // Null until the window has decided (categories and options); null keeps the earlier save-everything behavior.
    private volatile IReadOnlySet<string>? _automaticAttachmentScopes;

    // Official ("通知与学业") conversations: their saved copies are never removed by the rolling limit. Null until decided.
    private volatile IReadOnlySet<string>? _protectedAttachmentScopes;
    private readonly HashSet<string> _sessionProtectedScopes = new(StringComparer.Ordinal);
    private int _rollingCheckDue = 1;
    private long _lastRollingCheck;
    // Newest message whose copy the rolling limit removed: older backlog of other conversations is not downloaded
    // only to be removed by the next check (a question still downloads what it needs).
    private DateTimeOffset _rollingCutoffUtc = DateTimeOffset.MinValue;

    /// <summary>Only queued images and files of these conversations are downloaded; the others stay queued.</summary>
    public void SetAutomaticAttachmentScopes(IReadOnlySet<string> scopeKeys)
    {
        ArgumentNullException.ThrowIfNull(scopeKeys);
        _automaticAttachmentScopes = scopeKeys.ToHashSet(StringComparer.Ordinal);
        WakeQqAttachmentDownloads();
    }

    /// <summary>
    /// Downloads the queued images and files of <paramref name="scopeKeys"/>; copies of conversations outside
    /// <paramref name="protectedScopeKeys"/> are kept within the rolling limit, oldest message first.
    /// </summary>
    /// <remarks>
    /// <paramref name="protectedScopeKeys"/> is null until the saved grouping has loaded; nothing is removed until then.
    /// Protection only grows within a run: moving a group out of 通知与学业 (for example by a mis-drag) does not expose its
    /// copies before the next start, so the move can still be undone.
    /// </remarks>
    public void SetAutomaticAttachmentPolicy(IReadOnlySet<string> scopeKeys, IReadOnlySet<string>? protectedScopeKeys)
    {
        if (protectedScopeKeys is not null)
            lock (_sessionProtectedScopes)
            {
                _sessionProtectedScopes.UnionWith(protectedScopeKeys);
                _protectedAttachmentScopes = _sessionProtectedScopes.ToHashSet(StringComparer.Ordinal);
            }
        Interlocked.Exchange(ref _rollingCheckDue, 1);
        SetAutomaticAttachmentScopes(scopeKeys);
    }

    private async Task KeepOtherMediaWithinRollingLimitAsync(CancellationToken token)
    {
        // Not before the protected set is known; a check that cannot run yet stays due.
        if (_protectedAttachmentScopes is not { } protectedScopes || _archive.BoundAccountId is null) return;
        // After a non-official save, a changed policy, or every five minutes (copies saved for a question count too).
        var due = Interlocked.Exchange(ref _rollingCheckDue, 0) == 1 ||
            Environment.TickCount64 - Interlocked.Read(ref _lastRollingCheck) > 5 * 60_000;
        if (!due) return;
        Interlocked.Exchange(ref _lastRollingCheck, Environment.TickCount64);
        try
        {
            var (_, newestRemoved) = await ((FileLibraryService)FileLibrary).EnforceOtherMediaRollingLimitAsync(protectedScopes, token)
                .ConfigureAwait(false);
            if (newestRemoved is { } newest && newest > _rollingCutoffUtc) _rollingCutoffUtc = newest;
        }
        catch (Exception) when (!token.IsCancellationRequested) { Interlocked.Exchange(ref _rollingCheckDue, 1); }
    }

    private void WakeQqAttachmentDownloads()
    {
        if (_attachmentDownloadWake.CurrentCount != 0) return;
        try { _attachmentDownloadWake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task ObserveQqAttachmentDownloadsAsync()
    {
        var lifetime = _lifetime.Token;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                try
                {
                    if (_attachmentDownloadClient is { } client && _archive.BoundAccountId is { } account &&
                        OriginalStore.AvailableBytes > ProtectedArtifactStore.StartupReserveBytes + ProtectedArtifactStore.WorkingReserveBytes &&
                        HasAttachmentQuota(account) &&
                        _automaticAttachmentScopes is not { Count: 0 } &&
                        _archive.ReadDueQqAttachmentDownloads(account, DateTimeOffset.UtcNow, 1, _automaticAttachmentScopes).FirstOrDefault() is { } item)
                    {
                        if (item.SentAtUtc <= _rollingCutoffUtc && _protectedAttachmentScopes?.Contains(item.ScopeKey) == false)
                        {
                            _archive.FinishQqAttachmentDownload(account, item, null);
                            continue;
                        }
                        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                        // Files are no longer size-capped and the import gate is shared with every chat window, so three
                        // minutes failed large files and counted waiting for the gate as a download failure.
                        operation.CancelAfter(TimeSpan.FromMinutes(30));
                        string? assetId = null;
                        DateTimeOffset? retryAfter = null;
                        try { assetId = await RetainPendingQqAttachmentAsync(account, client, item, operation.Token).ConfigureAwait(false); }
                        catch (Exception error) when (!lifetime.IsCancellationRequested)
                        {
                            // Quota changes can restore service later. Transient QQ failures get two delayed retries.
                            if (error is AttachmentReadException { Code: "storage_quota" or "local_storage_full" })
                                retryAfter = DateTimeOffset.UtcNow.AddMinutes(15);
                            else if (item.Attempts < 2 && error is not AttachmentReadException { Code: "outside_scope" or "source_changed" or "file_size" })
                                retryAfter = DateTimeOffset.UtcNow.AddMinutes(item.Attempts == 0 ? 2 : 10);
                        }
                        lifetime.ThrowIfCancellationRequested();
                        // Keep the job pending if the account connection was superseded during a read.
                        if (ReferenceEquals(_attachmentDownloadClient, client))
                        {
                            _archive.FinishQqAttachmentDownload(account, item, assetId, retryAfter);
                            if (assetId is not null)
                                lock (_imagePreviewLock) _imagePreviews?.RetainedOriginalAvailable(item.ScopeKey, item.MessageId, item.Position);
                            if (assetId is not null && _protectedAttachmentScopes?.Contains(item.ScopeKey) != true)
                                Interlocked.Exchange(ref _rollingCheckDue, 1);
                        }
                        await KeepOtherMediaWithinRollingLimitAsync(lifetime).ConfigureAwait(false);
                        await Task.Delay(TimeSpan.FromMilliseconds(500), lifetime).ConfigureAwait(false);
                        continue;
                    }
                    await KeepOtherMediaWithinRollingLimitAsync(lifetime).ConfigureAwait(false);
                }
                catch (Exception) when (!lifetime.IsCancellationRequested)
                {
                    // Archive maintenance or low disk can temporarily prevent queue operations.
                    await Task.Delay(TimeSpan.FromSeconds(30), lifetime).ConfigureAwait(false);
                }
                await _attachmentDownloadWake.WaitAsync(TimeSpan.FromSeconds(30), lifetime).ConfigureAwait(false);
            }
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
    }

    private bool HasAttachmentQuota(string account)
    {
        var quota = ((AttachmentWorkspace)AttachmentWorkspace).CacheQuotaBytes;
        return quota == long.MaxValue || quota > 0 && OriginalStore.TotalStoredBytes() + _archive.GetParsedAttachmentBytes(account) < quota;
    }

    private async Task<string> RetainPendingQqAttachmentAsync(string account, LoopbackOneBotClient client,
        PendingQqAttachmentDownload item, CancellationToken token)
    {
        if (item.SentAtUtc == DateTimeOffset.MaxValue) throw QqAttachmentFailures.Create("outside_scope");
        var exact = new QueryScope([item.ScopeKey], item.SentAtUtc, item.SentAtUtc.AddTicks(1));
        var source = _archive.ReadScopedMessage(ReadScope(), item.MessageId) ?? throw QqAttachmentFailures.Create("outside_scope");
        if (source.Conversation?.AccountId != account || item.Position >= source.Elements.Count)
            throw QqAttachmentFailures.Create("outside_scope");
        var element = source.Elements[item.Position];
        if (element.Kind is not (MessageElementKind.Image or MessageElementKind.File))
            throw QqAttachmentFailures.Create("source_changed");

        var name = FileDisplayName(element);
        Stream bytes;
        if (element.Kind == MessageElementKind.Image)
            (bytes, name) = await ReadQqImageSnapshotAsync(source, element, VerifySource, token).ConfigureAwait(false);
        else
            bytes = await ReadQqFileSnapshotAsync(ReadScope, source, element, token).ConfigureAwait(false);
        using (bytes)
        {
            _ = AttachmentWorkspace;
            return await _attachments!.RetainQqOriginalAsync(bytes, name, item, VerifySource, token).ConfigureAwait(false);
        }

        QueryScope ReadScope()
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_attachmentDownloadClient, client) || _archive.BoundAccountId != account)
                throw QqAttachmentFailures.Create("outside_scope");
            return exact;
        }

        void VerifySource()
        {
            var current = _archive.ReadScopedMessage(ReadScope(), item.MessageId) ?? throw QqAttachmentFailures.Create("outside_scope");
            if (element.Kind == MessageElementKind.Image) QqImageDownload.VerifySameSource(source, element, current);
            else if (current.Conversation != source.Conversation || current.Elements.Count != source.Elements.Count ||
                current.Elements[item.Position].Kind != element.Kind || current.Elements[item.Position].Text != element.Text ||
                current.Elements[item.Position].Attributes.Count != element.Attributes.Count ||
                element.Attributes.Any(pair => current.Elements[item.Position].Attributes.GetValueOrDefault(pair.Key) != pair.Value))
                throw QqAttachmentFailures.Create("source_changed");
        }
    }

    private Stream? TryOpenAutomaticallyRetainedQqAttachment(CanonicalMessage source, MessageElement element, CancellationToken token) =>
        TryOpenAutomaticallyRetainedQqAttachment(source, element, token, out _);

    private Stream? TryOpenAutomaticallyRetainedQqAttachment(CanonicalMessage source, MessageElement element, CancellationToken token,
        out string? originalFingerprint)
    {
        originalFingerprint = null;
        token.ThrowIfCancellationRequested();
        if (_disposed || _archive.BoundAccountId is not { } account || source.Conversation?.AccountId != account ||
            source.ServerTimestampUtc == DateTimeOffset.MaxValue || element.Position < 0 || element.Position >= source.Elements.Count ||
            !ReferenceEquals(source.Elements[element.Position], element) || element.Kind is not (MessageElementKind.Image or MessageElementKind.File))
            return null;
        var queuedBlob = _archive.ReadRetainedQqAttachment(account, source.MessageId, element.Position)?.BlobId;
        if (Open(queuedBlob) is { } queued)
        {
            originalFingerprint = queuedBlob;
            return queued;
        }

        // The calling preview or question has already authorized this source. Do not enumerate the account's library or archive.
        var exact = new QueryScope([source.GroupId], source.ServerTimestampUtc, source.ServerTimestampUtc.AddTicks(1));
        var libraryBlob = _archive.ReadScopedQqLibraryOriginal(account, exact, source.MessageId, element.Position);
        if (libraryBlob == queuedBlob || Open(libraryBlob) is not { } library) return null;
        originalFingerprint = libraryBlob;
        return library;

        Stream? Open(string? blobId)
        {
            token.ThrowIfCancellationRequested();
            if (blobId is null || !OriginalStore.Contains(blobId)) return null;
            try { return OriginalStore.OpenOriginal(blobId, token); }
            catch (FileNotFoundException) { return null; }
        }
    }
}
