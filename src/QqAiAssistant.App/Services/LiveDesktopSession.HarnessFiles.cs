using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using AttachmentCache = QqAiAssistant.App.Services.Attachments.AttachmentWorkspace;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    public Task<HarnessFileMaterialSource> CreateHarnessFileMaterialsAsync(Guid generation, CancellationToken token = default) =>
        CreateHarnessQuestionFileMaterialsAsync(generation, null, [], token);

    /// <summary>
    /// QQ files of <paramref name="mediaGroupIds"/> within the active scope (null: the whole scope; empty: none) plus
    /// the PDFs chosen for this question.
    /// </summary>
    internal Task<HarnessFileMaterialSource> CreateHarnessQuestionFileMaterialsAsync(Guid generation, IReadOnlySet<string>? mediaGroupIds,
        IReadOnlyList<AttachmentDocumentInfo> selectedPdfs, CancellationToken token)
    {
        var options = CaptureAttachmentAiReadingOptions();
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested(); var active = GetActiveChatScope(generation);
            var account = _archive.BoundAccountId ?? throw QqAttachmentFailures.Create("outside_scope");
            var workspace = GetActiveChatAttachmentWorkspace(generation);
            if (selectedPdfs.Count > QqAiAssistant.App.Services.Attachments.AttachmentWorkspace.MaximumSelected)
                throw QqAttachmentFailures.Create("outside_scope");
            var selected = new Dictionary<string, AttachmentDocumentInfo>(StringComparer.Ordinal);
            var exactItems = new List<HarnessFileMaterialDescriptor>(selectedPdfs.Count);
            var capturedAt = DateTimeOffset.UtcNow;
            foreach (var info in selectedPdfs)
            {
                token.ThrowIfCancellationRequested();
                if (info.Format != "pdf" && !info.IsStreamingText || !AttachmentCache.SameSource(workspace.RequireInfo(info.Id), info))
                    throw QqAttachmentFailures.Create("outside_scope");
                var fileId = SelectedFullReadFileId(info);
                if (!selected.TryAdd(fileId, info)) throw QqAttachmentFailures.Create("outside_scope");
                exactItems.Add(new(fileId, $"attachment_{info.Id}_1", info.DisplayName,
                    info.SourceMessageId is null ? "本题手动选择的本机文件" : "本题手动选择的 QQ 文件", capturedAt, 0)
                { IsExplicitAttachment = true, IsStreamingText = info.IsStreamingText });
            }
            var mediaScope = MediaScope(active.Scope, mediaGroupIds);
            IReadOnlyList<ArchiveMediaElement> elements = mediaScope is null
                ? [] : _archive.ReadScopedMediaElements(mediaScope, MessageElementKind.File, token);
            var items = elements.Where(element => options.ReadGif || !AttachmentReadBudget.IsGif(FileDisplayName(element.FileText ?? "")))
                .Select(element => new HarnessFileMaterialDescriptor(
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(element.MessageId + ":file:" + element.ElementPosition))),
                element.MessageId, FileDisplayName(element.FileText ?? ""),
                CleanFileLabel($"{BeijingTime.DateTimeWithWeekday(element.SentAtUtc)}（北京时间） · {element.GroupDisplayName} · 文件 {element.ElementPosition + 1}", 1024),
                element.SentAtUtc, element.ElementPosition,
                long.TryParse(element.DeclaredSize, NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size >= 0 ? size : null)
            { GroupId = element.GroupId }).ToArray();
            GetActiveChatScope(generation); token.ThrowIfCancellationRequested();
            if (_archive.BoundAccountId != account) throw QqAttachmentFailures.Create("outside_scope");
            var prepared = new Dictionary<string, AttachmentDocumentInfo>(StringComparer.Ordinal);
            var imports = new SemaphoreSlim(1, 1);
            return new HarnessFileMaterialSource(generation, exactItems.Concat(items).ToArray(), true,
                async (item, unit, offset, maxBytes, cancellation) =>
                {
                    if (selected.TryGetValue(item.Id, out var selectedInfo))
                    {
                        CheckSelectedPdf(selectedInfo, cancellation);
                        var info = await workspace.EnsureOcrAsync(selectedInfo.Id, cancellation).ConfigureAwait(false);
                        if (unit > info.UnitCount) throw new HarnessMaterialReadException("invalid_file_page");
                        var text = workspace.ReadUnit(info.Id, unit);
                        CheckSelectedPdf(selectedInfo, cancellation);
                        return HarnessFileMaterialPageBuilder.Build(item, info with { SourceMessageId = item.SourceMessageId },
                            text, offset, maxBytes);
                    }
                    return await ReadHarnessQqFileAsync(generation, account, item, unit, offset, maxBytes, PrepareQqFileAsync, cancellation).ConfigureAwait(false);
                }, async (item, unit, cancellation) =>
                {
                    if (selected.TryGetValue(item.Id, out var selectedInfo))
                    {
                        CheckSelectedPdf(selectedInfo, cancellation);
                        _ = FileLibrary;
                        using var original = _fileLibrary!.OpenOriginal(selectedInfo.Id, cancellation);
                        var visual = await AttachmentPdfPageReader.PrepareAsync(selectedInfo, original, unit, cancellation,
                            item.SourceMessageId).ConfigureAwait(false);
                        try { CheckSelectedPdf(selectedInfo, cancellation); return visual.Image; }
                        catch { visual.Image.Dispose(); throw; }
                    }
                    return await ReadHarnessFilePageImageAsync(generation, account, item, unit, PrepareQqFileAsync, cancellation).ConfigureAwait(false);
                })
            {
                OpenMediaSpool = () => new ProtectedReadMediaSpool(_runtime),
                FileTokenLimit = options.FileTokenLimit,
                IgnoredGifCount = elements.Count - items.Length,
                OpenFullReadFile = (item, preferPdfPageImages, cancellation) => OpenFullReadFileAsync(generation, account, item,
                    selected.GetValueOrDefault(item.Id), workspace, preferPdfPageImages, options.ReadGif, cancellation)
            };

            void CheckSelectedPdf(AttachmentDocumentInfo info, CancellationToken cancellation)
            {
                cancellation.ThrowIfCancellationRequested();
                GetActiveChatScope(generation);
                if (_archive.BoundAccountId != account || !AttachmentCache.SameSource(workspace.RequireInfo(info.Id), info))
                    throw QqAttachmentFailures.Create("outside_scope");
            }

            // Text and page-image tools share the downloaded original. A text tool waiting
            // for OCR must not hold the import gate while another tool needs the pixels.
            async Task<AttachmentDocumentInfo> PrepareQqFileAsync(HarnessFileMaterialDescriptor item, CancellationToken cancellation)
            {
                await imports.WaitAsync(cancellation).ConfigureAwait(false);
                try
                {
                    if (prepared.TryGetValue(item.Id, out var info)) return info;
                    info = await PrepareQqBoundedAttachmentAsync(generation, item.SourceMessageId, item.ElementPosition, cancellation, options.ReadGif)
                        .ConfigureAwait(false);
                    if (info.SourceMessageId != item.SourceMessageId) throw QqAttachmentFailures.Create("source_changed");
                    prepared.Add(item.Id, info);
                    return info;
                }
                finally { imports.Release(); }
            }
        }, token);
    }

    private async Task<HarnessFileReadLease> OpenFullReadFileAsync(Guid generation, string account,
        HarnessFileMaterialDescriptor item, AttachmentDocumentInfo? selected, AttachmentWorkspace workspace,
        bool preferPdfPageImages, bool readGif, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        Stream? pending = null;
        MessageElement? expected = null;
        string? originalFingerprint = null;
        var isPdf = item.DisplayName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
        try
        {
            var token = deadline.Token;
            var source = CheckSource(token);
            if (selected is not null)
            {
                _ = FileLibrary;
                pending = _fileLibrary!.OpenOriginal(selected.Id, token, out originalFingerprint);
            }
            else
            {
                expected = source!.Elements[item.ElementPosition];
                pending = TryOpenAutomaticallyRetainedQqAttachment(source, expected, token, out originalFingerprint) ??
                    await ReadQqFileSnapshotAsync(generation, source, expected, token, computeContentHash: isPdf).ConfigureAwait(false);
            }
            _ = CheckSource(token);
            var original = pending;
            if (!readGif && AttachmentImageReader.IsGifOriginal(original)) throw new HarnessMaterialReadException("attachment_gif_disabled");
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            // The bounded parser records all successfully parsed text, but PDF pages also need the
            // original page numbers and scan flags. Keep the native per-page PDF path for those.
            if (selected is null && originalFingerprint is not null && !isPdf)
            {
                var snapshot = workspace.TryReadCompleteQqTextCache(item.SourceMessageId, item.ElementPosition,
                    item.DisplayName, originalFingerprint, generation, token);
                _ = CheckSource(token);
                if (snapshot is { } cached)
                {
                    return new HarnessFileReadLease((unit, offset, maxBytes, readToken) =>
                    {
                        _ = CheckSource(readToken);
                        if (unit < 1 || unit > cached.Info.UnitCount) throw new HarnessMaterialReadException("invalid_file_page");
                        var page = HarnessFileMaterialPageBuilder.Build(item, cached.Info, cached.Units[unit - 1], offset, maxBytes);
                        _ = CheckSource(readToken);
                        return Task.FromResult(page);
                    }, (_, _) => throw new HarnessMaterialReadException("file_page_image_unsupported"), unitCount: cached.Info.UnitCount);
                }
            }
            if (FullReadPlainTextFile.Supports(item.DisplayName))
            {
                var textLease = await FullReadPlainTextFile.OpenAsync(original, item, ct => _ = CheckSource(ct),
                    token).ConfigureAwait(false);
                pending = null;
                return textLease;
            }
            if (LocalAttachmentParser.SupportsFullReadDocument(item.DisplayName))
            {
                if (originalFingerprint is null && ProtectedArtifactStore.GetSnapshotContentHash(original) is { } contentHash)
                    originalFingerprint = AttachmentCache.OriginalFingerprint(account, contentHash);
                var format = Path.GetExtension(item.DisplayName).TrimStart('.').ToLowerInvariant();
                var sourceInfo = new AttachmentDocumentInfo(selected?.Id ?? item.Id, item.DisplayName, format, 1,
                    0, false, string.Empty, item.SourceMessageId);
                var structuredLease = await Task.Run(() => LocalAttachmentParser.OpenFullReadDocument(original, item,
                    ct => _ = CheckSource(ct), async (renderer, page, readToken) =>
                    {
                        _ = CheckSource(readToken);
                        _ = AttachmentPdfPageReader.ValidateRequest(sourceInfo, original, page, readToken,
                            item.SourceMessageId, fullRead: true);
                        FullReadPreparedVisualCache.Key? cacheKey = originalFingerprint is { } fingerprint
                            ? new(account, fingerprint, page) : null;
                        var image = cacheKey is { } key
                            ? await _fullReadPreparedVisuals.TryReadAsync(key, readToken,
                                AttachmentPdfPageReader.ImageId(sourceInfo.Id, page)).ConfigureAwait(false) : null;
                        try
                        {
                            if (image is null)
                            {
                                var visual = await renderer.PrepareAsync(sourceInfo, page, readToken,
                                    item.SourceMessageId, retainBitmap: preferPdfPageImages).ConfigureAwait(false);
                                image = visual.Image;
                                _ = CheckSource(readToken);
                                if (cacheKey is { } pendingKey)
                                    await _fullReadPreparedVisuals.TryRememberAsync(pendingKey, image, readToken).ConfigureAwait(false);
                            }
                            if (CheckSource(readToken) is { } verified)
                                image.QqSource = new(verified.GroupId, verified.GroupDisplayName, verified.MessageId);
                            return image;
                        }
                        catch { image?.Dispose(); throw; }
                    }, cancellationToken, preferPdfPageImages), token).ConfigureAwait(false);
                pending = null;
                return structuredLease;
            }
            var parse = await new LocalAttachmentParser().ParseAsync(original, item.DisplayName, token).ConfigureAwait(false);
            _ = CheckSource(token);
            if (parse.Units.Count == 0)
                throw new HarnessMaterialReadException("file_content_unavailable");
            var info = new AttachmentDocumentInfo(selected?.Id ?? item.Id, item.DisplayName, parse.Format,
                parse.Units.Count, parse.Units.Sum(unit => (long)unit.Text.Length), parse.HasUnreadVisuals,
                parse.Notices.Count == 0 ? string.Empty : CleanFileLabel(string.Join("；", parse.Notices), 1024), item.SourceMessageId);
            var lease = new HarnessFileReadLease((unit, offset, maxBytes, readToken) =>
            {
                _ = CheckSource(readToken);
                if (unit < 1 || unit > info.UnitCount) throw new HarnessMaterialReadException("invalid_file_page");
                return Task.FromResult(HarnessFileMaterialPageBuilder.Build(item, info, parse.Units[unit - 1], offset, maxBytes));
            }, (_, _) => throw new HarnessMaterialReadException("file_page_image_unsupported"), original, info.UnitCount);
            pending = null;
            return lease;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        { throw QqAttachmentFailures.Create("qq_source_timeout"); }
        catch (Exception error) when (error is IOException or CryptographicException)
        { throw new HarnessMaterialReadException("file_content_unavailable"); }
        finally { pending?.Dispose(); }

        CanonicalMessage? CheckSource(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _lifetime.Token.ThrowIfCancellationRequested();
            var active = GetActiveChatScope(generation);
            if (_archive.BoundAccountId != account) throw QqAttachmentFailures.Create("outside_scope");
            if (selected is not null)
            {
                if (!AttachmentCache.SameSource(workspace.RequireInfo(selected.Id), selected)) throw QqAttachmentFailures.Create("outside_scope");
                return null;
            }
            var source = _archive.ReadScopedMessage(active.Scope, item.SourceMessageId) ?? throw QqAttachmentFailures.Create("outside_scope");
            if (source.ServerTimestampUtc != item.SentAtUtc || item.GroupId is not null && source.GroupId != item.GroupId ||
                source.Conversation is { } conversation && conversation.AccountId != account ||
                item.ElementPosition < 0 || item.ElementPosition >= source.Elements.Count)
                throw QqAttachmentFailures.Create("source_changed");
            var element = source.Elements[item.ElementPosition];
            if (element.Kind != MessageElementKind.File || FileDisplayName(element) != item.DisplayName ||
                expected is not null && (element.Text != expected.Text || element.Attributes.Count != expected.Attributes.Count ||
                    expected.Attributes.Any(pair => element.Attributes.GetValueOrDefault(pair.Key) != pair.Value)))
                throw QqAttachmentFailures.Create("source_changed");
            return source;
        }
    }

    internal static string SelectedFullReadFileId(AttachmentDocumentInfo info) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(info.Id + (info.IsStreamingText ? ":selected-text" : ":selected-pdf"))));

    private async Task<HarnessFileMaterialPage> ReadHarnessQqFileAsync(Guid generation, string account,
        HarnessFileMaterialDescriptor item, int unit, int offset, int maxBytes,
        Func<HarnessFileMaterialDescriptor, CancellationToken, Task<AttachmentDocumentInfo>> prepare, CancellationToken token)
    {
        _ = CheckSource();
        var imported = await prepare(item, token).ConfigureAwait(false);
        _ = CheckSource();
        var workspace = GetActiveChatAttachmentWorkspace(generation);
        var info = await workspace.EnsureOcrAsync(imported.Id, token).ConfigureAwait(false);
        if (unit < 1 || unit > info.UnitCount) throw new HarnessMaterialReadException("invalid_file_page");
        var text = workspace.ReadUnit(info.Id, unit);
        var result = HarnessFileMaterialPageBuilder.Build(item, info, text, offset, maxBytes);
        _ = CheckSource(); token.ThrowIfCancellationRequested();
        return result;

        CanonicalMessage CheckSource()
        {
            token.ThrowIfCancellationRequested(); var active = GetActiveChatScope(generation);
            if (_archive.BoundAccountId != account) throw QqAttachmentFailures.Create("outside_scope");
            var source = _archive.ReadScopedMessage(active.Scope, item.SourceMessageId) ?? throw QqAttachmentFailures.Create("outside_scope");
            if (source.ServerTimestampUtc != item.SentAtUtc || source.Conversation is { } conversation && conversation.AccountId != account ||
                !source.Elements.Any(element => element.Kind == MessageElementKind.File && element.Position == item.ElementPosition && FileDisplayName(element) == item.DisplayName))
                throw QqAttachmentFailures.Create("source_changed");
            return source;
        }
    }
    private static string FileDisplayName(MessageElement element) => FileDisplayName(element.Text);
    private static string FileDisplayName(string text) => CleanFileLabel(
        text.StartsWith("[文件 ", StringComparison.Ordinal) && text.EndsWith(']') ? text[4..^1] : "QQ附件", 180);
    private static string CleanFileLabel(string value, int maximum)
    {
        var clean = new string(value.Where(character => !char.IsControl(character)).Take(maximum).ToArray());
        return string.IsNullOrWhiteSpace(clean) ? "QQ附件" : clean;
    }
}
