using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicContextSearchTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 12, 2, 0, 0, TimeSpan.Zero);
    private const string Keyword = "星空观测活动";
    private static readonly AcademicDrawerGroup[] Allowed = [new("10002", "当前学业群"), new("10003", "已授权社团群")];
    private static readonly HashSet<string> Community = new(StringComparer.Ordinal) { "10003" };

    [Fact]
    public void RelatedSearchKeepsSameGroupFirstAndPreservesEachRealSource()
    {
        using var fixture = new Fixture();
        var anchor = Message("anchor", Keyword, Sent);
        var same = Message("same", Keyword + "常规安排", Sent.AddDays(-40));
        var related = Message("related", Keyword + "近期公告", Sent.AddHours(-1), group: "10003");
        var hidden = Message("hidden", Keyword, Sent.AddHours(-2), group: "10004");
        var privateMessage = Message("private", Keyword, Sent.AddHours(-3), group: "10006", kind: ConversationKind.Private);
        fixture.Add(anchor, same, related, hidden, privateMessage);
        var allowed = Allowed.Append(new(privateMessage.GroupId, "不得读取的私聊")).ToArray();

        var result = fixture.Session.SearchAcademicContext("10001", anchor, allowed, Community, [Keyword],
            Sent.AddDays(-90), Sent.AddDays(1), true, default);

        Assert.Equal(new[] { same.MessageId, related.MessageId }, result.Hits.Select(hit => hit.Message.MessageId));
        Assert.False(result.Truncated);
        Assert.False(result.Hits[0].Source.IsCommunity);
        Assert.True(result.Hits[1].Source.IsCommunity);
        Assert.Equal("已授权社团群", result.Hits[1].Source.GroupName);
        Assert.All(result.Hits, hit =>
        {
            Assert.Equal(hit.Message.MessageId, hit.Source.MessageId);
            Assert.Equal(hit.Message.GroupId, hit.Source.GroupId);
            Assert.Equal(hit.Message.ServerTimestampUtc, hit.Source.SentAtUtc);
        });
        var sameOnly = fixture.Search(anchor, includeRelated: false);
        Assert.Equal(same.MessageId, Assert.Single(sameOnly.Hits).Message.MessageId);
    }

    [Fact]
    public void SixtyDayCapAndAuthorizedStartAreInclusiveAndFutureMessagesStayOutside()
    {
        using var fixture = new Fixture();
        var anchor = Message("anchor", Keyword, Sent);
        var boundary = Message("boundary", Keyword, Sent.AddDays(-60));
        var near = Message("near", Keyword, Sent.AddDays(-5));
        fixture.Add(anchor, boundary, near,
            Message("too-old", Keyword, Sent.AddDays(-60).AddTicks(-1)),
            Message("future", Keyword, Sent.AddTicks(1)));

        Assert.Equal(new[] { near.MessageId, boundary.MessageId }, fixture.Search(anchor).Hits.Select(hit => hit.Message.MessageId));
        var narrower = fixture.Session.SearchAcademicContext("10001", anchor, Allowed, Community, [Keyword],
            near.ServerTimestampUtc, Sent.AddDays(1), false, default);
        Assert.Equal(near.MessageId, Assert.Single(narrower.Hits).Message.MessageId);
        Assert.Empty(fixture.Session.SearchAcademicContext("10001", anchor, Allowed, Community, [Keyword],
            Sent.AddDays(-1), Sent, true, default).Hits);
    }

    [Fact]
    public void WindowsReturnNearbyHistoryBeforeOlderHistoryAndDeduplicateOverlappingTerms()
    {
        using var fixture = new Fixture();
        var anchor = Message("anchor", "当前通知", Sent);
        var nearby = Message("nearby", Keyword + "与合成课程", Sent.AddHours(-2));
        var middle = Message("middle", Keyword, Sent.AddDays(-8));
        var old = Message("old", Keyword, Sent.AddDays(-35));
        fixture.Add(old, middle, nearby, anchor);

        var result = fixture.Search(anchor, terms: [Keyword, "合成课程"]);
        Assert.Equal(new[] { nearby.MessageId, middle.MessageId, old.MessageId }, result.Hits.Select(hit => hit.Message.MessageId));
        Assert.False(result.Truncated);
    }

    [Fact]
    public void HiddenAnchorPrivateAnchorAndWrongAccountCannotReadAnyContext()
    {
        using var fixture = new Fixture();
        var anchor = Message("anchor", Keyword, Sent);
        fixture.Add(Message("hit", Keyword, Sent.AddHours(-1)));

        Assert.Empty(fixture.Session.SearchAcademicContext("10001", anchor, [Allowed[1]], Community, [Keyword],
            Sent.AddDays(-60), Sent.AddDays(1), true, default).Hits);
        Assert.Empty(fixture.Session.SearchAcademicContext("10009", anchor, Allowed, Community, [Keyword],
            Sent.AddDays(-60), Sent.AddDays(1), true, default).Hits);
        Assert.Empty(fixture.Search(Message("foreign-anchor", Keyword, Sent, account: "10009")).Hits);
        Assert.Empty(fixture.Search(Message("private-anchor", Keyword, Sent, kind: ConversationKind.Private)).Hits);
    }

    [Fact]
    public void ModelSelectedResultCountAndRequestCharacterBudgetsReportTruncation()
    {
        using var fixture = new Fixture();
        var anchor = Message("anchor", "当前通知", Sent);
        var matches = Enumerable.Range(0, 42).Select(index => Message("hit-" + index, Keyword,
            Sent.AddMinutes(-index - 1))).ToArray();
        fixture.Add(matches);
        Assert.Equal(matches.Take(16).Select(message => message.MessageId),
            fixture.Search(anchor).Hits.Select(hit => hit.Source.MessageId));
        var result = fixture.Session.SearchAcademicContext("10001", anchor, Allowed, Community, [Keyword],
            Sent.AddDays(-2), Sent.AddDays(1), false, default, maximumHits: 39);
        Assert.Equal(matches.Take(39).Select(message => message.MessageId), result.Hits.Select(hit => hit.Source.MessageId));
        Assert.True(result.Truncated);

        using var largeFixture = new Fixture();
        largeFixture.Add(Message("first", Keyword + new string('字', 60_000), Sent.AddMinutes(-1)),
            Message("second", Keyword + new string('字', 60_000), Sent.AddMinutes(-2)),
            Message("third", Keyword + new string('字', 60_000), Sent.AddMinutes(-3)),
            Message("usable", Keyword, Sent.AddMinutes(-4)));
        var bounded = largeFixture.Search(anchor);
        Assert.Equal(3, bounded.Hits.Count);
        Assert.True(bounded.Truncated);
        Assert.InRange(bounded.Hits.Sum(hit => AcademicNoticeContextSelector.PlainText(hit.Message).Length), 120_000,
            AcademicNoticeExtractor.MaximumBatchCharacters);
    }

    [Fact]
    public void KeywordSearchResumesWithinATimestampAfterAnEntirePageOfFileOnlyMatches()
    {
        using var fixture = new Fixture();
        var anchor = Message("anchor", "当前通知", Sent);
        var at = Sent.AddMinutes(-1);
        var ids = Enumerable.Range(0, 34).Select(index => $"same-time-{index}")
            .OrderBy(id => Message(id, Keyword, at).MessageId, StringComparer.Ordinal).ToArray();
        var hit = Message(ids[^1], "已上传报名表", at);
        fixture.Add([..ids.SkipLast(1).Select(id => Message(id, "资料", at, fileName: "报名表.pdf")), hit]);

        var result = fixture.Search(anchor, terms: ["报名表"]);

        Assert.Equal(hit.MessageId, Assert.Single(result.Hits).Source.MessageId);
        Assert.False(result.Truncated);
    }

    [Fact]
    public void FileNameMatchDoesNotHideAValidBodyMatchInEitherTermOrder()
    {
        using var fixture = new Fixture();
        var anchor = Message("anchor", "当前通知", Sent);
        var hit = Message("mixed", Keyword, Sent.AddMinutes(-1), fileName: "报名表.pdf");
        fixture.Add(hit);

        Assert.Empty(fixture.Search(anchor, terms: ["报名表"]).Hits);
        Assert.Equal(hit.MessageId, Assert.Single(fixture.Search(anchor, terms: ["报名表", Keyword]).Hits).Source.MessageId);
        Assert.Equal(hit.MessageId, Assert.Single(fixture.Search(anchor, terms: [Keyword, "报名表"]).Hits).Source.MessageId);
    }

    [Fact]
    public void TheLaterTermsReachEarlierAndRelatedHistoryWhenTheRequestHasCapacity()
    {
        using var fixture = new Fixture();
        var anchor = Message("anchor", "当前通知", Sent);
        var fifth = Message("fifth", "第五检索词", Sent.AddDays(-8));
        var sixth = Message("sixth", "第六检索词", Sent.AddDays(-30), group: "10003");
        fixture.Add(fifth, sixth);
        var result = fixture.Search(anchor, terms: ["第一检索词", "第二检索词", "第三检索词", "第四检索词", "第五检索词"]);
        Assert.Equal(fifth.MessageId, Assert.Single(result.Hits).Message.MessageId);
        Assert.False(result.Truncated);

        var shared = fixture.Search(anchor, includeRelated: true,
            terms: ["第一检索词", "第二检索词", "第三检索词", "第四检索词", "第五检索词", "第六检索词"]);
        Assert.Equal(new[] { fifth.MessageId, sixth.MessageId }, shared.Hits.Select(hit => hit.Message.MessageId));
        Assert.False(shared.Truncated);
    }

    [Fact]
    public void KeywordSearchIsLiteralAndCancellationStopsBeforeAnyRead()
    {
        using var fixture = new Fixture();
        var anchor = Message("anchor", "当前通知", Sent);
        var literal = Message("literal", "字段示例 ' OR 1=1 --", Sent.AddHours(-1));
        fixture.Add(literal, Message("decoy", "不能匹配的无关消息", Sent.AddHours(-2)));
        Assert.Equal(literal.MessageId, Assert.Single(fixture.Search(anchor, terms: ["' OR 1=1 --"]).Hits).Message.MessageId);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => fixture.Session.SearchAcademicContext("10001", anchor,
            Allowed, Community, [Keyword], Sent.AddDays(-60), Sent.AddDays(1), true, cancelled.Token));
    }

    [Fact]
    public void KeywordLookupFindsPreviouslyUnseenHitsBeyondItsFirstDatabasePage()
    {
        using var fixture = new Fixture();
        var anchor = Message("anchor", "当前事项", Sent);
        var matches = Enumerable.Range(1, 40)
            .Select(i => Message($"match-{i}", Keyword, Sent.AddMinutes(-i))).ToArray();
        var hidden = Message("hidden", Keyword, Sent.AddMinutes(-35), group: "10004");
        fixture.Add([anchor, ..matches, hidden]);
        var known = matches.Take(32).Select(message => message.MessageId).ToHashSet(StringComparer.Ordinal);

        var result = fixture.Session.SearchAcademicContext("10001", anchor, Allowed, Community, [Keyword],
            Sent.AddDays(-2), Sent.AddDays(1), true, default, excludedMessageIds: known);

        Assert.Equal(matches.Skip(32).Select(message => message.MessageId), result.Hits.Select(hit => hit.Source.MessageId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectionalLookupPassesDenseReadHistoryAndResumesWithinATimestamp(bool later)
    {
        using var fixture = new Fixture();
        var anchor = Message("anchor", "已经安排好了", Sent);
        var at = later ? Sent.AddSeconds(1) : Sent.AddSeconds(-1);
        var messages = Enumerable.Range(0, 156)
            .Select(i => Message($"row-{i}", $"其他同学的第{i}条消息", at, sender: "10009"))
            .OrderBy(message => message.MessageId, StringComparer.Ordinal).ToArray();
        if (!later) Array.Reverse(messages);
        var outside = Message("outside", "范围以外", later ? Sent.AddHours(2) : Sent.AddHours(-2));
        var foreign = Message("other-group", "同一时刻的其他群消息", at, group: "10004");
        fixture.Add([anchor, ..messages, outside, foreign]);
        var known = messages.Take(145).Select(message => message.MessageId).ToHashSet(StringComparer.Ordinal);
        var first = fixture.Session.ReadAcademicLookupWindow("10001", anchor, Sent.AddHours(-1), Sent.AddHours(1),
            later, 5, default, excludedMessageIds: known);
        Assert.Equal(messages.Skip(145).Take(5).Select(message => message.MessageId), first.Select(message => message.MessageId));

        var next = fixture.Session.ReadAcademicLookupWindow("10001", anchor, Sent.AddHours(-1), Sent.AddHours(1),
            later, 8, default, resumeAfter: first[^1]);
        Assert.Equal(messages.Skip(150).Select(message => message.MessageId), next.Select(message => message.MessageId));
        Assert.Empty(fixture.Session.ReadAcademicLookupWindow("10002", anchor, Sent.AddHours(-1), Sent.AddHours(1),
            later, 5, default));
        Assert.Empty(fixture.Session.ReadAcademicLookupWindow("10001", anchor, Sent.AddHours(-1), Sent.AddHours(1),
            later, 5, default, resumeAfter: foreign));
        Assert.Empty(fixture.Session.ReadAcademicLookupWindow("10001", anchor, Sent.AddHours(-1), Sent.AddHours(1),
            later, 5, default, resumeAfter: outside));
    }

    private static CanonicalMessage Message(string id, string text, DateTimeOffset at, string group = "10002",
        string account = "10001", ConversationKind kind = ConversationKind.Group, string sender = "10008", string? fileName = null)
    {
        var conversation = new ConversationRef(account, kind, group);
        var elements = new List<MessageElement> { new(0, MessageElementKind.Text, text) };
        if (fileName is not null) elements.Add(new(1, MessageElementKind.File, $"[文件 {fileName}]"));
        return new(MessageIdentity.CreateStableNative(conversation.ScopeKey, "synthetic-search:" + id), conversation.ScopeKey,
            "存档时的群名", sender, "合成发言人", at, at, at, elements, conversation);
    }

    private static SourceMessageEnvelope Envelope(CanonicalMessage message)
    {
        var sent = message.ServerTimestampUtc;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message.MessageId))).ToLowerInvariant();
        return new(message, new MessageObservation("search-observation-" + message.MessageId, message.MessageId,
            MessageSourceType.NapCatRealtime, "synthetic-search", message.MessageId, hash, "synthetic/v1", "synthetic/1",
            new(sent.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7), [], sent));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-context-search-" + Guid.NewGuid().ToString("N") + ".db");
        private readonly EncryptedMessageArchive _archive;
        internal LiveDesktopSession Session { get; }
        internal Fixture()
        {
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            // Exercise the real reader with synthetic encrypted data, without starting QQ, pipes or background workers.
            Session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Session, _archive);
        }
        internal void Add(params CanonicalMessage[] messages) => _archive.Ingest(messages.Select(Envelope).ToArray());
        internal AcademicContextSearchResult Search(CanonicalMessage anchor, bool includeRelated = false, IReadOnlyList<string>? terms = null) =>
            Session.SearchAcademicContext("10001", anchor, Allowed, Community, terms ?? [Keyword],
                Sent.AddDays(-90), Sent.AddDays(1), includeRelated, default);
        public void Dispose()
        {
            _archive.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
