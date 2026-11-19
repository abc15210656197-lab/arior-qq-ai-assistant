using System.Globalization;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.OneBotGateway;

public sealed partial class LoopbackOneBotClient
{
    /// <summary>Re-reads a retained group message and returns only links from previously unparsed
    /// share-card segments. The archive remains the authority for the message and its identity.</summary>
    public async Task<IReadOnlyList<string>> RecoverMessageShareUrlsAsync(CanonicalMessage expected, string nativeMessageId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();
        if (expected.Conversation is not { Kind: ConversationKind.Group } conversation)
            throw new ArgumentException("A verified group conversation is required.", nameof(expected));
        if (!expected.Elements.Any(IsUnparsedShareCard)) return [];
        var apiMessageId = RetainedApiMessageId(expected, nativeMessageId);
        string? sequence = null;
        if (SnowLuma && (!SourceNativeIdentity.TryParseSnowLuma(nativeMessageId, out _, out sequence) || sequence is null))
            throw new ArgumentException("A verified group sequence is required.", nameof(nativeMessageId));

        // get_msg may omit self_id. Verify the locally connected account before using the opaque handle.
        var login = await GetLoginInfoAsync(cancellationToken).ConfigureAwait(false);
        if (login.UserId != conversation.AccountId) throw MediaSourceMismatch();
        var data = await ReadRetainedMessagePayloadAsync(expected, conversation, apiMessageId, cancellationToken,
            allowRecoveredShare: true).ConfigureAwait(false);
        if (sequence is not null && JsonFields.Digits(data, "message_seq") != sequence)
            throw MediaSourceMismatch();
        var fresh = OneBotMessageNormalizer.NormalizeGroupMessage(data, expected.GroupDisplayName, _timeProvider.GetUtcNow(),
            BackfillSource, "share_card_refresh", conversation).Message;
        ValidateRetainedMediaMessage(expected, fresh, allowMergedIdentity: SnowLuma, allowRecoveredShare: true);
        cancellationToken.ThrowIfCancellationRequested();
        return expected.Elements.Zip(fresh.Elements)
            .Where(pair => IsRecoveredShareCard(pair.First, pair.Second))
            .Select(pair => pair.Second.Attributes["url"]).Distinct(StringComparer.Ordinal).Take(3).ToArray();
    }

    private string RetainedApiMessageId(CanonicalMessage expected, string nativeMessageId)
    {
        RequireReference(nativeMessageId, nameof(nativeMessageId), 128);
        if (expected.Identity.Kind == MessageIdentityKind.StableNative)
        {
            // SnowLuma can resolve an older conservatively merged NapCat identity. Its source
            // shape is checked here and the retrieved envelope is compared by actual fields.
            if (SnowLuma && SourceNativeIdentity.TryGetApiMessageId(BackfillSource, nativeMessageId, out var apiMessageId))
                return apiMessageId;
            if (!SnowLuma && long.TryParse(nativeMessageId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var nativeValue) &&
                nativeValue != 0 && nativeValue.ToString(CultureInfo.InvariantCulture) == nativeMessageId &&
                expected.MessageId == MessageIdentity.CreateStableNative(expected.GroupId, "napcat:" + nativeMessageId).MessageId)
                return nativeMessageId;
        }
        throw new ArgumentException("The native reference must belong to the retained message.", nameof(nativeMessageId));
    }

    private async Task<JsonElement> ReadRetainedMessagePayloadAsync(CanonicalMessage expected, ConversationRef conversation,
        string apiMessageId, CancellationToken cancellationToken, bool allowRecoveredShare = false)
    {
        JsonElement data;
        try { data = await InvokeAsync(ReadAction.Message, new { message_id = apiMessageId }, cancellationToken); }
        catch (OneBotGatewayException failure) when (failure.Failure == OneBotGatewayFailure.ApiRejected && !SnowLuma)
        {
            // The bounded read of the same peer rebuilds NapCat's ephemeral short-ID map.
            if (!await TryRecoverRetainedMediaCacheAsync(expected, apiMessageId, cancellationToken, allowRecoveredShare)) throw;
            data = await InvokeAsync(ReadAction.Message, new { message_id = apiMessageId }, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (JsonFields.Text(data, "message_type", 16) != (conversation.Kind == ConversationKind.Group ? "group" : "private") ||
            (JsonFields.OptionalText(data, "self_id") is not null && JsonFields.Digits(data, "self_id") != conversation.AccountId) ||
            JsonFields.Identifier(data, "message_id", allowNegative: true) != apiMessageId)
            throw MediaSourceMismatch();
        return data;
    }

    private static bool IsUnparsedShareCard(MessageElement element) =>
        element.Kind == MessageElementKind.Unknown && element.Text == "[未解析消息段]" &&
        element.Attributes.Count == 1 && element.Attributes.GetValueOrDefault("segment_type") == "json";

    private static bool IsRecoveredShareCard(MessageElement retained, MessageElement incoming) =>
        IsUnparsedShareCard(retained) && retained.Position == incoming.Position &&
        incoming.Kind == MessageElementKind.Link && incoming.Attributes.GetValueOrDefault("segment_type") == "json" &&
        incoming.Attributes.TryGetValue("url", out var url) && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0;
}
