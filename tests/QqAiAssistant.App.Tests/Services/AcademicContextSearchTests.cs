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
    public void ResultCountAndCharacterBudgetsReportTruncation()
    {
        using var fixture = new Fixture();
        var anchor = Message("anchor", "当前通知", Sent);
        fixture.Add(Enumerable.Range(0, 20).Select(index => Message("hit-" + index, Keyword,
            Sent.AddMinutes(-index - 1))).ToArray());
        var result = fixture.Search(anchor);
        Assert.Equal(16, result.Hits.Count);
        Assert.True(result.Truncated);

        using var largeFixture = new Fixture();
        largeFixture.Add(Message("too-large", Keyword + new string('字', 16_000), Sent.AddMinutes(-1)),
            Message("usable", Keyword, Sent.AddMinutes(-2)));
        var bounded = largeFixture.Search(anchor);
        Assert.Single(bounded.Hits);
        Assert.True(bounded.Truncated);
        Assert.InRange(bounded.Hits.Sum(hit => AcademicNoticeContextSelector.PlainText(hit.Message).Length), 1, 16_000);
    }

    [Fact]
    public void FourTermLimitAndSharedQueryBudgetDoNotPretendTheSearchWasExhaustive()
    {
        using var fixture = new Fixture();
        var anchor = Message("anchor", "当前通知", Sent);
        fixture.Add(Message("fifth", "第五检索词", Sent.AddHours(-1)));
        var result = fixture.Search(anchor, terms: ["第一检索词", "第二检索词", "第三检索词", "第四检索词", "第五检索词"]);
        Assert.Empty(result.Hits);
        Assert.True(result.Truncated);

        var shared = fixture.Search(anchor, includeRelated: true,
            terms: ["第一检索词", "第二检索词", "第三检索词", "第四检索词"]);
        Assert.Empty(shared.Hits);
        Assert.True(shared.Truncated);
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

    private static CanonicalMessage Message(string id, string text, DateTimeOffset at, string group = "10002",
        string account = "10001", ConversationKind kind = ConversationKind.Group)
    {
        var conversation = new ConversationRef(account, kind, group);
        return new(MessageIdentity.CreateStableNative(conversation.ScopeKey, "synthetic-search:" + id), conversation.ScopeKey,
            "存档时的群名", "10008", "合成发言人", at, at, at, [new(0, MessageElementKind.Text, text)], conversation);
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
