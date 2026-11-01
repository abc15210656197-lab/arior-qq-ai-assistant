using System.Globalization;

namespace QqAiAssistant.Contracts.Messages;

/// <summary>
/// The single place that turns a kernel's native message reference into the archive identity.
/// NapCat: <c>napcat:&lt;short id&gt;</c>. SnowLuma: the external id is <c>sl:&lt;message_id&gt;</c>, with
/// <c>:&lt;message_seq&gt;</c> appended for group messages; groups use the QQ group sequence
/// (unique per group) and private chats use SnowLuma's message_id (derived from the NT sequence).
/// SnowLuma's 32-bit message_id collides in large groups and is never a group identity.
/// </summary>
public static class SourceNativeIdentity
{
    public const string SnowLumaPrefix = "sl:";

    public static bool IsOneBot(MessageSourceType source) => IsNapCat(source) || IsSnowLuma(source);
    public static bool IsNapCat(MessageSourceType source) =>
        source is MessageSourceType.NapCatRealtime or MessageSourceType.NapCatBackfill;
    public static bool IsSnowLuma(MessageSourceType source) =>
        source is MessageSourceType.SnowLumaRealtime or MessageSourceType.SnowLumaBackfill;
    public static bool IsBackfill(MessageSourceType source) =>
        source is MessageSourceType.NapCatBackfill or MessageSourceType.SnowLumaBackfill;

    public static string SnowLumaExternalId(string messageId, string? groupSequence) =>
        SnowLumaPrefix + RequireSignedDigits(messageId, nameof(messageId)) +
        (groupSequence is null ? string.Empty : ":" + RequireDigits(groupSequence, nameof(groupSequence)));

    /// <summary>Parses <c>sl:&lt;message_id&gt;[:&lt;seq&gt;]</c>; false for any other shape.</summary>
    public static bool TryParseSnowLuma(string? externalId, out string messageId, out string? groupSequence)
    {
        messageId = string.Empty;
        groupSequence = null;
        if (externalId is null || !externalId.StartsWith(SnowLumaPrefix, StringComparison.Ordinal)) return false;
        var parts = externalId[SnowLumaPrefix.Length..].Split(':');
        if (parts.Length is < 1 or > 2 || !IsSignedDigits(parts[0]) || (parts.Length == 2 && !IsDigits(parts[1]))) return false;
        messageId = parts[0];
        groupSequence = parts.Length == 2 ? parts[1] : null;
        return true;
    }

    /// <summary>The message_id to send back to the kernel's API for this external id.</summary>
    public static bool TryGetApiMessageId(MessageSourceType source, string? externalId, out string messageId)
    {
        messageId = string.Empty;
        if (externalId is null) return false;
        if (IsSnowLuma(source)) return TryParseSnowLuma(externalId, out messageId, out _);
        if (!IsNapCat(source)) return false;
        messageId = externalId;
        return true;
    }

    /// <summary>Archive identity for a kernel message, or null when the reference has the wrong shape.</summary>
    public static MessageIdentity? TryCreate(MessageSourceType source, string scopeKey, string? externalId, bool isGroup)
    {
        if (externalId is null) return null;
        if (IsNapCat(source))
            return MessageIdentity.CreateStableNative(scopeKey, "napcat:" + externalId);
        if (!IsSnowLuma(source) || !TryParseSnowLuma(externalId, out var messageId, out var sequence)) return null;
        if (isGroup)
            return sequence is null ? null : MessageIdentity.CreateStableNative(scopeKey, "qqseq:" + sequence);
        return sequence is not null ? null : MessageIdentity.CreateStableNative(scopeKey, "slp:" + messageId);
    }

    private static string RequireDigits(string value, string name) =>
        IsDigits(value) ? value : throw new ArgumentException("A native sequence must be decimal digits.", name);

    private static string RequireSignedDigits(string value, string name) =>
        IsSignedDigits(value) ? value : throw new ArgumentException("A native message id must be a decimal integer.", name);

    private static bool IsDigits(string value) =>
        value.Length is > 0 and <= 20 && value.All(char.IsAsciiDigit) &&
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static bool IsSignedDigits(string value) =>
        value.Length is > 0 and <= 21 && IsDigits(value[0] == '-' ? value[1..] : value);
}
