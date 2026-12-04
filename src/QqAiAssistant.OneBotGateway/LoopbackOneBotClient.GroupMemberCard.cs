using System.Text.Json;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.OneBotGateway;

public sealed partial class LoopbackOneBotClient
{
    /// <summary>Reads the current group card of one structured mention in a retained group message.</summary>
    public async Task<string?> GetGroupMemberCardAsync(CanonicalMessage message, string targetId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        if (message.Conversation is not { Kind: ConversationKind.Group } conversation ||
            conversation.ScopeKey != message.GroupId)
            throw new ArgumentException("A retained message in a verified group conversation is required.", nameof(message));

        targetId = JsonFields.RequireDigits(targetId);
        if (!message.Elements.Any(element => QqMention.TryGetTargetId(element, out var mentionedId) && mentionedId == targetId))
            throw new ArgumentException("The target is not a structured mention in the retained message.", nameof(targetId));

        var accountId = JsonFields.RequireDigits(conversation.AccountId);
        var groupId = JsonFields.RequireDigits(conversation.PeerId);
        await RequireGroupMemberAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
        // The kernel may contact QQ even with its cache enabled. Use the same server pacing as history reads.
        var data = await InvokeAsync(ReadAction.GroupMemberCard,
            new { group_id = groupId, user_id = targetId, no_cache = false }, cancellationToken).ConfigureAwait(false);
        if (data.ValueKind == JsonValueKind.Null) return null;
        if (JsonFields.Digits(data, "group_id") != groupId || JsonFields.Digits(data, "user_id") != targetId ||
            (JsonFields.OptionalText(data, "self_id") is not null && JsonFields.Digits(data, "self_id") != accountId))
            throw GroupMemberSourceMismatch();

        if (!data.TryGetProperty("card", out var card) || card.ValueKind != JsonValueKind.String ||
            card.GetString() is not { Length: > 0 and <= 256 } name || string.IsNullOrWhiteSpace(name) ||
            name.Any(char.IsControl)) return null;

        await RequireGroupMemberAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return name.Trim();
    }

    private async Task RequireGroupMemberAccountAsync(string expectedAccountId, CancellationToken cancellationToken)
    {
        var login = await GetLoginInfoAsync(cancellationToken).ConfigureAwait(false);
        if (login.UserId != expectedAccountId) throw GroupMemberSourceMismatch();
    }

    private static OneBotGatewayException GroupMemberSourceMismatch() => new(
        "The group member card did not match the verified QQ account, group or target.", OneBotGatewayFailure.IdentityMismatch);
}
