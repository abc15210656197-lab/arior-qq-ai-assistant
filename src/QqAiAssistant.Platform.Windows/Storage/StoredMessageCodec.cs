using System.Text.Json;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.Platform.Windows.Storage;

internal static class StoredMessageCodec
{
    internal static string Encode(CanonicalMessage message) => JsonSerializer.Serialize(new MessageRecord(
        message.MessageId, message.Identity.CorrelationKey, message.Identity.Kind, message.GroupId,
        message.GroupDisplayName, message.SenderId, message.SenderDisplayName, message.ServerTimestampUtc,
        message.FirstObservedAtUtc, message.LastObservedAtUtc,
        message.Elements.Select(element => new ElementRecord(element.Position, element.Kind, element.Text, new Dictionary<string, string>(element.Attributes))).ToArray(),
        message.Conversation is null ? null : new ConversationRecord(message.Conversation.AccountId, message.Conversation.Kind, message.Conversation.PeerId)));

    internal static CanonicalMessage Decode(string json)
    {
        var record = JsonSerializer.Deserialize<MessageRecord>(json) ?? throw new InvalidDataException("Stored message is missing.");
        return new CanonicalMessage(
            MessageIdentity.Restore(record.MessageId, record.CorrelationKey, record.GroupId, record.IdentityKind),
            record.GroupId, record.GroupDisplayName, record.SenderId, record.SenderDisplayName,
            record.ServerTimestampUtc, record.FirstObservedAtUtc, record.LastObservedAtUtc,
            record.Elements.Select(element => new MessageElement(element.Position, element.Kind, element.Text, element.Attributes)).ToArray(),
            record.Conversation is null ? null : new ConversationRef(record.Conversation.AccountId, record.Conversation.Kind, record.Conversation.PeerId));
    }

    private sealed record MessageRecord(string MessageId, string CorrelationKey, MessageIdentityKind IdentityKind,
        string GroupId, string GroupDisplayName, string SenderId, string SenderDisplayName,
        DateTimeOffset ServerTimestampUtc, DateTimeOffset FirstObservedAtUtc, DateTimeOffset LastObservedAtUtc, ElementRecord[] Elements,
        ConversationRecord? Conversation = null);
    private sealed record ConversationRecord(string AccountId, ConversationKind Kind, string PeerId);
    private sealed record ElementRecord(int Position, MessageElementKind Kind, string Text, Dictionary<string, string> Attributes);
}
