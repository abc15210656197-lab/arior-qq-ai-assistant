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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FullCatalogKeepsVerifiedPrivatePeersButOnlyListedGroupsAreCurrent(bool recentAvailable)
    {
        const string account = "12345";
        var stranger = new ConversationRef(account, ConversationKind.Private, "20001");
        var departed = new ConversationRef(account, ConversationKind.Group, "20002");
        ConversationDescriptor[] cached =
        [
            new(stranger, "已核验临时会话"),
            new(departed, "已退群"),
            new(new ConversationRef("99999", ConversationKind.Private, "20003"), "另一账号"),
            new(new ConversationRef(account, ConversationKind.Private, "20004"), "历史私聊", isCurrent: false)
        ];
        OneBotRecentContact[] recent = recentAvailable
            ? [new(ConversationKind.Group, departed.PeerId, "最近仍显示旧群", Now),
               new(ConversationKind.Private, "20005", "新私聊", Now)] : [];
        var result = LiveDesktopSession.MergeVerifiedCatalog(account, [new("20006", "当前群", 1, 20)], [], cached, recent);
        Assert.Contains(result, item => item.Identity == stranger);
        Assert.Contains(result, item => item.Identity.PeerId == "20006");
        Assert.Equal(recentAvailable, result.Any(item => item.Identity.PeerId == "20005"));
        Assert.DoesNotContain(result, item => item.Identity == departed ||
            item.Identity.AccountId != account || item.Identity.PeerId == "20004");
    }

    [Fact]
    public void FastGroupNameCheckOnlyRenamesCurrentGroupsById()
    {
        var group = new ConversationRef("12345", ConversationKind.Group, "20001");
        var friend = new ConversationRef("12345", ConversationKind.Private, "20001");
        var historical = new ConversationRef("12345", ConversationKind.Group, "20002");
        var unchanged = new ConversationRef("12345", ConversationKind.Group, "20003");
        ConversationDescriptor[] cached =
        [
            new(group, "原群名", lastActivityUtc: Now),
            new(friend, "合成好友"),
            new(historical, "归档时的群名", isCurrent: false),
            new(unchanged, "仍用同名")
        ];
        var renamed = LiveDesktopSession.FindCurrentGroupNameChanges(
            [new(group.PeerId, "新群名", 2, 100), new(historical.PeerId, "历史群的后续名字", 2, 100),
                new(unchanged.PeerId, "仍用同名", 3, 100), new("20004", "新增群", 1, 100)],
            cached);

        var entry = Assert.Single(renamed);
        Assert.Equal(group, entry.Identity);
        Assert.Equal("新群名", entry.DisplayName);
        Assert.Equal(Now, entry.LastActivityUtc);
    }
}
