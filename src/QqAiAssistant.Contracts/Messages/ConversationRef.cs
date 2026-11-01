namespace QqAiAssistant.Contracts.Messages;

public enum ConversationKind
{
    Group,
    Private
}

/// <summary>Account-qualified live QQ identity. Group scope keys intentionally retain their legacy value.</summary>
public sealed record ConversationRef
{
    public ConversationRef(string accountId, ConversationKind kind, string peerId)
    {
        AccountId = RequireQqId(accountId, nameof(accountId));
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        Kind = kind;
        PeerId = RequireQqId(peerId, nameof(peerId));
        ScopeKey = kind == ConversationKind.Group ? PeerId : $"qqdm:{AccountId}:{PeerId}";
    }

    public string AccountId { get; }
    public ConversationKind Kind { get; }
    public string PeerId { get; }
    public string ScopeKey { get; }

    public static string RequireQqId(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length > 20 || value.Any(character => character is < '0' or > '9'))
            throw new ArgumentException("A live QQ account or peer ID must contain only digits.", parameterName);
        return value;
    }
}

public sealed record ConversationDescriptor
{
    public ConversationDescriptor(ConversationRef identity, string displayName, string? remark = null,
        bool isCurrent = true, DateTimeOffset? lastActivityUtc = null)
    {
        Identity = identity ?? throw new ArgumentNullException(nameof(identity));
        DisplayName = RequireDisplayName(displayName, nameof(displayName));
        Remark = remark is null ? null : RequireDisplayName(remark, nameof(remark), allowEmpty: true);
        if (lastActivityUtc == default(DateTimeOffset)) throw new ArgumentException("Activity timestamp is invalid.", nameof(lastActivityUtc));
        IsCurrent = isCurrent;
        LastActivityUtc = lastActivityUtc?.ToUniversalTime();
    }

    public ConversationRef Identity { get; }
    public string DisplayName { get; }
    public string? Remark { get; }
    public bool IsCurrent { get; }
    public DateTimeOffset? LastActivityUtc { get; }

    private static string RequireDisplayName(string value, string parameterName, bool allowEmpty = false)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        var normalized = value.Trim();
        if ((!allowEmpty && normalized.Length == 0) || normalized.Length > 256 || normalized.Any(char.IsControl))
            throw new ArgumentException("Conversation display name is invalid.", parameterName);
        return normalized;
    }
}

public static class ConversationLimits
{
    public const int MaximumSelected = 10_000;
}
