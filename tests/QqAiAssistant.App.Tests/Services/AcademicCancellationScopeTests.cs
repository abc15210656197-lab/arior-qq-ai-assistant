using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicCancellationScopeTests
{
    private const string Activity = "古籍影印体验";
    private const string OneSession = "古籍影印体验的校样场取消，装订场仍按计划举行。";
    private const string Whole = "古籍影印体验的全部场次取消。";
    private const string SessionReview = """[{"id":"r1","consistent":true,"calendar_change":"cancel","calendar_change_quote":"古籍影印体验的校样场取消，装订场仍按计划举行。","cancellation_scope":"sessions","cancelled_sessions":["s2"]}]""";
    private const string WholeReview = """[{"id":"r1","consistent":true,"calendar_change":"cancel","calendar_change_quote":"古籍影印体验的全部场次取消。","cancellation_scope":"whole"}]""";

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    public async Task SessionVerdictMapsToTheOriginalCardAndOnlyTheIdentifiedOccurrence(bool community, bool verifyWithProgram,
        bool chronological)
    {
        var (candidate, saved, review) = await Extract(community, verifyWithProgram, OneSession, SessionReview, chronological);

        Assert.Equal(AcademicChange.Cancel, candidate.Change);
        Assert.Equal(saved.Id, candidate.SameSavedItemId);
        Assert.False(candidate.NeedsReview);
        Assert.False(candidate.CancelsWholeSchedule);
        Assert.Equal(saved.RegistrationSessionId(saved.GetRegistrationSessions()[1]), Assert.Single(candidate.CancelledRegistrationSessionIds ?? []));
        var claimsOffset = review.LastIndexOf("待核对事项：\n", StringComparison.Ordinal) + "待核对事项：\n".Length;
        using var claims = JsonDocument.Parse(review[claimsOffset..]);
        var sessions = claims.RootElement[0].GetProperty("previous").GetProperty("sessions");
        Assert.Equal("s1", sessions[0].GetProperty("id").GetString());
        Assert.Equal("装订场", sessions[0].GetProperty("title").GetString());
        Assert.Equal("s2", sessions[1].GetProperty("id").GetString());
        Assert.Equal("校样场", sessions[1].GetProperty("title").GetString());
    }

    [Fact]
    public async Task OfficialNoticeFromAnotherGroupCanNameItsSavedCalendarItem()
    {
        var (candidate, saved, _) = await Extract(false, true, Whole, WholeReview, crossGroup: true);
        Assert.Equal(saved.Id, candidate.CalendarCancellationTargetId);
        Assert.True(candidate.CancelsWholeSchedule);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WholeEventVerdictNeedsNoSessionSelection(bool community)
    {
        var (candidate, saved, _) = await Extract(community, true, Whole, WholeReview);

        Assert.Equal(saved.Id, candidate.SameSavedItemId);
        Assert.True(candidate.CancelsWholeSchedule);
        Assert.Empty(candidate.CancelledRegistrationSessionIds ?? []);
    }

    [Theory]
    [InlineData(false, "cancel")]
    [InlineData(true, "postpone")]
    public async Task GroundedUndatedPostponementKeepsTheOriginalSessionIdentity(bool community, string change)
    {
        const string body = "新时间另行通知。古籍影印体验的校样场延期。";
        const string verdict = """[{"id":"r1","consistent":true,"calendar_change":"postpone","calendar_change_quote":"新时间另行通知。古籍影印体验的校样场延期。","cancellation_scope":"sessions","cancelled_sessions":["s2"]}]""";
        var (candidate, saved, _) = await Extract(community, true, body, verdict, change: change);

        Assert.False(candidate.NeedsReview);
        Assert.True(candidate.IsUndatedPostponement);
        Assert.Equal(body, candidate.Evidence);
        Assert.Null(candidate.Date);
        Assert.Equal(saved.RegistrationSessionId(saved.GetRegistrationSessions()[1]), Assert.Single(candidate.CancelledRegistrationSessionIds ?? []));
    }

    [Fact]
    public async Task AFinalCancellationSupersedingAReportedDelayIsNotAPostponement()
    {
        const string body = "此前通知古籍影印体验延期，新时间待定。现正式取消全部场次。";
        const string verdict = """[{"id":"r1","consistent":true,"calendar_change":"cancel","calendar_change_quote":"现正式取消全部场次。","cancellation_scope":"whole"}]""";
        var (candidate, _, _) = await Extract(false, true, body, verdict);
        Assert.False(candidate.NeedsReview);
        Assert.False(candidate.IsUndatedPostponement);
        Assert.True(candidate.CancelsWholeSchedule);
        Assert.Equal("现正式取消全部场次。", candidate.Evidence);
    }

    [Fact]
    public async Task AnUnverifiableCalendarChangeQuoteDoesNotConfirmPostponement()
    {
        const string body = "古籍影印体验的校样场延期，新时间待定。";
        const string verdict = """[{"id":"r1","consistent":true,"calendar_change":"postpone","calendar_change_quote":"原发布方确认改到下月。","cancellation_scope":"sessions","cancelled_sessions":["s2"]}]""";
        var (candidate, _, _) = await Extract(false, true, body, verdict, change: "postpone");
        Assert.True(candidate.NeedsReview);
        Assert.False(candidate.CancelsWholeSchedule);
        Assert.Empty(candidate.CancelledRegistrationSessionIds ?? []);
    }

    [Theory]
    [InlineData("""[{"id":"r1","consistent":true}]""")]
    [InlineData("""[{"id":"r1","consistent":true,"cancellation_scope":"sessions","cancelled_sessions":["s1","s8"]}]""")]
    [InlineData("""[{"id":"r1","consistent":true,"cancellation_scope":"whole","cancelled_sessions":["s2"]}]""")]
    public async Task IncompleteOrContradictoryReviewCannotCancelEvenOneSession(string verdict)
    {
        var (candidate, _, _) = await Extract(false, true, OneSession, verdict);
        Assert.True(candidate.NeedsReview);
        Assert.False(candidate.CancelsWholeSchedule);
        Assert.Empty(candidate.CancelledRegistrationSessionIds ?? []);
    }

    [Fact]
    public async Task ReviewRejectingHearsayCannotConfirmCancellation()
    {
        const string report = "听说古籍影印体验可能取消，等通知。";
        const string review = """[{"id":"r1","consistent":false,"reason":"发布者只在转述未经确认的说法。","cancellation_scope":"whole"}]""";
        var (candidate, _, _) = await Extract(true, false, report, review);
        Assert.True(candidate.NeedsReview);
        Assert.False(candidate.CancelsWholeSchedule);
        Assert.Empty(candidate.CancelledRegistrationSessionIds ?? []);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommunityRepostCannotCancelTheOrganizersScheduleEvenWithAConsistentVerdict(bool verifyWithProgram)
    {
        var (candidate, saved, _) = await Extract(true, verifyWithProgram, Whole, WholeReview, originalPublisher: false);
        Assert.Equal(saved.Id, candidate.CalendarCancellationTargetId);
        Assert.True(candidate.NeedsReview);
        Assert.False(candidate.CancelsWholeSchedule);
        Assert.Empty(candidate.CancelledRegistrationSessionIds ?? []);
    }

    private const string AuthoritativeWholeReview = """[{"id":"r1","consistent":true,"calendar_change":"cancel","calendar_change_quote":"古籍影印体验的全部场次取消。","cancellation_scope":"whole","authoritative":true}]""";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AnotherSendersCommunityCancelOfACommunityCardCountsOnceTheReviewJudgesItAuthoritative(bool crossGroup,
        bool chronological)
    {
        var (candidate, saved, review) = await Extract(true, true, Whole, AuthoritativeWholeReview, chronological,
            crossGroup: crossGroup && !chronological, originalPublisher: false);

        Assert.Equal(saved.Id, candidate.CalendarCancellationTargetId);
        Assert.False(candidate.NeedsReview);
        Assert.True(candidate.CancelsWholeSchedule);
        Assert.True(candidate.ReviewedCommunityAuthority);
        Assert.Contains("\"authority_check\":{", review, StringComparison.Ordinal);
        Assert.Contains("authoritative:true", review, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""[{"id":"r1","consistent":true,"calendar_change":"cancel","calendar_change_quote":"古籍影印体验的全部场次取消。","cancellation_scope":"whole","authoritative":false}]""")]
    [InlineData("""[{"id":"r1","consistent":false,"reason":"只是群友转述的传闻。"}]""")]
    public async Task AnotherSendersCommunityCancelTheReviewDoesNotConfirmWaitsForTheUser(string verdict)
    {
        var (candidate, _, _) = await Extract(true, true, Whole, verdict, originalPublisher: false);

        Assert.True(candidate.NeedsReview);
        Assert.False(candidate.CancelsWholeSchedule);
        Assert.False(candidate.ReviewedCommunityAuthority);
    }

    [Fact]
    public async Task TheCardsOwnPublisherNeedsNoAuthorityCheck()
    {
        var (candidate, _, review) = await Extract(true, true, Whole, WholeReview);

        Assert.True(candidate.CancelsWholeSchedule);
        Assert.False(candidate.ReviewedCommunityAuthority);
        Assert.DoesNotContain("\"authority_check\":{", review, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACommunityCancelOfAnOfficialCardWaitsForTheUserEvenWhenTheReviewCallsItAuthoritative()
    {
        var (candidate, _, review) = await Extract(true, true, Whole, AuthoritativeWholeReview, officialCard: true);

        Assert.True(candidate.NeedsReview);
        Assert.Equal(AcademicNoticeExtractor.UnverifiedCancellationPublisherReason, candidate.ReviewReason);
        Assert.False(candidate.CancelsWholeSchedule);
        Assert.DoesNotContain("\"authority_check\":{", review, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedReviewCannotReturnACancellation()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Extract(false, true, Whole, "not-json"));
    }

    private static async Task<(AcademicCandidate Candidate, AcademicItem Saved, string Review)> Extract(
        bool community, bool verifyWithProgram, string body, string verdict, bool chronological = false,
        bool crossGroup = false, bool originalPublisher = true, string change = "cancel", bool officialCard = false)
    {
        var oldSource = new AcademicSource("old", "101", "古籍社", new DateTimeOffset(2026, 10, 10, 4, 0, 0, TimeSpan.Zero),
            PublisherKey: new string('a', 64), IsCommunity: community && !officialCard);
        var source = oldSource with { MessageId = "current", SentAtUtc = oldSource.SentAtUtc.AddDays(1), IsCommunity = community,
            PublisherKey = originalPublisher ? oldSource.PublisherKey : new string('b', 64),
            GroupId = crossGroup ? "202" : oldSource.GroupId, GroupName = crossGroup ? "博物馆通知" : oldSource.GroupName };
        var supplement = oldSource with { MessageId = "supplement", PublisherKey = new string('b', 64),
            SentAtUtc = oldSource.SentAtUtc.AddHours(8) };
        const string oldText = "古籍影印体验报名，装订场10月21日，校样场10月22日。";
        var evidence = new AcademicScheduleEvidence(oldSource, oldText);
        var first = new AcademicRegistrationSession(new(2026, 10, 21), new(9, 0), null, null, null, evidence) { Title = "装订场" };
        var second = first with { Title = "校样场", Date = new(2026, 10, 22) };
        var value = new AcademicCandidate(Activity, AcademicItemKind.Task, oldText)
        {
            Registration = new(Activity) { Sessions = [first, second] }
        };
        var saved = new AcademicItem("saved-workshop", value, AcademicItemStatus.Active, [supplement, oldSource])
        {
            Disposition = AcademicItemDisposition.Held, Participation = AcademicParticipationDecision.Participating
        };
        saved = saved with { ConfirmedRegistrationSessionIds = [saved.RegistrationSessionId(second)] };
        var notice = new AcademicNotice(source, body)
        {
            CatalogSavedItems = [saved],
            SavedItemsForComparison = [new(Activity, value.Kind, null, null, null, null, null, null, null, null,
                Activity, null, IsOfficial: !community, IsCompleted: false) { ItemId = saved.Id, HasSessions = true }]
        };
        var draft = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        {
            title = Activity, kind = "task", change, evidence = body, needs_review = false,
            same_saved_item = community || crossGroup ? saved.Id : null, target_item = community || crossGroup ? null : saved.Id
        } } } });
        var client = new Client(draft, verdict);
        var extractor = new AcademicNoticeExtractor(client, null, reviewSchedules: true);
        var results = (community, chronological) switch
        {
            (true, true) => await extractor.ExtractCommunityChronologicalAsync([notice], [], default, null, null,
                LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, (_, _) => { }, verifyWithProgram, verifyWithAi: true),
            (true, false) => await extractor.ExtractCommunityAsync([notice], verifyWithProgram: verifyWithProgram, verifyWithAi: true),
            _ => await extractor.ExtractAsync([notice], verifyWithProgram: verifyWithProgram, verifyWithAi: true)
        };
        return (Assert.Single(results[source.MessageId]), saved, Assert.Single(client.Reviews));
    }

    private sealed class Client(string draft, string verdict) : ILocalAiClient
    {
        public List<string> Reviews { get; } = [];

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            var reviewing = request.Question.StartsWith(AcademicNoticeExtractor.ScheduleReviewQuestion, StringComparison.Ordinal);
            if (reviewing) Reviews.Add(request.Question);
            return Task.FromResult(new AiCompletion(reviewing ? verdict : draft, AiCompletionStatus.Completed, "stop"));
        }
    }
}
