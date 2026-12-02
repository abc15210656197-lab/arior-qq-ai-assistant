using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicShareRecoveryScopeTests
{
    private const string Group = "123";
    private static readonly DateTimeOffset Sent = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Unparsed_card_bound_by_scoped_native_reply_can_be_recovered_without_nearby_text()
    {
        var anchor = Notice();
        var target = Card("target", Sent.AddMinutes(-13));
        var unrelated = Card("unrelated", Sent.AddMinutes(-1));
        var archive = new ReplyArchive([target]);

        var sources = AcademicReplyContext.ShareRecoverySources(anchor, "通知群", [unrelated],
            Scope(), archive, () => { });

        Assert.Same(target, Assert.Single(sources));
        Assert.Equal(anchor.MessageId, Assert.Single(archive.Lookups));
    }

    [Fact]
    public void An_unresolved_native_reply_does_not_make_nearby_placeholders_readable()
    {
        var anchor = Notice();
        var archive = new ReplyArchive([]);

        var sources = AcademicReplyContext.ShareRecoverySources(anchor, "通知群",
            [Card("nearby-1", Sent.AddMinutes(-2)), Card("nearby-2", Sent.AddMinutes(-1))],
            Scope(), archive, () => { });

        Assert.Empty(sources);
    }

    [Fact]
    public void Share_recovery_rejects_other_groups_accounts_out_of_scope_and_future_reply_targets()
    {
        var anchor = Notice();
        var archive = new ReplyArchive([
            Card("wrong-group", Sent.AddMinutes(-2), group: "124"),
            Card("wrong-account", Sent.AddMinutes(-2), account: "222"),
            Card("outside-window", Sent.AddDays(-2)),
            Card("after-reply", Sent.AddMinutes(1))
        ]);

        Assert.Empty(AcademicReplyContext.ShareRecoverySources(anchor, "通知群", [],
            Scope(), archive, () => { }));
        Assert.Empty(AcademicReplyContext.ShareRecoverySources(anchor, "通知群", [],
            new QueryScope([Group], Sent.AddDays(-1), Sent.AddDays(1)), archive, () => { }));
        Assert.Single(archive.Lookups);
    }

    private static QueryScope Scope() => new([Group], Sent.AddDays(-1), Sent.AddDays(1), allowContext: true);

    private static CanonicalMessage Notice() => Message("anchor", Sent,
    [
        new(0, MessageElementKind.ReplyReference, "[回复 987654]", new Dictionary<string, string> { ["native_id"] = "987654" }),
        new(1, MessageElementKind.Text, "最后一场活动，请大家预留时间。")
    ]);

    private static CanonicalMessage Card(string key, DateTimeOffset at, string group = Group, string account = "111") =>
        Message(key, at, [new(0, MessageElementKind.Unknown, "[未解析消息段]",
            new Dictionary<string, string> { ["segment_type"] = "json" })], group, account);

    private static CanonicalMessage Message(string key, DateTimeOffset at, IReadOnlyList<MessageElement> elements,
        string group = Group, string account = "111") =>
        new(MessageIdentity.CreateStableNative(group, key), group, "通知群", "333", "发布者", at, at, at,
            elements, new(account, ConversationKind.Group, group));

    private sealed class ReplyArchive(IReadOnlyList<CanonicalMessage> targets) : IAcademicReplyArchive
    {
        internal List<string> Lookups { get; } = [];
        public IReadOnlyList<CanonicalMessage> ReadAcademicReplyTargets(QueryScope scope, CanonicalMessage anchor)
        {
            Assert.True(scope.AllowContext);
            Lookups.Add(anchor.MessageId);
            return targets;
        }
    }
}
