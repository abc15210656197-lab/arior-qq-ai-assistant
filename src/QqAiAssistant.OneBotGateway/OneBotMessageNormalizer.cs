using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.OneBotGateway;

public static class OneBotMessageNormalizer
{
    private static readonly Regex CqSegment = new(
        @"\[CQ:(?<type>[a-zA-Z0-9_]+)(?<parameters>(?:,[^\]]*)?)\]",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        TimeSpan.FromMilliseconds(100));

    public static SourceMessageEnvelope NormalizeGroupMessage(
        JsonElement value,
        string groupName,
        DateTimeOffset observedAt,
        MessageSourceType sourceType,
        string batchId,
        ConversationRef? conversation = null)
    {
        if (!SourceNativeIdentity.IsOneBot(sourceType))
        {
            throw new ArgumentOutOfRangeException(nameof(sourceType));
        }
        var snowLuma = SourceNativeIdentity.IsSnowLuma(sourceType);
        var stage = SourceValidationStage.Envelope;
        var field = SourceValidationField.ConversationId;
        try
        {
            var groupId = JsonFields.Digits(value, "group_id");
            // Legacy history can omit message_type. A matching group_id must never
            // override an explicit private (or otherwise non-group) message type.
            if ((JsonFields.OptionalText(value, "message_type") is { } type && type != "group") ||
                (conversation is not null &&
                    (conversation.Kind != ConversationKind.Group || conversation.PeerId != groupId)))
                throw new OneBotGatewayException("OneBot returned a message from another conversation.", OneBotGatewayFailure.IdentityMismatch);
            field = SourceValidationField.AccountId;
            if (conversation is not null && JsonFields.OptionalText(value, "self_id") is not null &&
                JsonFields.Digits(value, "self_id") != conversation.AccountId)
                throw new OneBotGatewayException("OneBot returned a message from another account.", OneBotGatewayFailure.IdentityMismatch,
                    validationStage: SourceValidationStage.Envelope, validationField: SourceValidationField.AccountId);
            field = SourceValidationField.SenderId;
            var senderId = value.TryGetProperty("user_id", out _)
                ? JsonFields.Digits(value, "user_id")
                : JsonFields.Digits(value.GetProperty("sender"), "user_id");
            field = SourceValidationField.MessageId;
            var nativeId = JsonFields.Identifier(value, "message_id", allowNegative: true);
            stage = SourceValidationStage.Timestamp;
            field = SourceValidationField.Time;
            var sourceTime = JsonFields.Integer(value, "time");
            var timestamp = new SourceTimestampMetadata(
                sourceTime.ToString(CultureInfo.InvariantCulture),
                SourceTimestampKind.UnixSeconds, SourceTimeZoneStatus.Absent, null, 0);
            stage = SourceValidationStage.Segment;
            field = SourceValidationField.Message;
            var warnings = new List<ParserWarning>();
            var elements = ParseElements(value.GetProperty("message"), groupId, warnings, linkReplies: !snowLuma);
            stage = SourceValidationStage.Envelope;
            field = SourceValidationField.DisplayName;
            var sender = value.GetProperty("sender");
            var displayName = JsonFields.SenderCard(sender, snowLuma);
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = JsonFields.OptionalText(sender, "nickname");
            }
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = senderId;
            }
            field = SourceValidationField.MessageId;
            // SnowLuma: the QQ group sequence is the identity; its 32-bit message_id is only the API handle.
            var externalId = snowLuma ? SourceNativeIdentity.SnowLumaExternalId(nativeId, JsonFields.Digits(value, "message_seq")) : nativeId;
            var identity = SourceNativeIdentity.TryCreate(sourceType, groupId, externalId, isGroup: true) ??
                throw InvalidFailure(SourceValidationStage.Envelope, SourceValidationField.MessageId, SourceValidationReason.InvalidIdentifier);
            field = SourceValidationField.DisplayName;
            var groupDisplayName = JsonFields.DisplayName(groupName);
            var senderDisplayName = JsonFields.DisplayName(displayName);
            stage = SourceValidationStage.ElementConstruction;
            field = SourceValidationField.Message;
            var message = new CanonicalMessage(
                identity, groupId, groupDisplayName, senderId,
                senderDisplayName, timestamp.UtcInstant, observedAt, observedAt, elements, conversation);
            var payloadHash = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(value.GetRawText()))).ToLowerInvariant();
            var observation = new MessageObservation(
                "obs_" + Guid.NewGuid().ToString("N"), identity.MessageId, sourceType, batchId,
                externalId, payloadHash, ParserContract(sourceType), "qqai-onebot/v1", timestamp,
                warnings, observedAt);
            return new SourceMessageEnvelope(message, observation);
        }
        catch (OneBotGatewayException exception)
        {
            throw exception.WithDiagnostics(stage: stage, field: field, reason: SourceValidationReason.ConstraintViolation);
        }
        catch (Exception exception) when (exception is ArgumentException or
            InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            throw InvalidFailure(stage, field, ReasonFor(exception, field));
        }
    }

    /// <summary>The requested peer is authoritative for self-sent history, which may omit target_id.</summary>
    public static SourceMessageEnvelope NormalizePrivateMessage(
        JsonElement value, ConversationDescriptor conversation, DateTimeOffset observedAt,
        MessageSourceType sourceType, string batchId)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (conversation.Identity.Kind != ConversationKind.Private)
            throw new ArgumentException("A private conversation is required.", nameof(conversation));
        if (!SourceNativeIdentity.IsOneBot(sourceType))
            throw new ArgumentOutOfRangeException(nameof(sourceType));
        var snowLuma = SourceNativeIdentity.IsSnowLuma(sourceType);
        var stage = SourceValidationStage.Envelope;
        var field = SourceValidationField.ConversationId;
        try
        {
            var reference = conversation.Identity;
            if (JsonFields.OptionalText(value, "message_type") is { } type && type != "private" ||
                JsonFields.OptionalText(value, "group_id") is { } groupId && groupId != "0")
                throw new OneBotGatewayException("OneBot returned a message from another conversation.", OneBotGatewayFailure.IdentityMismatch);
            field = SourceValidationField.AccountId;
            if (JsonFields.OptionalText(value, "self_id") is not null &&
                JsonFields.Digits(value, "self_id") != reference.AccountId)
                throw new OneBotGatewayException("OneBot returned a message from another account.", OneBotGatewayFailure.IdentityMismatch,
                    validationStage: SourceValidationStage.Envelope, validationField: SourceValidationField.AccountId);
            field = SourceValidationField.SenderId;
            var sender = value.GetProperty("sender");
            var senderId = value.TryGetProperty("user_id", out _)
                ? JsonFields.Digits(value, "user_id") : JsonFields.Digits(sender, "user_id");
            if (senderId != reference.PeerId && senderId != reference.AccountId)
                throw new OneBotGatewayException("OneBot returned a message from another peer.", OneBotGatewayFailure.IdentityMismatch);
            field = SourceValidationField.ConversationId;
            if (JsonFields.OptionalText(value, "target_id") is not null)
            {
                // Fixed NapCat 4.18.38 (handleMsg) sets target_id to the conversation peer
                // for every non-group message, received or sent. The go-cqhttp reading
                // ("the recipient") rejected every received friend message and dropped the stream.
                var targetId = JsonFields.Digits(value, "target_id");
                // SnowLuma leaves target_id empty on received messages and sets it to the peer on
                // sent ones; a received message addressed to this account is the same conversation.
                var addressedToSelf = snowLuma && targetId == reference.AccountId && senderId == reference.PeerId;
                if (targetId != reference.PeerId && !addressedToSelf)
                    throw new OneBotGatewayException("OneBot returned a message for another peer.", OneBotGatewayFailure.IdentityMismatch,
                        validationStage: SourceValidationStage.Envelope, validationField: SourceValidationField.ConversationId);
            }
            field = SourceValidationField.MessageId;
            var nativeId = JsonFields.Identifier(value, "message_id", allowNegative: true);
            stage = SourceValidationStage.Timestamp;
            field = SourceValidationField.Time;
            var sourceTime = JsonFields.Integer(value, "time");
            var timestamp = new SourceTimestampMetadata(sourceTime.ToString(CultureInfo.InvariantCulture),
                SourceTimestampKind.UnixSeconds, SourceTimeZoneStatus.Absent, null, 0);
            stage = SourceValidationStage.Segment;
            field = SourceValidationField.Message;
            var warnings = new List<ParserWarning>();
            var elements = ParseElements(value.GetProperty("message"), reference.ScopeKey, warnings, linkReplies: !snowLuma);
            stage = SourceValidationStage.Envelope;
            field = SourceValidationField.DisplayName;
            var displayName = JsonFields.SenderCard(sender, snowLuma);
            if (string.IsNullOrWhiteSpace(displayName)) displayName = JsonFields.OptionalText(sender, "nickname");
            if (string.IsNullOrWhiteSpace(displayName)) displayName = senderId;
            var externalId = snowLuma ? SourceNativeIdentity.SnowLumaExternalId(nativeId, null) : nativeId;
            var identity = SourceNativeIdentity.TryCreate(sourceType, reference.ScopeKey, externalId, isGroup: false) ??
                throw InvalidFailure(SourceValidationStage.Envelope, SourceValidationField.MessageId, SourceValidationReason.InvalidIdentifier);
            var groupDisplayName = JsonFields.DisplayName(conversation.DisplayName);
            var senderDisplayName = JsonFields.DisplayName(displayName);
            stage = SourceValidationStage.ElementConstruction;
            field = SourceValidationField.Message;
            var message = new CanonicalMessage(identity, reference.ScopeKey,
                groupDisplayName, senderId, senderDisplayName,
                timestamp.UtcInstant, observedAt, observedAt, elements, reference);
            var payloadHash = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(value.GetRawText()))).ToLowerInvariant();
            var observation = new MessageObservation("obs_" + Guid.NewGuid().ToString("N"), identity.MessageId,
                sourceType, batchId, externalId, payloadHash, ParserContract(sourceType), "qqai-onebot/v1",
                timestamp, warnings, observedAt);
            return new SourceMessageEnvelope(message, observation);
        }
        catch (OneBotGatewayException exception)
        {
            throw exception.WithDiagnostics(stage: stage, field: field, reason: SourceValidationReason.ConstraintViolation);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
            KeyNotFoundException or FormatException or OverflowException)
        {
            throw InvalidFailure(stage, field, ReasonFor(exception, field));
        }
    }

    private static string ParserContract(MessageSourceType sourceType) =>
        SourceNativeIdentity.IsSnowLuma(sourceType) ? "onebot11-snowluma/v1" : "onebot11-napcat/v1";

    internal static SourceMessageEnvelope WithConversation(SourceMessageEnvelope envelope, ConversationRef reference)
    {
        var message = envelope.Message;
        return new SourceMessageEnvelope(new CanonicalMessage(message.Identity, message.GroupId,
            message.GroupDisplayName, message.SenderId, message.SenderDisplayName, message.ServerTimestampUtc,
            message.FirstObservedAtUtc, message.LastObservedAtUtc, message.Elements, reference), envelope.Observation);
    }

    internal static IReadOnlyList<MessageElement> ParseElements(
        JsonElement message,
        string? groupId,
        List<ParserWarning> warnings,
        bool linkReplies = true)
    {
        // SnowLuma reply ids are its 32-bit message_id, not the group sequence the archive uses.
        if (!linkReplies) groupId = null;
        var result = new List<MessageElement>();
        var budget = new SourceTextBudget();
        if (message.ValueKind == JsonValueKind.String)
        {
            ParseCqString(message.GetString()!, groupId, warnings, result, budget);
        }
        else if (message.ValueKind == JsonValueKind.Array)
        {
            if (message.GetArrayLength() > 128)
            {
                throw InvalidFailure(SourceValidationStage.Segment, SourceValidationField.Message, SourceValidationReason.TooManySegments);
            }
            foreach (var segment in message.EnumerateArray())
            {
                try
                {
                    var sourceSegmentIndex = budget.ClaimSegment();
                    var type = JsonFields.Text(segment, "type", 64);
                    ParseSegment(type, segment.GetProperty("data"), groupId, warnings, result,
                        sourceSegmentIndex, budget);
                }
                catch (OneBotGatewayException exception)
                {
                    throw exception.WithDiagnostics(stage: SourceValidationStage.Segment,
                        field: SourceValidationField.SegmentData, reason: SourceValidationReason.ConstraintViolation);
                }
                catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException)
                {
                    throw InvalidFailure(SourceValidationStage.Segment, SourceValidationField.SegmentData,
                        ReasonFor(exception, SourceValidationField.SegmentData));
                }
            }
        }
        else
        {
            throw InvalidFailure(SourceValidationStage.Segment, SourceValidationField.Message, SourceValidationReason.WrongType);
        }
        if (result.Count == 0)
        {
            result.Add(new MessageElement(0, MessageElementKind.Unknown, "[空消息]"));
            AddWarning(warnings, ParserWarningCode.UnknownElementOmitted, "message");
        }
        return result.AsReadOnly();
    }

    private static void ParseSegment(
        string type, JsonElement data, string? groupId,
        List<ParserWarning> warnings, List<MessageElement> result,
        int sourceSegmentIndex, SourceTextBudget budget)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        MessageElementKind kind;
        string text;
        switch (type)
        {
            case "text":
                kind = MessageElementKind.Text;
                text = JsonFields.Text(data, "text", 64 * 1024, allowEmpty: true);
                if (text.Length == 0) return;
                break;
            case "at":
                kind = MessageElementKind.Mention;
                var target = JsonFields.Text(data, "qq", 32);
                attributes["target_id"] = target;
                text = target == "all" ? "@全体成员" : "@" + target;
                break;
            case "reply":
                kind = MessageElementKind.ReplyReference;
                var replyId = JsonFields.Identifier(data, "id", allowNegative: true);
                attributes["native_id"] = replyId;
                if (groupId is not null)
                {
                    attributes["message_id"] = MessageIdentity.CreateStableNative(groupId, "napcat:" + replyId).MessageId;
                }
                text = "[回复 " + replyId + "]";
                break;
            case "file":
                kind = MessageElementKind.File;
                var explicitFileId = JsonFields.OptionalText(data, "file_id");
                var fileId = explicitFileId ?? JsonFields.OptionalText(data, "file");
                // Fixed NapCat 4.18.38 sends {file: fileName, file_id: fileUuid}; only when
                // file_id is absent does "file" serve as the identifier instead of the name.
                var filename = JsonFields.OptionalText(data, "name") ?? JsonFields.OptionalText(data, "file_name") ??
                    (explicitFileId is not null ? JsonFields.OptionalText(data, "file") : null) ?? "未命名文件";
                AddAttribute(attributes, "file_id", fileId);
                AddAttribute(attributes, "size", JsonFields.OptionalText(data, "file_size"));
                AddAttribute(attributes, "busid", JsonFields.OptionalText(data, "busid"));
                AddAttribute(attributes, "url", JsonFields.OptionalText(data, "url"));
                text = "[文件 " + filename + "]";
                break;
            case "image":
                kind = MessageElementKind.Image;
                AddAttribute(attributes, "file", JsonFields.OptionalText(data, "file"));
                AddAttribute(attributes, "url", JsonFields.OptionalText(data, "url"));
                text = "[图片]";
                break;
            case "share":
                kind = MessageElementKind.Link;
                var url = JsonFields.Text(data, "url", 2048);
                if (!Uri.TryCreate(url, UriKind.Absolute, out var parsedUrl) ||
                    parsedUrl.Scheme is not "http" and not "https" || parsedUrl.UserInfo.Length != 0)
                {
                    throw InvalidFailure(SourceValidationStage.Segment, SourceValidationField.Url, SourceValidationReason.InvalidLink);
                }
                attributes["url"] = url;
                text = (JsonFields.OptionalText(data, "title") ?? "链接") + " " + url;
                break;
            case "json" when ReadSharedWebCard(data) is { } card:
                kind = MessageElementKind.Link;
                attributes["segment_type"] = type;
                attributes["url"] = card.Url;
                text = card.Title is { } title ? $"{title} {card.Url}" : card.Url;
                break;
            case "forward":
                kind = MessageElementKind.Unknown;
                AddAttribute(attributes, "forward_id", JsonFields.OptionalText(data, "id"));
                text = "[合并转发]";
                break;
            default:
                kind = MessageElementKind.Unknown;
                text = "[未解析消息段]";
                AddAttribute(attributes, "segment_type", type);
                AddWarning(warnings, ParserWarningCode.UnknownElementOmitted, "message.data");
                break;
        }
        foreach (var (name, value) in attributes) ValidateAttribute(name, value);
        AppendElement(kind, text, attributes, sourceSegmentIndex, budget, result);
    }

    private static (string Url, string? Title)? ReadSharedWebCard(JsonElement data)
    {
        if (CardField(data, "data") is not { } payload) return null;
        if (payload.ValueKind == JsonValueKind.Object) return Read(payload);
        if (payload.ValueKind != JsonValueKind.String || payload.GetString() is not { Length: > 0 and <= 32 * 1024 } json)
            return null;

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 24 });
            return Read(document.RootElement);
        }
        catch (JsonException)
        {
            // Unknown or malformed cards remain placeholders without dropping their message.
            return null;
        }

        static (string Url, string? Title)? Read(JsonElement root)
        {
            if (CardField(root, "meta") is not { } meta) return null;
            var detail = CardText(root, "app", 64) switch
            {
                "com.tencent.structmsg" => CardField(meta, "news") ?? CardField(meta, "detail"),
                "com.tencent.tuwen.lua" when CardText(root, "view", 64) == "news" => CardField(meta, "news"),
                "com.tencent.miniapp_01" => CardField(meta, "detail_1"),
                _ => null
            };
            if (detail is not { } item) return null;

            // Prefer the web address over an app launch link. Thumbnail, avatar and arbitrary
            // nested URLs are not the content the sender shared.
            foreach (var key in new[] { "qqdocurl", "webUrl", "jumpUrl", "url" })
            {
                var url = CardText(item, key, 2048);
                if (url is null || url.Any(char.IsWhiteSpace) ||
                    !Uri.TryCreate(url, UriKind.Absolute, out var parsed) || !parsed.IsWellFormedOriginalString() ||
                    parsed.Scheme is not ("http" or "https") || parsed.UserInfo.Length != 0 || parsed.IsLoopback)
                    continue;
                return (url, CardText(item, "title", 300));
            }
            return null;
        }

        static string? CardText(JsonElement item, string key, int maximumLength) =>
            CardField(item, key) is { ValueKind: JsonValueKind.String } field &&
            field.GetString() is { Length: > 0 } text && text.Length <= maximumLength &&
            !text.Any(char.IsControl) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

        static JsonElement? CardField(JsonElement item, string key)
        {
            if (item.ValueKind != JsonValueKind.Object) return null;
            JsonElement? match = null;
            foreach (var property in item.EnumerateObject())
            {
                if (!property.NameEquals(key)) continue;
                if (match is not null) return null;
                match = property.Value;
            }
            return match;
        }
    }

    private static void ParseCqString(
        string input, string? groupId, List<ParserWarning> warnings, List<MessageElement> result,
        SourceTextBudget budget)
    {
        if (input.Length > 128 * 1024)
        {
            throw InvalidFailure(SourceValidationStage.Segment, SourceValidationField.Text, SourceValidationReason.TextTooLong);
        }
        var position = 0;
        foreach (Match match in CqSegment.Matches(input))
        {
            AddText(input[position..match.Index]);
            var sourceSegmentIndex = budget.ClaimSegment();
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in match.Groups["parameters"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                if (separator <= 0 || !parameters.TryAdd(pair[..separator], DecodeCq(pair[(separator + 1)..])))
                {
                    throw InvalidFailure(SourceValidationStage.Segment, SourceValidationField.SegmentData, SourceValidationReason.ConstraintViolation);
                }
            }
            using var data = JsonDocument.Parse(JsonSerializer.Serialize(parameters));
            ParseSegment(match.Groups["type"].Value, data.RootElement, groupId, warnings, result,
                sourceSegmentIndex, budget);
            position = match.Index + match.Length;
        }
        AddText(input[position..]);

        void AddText(string value)
        {
            var decoded = DecodeCq(value);
            if (decoded.Length > 0)
            {
                var sourceSegmentIndex = budget.ClaimSegment();
                AppendElement(MessageElementKind.Text, decoded, null, sourceSegmentIndex, budget, result);
            }
        }
    }

    private static void AppendElement(MessageElementKind kind, string text,
        IReadOnlyDictionary<string, string>? attributes, int sourceSegmentIndex,
        SourceTextBudget budget, List<MessageElement> result)
    {
        ValidateElementText(text);
        budget.AddOriginalText(text.Length);
        result.AddRange(SourceTextEncoding.CreateElements(result.Count, kind, text, attributes, sourceSegmentIndex));
    }

    private sealed class SourceTextBudget
    {
        private int _sourceSegments;
        private int _originalTextLength;

        internal int ClaimSegment()
        {
            if (_sourceSegments >= 128)
                throw InvalidFailure(SourceValidationStage.Segment, SourceValidationField.Message,
                    SourceValidationReason.TooManySegments);
            return _sourceSegments++;
        }

        internal void AddOriginalText(int length)
        {
            if (length > 64 * 1024 - _originalTextLength)
                throw InvalidFailure(SourceValidationStage.Segment, SourceValidationField.Text,
                    SourceValidationReason.TextTooLong);
            _originalTextLength += length;
        }
    }

    private static string DecodeCq(string text) => text
        .Replace("&#91;", "[", StringComparison.Ordinal)
        .Replace("&#93;", "]", StringComparison.Ordinal)
        .Replace("&#44;", ",", StringComparison.Ordinal)
        .Replace("&amp;", "&", StringComparison.Ordinal);

    private static void AddAttribute(Dictionary<string, string> attributes, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        ValidateAttribute(name, value);
        attributes[name] = value;
    }

    private static void ValidateAttribute(string name, string value)
    {
        var field = JsonFields.DiagnosticField(name);
        if (value.Length > 2048)
            throw InvalidFailure(SourceValidationStage.ElementConstruction, field, SourceValidationReason.AttributeTooLong);
        if (value.Any(char.IsControl))
            throw InvalidFailure(SourceValidationStage.ElementConstruction, field, SourceValidationReason.UnsupportedControl);
    }

    private static void ValidateElementText(string text)
    {
        if (text.Length > 64 * 1024)
            throw InvalidFailure(SourceValidationStage.ElementConstruction, SourceValidationField.Text, SourceValidationReason.TextTooLong);
    }

    private static OneBotGatewayException InvalidFailure(SourceValidationStage stage,
        SourceValidationField field, SourceValidationReason reason) => new(
            "OneBot returned an invalid message.", OneBotGatewayFailure.InvalidMessage,
            validationStage: stage, validationField: field, validationReason: reason);

    private static SourceValidationReason ReasonFor(Exception exception, SourceValidationField field) => exception switch
    {
        KeyNotFoundException => SourceValidationReason.Missing,
        ArgumentOutOfRangeException or OverflowException => SourceValidationReason.OutOfRange,
        ArgumentException when exception.InnerException is ArgumentOutOfRangeException => SourceValidationReason.OutOfRange,
        InvalidOperationException or FormatException => SourceValidationReason.WrongType,
        ArgumentException when field is SourceValidationField.AccountId or SourceValidationField.ConversationId
            or SourceValidationField.SenderId or SourceValidationField.MessageId or SourceValidationField.ReplyId => SourceValidationReason.InvalidIdentifier,
        _ => SourceValidationReason.ConstraintViolation
    };

    private static void AddWarning(List<ParserWarning> warnings, ParserWarningCode code, string path)
    {
        var index = warnings.FindIndex(warning => warning.Code == code && warning.FieldPath == path);
        if (index >= 0)
        {
            warnings[index] = new ParserWarning(code, path, warnings[index].OccurrenceCount + 1);
        }
        else
        {
            warnings.Add(new ParserWarning(code, path));
        }
    }
}

internal static class JsonFields
{
    internal static string Text(JsonElement value, string name, int maximumLength = 2048, bool allowEmpty = false)
    {
        var text = OptionalText(value, name);
        if (text is null || (!allowEmpty && string.IsNullOrWhiteSpace(text)))
            throw FieldFailure(name, SourceValidationReason.Missing);
        if (text.Length > maximumLength)
            throw FieldFailure(name, name == "text" ? SourceValidationReason.TextTooLong : SourceValidationReason.AttributeTooLong);
        return text;
    }

    /// <summary>
    /// SnowLuma 2.3.2 passes a rich group card (several text/emoji segments) through as its raw
    /// protobuf bytes, e.g. 0A 0B 12 09 &lt;text&gt; 0A 05 0A 03 &lt;text&gt; 10 00. Such a card is unusable,
    /// not a hostile name: treat it like an empty card so the nickname is used. The segments are
    /// never guessed. NapCat cards keep the strict control-character rejection.
    /// </summary>
    internal static string? SenderCard(JsonElement sender, bool snowLuma)
    {
        var card = OptionalText(sender, "card");
        return snowLuma && card is not null && card.Any(char.IsControl) ? null : card;
    }

    internal static string? OptionalText(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw FieldFailure(name, SourceValidationReason.WrongType);
        }
        if (!value.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null) return null;
        return field.ValueKind switch
        {
            JsonValueKind.String => field.GetString(),
            JsonValueKind.Number => field.GetRawText(),
            _ => throw FieldFailure(name, SourceValidationReason.WrongType)
        };
    }

    internal static long Integer(JsonElement value, string name)
    {
        var text = Text(value, name, 24);
        if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var result))
        {
            throw FieldFailure(name, SourceValidationReason.WrongType);
        }
        return result;
    }

    internal static string Digits(JsonElement value, string name) => RequireDigits(Text(value, name, 20));

    internal static string RequireDigits(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > 20 || !value.All(char.IsAsciiDigit) ||
            !ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed == 0)
        {
            throw new ArgumentException("A positive decimal QQ identifier is required.");
        }
        return parsed.ToString(CultureInfo.InvariantCulture);
    }

    internal static string Identifier(JsonElement value, string name, bool allowNegative = false)
    {
        var text = Text(value, name, 128);
        if (text.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.')) ||
            (!allowNegative && text[0] == '-'))
        {
            throw FieldFailure(name, SourceValidationReason.InvalidIdentifier);
        }
        return text;
    }

    internal static string DisplayName(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > 256) throw FieldFailure("nickname", SourceValidationReason.AttributeTooLong);
        if (value.Any(char.IsControl)) throw FieldFailure("nickname", SourceValidationReason.UnsupportedControl);
        return value.Trim();
    }

    internal static SourceValidationField DiagnosticField(string name) => name switch
    {
        "self_id" => SourceValidationField.AccountId,
        "group_id" or "target_id" => SourceValidationField.ConversationId,
        "user_id" => SourceValidationField.SenderId,
        "message_id" => SourceValidationField.MessageId,
        "time" => SourceValidationField.Time,
        "message" => SourceValidationField.Message,
        "type" => SourceValidationField.SegmentType,
        "data" => SourceValidationField.SegmentData,
        "text" => SourceValidationField.Text,
        "file" or "file_id" or "file_name" => SourceValidationField.File,
        "url" => SourceValidationField.Url,
        "id" or "native_id" => SourceValidationField.ReplyId,
        "card" or "nickname" or "name" => SourceValidationField.DisplayName,
        _ => SourceValidationField.Attribute
    };

    private static OneBotGatewayException FieldFailure(string name, SourceValidationReason reason) => new(
        "OneBot response contains an invalid field.", OneBotGatewayFailure.InvalidShape,
        validationField: DiagnosticField(name), validationReason: reason);
}
