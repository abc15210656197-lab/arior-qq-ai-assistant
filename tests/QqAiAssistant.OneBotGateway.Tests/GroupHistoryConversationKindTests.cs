using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.OneBotGateway.Tests;

public sealed class GroupHistoryConversationKindTests
{
    private static readonly ConversationRef Group = new("10001000", ConversationKind.Group, "123456");

    [Theory]
    [InlineData(MessageSourceType.NapCatBackfill, "private")]
    [InlineData(MessageSourceType.SnowLumaBackfill, "private")]
    [InlineData(MessageSourceType.NapCatBackfill, "unknown")]
    public void MatchingGroupAndAccountCannotOverrideANonGroupMessage(
        MessageSourceType source, string messageType)
    {
        var error = Assert.Throws<OneBotGatewayException>(() => Normalize(source, messageType));

        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, error.Failure);
        Assert.Equal(SourceValidationStage.Envelope, error.ValidationStage);
        Assert.Equal(SourceValidationField.ConversationId, error.ValidationField);
        Assert.DoesNotContain("synthetic-only", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MessageSourceType.NapCatBackfill)]
    [InlineData(MessageSourceType.SnowLumaBackfill)]
    public void ExplicitAndOmittedGroupTypesKeepTheSameNativeIdentity(MessageSourceType source)
    {
        var explicitGroup = Normalize(source, "group");
        var legacy = Normalize(source, null);

        Assert.Equal(Group, explicitGroup.Message.Conversation);
        Assert.Equal(Group, legacy.Message.Conversation);
        Assert.Equal(explicitGroup.Message.MessageId, legacy.Message.MessageId);
    }

    private static SourceMessageEnvelope Normalize(MessageSourceType source, string? messageType)
    {
        var record = JsonNode.Parse("""
            {"self_id":10001000,"group_id":123456,"user_id":20002000,"message_id":17,
             "message_seq":113,"time":1787209200,"sender":{"nickname":"synthetic"},"message":"synthetic-only"}
            """)!.AsObject();
        if (messageType is not null) record["message_type"] = messageType;
        return OneBotMessageNormalizer.NormalizeGroupMessage(JsonSerializer.SerializeToElement(record),
            "group", DateTimeOffset.FromUnixTimeSeconds(1787210000), source, "batch_test", Group);
    }
}
