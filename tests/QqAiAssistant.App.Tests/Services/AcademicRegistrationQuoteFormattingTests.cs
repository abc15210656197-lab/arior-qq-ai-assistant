using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicRegistrationSessionExtractionTests
{
    [Fact]
    public async Task FormatsOfAnArticleHeadingAndClocksKeepTheOriginalBoundSession()
    {
        var articleSchedule = FirstSchedule.Replace(":", "：", StringComparison.Ordinal)
            .Replace("\n", "\r\n", StringComparison.Ordinal);
        var article = Article.Replace(FirstSchedule, articleSchedule, StringComparison.Ordinal);
        var first = FirstSession("09:10", "10:05") with
        {
            Title = FirstTitle.Replace('：', ':'),
            TitleQuote = PrintedTitle.Replace('：', ':').Replace("\n", "", StringComparison.Ordinal),
            Evidence = FirstSchedule.Replace('：', ':')
        };

        var candidate = await ExtractCandidateAsync(article, first, SecondSession());

        var sessions = Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions();
        Assert.Equal(2, sessions.Count);
        var confirmed = Assert.Single(sessions, item => item.Date.Day == 15);
        Assert.Equal(first.Title, confirmed.Title);
        Assert.Equal(new TimeOnly(9, 10), confirmed.Time);
        Assert.Equal(new TimeOnly(10, 5), confirmed.EndTime);
        Assert.Equal(articleSchedule, confirmed.Evidence.Quote);
        Assert.Equal(ArticleUrl, confirmed.Evidence.LinkedMaterial?.Url);
        Assert.Empty(candidate.ScheduleProposals ?? []);
    }

    [Fact]
    public async Task FormattingRecoveryDoesNotRepairAChangedClockOrBorrowASectionsHeading()
    {
        var article = Article.Replace(FirstSchedule, FirstSchedule.Replace(":", "：", StringComparison.Ordinal), StringComparison.Ordinal);
        var changedClock = FirstSession("09:40", "10:05") with { Evidence = FirstSchedule.Replace('：', ':') };
        var wrongTitle = FirstSession("14:20", "15:15") with
        {
            Title = SecondTitle,
            TitleQuote = SecondTitle,
            Evidence = FirstSchedule.Replace('：', ':')
        };

        var candidate = await ExtractCandidateAsync(article, changedClock, wrongTitle, SecondSession());

        var confirmed = Assert.Single(Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions());
        Assert.Equal(16, confirmed.Date.Day);
        var suggestions = candidate.ScheduleProposals ?? [];
        Assert.Equal(2, suggestions.Length);
        Assert.Contains(suggestions, suggestion => suggestion.Time == new TimeOnly(9, 40));
        Assert.Contains(suggestions, suggestion => suggestion.Title == SecondTitle && suggestion.Date?.Day == 15);
        Assert.All(suggestions, suggestion => Assert.Equal(ArticleUrl, suggestion.Evidence.LinkedMaterial?.Url));
    }
}

public sealed class AcademicExpandedScheduleQuoteFormattingTests
{
    [Fact]
    public void FormattingRecoveryPreservesBlankParagraphs()
    {
        const string paragraphs = "阅读活动\r\n \r\n时间另行通知。";
        Assert.Null(AcademicQuoteGrounding.Find(paragraphs, "阅读活动时间另行通知。", 1200));
        Assert.Equal(paragraphs, AcademicQuoteGrounding.Find(paragraphs, "阅读活动\n\n时间另行通知。", 1200));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task FormattedSubjectCanOnlyUseTheCitedSameGroupSchedule(bool expanded, bool sameGroup)
    {
        const string anchorText = "请参加星空观测活动（初级）。";
        const string previous = "星空观测活动（初级）于11月14日19：00在东区举行。";
        var now = new DateTimeOffset(2026, 11, 11, 14, 0, 0, TimeSpan.Zero);
        var publisher = new string('A', 64);
        var earlier = expanded ? now.AddDays(-2) : now.AddMinutes(-10);
        var history = new AcademicNotice(new("history", sameGroup ? "group" : "other", "活动群", earlier, PublisherKey: publisher),
            previous, IsExpandedContext: expanded);
        var notice = new AcademicNotice(new("current", "group", "活动群", now, PublisherKey: publisher), anchorText)
        {
            Context = sameGroup ? [history] : [],
            RelatedContext = sameGroup ? [] : [history]
        };
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        {
            title = "星空观测活动(初级)", kind = "event", change = "create", evidence = anchorText,
            date = "2026-11-14", date_quote = "11月14日", time = "19:00", time_quote = "19:00", location = "东区",
            schedule_source = "m2", schedule_evidence = previous.Replace('（', '(').Replace('）', ')').Replace('：', ':')
        } } } });

        var result = await new AcademicNoticeExtractor(new FixedReply(reply)).ExtractAsync([notice]);
        var candidate = Assert.Single(result["current"]);

        if (sameGroup)
        {
            Assert.Equal(new TimeOnly(19, 0), candidate.Time);
            Assert.Contains(candidate.ScheduleEvidence!.Quote, previous, StringComparison.Ordinal);
            Assert.Equal(history.Source, candidate.ScheduleEvidence?.Source);
            Assert.Empty(candidate.ScheduleProposals ?? []);
        }
        else
        {
            Assert.Null(candidate.Time);
            Assert.Null(candidate.ScheduleEvidence);
            Assert.Equal(notice.Source, Assert.Single(candidate.ScheduleProposals ?? []).Evidence.Source);
        }
    }

    private sealed class FixedReply(string json) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(json, AiCompletionStatus.Completed, "stop"));
    }
}
