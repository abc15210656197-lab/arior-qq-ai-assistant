using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    // The caller holds the same catalog read gate used for file text, preventing duplicate imports/downloads.
    private async Task<HarnessImageAsset> ReadHarnessFilePageImageAsync(Guid generation, string account,
        HarnessFileMaterialDescriptor item, int page, IDictionary<string, AttachmentDocumentInfo> prepared,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(55)); var token = linked.Token;
        HarnessImageAsset? pending = null;
        try
        {
            CheckSource();
            if (!prepared.TryGetValue(item.Id, out var info))
            {
                info = await PrepareQqBoundedAttachmentAsync(generation, item.SourceMessageId, item.ElementPosition, token).ConfigureAwait(false);
                CheckSource();
                if (info.SourceMessageId != item.SourceMessageId) throw QqAttachmentFailures.Create("source_changed");
                prepared[item.Id] = info;
            }
            if (info.SourceMessageId != item.SourceMessageId) throw QqAttachmentFailures.Create("source_changed");
            if (info.Format != "pdf") throw new HarnessMaterialReadException("file_page_image_unsupported");
            CheckSource();
            if (FileLibrary is not FileLibraryService library) throw new HarnessMaterialReadException("file_content_unavailable");
            using var original = library.OpenOriginal(info.Id, token);
            CheckSource();
            var visual = await AttachmentPdfPageReader.PrepareAsync(info, original, page, token, item.SourceMessageId).ConfigureAwait(false);
            pending = visual.Image;
            if (visual.SourceMessageId != item.SourceMessageId || visual.Page != page || visual.PageCount < page)
                throw QqAttachmentFailures.Create("source_changed");
            var verified = CheckSource();
            token.ThrowIfCancellationRequested();
            pending.QqSource = new(verified.GroupId, verified.GroupDisplayName, verified.MessageId);
            var result = pending; pending = null; return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        { throw QqAttachmentFailures.Create("qq_source_timeout"); }
        finally { pending?.Dispose(); }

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
}
