using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace QqAiAssistant.Contracts.Messages;

public enum MessageIdentityKind
{
    StableNative,
    AmbiguousHeuristic
}

/// <summary>
/// Separates identities that are safe to merge from heuristic correlation
/// candidates that must remain distinct until a later explicit resolution.
/// </summary>
public sealed record MessageIdentity
{
    private MessageIdentity(
        string messageId,
        string correlationKey,
        string groupId,
        MessageIdentityKind kind)
    {
        MessageId = OpaqueIdentifierRules.Require(messageId, nameof(messageId));
        CorrelationKey = OpaqueIdentifierRules.Require(
            correlationKey,
            nameof(correlationKey));
        GroupId = OpaqueIdentifierRules.Require(groupId, nameof(groupId));
        Kind = kind;
    }

    public string MessageId { get; }

    public string CorrelationKey { get; }

    public string GroupId { get; }

    public MessageIdentityKind Kind { get; }

    public static MessageIdentity Restore(
        string messageId, string correlationKey, string groupId, MessageIdentityKind kind)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        var messagePrefix = kind == MessageIdentityKind.StableNative ? "msg_native_" : "msg_ambiguous_";
        if (!messageId.StartsWith(messagePrefix, StringComparison.Ordinal))
            throw new ArgumentException("Stored message identity has an invalid kind prefix.", nameof(messageId));
        return new MessageIdentity(messageId, correlationKey, groupId, kind);
    }

    public static MessageIdentity CreateStableNative(
        string groupId,
        string nativeMessageId)
    {
        var normalizedGroupId = OpaqueIdentifierRules.Require(
            groupId,
            nameof(groupId));
        var normalizedNativeId = OpaqueIdentifierRules.Require(
            nativeMessageId,
            nameof(nativeMessageId));
        var hash = HashComponents(
            "qq-native-message/v1",
            normalizedGroupId,
            normalizedNativeId);
        return new MessageIdentity(
            $"msg_native_{hash}",
            $"native_{hash}",
            normalizedGroupId,
            MessageIdentityKind.StableNative);
    }

    public static MessageIdentity CreateAmbiguousHeuristic(
        string groupId,
        string senderId,
        DateTimeOffset serverTimestamp,
        IReadOnlyList<MessageElement> elements,
        string occurrenceDiscriminator)
    {
        var normalizedGroupId = OpaqueIdentifierRules.Require(
            groupId,
            nameof(groupId));
        var normalizedSenderId = OpaqueIdentifierRules.Require(
            senderId,
            nameof(senderId));
        var normalizedOccurrence = OpaqueIdentifierRules.Require(
            occurrenceDiscriminator,
            nameof(occurrenceDiscriminator));
        if (serverTimestamp == default)
        {
            throw new ArgumentException(
                "Server timestamp must be present.",
                nameof(serverTimestamp));
        }
        ArgumentNullException.ThrowIfNull(elements);
        var orderedElements = elements.OrderBy(element => element.Position).ToArray();
        if (orderedElements.Length == 0 ||
            orderedElements.Where((element, index) => element.Position != index).Any())
        {
            throw new ArgumentException(
                "Heuristic identity elements must be contiguous and non-empty.",
                nameof(elements));
        }

        var components = new List<string>
        {
            "qq-heuristic-message/v1",
            normalizedGroupId,
            normalizedSenderId,
            serverTimestamp.ToUniversalTime().UtcTicks.ToString(
                CultureInfo.InvariantCulture),
            orderedElements.Length.ToString(CultureInfo.InvariantCulture)
        };
        foreach (var element in orderedElements)
        {
            components.Add(element.Position.ToString(CultureInfo.InvariantCulture));
            components.Add(((int)element.Kind).ToString(CultureInfo.InvariantCulture));
            components.Add(element.Text);
            components.Add(element.Attributes.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var attribute in element.Attributes.OrderBy(
                         pair => pair.Key,
                         StringComparer.Ordinal))
            {
                components.Add(attribute.Key);
                components.Add(attribute.Value);
            }
        }

        var candidateHash = HashComponents(components);
        var correlationKey = $"candidate_{candidateHash}";
        var occurrenceHash = HashComponents(
            "qq-heuristic-occurrence/v1",
            correlationKey,
            normalizedOccurrence);
        return new MessageIdentity(
            $"msg_ambiguous_{occurrenceHash}",
            correlationKey,
            normalizedGroupId,
            MessageIdentityKind.AmbiguousHeuristic);
    }

    private static string HashComponents(params string[] components) =>
        HashComponents((IEnumerable<string>)components);

    private static string HashComponents(IEnumerable<string> components)
    {
        var canonical = new StringBuilder();
        foreach (var component in components)
        {
            canonical
                .Append(component.Length.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(component);
        }

        return Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())))
            .ToLowerInvariant();
    }
}
