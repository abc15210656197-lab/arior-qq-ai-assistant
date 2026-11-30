using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicScheduleReviewExtractionTests
{
    private const string Title = "旧书装帧课";
    private const string Room = "松林楼201";
    private const string Notice = "旧书装帧课于9月14日14:15–15:45在松林楼201举行。";
    private static readonly AcademicSource Source = new("binding-notice", "reading-club", "社区读书会",
        new DateTimeOffset(2026, 9, 12, 2, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task MatchingSuggestionNeedsNoSeparateDecision()
    {
        var candidate = await Extract();
        Assert.Empty(candidate.ScheduleProposals ?? []);
        Assert.Equal(new DateOnly(2026, 9, 14), candidate.Date);
        Assert.Equal(new TimeOnly(14, 15), candidate.Time);
        Assert.Equal(new TimeOnly(15, 45), candidate.EndTime);
        Assert.Equal(Room, candidate.Location);
    }

    [Theory]
    [InlineData("14:45", "15:55", Room)]
    [InlineData("14:15", "15:45", "北园楼305")]
    public async Task AConflictPreservesTheModelValuesAndTheActualSourceForAnExplicitDecision(
        string start, string end, string room)
    {
        var candidate = await Extract(start, end, room);
        var proposal = Assert.Single(candidate.ScheduleProposals ?? []);
        Assert.False(proposal.IsRegistrationSession);
        Assert.Equal(Title, proposal.Title);
        Assert.Equal(new DateOnly(2026, 9, 14), proposal.Date);
        Assert.Equal(TimeOnly.ParseExact(start, "HH:mm"), proposal.Time);
        Assert.Equal(TimeOnly.ParseExact(end, "HH:mm"), proposal.EndTime);
        Assert.Equal(room, proposal.Location);
        Assert.Equal(Source, proposal.Evidence.Source);
        Assert.Equal(Notice, proposal.Evidence.Quote);
        Assert.False(string.IsNullOrWhiteSpace(proposal.Reason));
        if (room != Room) Assert.NotEqual(room, candidate.Location);
        else Assert.NotEqual(proposal.Time, candidate.Time);
    }

    [Fact]
    public async Task IncorrectDayStaysVisibleWithTheModelTitleAndDate()
    {
        var candidate = await Extract(date: "2026-09-16");
        var proposal = Assert.Single(candidate.ScheduleProposals ?? []);
        Assert.Equal(new DateOnly(2026, 9, 16), proposal.Date);
        Assert.Equal(Title, proposal.Title);
        Assert.Contains("9月14日", proposal.Evidence.Quote);
        Assert.NotEqual(proposal.Date, candidate.Date);
    }

    [Fact]
    public async Task RetryingTheSameSuggestionKeepsItsIdentityWhileANewAlternativeCanBeReviewed()
    {
        var first = Assert.Single((await Extract(start: "14:30")).ScheduleProposals ?? []);
        var repeated = Assert.Single((await Extract(start: "14:30")).ScheduleProposals ?? []);
        var alternative = Assert.Single((await Extract(start: "14:40")).ScheduleProposals ?? []);
        Assert.False(string.IsNullOrWhiteSpace(first.Id));
        Assert.Equal(first.Id, repeated.Id);
        Assert.NotEqual(first.Id, alternative.Id);
    }

    [Fact]
    public async Task AnUnmatchedQuotePreservesTheProposedScheduleAndOtherItemsInTheBatch()
    {
        const string unfound = "有人说活动改在海棠楼，具体情况请自行打听。";
        const string secondText = "种子交换会于9月17日10:20在冬青楼105举行。";
        var second = new AcademicNotice(Source with { MessageId = "seed-notice" }, secondText);
        var reply = new object[]
        {
            new { source = "m1", items = new[] { new
            {
                title = Title, kind = "event", change = "create", evidence = unfound, needs_review = false,
                date = "2026-09-14", date_quote = "9月14日", time = "15:05", time_quote = "15:05",
                location = "海棠楼108"
            } } },
            new { source = "m2", items = new[] { new
            {
                title = "种子交换会", kind = "event", change = "create", evidence = secondText, needs_review = false,
                date = "2026-09-17", date_quote = "9月17日", time = "10:20", time_quote = "10:20",
                location = "冬青楼105"
            } } }
        };
        var result = await new AcademicNoticeExtractor(new Client(JsonSerializer.Serialize(reply)))
            .ExtractAsync([new(Source, Notice), second]);
        var first = Assert.Single(result[Source.MessageId]);
        var proposal = Assert.Single(first.ScheduleProposals ?? []);
        Assert.Equal(Title, proposal.Title);
        Assert.Equal(new TimeOnly(15, 5), proposal.Time);
        Assert.Equal("海棠楼108", proposal.Location);
        Assert.Equal(Source, proposal.Evidence.Source);
        Assert.Equal(Notice, proposal.Evidence.Quote);
        Assert.DoesNotContain(unfound, JsonSerializer.Serialize(first, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));
        var valid = Assert.Single(result[second.Source.MessageId]);
        Assert.Empty(valid.ScheduleProposals ?? []);
        Assert.Equal(new TimeOnly(10, 20), valid.Time);
        Assert.Equal("冬青楼105", valid.Location);
    }

    [Fact]
    public async Task AnotherNoticesMaterialCannotBeBorrowedForAProposal()
    {
        const string otherQuote = "另一项外出活动在林场西门集合。";
        var otherSource = Source with { MessageId = "outdoor-notice" };
        var otherNotice = new AcademicNotice(otherSource, "外出活动，详见推文。")
        {
            AttachedMaterials = [new(otherSource, otherQuote)
            {
                LinkedMaterial = new("https://example.org/outdoor", "外出活动安排", false)
            }]
        };
        var candidate = await Extract(start: "14:35", scheduleSource: "m3", scheduleEvidence: otherQuote,
            otherNotice: otherNotice);
        foreach (var proposal in candidate.ScheduleProposals ?? [])
        {
            Assert.Equal(Source, proposal.Evidence.Source);
            Assert.Contains(proposal.Evidence.Quote, Notice, StringComparison.Ordinal);
            Assert.DoesNotContain(otherQuote, proposal.Evidence.Quote);
        }
        Assert.DoesNotContain(otherQuote, candidate.Evidence);
        Assert.NotEqual(new TimeOnly(14, 35), candidate.Time);
    }

    [Theory]
    [InlineData(true, "r1")]
    [InlineData(false, null)]
    [InlineData(false, "r9")]
    public async Task SameSourceAssignmentPartsCanBeConsolidatedWithoutDroppingEitherAction(
        bool sameAssignment, string? sameAssignmentAs)
    {
        const string first = "请预习第四课并完成听力练习";
        const string second = "请修改小组方案并提交演讲稿";
        const string heading = "学术英语·作业";
        var noticeText = (sameAssignment ? "本次作业有两项要求：" : "以下是两个独立任务：") + first + "。" + second + "。";
        var notice = new AcademicNotice(Source, noticeText) { IsImageText = true };
        var extraction = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { Part(first, "预习和听力", "unspecified"), Part(second, "小组演讲稿", null) } }
        });
        var review = JsonSerializer.Serialize(new object[]
        {
            new { id = "r1", consistent = true },
            new { id = "r2", consistent = true, same_assignment_as = sameAssignmentAs }
        });
        var client = new AssignmentClient(extraction, review);
        var result = await new AcademicNoticeExtractor(client).ExtractAsync([notice], verifyWithAi: true);
        var cards = result[Source.MessageId];

        Assert.Equal(1, client.ReviewCalls);
        if (sameAssignment)
        {
            var assignment = Assert.Single(cards);
            Assert.Equal(heading, assignment.LayeredText?.Headline);
            Assert.Equal(new[] { first, second }, assignment.LayeredText!.KeyPoints.ToArray());
            Assert.Contains(first, assignment.Details);
            Assert.Contains(second, assignment.Details);
            Assert.Equal(first + "。" + second, assignment.Evidence);
        }
        else
        {
            Assert.Equal(2, cards.Count);
            Assert.All(cards, card => Assert.Null(card.LayeredText?.Headline));
            Assert.Equal(new[] { "预习和听力", "小组演讲稿" }, cards.Select(card => card.DisplayTitle));
        }

        static object Part(string quote, string display, string? role) => new
        {
            kind = "task", change = "create", title = quote, evidence = quote,
            display_title = display, date_role = role, summary = quote,
            card_text = new { headline = heading, key_points = new[] { quote } }
        };
    }

    private sealed class AssignmentClient(string extraction, string review) : ILocalAiClient
    {
        internal int ReviewCalls { get; private set; }

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (request.IsAcademicScheduleReview)
            {
                ReviewCalls++;
                Assert.Contains("\"assignment_parts\":true", request.Question);
                Assert.Contains("请预习第四课并完成听力练习", request.Question);
                Assert.Contains("请修改小组方案并提交演讲稿", request.Question);
            }
            return Task.FromResult(new AiCompletion(request.IsAcademicScheduleReview ? review : extraction,
                AiCompletionStatus.Completed, "stop"));
        }
    }

    private static async Task<AcademicCandidate> Extract(string start = "14:15", string end = "15:45",
        string room = Room, string? scheduleSource = null, string? scheduleEvidence = null, string date = "2026-09-14",
        AcademicNotice? otherNotice = null)
    {
        var item = new
        {
            title = Title, kind = "event", change = "create", needs_review = false, evidence = Notice,
            date, date_quote = "9月14日", time = start, time_quote = start,
            end_time = end, end_time_quote = end, location = room, schedule_source = scheduleSource,
            schedule_evidence = scheduleEvidence
        };
        var messages = new List<object> { new { source = "m1", items = new[] { item } } };
        var notices = new List<AcademicNotice> { new(Source, Notice) };
        if (otherNotice is not null)
        {
            notices.Add(otherNotice);
            messages.Add(new { source = "m2", items = Array.Empty<object>() });
        }
        var response = JsonSerializer.Serialize(messages);
        var result = await new AcademicNoticeExtractor(new Client(response)).ExtractAsync(notices);
        return Assert.Single(result[Source.MessageId]);
    }

    private sealed class Client(string response) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(response, AiCompletionStatus.Completed, "stop"));
    }
}
