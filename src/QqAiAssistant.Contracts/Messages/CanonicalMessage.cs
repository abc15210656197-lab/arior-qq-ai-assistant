namespace QqAiAssistant.Contracts.Messages;

public sealed record CanonicalMessage
{
    public CanonicalMessage(
        MessageIdentity identity,
        string groupId,
        string groupDisplayName,
        string senderId,
        string senderDisplayName,
        DateTimeOffset serverTimestamp,
        DateTimeOffset firstObservedAt,
        DateTimeOffset lastObservedAt,
        IReadOnlyList<MessageElement> elements,
        ConversationRef? conversation = null)
    {
        Identity = identity ?? throw new ArgumentNullException(nameof(identity));
        GroupId = OpaqueIdentifierRules.Require(groupId, nameof(groupId));
        if (conversation is not null && !conversation.ScopeKey.Equals(GroupId, StringComparison.Ordinal))
            throw new ArgumentException("Conversation identity does not match the canonical scope key.", nameof(conversation));
        if (GroupId.StartsWith("qqdm:", StringComparison.Ordinal) && conversation?.Kind != ConversationKind.Private)
            throw new ArgumentException("Private messages require their account-qualified conversation identity.", nameof(conversation));
        Conversation = conversation;
        SenderId = OpaqueIdentifierRules.Require(senderId, nameof(senderId));
        if (!Identity.GroupId.Equals(GroupId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Message identity group does not match the canonical message group.",
                nameof(identity));
        }
        MessageId = Identity.MessageId;
        ArgumentException.ThrowIfNullOrWhiteSpace(groupDisplayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(senderDisplayName);
        ArgumentNullException.ThrowIfNull(elements);

        var orderedElements = elements.OrderBy(element => element.Position).ToArray();
        if (orderedElements.Length == 0 ||
            orderedElements.Where((element, index) => element.Position != index).Any())
        {
            throw new ArgumentException(
                "Message elements must be non-empty and use contiguous zero-based positions.",
                nameof(elements));
        }
        SourceTextEncoding.ValidateSequence(orderedElements);

        var firstUtc = firstObservedAt.ToUniversalTime();
        var lastUtc = lastObservedAt.ToUniversalTime();
        if (lastUtc < firstUtc)
        {
            throw new ArgumentException(
                "Last observation cannot precede the first observation.",
                nameof(lastObservedAt));
        }
        if (serverTimestamp == default || firstObservedAt == default)
        {
            throw new ArgumentException("Message timestamps must be present.");
        }

        GroupDisplayName = RequireDisplayName(groupDisplayName, nameof(groupDisplayName));
        SenderDisplayName = RequireDisplayName(senderDisplayName, nameof(senderDisplayName));
        ServerTimestampUtc = serverTimestamp.ToUniversalTime();
        FirstObservedAtUtc = firstUtc;
        LastObservedAtUtc = lastUtc;
        Elements = Array.AsReadOnly(orderedElements);
    }

    public string MessageId { get; }

    public MessageIdentity Identity { get; }

    public string GroupId { get; }

    /// <summary>Null only for legacy/imported group records; GroupId is the opaque scope alias for both kinds.</summary>
    public ConversationRef? Conversation { get; }

    public string GroupDisplayName { get; }

    public string SenderId { get; }

    public string SenderDisplayName { get; }

    public DateTimeOffset ServerTimestampUtc { get; }

    public DateTimeOffset FirstObservedAtUtc { get; }

    public DateTimeOffset LastObservedAtUtc { get; }

    public IReadOnlyList<MessageElement> Elements { get; }

    public string VisibleText => string.Concat(
        Elements.Select(SourceTextEncoding.GetVisibleText));

    private static string RequireDisplayName(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        var normalized = value.Trim();
        if (normalized.Length > 256 || normalized.Any(char.IsControl))
        {
            throw new ArgumentException("Display name is invalid.", parameterName);
        }

        return normalized;
    }
}
