using System.Net.Http;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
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
            .OfType<string>().Where(existing.Add).Take(3).Select((url, index) => new MessageElement(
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
