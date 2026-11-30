using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicCurrentOccurrenceTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 11, 14, 0, 0, TimeSpan.Zero);
    private const string Subject = "星空观测活动";
    private const string Question = "这周末还有星空观测活动了吗？";
    private const string Answer = "有的有的 和之前安排一样 周六晚上在东区 周日晚上在西区";

    [Theory]
    [InlineData(Answer, false)]
    [InlineData(Answer, true)]
    [InlineData("有的有的和之前安排一样周六晚上在东区周日晚上在西区", true)]
    [InlineData("有的有的，和之前安排一样，周六晚上在东区，周日晚上在西区。", true)]
    public async Task WholeAnswerEvidenceKeepsEachCurrentWeekdayVenueAndDecoratedDisplayName(string original, bool community)
    {
        var items = await Extract(original,
            [Row(original, "周六", "东区", "2026-11-14"), Row(original, "周日", "西区", "2026-11-15")], community);
        Assert.Equal(2, items.Count);
        Assert.Equal(new DateOnly(2026, 11, 14), items[0].Date);
        Assert.Equal(new DateOnly(2026, 11, 15), items[1].Date);
        Assert.Equal(new[] { "东区", "西区" }, items.Select(item => item.Location));
        Assert.Equal(new[] { "东区校区天文星空观测活动", "西区校区天文星空观测活动" }, items.Select(item => item.DisplayTitle));
        Assert.All(items, item =>
        {
            Assert.Equal(Subject, item.Title);
            Assert.Equal(original, item.Evidence);
            Assert.Equal("晚上", item.ScheduleWording);
            Assert.Null(item.Time);
            Assert.Null(item.ScheduleEvidence);
            // A lead from another group is not sent to review just for its origin; the source badge marks it.
            Assert.False(item.NeedsReview);
            Assert.Null(item.ReviewReason);
        });
    }

    [Fact]
    public async Task DateAndVenueFromDifferentSessionsCannotBePaired()
    {
        var item = Assert.Single(await Extract(Answer, [Row(Answer, "周六", "西区", "2026-11-14")]));
        Assert.True(item.Date is null || item.AwaitsScheduleReview);
        Assert.True(item.NeedsReview);
    }

    [Fact]
    public async Task RepeatedWeekdayAndVenueDoNotSelectAnArbitraryClock()
    {
        const string original = "和之前安排一样 周六19:00在东区 周六20:00在东区";
        var item = Assert.Single(await Extract(original, [Row(original, "周六", "东区", "2026-11-14", "19:00")]));
        Assert.Equal(new DateOnly(2026, 11, 14), item.Date);
        // Not confirmed: no clock, or the cited clock held for the independent review.
        Assert.True(item.Time is null || item.AwaitsScheduleReview);
        Assert.True(item.NeedsReview);
    }

    [Fact]
    public async Task AClockFromTheOtherDateIsNotCopiedAcrossTheWholeQuote()
    {
        const string original = "和之前安排一样 周六19:00在东区 周日20:00在西区";
        var correct = await Extract(original,
            [Row(original, "周六", "东区", "2026-11-14", "19:00"), Row(original, "周日", "西区", "2026-11-15", "20:00")]);
        Assert.Equal(new TimeOnly(19, 0), correct[0].Time);
        Assert.Equal(new TimeOnly(20, 0), correct[1].Time);
        var wrong = Assert.Single(await Extract(original, [Row(original, "周六", "东区", "2026-11-14", "20:00")]));
        Assert.Equal(new DateOnly(2026, 11, 14), wrong.Date);
        Assert.Null(wrong.Time);
        Assert.True(wrong.NeedsReview);
    }

    [Theory]
    [InlineData("可能")]
    [InlineData("暂定")]
    [InlineData("已取消")]
    public async Task AnUncertainOrCancelledAnswerIsNoLongerHeldByWordListsOnceSplit(string qualifier)
    {
        // Whether the answer is tentative is the model's call; the doubt-word list no longer holds it. ("已取消" is still
        // marked as an unresolved change: see AcademicNoticeExtractor.ValidateCandidate.)
        var original = qualifier + Answer;
        var item = Assert.Single(await Extract(original, [Row(original, "周六", "东区", "2026-11-14")], community: false));
        Assert.NotEqual(AcademicNoticeExtractor.TentativeScheduleReviewReason, item.ReviewReason);
    }

    [Fact]
    public async Task AlternativeDatesDoNotBecomeSeparateConfirmedOccurrences()
    {
        const string original = "和之前安排一样 周六晚上在东区或周日晚上在西区";
        var item = Assert.Single(await Extract(original, [Row(original, "周日", "西区", "2026-11-15")]));
        // Not confirmed: either no date, or a cited date held for the independent review to decide.
        Assert.True(item.Date is null || item.AwaitsScheduleReview);
        Assert.True(item.NeedsReview);
    }

    [Fact]
    public async Task ASeparateNamedEventCannotSupplyTheReferencedSubjectsOccurrence()
    {
        const string original = "星空观测活动和之前安排一样周六晚上在东区器材培训周日晚上在西区";
        var item = Assert.Single(await Extract(original, [Row(original, "周日", "西区", "2026-11-15")]));
        Assert.True(item.Date is null || item.AwaitsScheduleReview);
        Assert.True(item.NeedsReview);
    }

    private static Dictionary<string, object?> Row(string original, string day, string location, string date, string? time = null) => new()
    {
        ["title"] = Subject, ["display_title"] = location + "校区天文" + Subject,
        ["display_title_sources"] = new[] { new { source = "m1", quote = original }, new { source = "m2", quote = Question } },
        ["kind"] = "event", ["evidence"] = original, ["change"] = "create", ["needs_review"] = false,
        ["date"] = date, ["date_quote"] = day, ["location"] = location, ["time"] = time, ["time_quote"] = time
    };

    private static async Task<IReadOnlyList<AcademicCandidate>> Extract(string original, Dictionary<string, object?>[] items, bool community = true)
    {
        var question = new AcademicNotice(new("question", "group", "天文社团", Sent.AddHours(-4)), Question, IsExplicitReplyContext: true);
        var notice = new AcademicNotice(new("answer", "group", "天文社团", Sent, IsCommunity: community), original, Context: [question]);
        var response = JsonSerializer.Serialize(new[] { new { source = "m1", items } });
        var extractor = new AcademicNoticeExtractor(new Client(response));
        return (community ? await extractor.ExtractCommunityAsync([notice]) : await extractor.ExtractAsync([notice]))["answer"];
    }

    private sealed class Client(string response) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(response, AiCompletionStatus.Completed, "stop"));
    }
}
