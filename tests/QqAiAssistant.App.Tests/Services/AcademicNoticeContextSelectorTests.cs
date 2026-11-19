using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicNoticeContextSelectorTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 8, 4, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ExactReplyMayComeFromAnotherPublisherButNeverFromAnotherGroupOrAccount()
    {
        var anchor = Message("anchor", "线代实验报告稍后发出", Sent);
        var reply = Message("reply", "周五22:00前提交。", Sent.AddMinutes(3), "10009", replyId: anchor.MessageId);
        var otherGroup = Message("other-group", "这是另一个群的截止时间", Sent.AddMinutes(1),
            group: "10003", replyId: anchor.MessageId);
        var otherAccount = Message("other-account", "这是另一个账号的通知", Sent.AddMinutes(1),
            account: "10005", replyId: anchor.MessageId);
        var privateChat = Message("private", "这是私聊消息", Sent.AddMinutes(1),
            kind: ConversationKind.Private, replyId: anchor.MessageId);

        var context = Assert.Single(AcademicNoticeContextSelector.Select(anchor, "学业群",
            [anchor, otherGroup, otherAccount, privateChat, reply, reply], 10_000));
        Assert.Equal(reply.MessageId, context.Source.MessageId);
        Assert.Equal(anchor.GroupId, context.Source.GroupId);
        Assert.Equal(reply.ServerTimestampUtc, context.Source.SentAtUtc);
        Assert.True(context.IsExplicitReplyContext);
        Assert.Equal("周五22:00前提交。", context.Text);
        Assert.DoesNotContain("不会发送的链接", context.Text);
    }

    [Fact]
    public void SamePublisherContinuationLinksOnlyItsClosestNamedNotice()
    {
        var algebra = Message("algebra", "线代实验报告请准备。", Sent);
        var physics = Message("physics", "物理实验报告请准备。", Sent.AddSeconds(35));
        var date = Message("date", "截止时间：周五22:00。", Sent.AddSeconds(70));
        var stranger = Message("stranger", "截止时间：周六09:00。", Sent.AddSeconds(71), sender: "10009");

        Assert.Empty(AcademicNoticeContextSelector.Select(algebra, "学业群", [physics, date, stranger], 10_000));
        var later = Assert.Single(AcademicNoticeContextSelector.Select(physics, "学业群", [algebra, date, stranger], 10_000));
        Assert.Equal(date.MessageId, later.Source.MessageId);
        Assert.False(later.IsExplicitReplyContext);
        Assert.False(later.IsBackgroundOnlyContext);
        var earlier = Assert.Single(AcademicNoticeContextSelector.Select(date, "学业群", [algebra, physics, stranger], 10_000));
        Assert.Equal(physics.MessageId, earlier.Source.MessageId);
        Assert.False(earlier.IsBackgroundOnlyContext);
    }

    [Fact]
    public void WebSharesBindOnlyToTheirOwnExplicitNoticeAndKeepTheSharingMessage()
    {
        const string group = "合成通知群";
        var anchor = Message("anchor", "博物馆夜游请自愿报名，详情参考推送。", Sent);
        var first = MaterialMessage("details", Sent.AddSeconds(16), "https://example.com/night-tour");
        var otherPublisher = MaterialMessage("different-sender", Sent.AddSeconds(20), "https://example.com/other", sender: "10009");
        var second = MaterialMessage("form", Sent.AddSeconds(29), "https://example.com/form");
        var nextNotice = Message("next", "这周排练调整", Sent.AddSeconds(30));
        var excluded = MaterialMessage("later", Sent.AddSeconds(40), "https://example.com/rehearsal");
        var crossAccount = MaterialMessage("other-account", Sent.AddSeconds(25), "https://example.com/secret", account: "10003");

        var context = AcademicNoticeContextSelector.Select(anchor, group,
            [first, otherPublisher, second, nextNotice, excluded, crossAccount], 10_000);
        var materials = context.Where(item => item.LinkedMaterialAnchorId == anchor.MessageId).ToArray();
        Assert.Equal(new[] { first.MessageId, second.MessageId }, materials.Select(item => item.Source.MessageId));
        Assert.Equal(new[] { "https://example.com/night-tour", "https://example.com/form" }, materials.SelectMany(item => item.LinkedUrls));
        Assert.All(materials, item => Assert.False(item.IsBackgroundOnlyContext));

        var withoutReference = Message("general", "博物馆夜游请自愿报名。", Sent);
        Assert.DoesNotContain(AcademicNoticeContextSelector.Select(withoutReference, group, [first, second], 10_000),
            item => item.LinkedMaterialAnchorId is not null);
    }

    [Fact]
    public void OnlyBoundUnparsedShareCardsCanBeRequestedAgain()
    {
        var anchor = Message("anchor", "自然观察志愿活动，详见海报。", Sent);
        var first = MaterialMessage("old-card", Sent.AddSeconds(12));
        var bystander = MaterialMessage("someone-else", Sent.AddSeconds(13), sender: "10009");
        var boundary = Message("subsequent", "还有另一条安排", Sent.AddSeconds(20));
        var excluded = MaterialMessage("too-late", Sent.AddSeconds(21));

        var selected = AcademicNoticeContextSelector.UnparsedMaterialCarriers(anchor, "合成通知群",
            [first, bystander, boundary, excluded]);
        Assert.Same(first, Assert.Single(selected));
    }

    [Fact]
    public void MatchingNamedSubjectIsAllowedButGenericCourseNumberAndBudgetsDoNotWiden()
    {
        var anchor = Message("anchor", "线代第4次作业已布置。", Sent);
        var same = Message("same", "线代第4次作业，截止时间是周五22:00。", Sent.AddMinutes(5));
        var other = Message("other", "物理第4次作业，截止时间是周五12:00。", Sent.AddSeconds(30));
        var old = Message("old", "线代第4次作业，截止时间是周六。", Sent.AddMinutes(-20));
        var repeatedGeneric = Message("generic", "第4次作业，截止时间是明天。", Sent.AddSeconds(50));

        Assert.Empty(AcademicNoticeContextSelector.Select(anchor, "学业群", [same], availableCharacters: 5));
        var selected = AcademicNoticeContextSelector.Select(anchor, "学业群", [old, same, other, repeatedGeneric], 10_000);
        var context = Assert.Single(selected);
        Assert.Equal(same.MessageId, context.Source.MessageId);
        Assert.False(context.IsBackgroundOnlyContext);
    }

    [Fact]
    public void ActionPrefixesDoNotHideTheTopicAndAssignmentNumbersStayDistinct()
    {
        var anchor = Message("anchor", "请完成线代作业4。", Sent);
        var same = Message("same", "线代作业4截止时间是周五。", Sent.AddMinutes(5));
        var different = Message("different", "线代作业40截止时间是明天。", Sent.AddMinutes(4));
        var context = Assert.Single(AcademicNoticeContextSelector.Select(anchor, "学业群", [same, different], 10_000));
        Assert.Equal(same.MessageId, context.Source.MessageId);
    }

    [Fact]
    public void AFragmentCanUseNearbyBackgroundWithoutPullingInTheWholeDay()
    {
        var anchor = Message("anchor", "写没用AI的再去第五章做一下内部链接", Sent);
        var directions = Message("directions", "这次在悦读平台交第五章的练习。", Sent.AddHours(-12));
        var nearby = Message("nearby", "两种方式任选其一。", Sent.AddSeconds(-10), sender: "10009");
        var tomorrow = Message("later", "稍后补充。", Sent.AddSeconds(10), sender: "10009");
        var outside = Message("outside", "昨天讨论的安排。", Sent.AddHours(-25));
        var anotherGroup = Message("another-group", "同样的练习。", Sent.AddSeconds(-5), group: "10003");
        var anotherAccount = Message("another-account", "同样的练习。", Sent.AddSeconds(-6), account: "10005");

        var selected = AcademicNoticeContextSelector.Select(anchor, "学业群",
            [nearby, outside, tomorrow, anotherGroup, directions, anotherAccount, nearby], 10_000);

        Assert.Equal(nearby.MessageId, Assert.Single(selected).Source.MessageId);
        Assert.All(selected, item =>
        {
            Assert.True(item.IsBackgroundOnlyContext);
            Assert.False(item.IsExplicitReplyContext);
            Assert.DoesNotContain("不会发送的链接", item.Text);
        });
    }

    [Fact]
    public void ExplicitReplyAndVerifiedTopicWinBeforeCloserBackgroundUnderTheCharacterBudget()
    {
        var earlier = Message("reference", "这是原通知。", Sent.AddDays(-2), sender: "10009");
        var anchor = Message("anchor", "请准备线代作业4。", Sent, replyId: earlier.MessageId);
        var topic = Message("topic", "线代作业4截止时间是周五。", Sent.AddMinutes(5));
        var noise = Message("noise", "旁边一句闲聊。", Sent.AddSeconds(-1), sender: "10009");

        var selected = AcademicNoticeContextSelector.Select(anchor, "学业群", [topic, noise, earlier],
            AcademicNoticeContextSelector.PlainText(earlier).Length + AcademicNoticeContextSelector.PlainText(topic).Length);

        Assert.Equal(new[] { earlier.MessageId, topic.MessageId }, selected.Select(item => item.Source.MessageId));
        Assert.True(selected[0].IsExplicitReplyContext);
        Assert.All(selected, item => Assert.False(item.IsBackgroundOnlyContext));
    }

    [Fact]
    public void BackgroundContextKeepsOnlyTwoNearestEntries()
    {
        var anchor = Message("anchor", "去第五章看看。", Sent);
        var previous = Enumerable.Range(1, AcademicNoticeContextSelector.MaximumPerNotice + 6)
            .Select(offset => Message($"previous-{offset}", "附近消息。", Sent.AddSeconds(-offset), sender: "10009")).ToArray();

        var selected = AcademicNoticeContextSelector.Select(anchor, "学业群", previous, 10_000);

        Assert.Equal(previous.Take(AcademicNoticeContextSelector.MaximumBackgroundPerNotice).Reverse().Select(item => item.MessageId),
            selected.Select(item => item.Source.MessageId));
        Assert.All(selected, item => Assert.True(item.IsBackgroundOnlyContext));
    }

    [Fact]
    public void ACompleteNoticeUsesLinkedEvidenceWithoutFillingItsContextWithChatter()
    {
        var anchor = Message("anchor", "线代答疑讲座周五14:00开始，新教107。", Sent);
        var chatter = Message("noise", "明天下雨吗？", Sent.AddMinutes(-1), sender: "10009");
        var linked = Message("linked", "线代答疑讲座14:00–15:00。", Sent.AddMinutes(1));
        Assert.Empty(AcademicNoticeContextSelector.Select(anchor, "学业群", [chatter], 10_000));
        Assert.Equal(linked.MessageId, Assert.Single(AcademicNoticeContextSelector.Select(anchor,
            "学业群", [chatter, linked], 10_000)).Source.MessageId);
        Assert.Equal(TimeSpan.FromMinutes(15), AcademicNoticeContextSelector.InitialLookback(anchor.VisibleText));
    }

    [Fact]
    public void AShortAnswerPrefersEarlierQuestionsOverNearbyChatterWithoutProvingTheLink()
    {
        var anchor = Message("answer", "没有，下周出", Sent);
        var first = Message("first", "考试成绩什么时候出呢", Sent.AddHours(-2), sender: "10009");
        var second = Message("second", "信物出成绩了吗", Sent.AddHours(-1), sender: "10010");
        var chatter = Enumerable.Range(1, 12)
            .Select(offset => Message($"noise-{offset}", "收到", Sent.AddSeconds(-offset))).ToArray();
        var context = AcademicNoticeContextSelector.Select(anchor, "学业群", [first, second, .. chatter], 10_000);

        Assert.Equal(new[] { first.MessageId, second.MessageId }, context.Select(item => item.Source.MessageId));
        Assert.All(context, item =>
        {
            Assert.True(item.IsBackgroundOnlyContext);
            Assert.False(item.IsExplicitReplyContext);
        });
        Assert.Equal(TimeSpan.FromHours(24), AcademicNoticeContextSelector.InitialLookback(anchor.VisibleText));
    }

    [Fact]
    public void ArchivedContextUsesNearestRowsWithinTheAuthorizedGroupAndTime()
    {
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-context-test-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount("10001");
            var anchor = Message("anchor", "线代考试等候后续通知", Sent);
            var nearestEarlier = Message("previous", "线代考试预告", Sent.AddSeconds(-10));
            var nearestLater = Message("following", "线代考试周五举行", Sent.AddSeconds(10));
            var older = Message("older", "线代考试旧信息", Sent.AddMinutes(-2));
            var excludedGroup = Message("foreign-group", "线代考试外群信息", Sent.AddSeconds(1), group: "10003");
            archive.Ingest([Envelope(older), Envelope(nearestEarlier), Envelope(anchor), Envelope(excludedGroup), Envelope(nearestLater)]);
            var scope = new QueryScope([anchor.GroupId], Sent.AddMinutes(-1), Sent.AddMinutes(1), allowContext: true);
            var noContext = new QueryScope([anchor.GroupId], Sent.AddMinutes(-1), Sent.AddMinutes(1));

            Assert.Equal(new[] { nearestEarlier.MessageId, nearestLater.MessageId },
                archive.ReadAcademicNeighbors("10001", scope, anchor, 1, default).Select(item => item.MessageId));
            Assert.Equal(nearestEarlier.MessageId, archive.ReadAcademicContextReply("10001", scope, nearestEarlier.MessageId)?.MessageId);
            Assert.Null(archive.ReadAcademicContextReply("10001", scope, excludedGroup.MessageId));
            Assert.Null(archive.ReadAcademicContextReply("10001", scope, older.MessageId));
            Assert.Throws<ArgumentException>(() => archive.ReadAcademicContextReply("10001", noContext, nearestEarlier.MessageId));
            Assert.Throws<InvalidOperationException>(() => archive.ReadAcademicNeighbors("10005", scope, anchor, 1, default));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }

    private static SourceMessageEnvelope Envelope(CanonicalMessage message)
    {
        var sent = message.ServerTimestampUtc;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message.MessageId))).ToLowerInvariant();
        return new(message, new MessageObservation("context-observation-" + message.MessageId, message.MessageId,
            MessageSourceType.NapCatRealtime, "synthetic-academic-context", message.MessageId, hash, "synthetic/v1", "synthetic/1",
            new(sent.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], sent));
    }

    private static CanonicalMessage Message(string id, string text, DateTimeOffset at, string sender = "10008",
        string group = "10002", string account = "10001", ConversationKind kind = ConversationKind.Group,
        string? replyId = null)
    {
        var conversation = new ConversationRef(account, kind, group);
        var elements = new List<MessageElement> { new(0, MessageElementKind.Text, text) };
        if (replyId is not null)
            elements.Add(new(elements.Count, MessageElementKind.ReplyReference, "[回复]",
                new Dictionary<string, string> { ["message_id"] = replyId }));
        elements.Add(new(elements.Count, MessageElementKind.Link, "不会发送的链接"));
        return new(MessageIdentity.CreateStableNative(conversation.ScopeKey, "synthetic:" + id),
            conversation.ScopeKey, "合成群", sender, "合成发布者", at, at, at, elements, conversation);
    }

    private static CanonicalMessage MaterialMessage(string id, DateTimeOffset at, string? url = null,
        string sender = "10008", string account = "10001")
    {
        var conversation = new ConversationRef(account, ConversationKind.Group, "10002");
        var element = url is not null
            ? new MessageElement(0, MessageElementKind.Link, url, new Dictionary<string, string> { ["url"] = url })
            : new MessageElement(0, MessageElementKind.Unknown, "[未解析消息段]",
                new Dictionary<string, string> { ["segment_type"] = "json" });
        return new(MessageIdentity.CreateStableNative(conversation.ScopeKey, "synthetic:" + id),
            conversation.ScopeKey, "合成群", sender, "合成发布者", at, at, at, [element], conversation);
    }
}
