using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    public Task<HarnessFileMaterialSource> CreateHarnessFileMaterialsAsync(Guid generation, CancellationToken token = default) =>
        Task.Run(() =>
        {
            token.ThrowIfCancellationRequested(); var active = ScopeManager.GetActive(generation);
            var account = _archive.BoundAccountId ?? throw QqAttachmentFailures.Create("outside_scope");
            var page = _archive.ReadScopedFileMessages(active.Scope, token: token);
            var items = page.Messages.SelectMany(message => message.Elements.Where(element => element.Kind == MessageElementKind.File)
                .Select(element => new HarnessFileMaterialDescriptor(
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message.MessageId + ":file:" + element.Position))),
                    message.MessageId, FileDisplayName(element),
                    CleanFileLabel($"{message.ServerTimestampUtc:yyyy-MM-dd HH:mm:ss} UTC · {message.GroupDisplayName} · 文件 {element.Position + 1}", 1024),
                    message.ServerTimestampUtc, element.Position,
                    long.TryParse(element.Attributes.GetValueOrDefault("size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size >= 0 ? size : null)))
                .Take(513).ToArray();
            ScopeManager.GetActive(generation); token.ThrowIfCancellationRequested();
            if (_archive.BoundAccountId != account) throw QqAttachmentFailures.Create("outside_scope");
            var prepared = new Dictionary<string, AttachmentDocumentInfo>(StringComparer.Ordinal);
            var reads = new SemaphoreSlim(1, 1);
            return new HarnessFileMaterialSource(generation, items.Take(512).ToArray(), page.ListingIsComplete && items.Length <= 512,
                async (item, unit, offset, maxBytes, cancellation) =>
                {
                    await reads.WaitAsync(cancellation).ConfigureAwait(false);
                    try { return await ReadHarnessQqFileAsync(generation, account, item, unit, offset, maxBytes, prepared, cancellation).ConfigureAwait(false); }
                    finally { reads.Release(); }
                }, async (item, unit, cancellation) =>
                {
                    await reads.WaitAsync(cancellation).ConfigureAwait(false);
                    try { return await ReadHarnessFilePageImageAsync(generation, account, item, unit, prepared, cancellation).ConfigureAwait(false); }
                    finally { reads.Release(); }
                });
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
        _ = AttachmentWorkspace;
        AttachmentTextUnit text;
        try { text = _attachments!.ReadUnit(info.Id, unit); }
        catch { prepared.Remove(item.Id); throw; }
        var result = HarnessFileMaterialPageBuilder.Build(item, info, text, offset, maxBytes);
        _ = CheckSource(); token.ThrowIfCancellationRequested();
        return result;

        CanonicalMessage CheckSource()
        {
            token.ThrowIfCancellationRequested(); var active = ScopeManager.GetActive(generation);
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
