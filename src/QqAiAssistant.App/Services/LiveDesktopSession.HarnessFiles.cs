using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;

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
        IReadOnlyList<AttachmentDocumentInfo> selectedPdfs, CancellationToken token) =>
        Task.Run(() =>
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
                if (info.Format != "pdf" || workspace.RequireInfo(info.Id) != info)
                    throw QqAttachmentFailures.Create("outside_scope");
                var fileId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(info.Id + ":selected-pdf")));
                if (!selected.TryAdd(fileId, info)) throw QqAttachmentFailures.Create("outside_scope");
                exactItems.Add(new(fileId, $"attachment_{info.Id}_1", info.DisplayName,
                    info.SourceMessageId is null ? "本题手动选择的本机 PDF" : "本题手动选择的 QQ PDF", capturedAt, 0)
                { IsExplicitAttachment = true });
            }
            var scopedLimit = HarnessFileMaterialSource.MaximumCatalogItems - exactItems.Count;
            var mediaScope = MediaScope(active.Scope, mediaGroupIds);
            var page = mediaScope is null ? null : _archive.ReadScopedFileMessages(mediaScope, token: token);
            var items = (page?.Messages ?? []).SelectMany(message => message.Elements.Where(element => element.Kind == MessageElementKind.File)
                .Select(element => new HarnessFileMaterialDescriptor(
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message.MessageId + ":file:" + element.Position))),
                    message.MessageId, FileDisplayName(element),
                    CleanFileLabel($"{BeijingTime.DateTimeWithWeekday(message.ServerTimestampUtc)}（北京时间） · {message.GroupDisplayName} · 文件 {element.Position + 1}", 1024),
                    message.ServerTimestampUtc, element.Position,
                    long.TryParse(element.Attributes.GetValueOrDefault("size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size >= 0 ? size : null)))
                .Take(scopedLimit + 1).ToArray();
            GetActiveChatScope(generation); token.ThrowIfCancellationRequested();
            if (_archive.BoundAccountId != account) throw QqAttachmentFailures.Create("outside_scope");
            var prepared = new Dictionary<string, AttachmentDocumentInfo>(StringComparer.Ordinal);
            var reads = new SemaphoreSlim(1, 1);
            return new HarnessFileMaterialSource(generation, exactItems.Concat(items.Take(scopedLimit)).ToArray(),
                (page?.ListingIsComplete ?? true) && items.Length <= scopedLimit,
                async (item, unit, offset, maxBytes, cancellation) =>
                {
                    await reads.WaitAsync(cancellation).ConfigureAwait(false);
                    try
                    {
                        if (selected.TryGetValue(item.Id, out var selectedInfo))
                        {
                            CheckSelectedPdf(selectedInfo, cancellation);
                            if (unit > selectedInfo.UnitCount) throw new HarnessMaterialReadException("invalid_file_page");
                            var text = workspace.ReadUnit(selectedInfo.Id, unit);
                            CheckSelectedPdf(selectedInfo, cancellation);
                            return HarnessFileMaterialPageBuilder.Build(item, selectedInfo with { SourceMessageId = item.SourceMessageId },
                                text, offset, maxBytes);
                        }
                        return await ReadHarnessQqFileAsync(generation, account, item, unit, offset, maxBytes, prepared, cancellation).ConfigureAwait(false);
                    }
                    finally { reads.Release(); }
                }, async (item, unit, cancellation) =>
                {
                    await reads.WaitAsync(cancellation).ConfigureAwait(false);
                    try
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
                        return await ReadHarnessFilePageImageAsync(generation, account, item, unit, prepared, cancellation).ConfigureAwait(false);
                    }
                    finally { reads.Release(); }
                });

            void CheckSelectedPdf(AttachmentDocumentInfo info, CancellationToken cancellation)
            {
                cancellation.ThrowIfCancellationRequested();
                GetActiveChatScope(generation);
                if (_archive.BoundAccountId != account || workspace.RequireInfo(info.Id) != info)
                    throw QqAttachmentFailures.Create("outside_scope");
            }
        }, token);

    private async Task<HarnessFileMaterialPage> ReadHarnessQqFileAsync(Guid generation, string account,
        HarnessFileMaterialDescriptor item, int unit, int offset, int maxBytes,
        IDictionary<string, AttachmentDocumentInfo> prepared, CancellationToken token)
    {
        _ = CheckSource();
        if (!prepared.TryGetValue(item.Id, out var info))
        {
            info = await PrepareQqAttachmentAsync(generation, item.SourceMessageId, item.ElementPosition, token).ConfigureAwait(false);
            _ = CheckSource();
            if (info.SourceMessageId != item.SourceMessageId) throw QqAttachmentFailures.Create("source_changed");
            prepared[item.Id] = info;
        }
        if (unit < 1 || unit > info.UnitCount) throw new HarnessMaterialReadException("invalid_file_page");
        _ = CheckSource();
        var workspace = GetActiveChatAttachmentWorkspace(generation);
        AttachmentTextUnit text;
        try { text = workspace.ReadUnit(info.Id, unit); }
        catch { prepared.Remove(item.Id); throw; }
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
    private static string FileDisplayName(MessageElement element) => CleanFileLabel(
        element.Text.StartsWith("[文件 ", StringComparison.Ordinal) && element.Text.EndsWith(']') ? element.Text[4..^1] : "QQ附件", 180);
    private static string CleanFileLabel(string value, int maximum)
    {
        var clean = new string(value.Where(character => !char.IsControl(character)).Take(maximum).ToArray());
        return string.IsNullOrWhiteSpace(clean) ? "QQ附件" : clean;
    }
}
