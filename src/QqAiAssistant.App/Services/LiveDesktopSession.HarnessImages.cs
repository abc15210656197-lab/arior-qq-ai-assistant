using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    /// <summary>
    /// Catalog of QQ images in the active scope, limited to <paramref name="mediaGroupIds"/> (the selected conversations
    /// whose images and files are given to the model); null keeps the whole scope.
    /// </summary>
    public Task<HarnessImageMaterialSource> CreateHarnessImageMaterialsAsync(Guid generation, IReadOnlySet<string>? mediaGroupIds,
        CancellationToken token = default) =>
        Task.Run(() =>
        {
            token.ThrowIfCancellationRequested(); var active = GetActiveChatScope(generation);
            var account = _archive.BoundAccountId ?? throw QqAttachmentFailures.Create("outside_scope");
            var mediaScope = MediaScope(active.Scope, mediaGroupIds);
            var page = mediaScope is null ? new([], true) : _archive.ReadScopedImageMessages(mediaScope, token: token);
            var items = page.Messages.SelectMany(message => message.Elements.Where(element => element.Kind == MessageElementKind.Image)
                .Select(element => new HarnessImageMaterialDescriptor(
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message.MessageId + ":image:" + element.Position))),
                    message.MessageId, $"{BeijingTime.DateTimeWithWeekday(message.ServerTimestampUtc)}（北京时间） · {message.GroupDisplayName} · 图片 {element.Position + 1}",
                    message.ServerTimestampUtc, element.Position))).Take(HarnessImageMaterialSource.MaximumCatalogItems + 1).ToArray();
            GetActiveChatScope(generation); token.ThrowIfCancellationRequested();
            if (_archive.BoundAccountId != account) throw QqAttachmentFailures.Create("outside_scope");
            return new HarnessImageMaterialSource(generation, items.Take(HarnessImageMaterialSource.MaximumCatalogItems).ToArray(),
                page.ListingIsComplete && items.Length <= HarnessImageMaterialSource.MaximumCatalogItems,
                (item, cancellation) => ReadHarnessQqImageAsync(generation, account, item, cancellation));
        }, token);

    // The active scope narrowed to the conversations whose media may be read; null when none of them is in it.
    private static QueryScope? MediaScope(QueryScope scope, IReadOnlySet<string>? mediaGroupIds)
    {
        if (mediaGroupIds is null) return scope;
        var groups = scope.GroupIds.Where(mediaGroupIds.Contains).ToArray();
        return groups.Length == 0 ? null : new QueryScope(groups, scope.StartUtcInclusive, scope.EndUtcExclusive, scope.AllowContext);
    }

    private async Task<HarnessImageAsset> ReadHarnessQqImageAsync(Guid generation, string account,
        HarnessImageMaterialDescriptor item, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(45)); var token = linked.Token;
        try
        {
            var source = CheckSource();
            var element = source.Elements.SingleOrDefault(element => element.Position == item.ElementPosition && element.Kind == MessageElementKind.Image)
                ?? throw QqAttachmentFailures.Create("qq_source_invalid_reference");
            using var original = TryOpenAutomaticallyRetainedQqAttachment(source, element, token) ??
                (await ReadQqImageSnapshotAsync(source, element,
                    () => QqImageDownload.VerifySameSource(source, element, CheckSource()), token).ConfigureAwait(false)).Bytes;
            _ = CheckSource();
            var id = Convert.ToHexString(await SHA256.HashDataAsync(original, token).ConfigureAwait(false));
            original.Position = 0;
            var info = new AttachmentDocumentInfo(id, "QQ授权图片", "image", 0, 0, true, "按本题授权范围读取", item.SourceMessageId);
            var prepared = await AttachmentImageReader.PrepareAsync(info, original, token).ConfigureAwait(false);
            try
            {
                var verified = CheckSource();
                token.ThrowIfCancellationRequested();
                prepared.QqSource = new(verified.GroupId, verified.GroupDisplayName, verified.MessageId);
                return prepared;
            }
            catch { prepared.Dispose(); throw; }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        { throw QqAttachmentFailures.Create("qq_source_timeout"); }

        CanonicalMessage CheckSource()
        {
            token.ThrowIfCancellationRequested(); var active = GetActiveChatScope(generation);
            if (_archive.BoundAccountId != account) throw QqAttachmentFailures.Create("outside_scope");
            var source = _archive.ReadScopedMessage(active.Scope, item.SourceMessageId) ?? throw QqAttachmentFailures.Create("outside_scope");
            if (source.ServerTimestampUtc != item.SentAtUtc || source.Conversation is { } conversation && conversation.AccountId != account)
                throw QqAttachmentFailures.Create("source_changed");
            return source;
        }
    }
}
