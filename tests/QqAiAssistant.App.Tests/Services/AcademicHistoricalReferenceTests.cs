using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicHistoricalReferenceTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 11, 14, 0, 0, TimeSpan.Zero);
    private const string Subject = "星空观测活动";
    private const string Answer = "有的有的，和之前安排一样，周六晚上在东区，周日晚上在西区。";
    private const string Saturday = "周六晚上在东区";
    private const string Standing = "星空观测活动固定安排：每周六19:00–20:30，地点：东区；每周日18:00–19:30，地点：西区。";
    private const string SaturdayHistory = "星空观测活动固定安排：每周六19:00–20:30，地点：东区";

    [Fact]
    public void ReferencedQuestionAndEarlierAnnouncementAreSelectedAcrossPublishersAndHours()
    {
        var question = Message("question", "这周还有星空观测活动吗？", Sent.AddHours(-4), "student");
        var anchor = Message("answer", Answer, Sent, "organizer", replyId: question.MessageId);
        var history = Message("standing", Standing, Sent.AddDays(-8), "prior-organizer");
        var unrelated = Message("other-event", "器材培训每周六19:00，地点：东区。", Sent.AddDays(-2));
        var otherGroup = Message("other-group", Standing, Sent.AddDays(-1), group: "other");
        var otherAccount = Message("other-account", Standing, Sent.AddDays(-1), account: "other");

        var context = AcademicNoticeContextSelector.Select(anchor, "社团群",
            [question, history, unrelated, otherGroup, otherAccount], 10_000);

        Assert.Equal(question.MessageId, Assert.Single(context, item => item.IsExplicitReplyContext).Source.MessageId);
        Assert.Equal(history.MessageId, Assert.Single(context, item => item.IsHistoricalReferenceContext).Source.MessageId);
        Assert.DoesNotContain(context, item => item.Source.MessageId == otherGroup.MessageId ||
            item.Source.MessageId == otherAccount.MessageId || item.Source.MessageId == unrelated.MessageId);
    }

    [Fact]
    public async Task CurrentWeekdayAndVenueSelectOneHistoricalSessionWithoutReusingItsDate()
    {
        var (candidate, _) = await Extract(Standing);
        Assert.Equal(Subject, candidate.Title);
        Assert.Equal(new DateOnly(2026, 11, 14), candidate.Date);
        Assert.Equal(new TimeOnly(19, 0), candidate.Time);
        Assert.Equal(new TimeOnly(20, 30), candidate.EndTime);
        Assert.Equal("东区", candidate.Location);
        Assert.False(candidate.NeedsReview);
        Assert.Equal("history", candidate.ScheduleEvidence?.Source.MessageId);
    }

    [Fact]
    public void MultipleDifferentUnquotedQuestionsDoNotBindAnAmbiguousAnswer()
    {
        var answer = Notice("answer", Answer, Sent);
        var first = Notice("first", "这周还有星空观测活动吗？", Sent.AddHours(-4));
        var second = Notice("second", "这周还有器材培训吗？", Sent.AddMinutes(-30));
        Assert.False(AcademicHistoricalReference.HasSubject(answer, Subject, [first, second]));
        Assert.False(AcademicHistoricalReference.HasSubject(answer, "器材培训", [first, second]));
        Assert.True(AcademicHistoricalReference.HasSubject(answer, Subject,
            [first with { IsExplicitReplyContext = true }, second]));
    }

    [Fact]
    public void AnExplicitReferenceToAnEarlierStandingNoticeKeepsBothEvidenceRoles()
    {
        var earlier = Message("standing", Standing, Sent.AddDays(-8));
        var anchor = Message("answer", Answer, Sent, replyId: earlier.MessageId);
        var context = Assert.Single(AcademicNoticeContextSelector.Select(anchor, "社团群", [earlier], 10_000));
        Assert.True(context.IsExplicitReplyContext);
        Assert.True(context.IsHistoricalReferenceContext);
        var answer = Notice("answer", Answer, Sent);
        Assert.True(AcademicHistoricalReference.HasSubject(answer with { Source = answer.Source with
            { GroupId = context.Source.GroupId } }, Subject, [context]));
    }

    [Theory]
    [InlineData("东区星空观测活动")]
    [InlineData("星空观测活动（东区）")]
    public async Task OnlyTheCurrentQuotedVenueMayQualifyTheQuestionSubject(string title)
    {
        var (candidate, _) = await Extract(Standing, title: title);
        Assert.Equal(title, candidate.Title);
        Assert.Equal(new TimeOnly(19, 0), candidate.Time);
        Assert.False(candidate.NeedsReview);
    }

    [Fact]
    public async Task AReplyCanKeepTheVerifiedNameAndCurrentFuzzyScheduleWithoutInventingAnOldClock()
    {
        var (candidate, _) = await Extract(null, time: null, endTime: null);
        Assert.Equal(Subject, candidate.Title);
        Assert.Equal(new DateOnly(2026, 11, 14), candidate.Date);
        Assert.Equal("东区", candidate.Location);
        Assert.Null(candidate.Time);
        Assert.Null(candidate.ScheduleEvidence);
        Assert.False(candidate.NeedsReview);
    }

    [Theory]
    [InlineData("星空观测活动11月7日19:00–20:30，地点：东区。", "19:00–20:30")]
    [InlineData("星空观测活动临时改到周六19:00–20:30，地点：东区。", "19:00–20:30")]
    [InlineData("星空观测活动每周日19:00–20:30，地点：东区。", "19:00–20:30")]
    [InlineData("星空观测活动每周六19:00–20:30，地点：西区。", "19:00–20:30")]
    [InlineData("器材培训形式和星空观测活动一样，每周六19:00–20:30，地点：东区。", "19:00–20:30")]
    [InlineData("器材培训每周六19:00–20:30，地点：东区。", "19:00–20:30")]
    public async Task DatedTemporaryOtherSessionAndOtherEventCannotSupplyTheClock(string history, string historyQuote)
    {
        var (candidate, _) = await Extract(history, historyQuote: historyQuote);
        Assert.Equal(Subject, candidate.Title);
        Assert.Equal(new DateOnly(2026, 11, 14), candidate.Date);
        Assert.Null(candidate.Time);
        Assert.Null(candidate.ScheduleEvidence);
        Assert.True(candidate.NeedsReview);
    }

    [Fact]
    public async Task ConflictingStandingTimesRemainUnresolved()
    {
        var conflicting = Notice("conflict", "星空观测活动固定安排：每周六20:00–21:30，地点：东区。", Sent.AddDays(-2))
            with { IsHistoricalReferenceContext = true };
        var (candidate, _) = await Extract(Standing, additional: [conflicting]);
        Assert.Null(candidate.Time);
        Assert.Null(candidate.ScheduleEvidence);
        Assert.True(candidate.NeedsReview);
    }

    [Theory]
    [InlineData("星空观测活动每周六19:00–20:30，地点：东区；器材培训每周日18:00–19:30，地点：西区。")]
    [InlineData("星空观测活动地点：东区；器材培训每周日18:00–19:30，地点：西区。")]
    public async Task AnotherNamedEventInTheSameHistoricalAnnouncementCannotSupplyASession(string history)
    {
        var (candidate, _) = await Extract(
            history,
            historyQuote: "18:00–19:30", time: "18:00", endTime: "19:30",
            currentEvidence: "周日晚上在西区", currentDate: "2026-11-15", dateQuote: "周日", location: "西区");
        Assert.Null(candidate.Time);
        Assert.True(candidate.NeedsReview);
    }

    [Fact]
    public async Task MorningStandingTimeCannotReplaceTheCurrentEvening()
    {
        var (candidate, _) = await Extract("星空观测活动每周六09:00–10:30，地点：东区。",
            historyQuote: "09:00–10:30", time: "09:00", endTime: "10:30");
        Assert.Null(candidate.Time);
        Assert.True(candidate.NeedsReview);
    }

    [Fact]
    public async Task CommunityEvidenceKeepsItsOwnBoundQuestionAndDoesNotBecomeOfficial()
    {
        var (candidate, request) = await Extract(Standing, community: true);
        Assert.Equal(Subject, candidate.Title);
        Assert.Equal(new TimeOnly(19, 0), candidate.Time);
        // Its origin is carried by the community source, not by a forced review.
        Assert.NotEqual(AcademicCandidate.CommunityReviewReason, candidate.ReviewReason);
        Assert.True(candidate.ScheduleEvidence?.Source.IsCommunity);
        Assert.All(request.Evidence.Skip(1), evidence => Assert.Equal("m1", evidence.AcademicContextFor));
    }

    [Fact]
    public async Task CommunityRejectsAContextFromAnotherGroupBeforeCallingTheModel()
    {
        var client = new FakeClient("[]");
        var notice = Notice("answer", Answer, Sent) with
        {
            Source = Notice("answer", Answer, Sent).Source with { IsCommunity = true },
            Context = [Notice("foreign", Standing, Sent.AddDays(-1)) with
                { Source = Notice("foreign", Standing, Sent.AddDays(-1)).Source with { GroupId = "other" } }]
        };
        await Assert.ThrowsAsync<ArgumentException>(() => new AcademicNoticeExtractor(client).ExtractCommunityAsync([notice]));
        Assert.Null(client.Request);
    }

    private static async Task<(AcademicCandidate Candidate, AiRequest Request)> Extract(string? history,
        string historyQuote = SaturdayHistory, string title = Subject, string? time = "19:00", string? endTime = "20:30",
        IReadOnlyList<AcademicNotice>? additional = null, bool community = false, string currentEvidence = Saturday,
        string currentDate = "2026-11-14", string dateQuote = "周六", string location = "东区")
    {
        var question = Notice("question", "这周还有星空观测活动吗？", Sent.AddHours(-4)) with { IsExplicitReplyContext = true };
        var context = new List<AcademicNotice> { question };
        if (history is not null) context.Add(Notice("history", history, Sent.AddDays(-8)) with { IsHistoricalReferenceContext = true });
        if (additional is not null) context.AddRange(additional);
        var notice = Notice("answer", Answer, Sent) with { Context = context };
        if (community) notice = notice with { Source = notice.Source with { IsCommunity = true } };
        var model = new
        {
            title, kind = "event", evidence = currentEvidence, change = "create", needs_review = false, location,
            date = currentDate, date_quote = dateQuote, time, time_quote = time, end_time = endTime, end_time_quote = endTime,
            schedule_source = history is null ? null : "m3", schedule_evidence = history is null ? null : historyQuote
        };
        var client = new FakeClient(JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { model } } }));
        var extractor = new AcademicNoticeExtractor(client);
        var results = community ? await extractor.ExtractCommunityAsync([notice]) : await extractor.ExtractAsync([notice]);
        return (Assert.Single(results[notice.Source.MessageId]), Assert.IsType<AiRequest>(client.Request));
    }

    private static AcademicNotice Notice(string id, string text, DateTimeOffset at) =>
        new(new(id, "group", "合成社团群", at, id + "-publisher"), text);

    private static CanonicalMessage Message(string id, string text, DateTimeOffset at, string sender = "sender",
        string group = "10002", string account = "10001", string? replyId = null)
    {
        var conversation = new ConversationRef(account == "other" ? "10005" : account,
            ConversationKind.Group, group == "other" ? "10003" : group);
        var elements = new List<MessageElement> { new(0, MessageElementKind.Text, text) };
        if (replyId is not null) elements.Add(new(1, MessageElementKind.ReplyReference, "[回复]",
            new Dictionary<string, string> { ["message_id"] = replyId }));
        return new(MessageIdentity.CreateStableNative(conversation.ScopeKey, "synthetic:" + id), conversation.ScopeKey,
            "合成社团群", sender, sender, at, at, at, elements, conversation);
    }

    private sealed class FakeClient(string answer) : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop"));
        }
    }
}
