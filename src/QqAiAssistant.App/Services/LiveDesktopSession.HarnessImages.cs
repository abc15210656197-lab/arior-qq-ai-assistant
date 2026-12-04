using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using AttachmentCache = QqAiAssistant.App.Services.Attachments.AttachmentWorkspace;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    /// <summary>
    /// Catalog of QQ images in the active scope, limited to <paramref name="mediaGroupIds"/> (the selected conversations
    /// whose images and files are given to the model); null keeps the whole scope.
    /// </summary>
    public Task<HarnessImageMaterialSource> CreateHarnessImageMaterialsAsync(Guid generation, IReadOnlySet<string>? mediaGroupIds,
        CancellationToken token = default)
    {
        var options = CaptureAttachmentAiReadingOptions();
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested(); var active = GetActiveChatScope(generation);
            var account = _archive.BoundAccountId ?? throw QqAttachmentFailures.Create("outside_scope");
            var mediaScope = MediaScope(active.Scope, mediaGroupIds);
            IReadOnlyList<ArchiveMediaElement> elements = mediaScope is null
                ? [] : _archive.ReadScopedMediaElements(mediaScope, MessageElementKind.Image, token);
            var items = elements.Where(element => options.ReadGif || !AttachmentReadBudget.IsGif(element.ImageFileName))
                .Select(element => new HarnessImageMaterialDescriptor(
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(element.MessageId + ":image:" + element.ElementPosition))),
                element.MessageId, $"{BeijingTime.DateTimeWithWeekday(element.SentAtUtc)}（北京时间） · {element.GroupDisplayName} · 图片 {element.ElementPosition + 1}",
                element.SentAtUtc, element.ElementPosition) { GroupId = element.GroupId }).ToArray();
            GetActiveChatScope(generation); token.ThrowIfCancellationRequested();
            if (_archive.BoundAccountId != account) throw QqAttachmentFailures.Create("outside_scope");
            return new HarnessImageMaterialSource(generation, items, true,
                (item, cancellation) => ReadHarnessQqImageAsync(generation, account, item, options.ReadGif, cancellation))
            {
                OpenMediaSpool = () => new ProtectedReadMediaSpool(_runtime),
                IgnoredGifCount = elements.Count - items.Length
            };
        }, token);
    }

    // The active scope narrowed to the conversations whose media may be read; null when none of them is in it.
    private static QueryScope? MediaScope(QueryScope scope, IReadOnlySet<string>? mediaGroupIds)
    {
        if (mediaGroupIds is null) return scope;
        var groups = scope.GroupIds.Where(mediaGroupIds.Contains).ToArray();
        return groups.Length == 0 ? null : new QueryScope(groups, scope.StartUtcInclusive, scope.EndUtcExclusive, scope.AllowContext);
    }

    private async Task<HarnessImageAsset> ReadHarnessQqImageAsync(Guid generation, string account,
        HarnessImageMaterialDescriptor item, bool readGif, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(45)); var token = linked.Token;
        try
        {
            var source = CheckSource(token);
            var element = source.Elements.SingleOrDefault(element => element.Position == item.ElementPosition && element.Kind == MessageElementKind.Image)
                ?? throw QqAttachmentFailures.Create("qq_source_invalid_reference");
            if (!readGif && AttachmentReadBudget.IsGif(element.Attributes.GetValueOrDefault("file")))
                throw new HarnessMaterialReadException("attachment_gif_disabled");
            using var original = TryOpenAutomaticallyRetainedQqAttachment(source, element, token, out var fingerprint) ??
                (await ReadQqImageSnapshotAsync(source, element,
                    () => VerifySource(token), token, readGif).ConfigureAwait(false)).Bytes;
            VerifySource(token);
            if (!readGif && AttachmentImageReader.IsGifOriginal(original)) throw new HarnessMaterialReadException("attachment_gif_disabled");
            HarnessImageAsset? prepared = fingerprint is null ? null :
                await _fullReadPreparedVisuals.TryReadAsync(new(account, fingerprint), token).ConfigureAwait(false);
            try
            {
                if (prepared is null)
                {
                    original.Position = 0;
                    var id = Convert.ToHexString(await SHA256.HashDataAsync(original, token).ConfigureAwait(false));
                    original.Position = 0;
                    var key = new FullReadPreparedVisualCache.Key(account, AttachmentCache.OriginalFingerprint(account, id));
                    if (fingerprint is null)
                        prepared = await _fullReadPreparedVisuals.TryReadAsync(key, token).ConfigureAwait(false);
                    if (prepared is null)
                    {
                        var info = new AttachmentDocumentInfo(id, "QQ授权图片", "image", 0, 0, true, "按本题授权范围读取", item.SourceMessageId);
                        prepared = await AttachmentImageReader.PrepareAsync(info, original, token).ConfigureAwait(false);
                        VerifySource(token);
                        await _fullReadPreparedVisuals.TryRememberAsync(key, prepared, token).ConfigureAwait(false);
                    }
                }
                var verified = VerifySource(token);
                prepared.QqSource = new(verified.GroupId, verified.GroupDisplayName, verified.MessageId);
                prepared.VerifySource = cancellation => _ = VerifySource(cancellation);
                return prepared;
            }
            catch { prepared?.Dispose(); throw; }

            CanonicalMessage VerifySource(CancellationToken verificationToken)
            {
                verificationToken.ThrowIfCancellationRequested();
                _lifetime.Token.ThrowIfCancellationRequested();
                var current = CheckSource(verificationToken);
                QqImageDownload.VerifySameSource(source, element, current);
                return current;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        { throw QqAttachmentFailures.Create("qq_source_timeout"); }

        CanonicalMessage CheckSource(CancellationToken verificationToken)
        {
            verificationToken.ThrowIfCancellationRequested(); var active = GetActiveChatScope(generation);
            if (_archive.BoundAccountId != account) throw QqAttachmentFailures.Create("outside_scope");
            var source = _archive.ReadScopedMessage(active.Scope, item.SourceMessageId) ?? throw QqAttachmentFailures.Create("outside_scope");
            if (source.ServerTimestampUtc != item.SentAtUtc || item.GroupId is not null && source.GroupId != item.GroupId ||
                source.Conversation is { } conversation && conversation.AccountId != account)
                throw QqAttachmentFailures.Create("source_changed");
            return source;
        }
    }
}
