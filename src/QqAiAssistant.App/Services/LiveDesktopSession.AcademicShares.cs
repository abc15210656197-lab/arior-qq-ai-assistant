using System.Net.Http;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    internal async Task<(CanonicalMessage Anchor, IReadOnlyList<CanonicalMessage> Candidates, int Attempted, int Recovered)>
        RecoverAcademicContextSharesAsync(string accountId, CanonicalMessage anchor, string groupName,
            IReadOnlyList<CanonicalMessage> candidates, DateTimeOffset start, DateTimeOffset end,
            CancellationToken token, IDictionary<string, CanonicalMessage>? batchRecoveries = null)
    {
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (_disposed || _archive.BoundAccountId != accountId ||
                anchor.Conversation is { } conversation &&
                (conversation.Kind != ConversationKind.Group || conversation.AccountId != accountId))
                throw new OperationCanceledException("The academic account changed during share recovery.", token);
        }

        Check();
        if (!HasUnparsedAcademicShare(anchor) && !anchor.Elements.Any(element => element.Kind == MessageElementKind.ReplyReference) &&
            !candidates.Any(HasUnparsedAcademicShare))
            return (anchor, candidates, 0, 0);

        var scope = new QueryScope([anchor.GroupId], start, end, allowContext: true);
        var sources = AcademicReplyContext.ShareRecoverySources(anchor, groupName, candidates, scope, _archive, Check);
        if (sources.Count == 0) return (anchor, candidates, 0, 0);

        var results = await Task.WhenAll(sources.Select(message =>
            batchRecoveries is not null && batchRecoveries.TryGetValue(message.MessageId, out var existing)
                ? Task.FromResult(existing)
                : RecoverAcademicSharesAsync(accountId, message, token))).ConfigureAwait(false);
        Check();

        var recovered = new Dictionary<string, CanonicalMessage>(StringComparer.Ordinal);
        for (var index = 0; index < sources.Count; index++)
        {
            var message = results[index];
            if (batchRecoveries is not null) batchRecoveries[message.MessageId] = message;
            if (AcademicNoticeMaterialReader.ArchivedUrls(message).Count > AcademicNoticeMaterialReader.ArchivedUrls(sources[index]).Count)
                recovered.Add(message.MessageId, message);
        }
        if (recovered.Count == 0) return (anchor, candidates, sources.Count, 0);
        var refreshedAnchor = recovered.GetValueOrDefault(anchor.MessageId) ?? anchor;
        var refreshedCandidates = recovered.Values.Where(message => message.MessageId != anchor.MessageId)
            .Concat(candidates).DistinctBy(message => message.MessageId, StringComparer.Ordinal).ToArray();
        return (refreshedAnchor, refreshedCandidates, sources.Count, recovered.Count);
    }

    internal static bool HasUnparsedAcademicShare(CanonicalMessage message) => message.Elements.Any(element =>
        element.Kind == MessageElementKind.Unknown && element.Text == "[未解析消息段]" &&
        element.Attributes.GetValueOrDefault("segment_type") == "json");

    internal async Task<CanonicalMessage> RecoverAcademicSharesAsync(string accountId, CanonicalMessage message,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!HasUnparsedAcademicShare(message) || _disposed || _client is not { } client ||
            _archive.BoundAccountId != accountId || message.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) ||
            message.Conversation is { } conversation && (conversation.Kind != ConversationKind.Group || conversation.AccountId != accountId))
            return message;

        var exact = new QueryScope([message.GroupId], message.ServerTimestampUtc, message.ServerTimestampUtc.AddTicks(1));
        var native = _archive.ReadScopedNativeMessageReference(exact, message.MessageId, snowLuma: _kernel == QqKernel.SnowLuma);
        if (native is null) return message;
        var expected = message.Conversation is null ? WithElements(message, message.Elements,
            new ConversationRef(accountId, ConversationKind.Group, message.GroupId)) : message;
        IReadOnlyList<string> recovered;
        try { recovered = await client.RecoverMessageShareUrlsAsync(expected, native, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return message; }
        catch (Exception error) when (error is OneBotGatewayException or HttpRequestException) { return message; }
        token.ThrowIfCancellationRequested();
        if (_disposed || !ReferenceEquals(_client, client) || _archive.BoundAccountId != accountId) return message;
        var existing = message.Elements.Where(element => element.Kind == MessageElementKind.Link)
            .Select(element => element.Attributes.GetValueOrDefault("url")).ToHashSet(StringComparer.Ordinal);
        var links = recovered.Select(url => PublicWebService.TryNormalizeUrl(url, out var parsed) ? parsed.AbsoluteUri : null)
            .OfType<string>().Where(existing.Add).Select((url, index) => new MessageElement(
                message.Elements.Count + index, MessageElementKind.Link, "QQ 分享网页", new Dictionary<string, string> { ["url"] = url }))
            .ToArray();
        // Keep the exact source identity for material provenance. This interpretation is transient;
        // the original archive row and its receipt are never rewritten by a notice recheck.
        return links.Length == 0 ? message : WithElements(message, [.. message.Elements, .. links], message.Conversation);
    }

    private static CanonicalMessage WithElements(CanonicalMessage message, IReadOnlyList<MessageElement> elements,
        ConversationRef? conversation) => new(message.Identity, message.GroupId, message.GroupDisplayName, message.SenderId,
        message.SenderDisplayName, message.ServerTimestampUtc, message.FirstObservedAtUtc, message.LastObservedAtUtc,
        elements, conversation);
}
