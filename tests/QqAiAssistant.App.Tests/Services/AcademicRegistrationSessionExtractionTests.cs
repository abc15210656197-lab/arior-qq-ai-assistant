using System.Text.Json;
using System.Text.Json.Serialization;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicRegistrationSessionExtractionTests
{
    private const string Series = "社区观察公开课";
    private const string NoticeText = Series + "开放报名，请在9月12日17:00前填写报名表。各讲安排见推文。";
    private const string FirstLine = "“听见城市”：沿着清晨街巷、午后市集与夜间车站的声音轨迹";
    private const string Subtitle = "认识季节变化中的生物群落，学习以便携收音设备建立开放的声景档案，并把日常观察写成可由不同社区共同维护的聆听地图";
    private const string FirstTitle = FirstLine + Subtitle;
    private const string PrintedTitle = FirstLine + "\n" + Subtitle;
    private const string FirstSchedule = "时间：9月15日09:10–10:05、14:20–15:15（内容相同，任选一场）\n地点：西园楼206";
    private const string SecondTitle = "石上留下的线索";
    private const string SecondSchedule = "时间：9月16日16:10–17:30\n地点：东岭楼308";
    private const string Article = Series + "\n\n" + PrintedTitle + "\n讲者：杨林\n" + FirstSchedule +
        "\n\n" + SecondTitle + "\n讲者：于沙\n" + SecondSchedule;

    [Fact]
    public async Task TwoIntervalsPrintedOnOneLineKeepTheirCompleteSharedTitleAndVenue()
    {
        var sessions = await ExtractAsync(
            FirstSession("09:10", "10:05"), FirstSession("14:20", "15:15"), SecondSession());

        Assert.Equal(3, sessions.Count);
        Assert.Contains(sessions, IsFirstAt(9, 10, 10, 5));
        Assert.Contains(sessions, IsFirstAt(14, 20, 15, 15));
        Assert.Contains(sessions, IsVerifiedSecondSession);
    }

    [Fact]
    public async Task OneProposedIntervalDoesNotSilentlyAddAnotherPrintedOption()
    {
        var sessions = await ExtractAsync(FirstSession("09:10", "10:05"), SecondSession());

        Assert.Equal(2, sessions.Count);
        Assert.Contains(sessions, IsFirstAt(9, 10, 10, 5));
        Assert.DoesNotContain(sessions, IsFirstAt(14, 20, 15, 15));
        Assert.Contains(sessions, IsVerifiedSecondSession);
    }

    [Fact]
    public async Task MentionOfAnotherHeadingInTheIntroductionDoesNotStartANewSection()
    {
        var article = Article.Replace("讲者：杨林\n",
            "讲者：杨林\n上课前可以参阅《" + SecondTitle + "》的阅读材料，两门课均向社区开放。\n",
            StringComparison.Ordinal);
        var sessions = await ExtractFromArticleAsync(article,
            [FirstSession("09:10", "10:05"), FirstSession("14:20", "15:15"), SecondSession()]);

        Assert.Equal(3, sessions.Count);
        Assert.Contains(sessions, IsFirstAt(9, 10, 10, 5));
        Assert.Contains(sessions, IsFirstAt(14, 20, 15, 15));
        Assert.Contains(sessions, IsVerifiedSecondSession);
    }

    [Fact]
    public async Task LegacyReplyWithoutTitleQuoteKeepsTheTwoExplicitIntervalsAndTheFullPrintedTitle()
    {
        var article = Article.Replace(PrintedTitle, FirstTitle, StringComparison.Ordinal);
        var sessions = await ExtractFromArticleAsync(article,
        [
            FirstSession("09:10", "10:05") with { TitleQuote = null },
            FirstSession("14:20", "15:15") with { TitleQuote = null },
            SecondSession() with { TitleQuote = null }
        ]);

        Assert.Contains(sessions, IsVerifiedSecondSession);
        Assert.Contains(sessions, IsFirstAt(9, 10, 10, 5));
        Assert.Contains(sessions, IsFirstAt(14, 20, 15, 15));
    }

    [Fact]
    public async Task CannotJoinAStartWithTheEndOfTheOtherInterval()
    {
        var sessions = await ExtractAsync(FirstSession("09:10", "15:15"),
            FirstSession("14:20", "15:15"), SecondSession());

        Assert.DoesNotContain(sessions, session => session.Time == new TimeOnly(9, 10) &&
            session.EndTime == new TimeOnly(15, 15));
        Assert.Contains(sessions, IsFirstAt(14, 20, 15, 15));
        Assert.Contains(sessions, IsVerifiedSecondSession);
    }

    [Fact]
    public async Task NeighboringHeadingCannotNameThePreviousSectionsSchedule()
    {
        var sessions = await ExtractAsync(FirstSession("09:10", "10:05") with
        {
            Title = SecondTitle, TitleQuote = SecondTitle
        }, SecondSession());

        Assert.DoesNotContain(sessions, session => session.Title == SecondTitle && session.Date.Day == 15);
        Assert.Contains(sessions, IsVerifiedSecondSession);
    }

    [Fact]
    public async Task NeighboringVenueCannotBecomeTheLocationOfTheFirstSession()
    {
        var sessions = await ExtractAsync(FirstSession("09:10", "10:05") with { Location = "东岭楼308" },
            SecondSession());

        Assert.DoesNotContain(sessions, session => session.Date.Day == 15 && session.Location == "东岭楼308");
        Assert.Contains(sessions, IsVerifiedSecondSession);
    }

    [Fact]
    public async Task EveryGroundedOptionOfALargeSignupReachesTheChooser()
    {
        var proposals = Enumerable.Range(1, 13).Select(number =>
        {
            var title = $"城市测绘实践第{number}组";
            var room = $"南苑{200 + number}室";
            var evidence = $"时间：9月16日09:00–10:00\n地点：{room}";
            return new Proposal(title, title, "2026-09-16", "9月16日", "09:00", "10:00", room, evidence);
        }).ToArray();
        var article = Series + "\n\n" + string.Join("\n\n", proposals.Select(p => p.Title + "\n" + p.Evidence));

        var sessions = await ExtractFromArticleAsync(article, proposals);

        Assert.Equal(proposals.Length, sessions.Count);
        Assert.All(proposals, option => Assert.Contains(sessions,
            session => session.Title == option.Title && session.Location == option.Location));
    }

    private static Predicate<AcademicRegistrationSession> IsFirstAt(int hour, int minute, int endHour, int endMinute) =>
        session => session.Title == FirstTitle && session.Date == new DateOnly(2026, 9, 15) &&
            session.Time == new TimeOnly(hour, minute) && session.EndTime == new TimeOnly(endHour, endMinute) &&
            session.Location == "西园楼206" && session.Evidence.LinkedMaterial?.Url == ArticleUrl;

    private static bool IsVerifiedSecondSession(AcademicRegistrationSession session) =>
        session.Title == SecondTitle && session.Date == new DateOnly(2026, 9, 16) &&
        session.Time == new TimeOnly(16, 10) && session.EndTime == new TimeOnly(17, 30) &&
        session.Location == "东岭楼308";

    private const string ArticleUrl = "https://example.org/field-observations";

    private sealed record Proposal(string Title, string? TitleQuote, string Date, string DateQuote, string Time,
        string EndTime, string Location, string Evidence, string? SourceOverride = null);

    [Theory]
    [InlineData("", "下午16：00", "17：30", "16:00", "17:30", null)]
    [InlineData("拟于", "下午16：00", "17：30", "16:00", "17:30", null)]
    [InlineData("暂定于", "下午16：00", "17：30", "16:00", "17:30", null)]
    [InlineData("拟于", "晚7：00", "8：30", "19:00", "20:30", null)]
    [InlineData("拟于", "晚7：00", "8：30", "19:00", "20:30", "拟于")]
    [InlineData("拟于", "晚7：00", "8：30", "19:00", "20:30", "活动已取消，请勿前往。")]
    public async Task SameNoticeWithRelativeDateAnnotationsAndCrossSentenceDeadlineVerifiesWithoutProposals(
        string planWording, string startQuote, string endQuote, string start, string end, string? citedConflict)
    {
        var sessionQuote = planWording + $"11月25日（明天）{startQuote}-{endQuote}在鼓楼校区大礼堂将举行星海科学馆揭牌捐赠仪式暨学术报告会。";
        var noticeText = "各位同学，" + sessionQuote +
            "现面向新生学院各书院同学开放名额，欢迎感兴趣的同学报名参加！报名截止到11月24日（今天）下午16:00！";
        const string cancellation = "活动已取消，请勿前往。";
        if (citedConflict == cancellation) noticeText += cancellation;
        const string title = "星海科学馆揭牌捐赠仪式暨学术报告会";
        var source = new AcademicSource("notice-rel", "group-1", "书院通知群",
            new DateTimeOffset(2026, 11, 24, 2, 10, 0, TimeSpan.Zero));
        var reply = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                items = new[]
                {
                    new
                    {
                        title,
                        kind = "task",
                        change = "create",
                        evidence = noticeText,
                        date_role = "deadline",
                        date = "2026-11-24",
                        date_quote = "11月24日（今天）",
                        time = "16:00",
                        time_quote = "下午16:00",
                        registration = new
                        {
                            activity_title = title,
                            session = new
                            {
                                title,
                                date = "2026-11-25",
                                date_quote = "11月25日（明天）",
                                time = start,
                                time_quote = startQuote,
                                end_time = end,
                                end_time_quote = endQuote,
                                location = "鼓楼校区大礼堂",
                                location_quote = "鼓楼校区大礼堂",
                                schedule_evidence = sessionQuote
                            }
                        }
                    }
                }
            }
        });
        var verdicts = new List<object>();
        if (citedConflict == cancellation) verdicts.Add(new { id = "r1", consistent = true });
        if (citedConflict is not null)
            verdicts.Add(new { id = citedConflict == cancellation ? "r2" : "r1", consistent = false,
                reason = citedConflict, conflict = new { source = "m1", quote = citedConflict } });
        var verdict = verdicts.Count == 0 ? null : JsonSerializer.Serialize(verdicts);
        var extractor = new AcademicNoticeExtractor(new StaticReplyClient(reply, verdict), materials: null,
            reviewSchedules: citedConflict is not null);
        if (citedConflict is not null)
            extractor.Options = AcademicAdvancedOptions.Default with { EveningClock = AcademicEveningClock.Review };
        var result = await extractor.ExtractAsync([new AcademicNotice(source, noticeText)], verifyWithAi: false);
        var candidate = Assert.Single(result[source.MessageId]);

        Assert.False(candidate.NeedsReview);
        Assert.Null(candidate.ReviewReason);
        Assert.Equal(AcademicDateRole.Deadline, candidate.DateRole);
        Assert.Equal(new DateOnly(2026, 11, 24), candidate.Date);
        Assert.Equal(new TimeOnly(16, 0), candidate.Time);
        if (citedConflict == cancellation)
        {
            var proposal = Assert.Single(candidate.ScheduleProposals ?? []);
            Assert.Contains(cancellation, proposal.Reason);
            Assert.Empty(candidate.Registration!.GetSessions());
            return;
        }
        Assert.Empty(candidate.ScheduleProposals ?? []);
        var session = Assert.Single(Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions());
        Assert.Equal(new DateOnly(2026, 11, 25), session.Date);
        Assert.Equal(TimeOnly.ParseExact(start, "HH:mm"), session.Time);
        Assert.Equal(TimeOnly.ParseExact(end, "HH:mm"), session.EndTime);
        Assert.Equal("鼓楼校区大礼堂", session.Location);
    }

    [Fact]
    public async Task ContradictoryRelativeDateAnnotationStillRequiresReview()
    {
        // Sent on 2026-11-24, so "11月25日（今天）" contradicts itself and must not silently verify.
        const string noticeText = "请于11月25日（今天）下午16:00前完成讲座报名。";
        var source = new AcademicSource("notice-bad-rel", "group-1", "书院通知群",
            new DateTimeOffset(2026, 11, 24, 2, 10, 0, TimeSpan.Zero));
        var reply = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                items = new[]
                {
                    new
                    {
                        title = "完成讲座报名",
                        kind = "task",
                        change = "create",
                        evidence = noticeText,
                        date_role = "deadline",
                        date = "2026-11-25",
                        date_quote = "11月25日（今天）",
                        time = "16:00",
                        time_quote = "下午16:00"
                    }
                }
            }
        });
        var result = await new AcademicNoticeExtractor(new StaticReplyClient(reply)).ExtractAsync([new AcademicNotice(source, noticeText)]);
        var candidate = Assert.Single(result[source.MessageId]);

        Assert.True(candidate.NeedsReview);
        Assert.Equal(AcademicNoticeExtractor.PendingScheduleReviewReason, candidate.ReviewReason);
    }

    [Fact]
    public async Task ATranscriptMismatchKeepsRegistrationWhenTheEventDateIsNotTheDeadline()
    {
        const string activity = "“循声”主题观鸟活动";
        const string schedule = "活动时间：9月15日下午";
        const string text = "中心推出" + activity + "。\n" + schedule + "\n📍活动地点：湿地入口\n请填写报名表，先到先得。";
        var source = new AcademicSource("notice", "group", "社区通知", new(2026, 9, 10, 1, 0, 0, TimeSpan.Zero));
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new {
                title = activity, kind = "task", change = "create", evidence = text.Replace("📍", "🚏", StringComparison.Ordinal),
                date_role = "deadline", date = (string?)null, time = (string?)null,
                registration = new { activity_title = activity, sessions = new[] { new {
                    title = activity, title_quote = activity, notice_topic = "观鸟活动", date = "2026-09-15",
                    date_quote = "9月15日", schedule_evidence = schedule, location = "湿地入口",
                    location_quote = "活动地点：湿地入口"
                } } }
            } } }
        });
        // A review response may still try to propose the date of the occurrence.
        const string verdict = """[{"id":"r1","consistent":true,"schedule":{"date":"2026-09-15","date_role":"start","source":"m1","quote":"活动时间：9月15日下午"}}]""";
        var client = new StaticReplyClient(reply, verdict);
        var result = await new AcademicNoticeExtractor(client, null, reviewSchedules: true)
            .ExtractAsync([new(source, text)]);
        var item = Assert.Single(result[source.MessageId]);
        Assert.Equal(AcademicDateRole.Deadline, item.DateRole);
        Assert.Null(item.Date);
        Assert.Null(item.Time);
        var session = Assert.Single(Assert.IsType<AcademicRegistration>(item.Registration).GetSessions());
        Assert.Equal(new DateOnly(2026, 9, 15), session.Date);
        Assert.Equal("下午", session.ScheduleWording);
        Assert.Equal("湿地入口", session.Location);
    }

    private sealed class StaticReplyClient(string reply, string? verdict = null) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(verdict is not null &&
                request.Question.StartsWith(AcademicNoticeExtractor.ScheduleReviewQuestion, StringComparison.Ordinal)
                ? verdict : reply, AiCompletionStatus.Completed, "stop"));
    }

    private static Proposal FirstSession(string from, string to) =>
        new(FirstTitle, PrintedTitle, "2026-09-15", "9月15日", from, to, "西园楼206", FirstSchedule);

    private static Proposal SecondSession() =>
        new(SecondTitle, SecondTitle, "2026-09-16", "9月16日", "16:10", "17:30", "东岭楼308", SecondSchedule);

    private static Task<IReadOnlyList<AcademicRegistrationSession>> ExtractAsync(params Proposal[] proposals) =>
        ExtractFromArticleAsync(Article, proposals);

    private static async Task<IReadOnlyList<AcademicRegistrationSession>> ExtractFromArticleAsync(string articleText,
        Proposal[] proposals)
    {
        var candidate = await ExtractCandidateAsync(articleText, proposals);
        return Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions();
    }

    private static Task<AcademicCandidate> ExtractCandidateAsync(string articleText, params Proposal[] proposals) =>
        ExtractCandidateAsync(NoticeText, Series, articleText, proposals);

    private static async Task<AcademicCandidate> ExtractCandidateAsync(string noticeText, string activityTitle,
        string articleText, Proposal[] proposals)
    {
        var source = new AcademicSource("notice", "group", "社区通知", new(2026, 9, 10, 1, 0, 0, TimeSpan.Zero));
        var article = new AcademicNotice(source, articleText) { LinkedMaterial = new(ArticleUrl, Series, false) };
        var notice = new AcademicNotice(source, noticeText) { AttachedMaterials = [article] };
        var result = await new AcademicNoticeExtractor(new ModelReply(proposals, noticeText, activityTitle)).ExtractAsync([notice]);
        var candidate = Assert.Single(result[source.MessageId]);
        Assert.Equal(AcademicDateRole.Deadline, candidate.DateRole);
        Assert.Equal(new DateOnly(2026, 9, 12), candidate.Date);
        Assert.Equal(new TimeOnly(17, 0), candidate.Time);
        return candidate;
    }

    private sealed class ModelReply(Proposal[] proposals, string noticeText, string activityTitle) : ILocalAiClient
    {
        private static readonly JsonSerializerOptions ReplyOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            CodexCliAiClient.Prepare(request);
            var anchor = Assert.Single(request.Evidence, source => source.AcademicLinkedMaterial is null);
            var article = Assert.Single(request.Evidence, source => source.AcademicLinkedMaterial is not null);
            Assert.Equal(anchor.MessageId, article.AcademicContextFor);
            var sessions = proposals.Select(p => new
            {
                title = p.Title, title_quote = p.TitleQuote, notice_topic = Series,
                date = p.Date, date_quote = p.DateQuote, time = p.Time, time_quote = p.Time,
                end_time = p.EndTime, end_time_quote = p.EndTime, location = p.Location,
                schedule_source = p.SourceOverride ?? article.MessageId, schedule_evidence = p.Evidence
            });
            var item = new
            {
                title = Series, kind = "task", change = "create", evidence = noticeText,
                date_role = "deadline", date = "2026-09-12", date_quote = "9月12日", time = "17:00", time_quote = "17:00",
                registration = new { activity_title = activityTitle, sessions }
            };
            var reply = JsonSerializer.Serialize(new[] { new { source = anchor.MessageId, items = new[] { item } } }, ReplyOptions);
            return Task.FromResult(new AiCompletion(reply, AiCompletionStatus.Completed, "stop"));
        }
    }
}
