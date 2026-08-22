using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.Search.Tests.Query;

public sealed class LocalMessageQueryServiceTests
{
    [Fact]
    public void Search_UsesTheSelectedGroupUtcHalfOpenTimeWindowAndKeyword()
    {
        var scope = new QueryScope(
            ["group-a"],
            DateTimeOffset.Parse("2026-08-20T08:00:00+08:00"),
            DateTimeOffset.Parse("2026-08-20T10:00:00+08:00"));
        var service = new LocalMessageQueryService(new FixedStore(
        [
            CreateMessage("before", "group-a", "2026-08-19T23:59:59Z", "作业"),
            CreateMessage("start", "group-a", "2026-08-20T00:00:00Z", "作业开始"),
            CreateMessage("inside", "group-a", "2026-08-20T01:00:00Z", "交作业"),
            CreateMessage("wrong-group", "group-b", "2026-08-20T01:00:00Z", "作业"),
            CreateMessage("wrong-keyword", "group-a", "2026-08-20T01:30:00Z", "考试"),
            CreateMessage("end", "group-a", "2026-08-20T02:00:00Z", "作业截止")
        ]));

        var hits = service.Search(scope, "作业");

        Assert.Equal(2, hits.Count);
        Assert.Equal(
            [
                MessageIdentity.CreateStableNative("group-a", "start").MessageId,
                MessageIdentity.CreateStableNative("group-a", "inside").MessageId
            ],
            hits.Select(hit => hit.MessageId));
        Assert.All(hits, hit => Assert.Equal("group-a", hit.GroupId));
        Assert.Equal(DateTimeOffset.Parse("2026-08-20T00:00:00Z"), hits[0].ServerTimestampUtc);
        Assert.Equal(DateTimeOffset.Parse("2026-08-20T01:00:00Z"), hits[1].ServerTimestampUtc);
        Assert.Empty(service.Search(scope, "Student A"));
    }

    [Fact]
    public void Search_DoesNotRequireOrMutateAnActiveQueryScopeManager()
    {
        var manager = new ActiveQueryScopeManager();
        var scope = new QueryScope(
            ["group-a"],
            DateTimeOffset.Parse("2026-08-20T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-21T00:00:00Z"));
        var service = new LocalMessageQueryService(new FixedStore(
        [
            CreateMessage("local", "group-a", "2026-08-20T12:00:00Z", "实验报告")
        ]));

        var hit = Assert.Single(service.Search(scope, "实验报告"));

        Assert.Equal("group-a", hit.GroupId);
        Assert.Throws<NoActiveScopeException>(() => manager.GetActive(Guid.NewGuid()));
    }

    [Fact]
    public void Search_PreservesTheCompleteOriginalText()
    {
        var original = "作业" + new string('甲', 700) + "原文结尾";
        var scope = new QueryScope(
            ["group-a"],
            DateTimeOffset.Parse("2026-08-20T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-21T00:00:00Z"));
        var service = new LocalMessageQueryService(new FixedStore(
        [
            CreateMessage("long", "group-a", "2026-08-20T12:00:00Z", original)
        ]));

        var hit = Assert.Single(service.Search(scope, "作业"));

        Assert.Equal(original, hit.OriginalText);
    }

    private static CanonicalMessage CreateMessage(
        string nativeId,
        string groupId,
        string timestamp,
        string text)
    {
        var sentAt = DateTimeOffset.Parse(timestamp);
        return new CanonicalMessage(
            MessageIdentity.CreateStableNative(groupId, nativeId),
            groupId,
            $"Display {groupId}",
            "sender-a",
            "Student A",
            sentAt,
            sentAt.AddMinutes(1),
            sentAt.AddMinutes(1),
            [new MessageElement(0, MessageElementKind.Text, text)]);
    }

    private sealed class FixedStore(IReadOnlyList<CanonicalMessage> messages) :
        IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => messages;
    }
}
