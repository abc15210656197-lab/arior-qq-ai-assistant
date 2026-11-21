using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicRegistrationSessionExtractionTests
{
    [Fact]
    public async Task UnknownSessionSourcePreservesModelFieldsButDisplaysOnlyTheRealSignupNotice()
    {
        var proposed = FirstSession("09:10", "10:05") with { SourceOverride = "m999" };
        var candidate = await ExtractCandidateAsync(Article, proposed, SecondSession());

        Assert.True(IsVerifiedSecondSession(Assert.Single(candidate.Registration!.GetSessions())));
        var pending = Assert.Single(candidate.ScheduleProposals ?? []);
        Assert.True(pending.IsRegistrationSession);
        Assert.Equal(proposed.Title, pending.Title);
        Assert.Equal(new DateOnly(2026, 9, 15), pending.Date);
        Assert.Equal(new TimeOnly(9, 10), pending.Time);
        Assert.Equal(new TimeOnly(10, 5), pending.EndTime);
        Assert.Equal(proposed.Location, pending.Location);
        Assert.Equal(NoticeText, pending.Evidence.Quote);
        Assert.Null(pending.Evidence.LinkedMaterial);
        Assert.Contains("场次来源无法核对", pending.Reason);
    }

    [Fact]
    public async Task ADateThatCannotBePlacedOnTheCalendarDoesNotDropTheProposedSession()
    {
        var proposed = FirstSession("09:10", "10:05") with { Date = "下周末" };
        var candidate = await ExtractCandidateAsync(Article, proposed);

        Assert.Empty(candidate.Registration!.GetSessions());
        var pending = Assert.Single(candidate.ScheduleProposals ?? []);
        Assert.Null(pending.Date);
        Assert.Equal(proposed.Title, pending.Title);
        Assert.Equal(new TimeOnly(9, 10), pending.Time);
        Assert.Equal(new TimeOnly(10, 5), pending.EndTime);
        Assert.Equal(proposed.Location, pending.Location);
        Assert.Contains("下周末", pending.Reason);
    }

    [Fact]
    public async Task GroundedActivityTitleWithAWeekdayAndPunctuationStillShowsItsSessions()
    {
        const string activity = "周末公开课：" + Series;
        var candidate = await ExtractCandidateAsync(activity + "，" + NoticeText, activity, Article, [SecondSession()]);

        Assert.Equal(activity, candidate.Registration!.ActivityTitle);
        Assert.True(IsVerifiedSecondSession(Assert.Single(candidate.Registration.GetSessions())));
        Assert.Empty(candidate.ScheduleProposals ?? []);
    }

    [Fact]
    public async Task AnUnverifiedLinkBetweenTheModelActivityAndNoticeDoesNotDiscardItsSessions()
    {
        const string activity = "模型给出的另一项活动名";
        var proposed = SecondSession();
        var candidate = await ExtractCandidateAsync(NoticeText, activity, Article, [proposed]);

        Assert.Equal(activity, candidate.Registration!.ActivityTitle);
        Assert.Empty(candidate.Registration.GetSessions());
        AssertPendingSession(proposed, Assert.Single(candidate.ScheduleProposals ?? []));
    }

    [Theory]
    [InlineData("09:10", "10:05", "东岭楼308")]
    [InlineData("09:10", "15:15", "西园楼206")]
    public async Task UnverifiedRoomOrIntervalIsKeptForReviewWithTheOriginalModelFields(
        string start, string end, string room)
    {
        var proposed = FirstSession(start, end) with { Location = room };
        var candidate = await ExtractCandidateAsync(Article, proposed, SecondSession());

        var sessions = Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions();
        Assert.True(IsVerifiedSecondSession(Assert.Single(sessions)));
        var pending = Assert.Single(candidate.ScheduleProposals ?? []);
        AssertPendingSession(proposed, pending);
    }

    [Fact]
    public async Task LineWrappingOfAnOtherwiseIdenticalHeadingNeedsNoAdditionalDecision()
    {
        var proposed = FirstSession("09:10", "10:05");
        var candidate = await ExtractCandidateAsync(Article, proposed);

        Assert.Contains(Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions(),
            IsFirstAt(9, 10, 10, 5));
        Assert.Empty(candidate.ScheduleProposals ?? []);
    }

    [Fact]
    public async Task ShortenedModelTitleAndItsFullSourceHeadingAreLeftForReview()
    {
        var proposed = FirstSession("09:10", "10:05") with { Title = "听见城市" };
        var candidate = await ExtractCandidateAsync(Article, proposed);

        Assert.Empty(Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions());
        var pending = Assert.Single(candidate.ScheduleProposals ?? []);
        AssertPendingSession(proposed, pending);
    }

    [Fact]
    public async Task CitingTheNextTitleInsideAnIntroductionDoesNotGiveItTheCurrentSectionsTime()
    {
        var article = Article.Replace("讲者：杨林\n",
            "讲者：杨林\n这一讲将引用《" + SecondTitle + "》的部分观察手记。\n", StringComparison.Ordinal);
        var proposed = FirstSession("09:10", "10:05") with { Title = SecondTitle, TitleQuote = SecondTitle };
        var candidate = await ExtractCandidateAsync(article, proposed, SecondSession());

        Assert.True(IsVerifiedSecondSession(Assert.Single(
            Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions())));
        AssertPendingSession(proposed, Assert.Single(candidate.ScheduleProposals ?? []));
    }

    [Fact]
    public async Task ProvenSessionCanStartBeforeARollingSignupCloses()
    {
        const string times = "时间：9月11日16:10–17:30\n地点：东岭楼308";
        const string article = Series + "\n报名期间滚动开课，各场可提前或现场报名。\n\n" + SecondTitle + "\n" + times;
        var proposed = SecondSession() with { Date = "2026-09-11", DateQuote = "9月11日", Evidence = times };
        var candidate = await ExtractCandidateAsync(article, proposed);

        var session = Assert.Single(Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions());
        Assert.Equal(SecondTitle, session.Title);
        Assert.Equal(new DateOnly(2026, 9, 11), session.Date);
        Assert.Equal(new TimeOnly(16, 10), session.Time);
        Assert.Equal(new TimeOnly(17, 30), session.EndTime);
        Assert.Equal("东岭楼308", session.Location);
        Assert.Equal(new DateOnly(2026, 9, 12), candidate.Date);
        Assert.Empty(candidate.ScheduleProposals ?? []);
    }

    private static void AssertPendingSession(Proposal proposed, AcademicScheduleProposal pending)
    {
        Assert.True(pending.IsRegistrationSession);
        Assert.Equal(proposed.Title, pending.Title);
        Assert.Equal(DateOnly.ParseExact(proposed.Date, "yyyy-MM-dd"), pending.Date);
        Assert.Equal(TimeOnly.ParseExact(proposed.Time, "HH:mm"), pending.Time);
        Assert.Equal(TimeOnly.ParseExact(proposed.EndTime, "HH:mm"), pending.EndTime);
        Assert.Equal(proposed.Location, pending.Location);
        Assert.Equal("notice", pending.Evidence.Source.MessageId);
        Assert.Equal(ArticleUrl, pending.Evidence.LinkedMaterial?.Url);
        Assert.Equal(proposed.Evidence, pending.Evidence.Quote);
        Assert.False(string.IsNullOrWhiteSpace(pending.Reason));
    }
}
