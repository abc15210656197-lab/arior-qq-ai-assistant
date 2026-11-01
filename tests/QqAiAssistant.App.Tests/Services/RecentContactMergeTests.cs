using QqAiAssistant.App.Services;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.App.Tests.Services;

public sealed class RecentContactMergeTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-26T04:00:00Z");

    [Fact]
    public void FriendKeepsItsListedNameAndRemarkButGainsRecentActivity()
    {
        var friend = new ConversationRef("12345", ConversationKind.Private, "20001");
        var descriptors = new List<ConversationDescriptor> { new(friend, "好友昵称", "备注名") };

        LiveDesktopSession.MergeRecentContact(descriptors, friend,
            new OneBotRecentContact(ConversationKind.Private, "20001", "最近联系显示名", Now.AddHours(-2)));

        var merged = Assert.Single(descriptors);
        Assert.Equal("好友昵称", merged.DisplayName);
        Assert.Equal("备注名", merged.Remark);
        Assert.Equal(Now.AddHours(-2), merged.LastActivityUtc);
    }

    [Fact]
    public void OlderOrMissingActivityNeverReplacesNewerKnownActivity()
    {
        var friend = new ConversationRef("12345", ConversationKind.Private, "20001");
        var descriptors = new List<ConversationDescriptor> { new(friend, "好友昵称", lastActivityUtc: Now) };

        LiveDesktopSession.MergeRecentContact(descriptors, friend,
            new OneBotRecentContact(ConversationKind.Private, "20001", "最近联系显示名", Now.AddDays(-1)));
        LiveDesktopSession.MergeRecentContact(descriptors, friend,
            new OneBotRecentContact(ConversationKind.Private, "20001", "最近联系显示名", null));

        Assert.Equal(Now, Assert.Single(descriptors).LastActivityUtc);
    }

    [Fact]
    public void UnlistedStrangerSessionIsAddedWithItsActivity()
    {
        var stranger = new ConversationRef("12345", ConversationKind.Private, "30001");
        var descriptors = new List<ConversationDescriptor>();

        LiveDesktopSession.MergeRecentContact(descriptors, stranger,
            new OneBotRecentContact(ConversationKind.Private, "30001", "临时会话", Now.AddMinutes(-5)));

        var added = Assert.Single(descriptors);
        Assert.Equal("临时会话", added.DisplayName);
        Assert.Equal(Now.AddMinutes(-5), added.LastActivityUtc);
    }
}
