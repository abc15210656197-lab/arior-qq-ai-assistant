using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicImplicitClockTests
{
    private const string Title = "天文社观测活动";
    private static readonly AcademicSource Source = new("m-clock", "90001", "测试通知群",
        new DateTimeOffset(2026, 12, 4, 2, 0, 0, TimeSpan.Zero));

    [Theory]
    [InlineData("今晚8:30", 4, 20)]
    [InlineData("明晚 08:30", 5, 20)]
    [InlineData("后晚８：３０", 6, 20)]
    [InlineData("明晚20:30", 5, 20)]
    [InlineData("明早8:30", 5, 8)]
    [InlineData("明天8:30", 5, 8)]
    public void RecoveryAndSingleClockRespectTheAdjacentDayPeriod(string when, int day, int hour)
    {
        var evidence = $"{Title}定于{when}开始。";
        var candidate = Recover(evidence);

        Assert.Equal(new DateOnly(2026, 12, day), candidate.Date);
        Assert.Equal(new TimeOnly(hour, 30), candidate.Time);
        Assert.Equal(candidate.Time, AcademicNoticeExtractor.ReadSingleQuotedClock(evidence, allowEndOfDay: false));
        Assert.Equal(evidence, candidate.Evidence);
    }

    [Fact]
    public void ADeadlineMarkerIsNotAnEveningPeriod()
    {
        const string evidence = "明天最晚8:30前提交观测记录。";
        Assert.Equal(new TimeOnly(8, 30), AcademicNoticeExtractor.ReadSingleQuotedClock(evidence, allowEndOfDay: true));
    }

    [Theory]
    [InlineData("今晚12点")]
    [InlineData("明晚 12:00")]
    [InlineData("后晚十二点半")]
    [InlineData("明天晚上12:00")]
    public void AmbiguousEveningTwelveDoesNotBecomeNoon(string when)
    {
        var evidence = $"{Title}定于{when}开始。";
        var candidate = Recover(evidence);
        Assert.Null(candidate.Time);
        Assert.True(candidate.NeedsReview);
        Assert.Null(AcademicNoticeExtractor.ReadSingleQuotedClock(evidence, allowEndOfDay: true));
    }

    [Fact]
    public void ExplicitNoonRemainsValid()
    {
        var candidate = Recover($"{Title}定于明天中午12:00开始。");
        Assert.Equal(new TimeOnly(12, 0), candidate.Time);
        Assert.False(candidate.NeedsReview);
    }

    [Theory]
    [InlineData("今晚", "2026-12-04", "12点", "12点")]
    [InlineData("明晚", "2026-12-05", "12:00", "12:00")]
    [InlineData("明晚", "2026-12-05", "12:00", "明晚12:00")]
    public async Task AModelCitationCannotTurnAmbiguousMidnightIntoNoon(
        string day, string date, string clock, string timeQuote)
    {
        var evidence = $"{Title}定于{day}{clock}开始。";
        var candidate = await ExtractAsync(evidence, new
        {
            title = Title, kind = "event", evidence, change = "create", date_role = "start",
            date, date_quote = day, time = "12:00", time_quote = timeQuote
        });
        Assert.True(candidate.NeedsReview);
        Assert.Null(candidate.Time);
        Assert.Equal(evidence, candidate.Evidence);
    }

    [Fact]
    public void TheEveningAppliesToBothClocksWithinTheSameRange()
    {
        var candidate = Recover($"{Title}时间为明晚8:30-9:30。");
        Assert.Equal(new TimeOnly(20, 30), candidate.Time);
        Assert.Equal(new TimeOnly(21, 30), candidate.EndTime);
    }

    [Fact]
    public void TheNextDayBoundaryDoesNotInheritTheEveningPeriod()
    {
        var candidate = Recover($"{Title}时间为今晚8:30至次日1:30。");
        Assert.True(candidate.NeedsReview);
        var range = Assert.IsType<AcademicUnrepresentableRange>(candidate.UnrepresentableRange);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 17, 30, 0, TimeSpan.Zero), range.EndsAtUtc);
    }

    [Fact]
    public async Task RegistrationVerifiesBothEveningIntervalsAndRejectsAnUnqualifiedMorningClaim()
    {
        const string action = "请报名参加天文社观测活动。";
        const string schedule = "明晚8:00-8:30、9:00-9:30";
        var candidate = await ExtractAsync(action + schedule, new
        {
            title = Title, kind = "task", evidence = action, change = "create", date_role = "deadline",
            registration = new
            {
                activity_title = Title,
                sessions = new[]
                {
                    Session("20:00", "20:30", "8:00", "8:30"),
                    Session("21:00", "21:30", "9:00", "9:30"),
                    Session("09:00", "09:30", "9:00", "9:30")
                }
            }
        });
        var sessions = Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions();
        Assert.Collection(sessions,
            first => CheckInterval(first, 20),
            second => CheckInterval(second, 21));

        static object Session(string time, string end, string quote, string endQuote) => new
        {
            date = "2026-12-05", date_quote = "明晚", schedule_evidence = schedule,
            time, time_quote = quote, end_time = end, end_time_quote = endQuote
        };

        static void CheckInterval(AcademicRegistrationSession session, int hour)
        {
            Assert.Equal(new DateOnly(2026, 12, 5), session.Date);
            Assert.Equal(new TimeOnly(hour, 0), session.Time);
            Assert.Equal(new TimeOnly(hour, 30), session.EndTime);
            Assert.Equal(schedule, session.Evidence.Quote);
        }
    }

    [Fact]
    public void DisplayRangesShareAnEveningOnlyAcrossListSeparators()
    {
        const string schedule = "明晚8:00-8:30、9:00-9:30。另有10:00-10:30。";
        var candidate = new AcademicCandidate(Title, AcademicItemKind.Event, schedule,
            Date: new DateOnly(2026, 12, 5), Details: "20:00-20:30、21:00-21:30、22:00-22:30");
        Assert.Collection(AcademicNoticeExtractor.ReadDisplayTimeRanges(candidate, Source),
            first => Assert.Equal((new TimeOnly(20, 0), new TimeOnly(20, 30)), first),
            second => Assert.Equal((new TimeOnly(21, 0), new TimeOnly(21, 30)), second));
    }

    [Theory]
    [InlineData("8:30")]
    [InlineData("明晚 8:30")]
    public async Task TheLocalVerifierAcceptsTheEveningWhenTheQuoteIncludesOrOmitsTheDay(string timeQuote)
    {
        const string evidence = "天文社观测活动定于明晚 8:30 开始。";
        var candidate = await ExtractAsync(evidence, new
        {
            title = Title, kind = "event", evidence, change = "create", date_role = "start",
            date = "2026-12-05", date_quote = "明晚", time = "20:30", time_quote = timeQuote
        });
        Assert.Equal(new TimeOnly(20, 30), candidate.Time);
        Assert.False(candidate.AwaitsScheduleReview);
        Assert.False(candidate.NeedsReview);
        Assert.Equal(evidence, candidate.Evidence);
    }

    private static async Task<AcademicCandidate> ExtractAsync(string text, object item)
    {
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", disposition = "actionable", decision_reason = "活动时间已明确", items = new[] { item } }
        });
        var extractor = new AcademicNoticeExtractor(new Client(reply));
        var result = await extractor.ExtractAsync([new AcademicNotice(Source, text)],
            verifyWithProgram: true, verifyWithAi: false);
        return Assert.Single(result[Source.MessageId]);
    }

    private static AcademicCandidate Recover(string evidence) =>
        AcademicNoticeExtractor.RecoverGroundedSchedule(
            new AcademicCandidate(Title, AcademicItemKind.Event, evidence), new AcademicNotice(Source, evidence));

    private sealed class Client(string reply) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(reply, AiCompletionStatus.Completed, "stop"));
    }
}
