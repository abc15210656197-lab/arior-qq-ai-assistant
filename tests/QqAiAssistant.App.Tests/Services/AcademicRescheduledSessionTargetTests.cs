using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicRescheduledSessionTargetTests
{
    private const string Activity = "绘本创作工坊";
    private const string Post = "绘本创作工坊的装帧场改为11月26日15:00开始。";
    private const string Reminder = "绘本创作工坊的装帧场按原安排于11月25日14:00开始，请带好材料。";

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task ReviewCanSelectTheSameOriginalSessionForOfficialAndCommunityUpdates(bool community, bool verifyWithProgram,
        bool chronological)
    {
        var (result, original, previous) = await Extract(community, verifyWithProgram, Post, "s2", chronological: chronological);
        var slots = previous.GetProperty("sessions").EnumerateArray().ToArray();
        Assert.Equal(new[] { "s1", "s2" }, slots.Select(slot => slot.GetProperty("id").GetString()));
        Assert.Equal(new[] { "调色场", "装帧场" }, slots.Select(slot => slot.GetProperty("title").GetString()));
        Assert.Equal("deadline", previous.GetProperty("date_role").GetString());
        Assert.Equal("2026-11-21", previous.GetProperty("date").GetString());
        Assert.False(result.NeedsReview);
        Assert.Equal(original.Id, result.SameSavedItemId);
        Assert.Equal(original.RegistrationSessionId(original.GetRegistrationSessions()[1]), result.RescheduledRegistrationSessionId);
        Assert.Equal(AcademicDateRole.Start, result.DateRole);
        Assert.Equal(new DateOnly(2026, 11, 26), result.Date);
        Assert.Equal(new TimeOnly(15, 0), result.Time);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("s8", true)]
    [InlineData("s2", false)]
    public async Task AnUnresolvedOrRejectedScopeCannotSelectASessionEvenWhenOnlyOneIsOnTheCalendar(string? alias, bool consistent)
    {
        var (result, original, _) = await Extract(false, true, Post, alias, consistent, selected: true);
        Assert.Single(original.ConfirmedRegistrationSessionIds!.Value);
        Assert.Null(result.RescheduledRegistrationSessionId);
        Assert.True(result.NeedsReview);
        Assert.False(result.ConfirmedScheduleChange);
        if (consistent)
        {
            Assert.True(result.UnresolvedRescheduledRegistrationSession);
            Assert.Equal(original.Id, result.SameSavedItemId);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReaffirmingAnExistingSessionDoesNotBecomeAReschedule(bool community)
    {
        var (result, original, _) = await Extract(community, false, Reminder, "s2", supplement: true);
        Assert.Null(result.RescheduledRegistrationSessionId);
        Assert.False(result.ConfirmedScheduleChange);
        Assert.False(result.ExplicitScheduleCorrection);
        Assert.Equal(original.Id, result.SameSavedItemId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutIndependentReviewAChangedOccurrenceRemainsUnresolvedOnTheSignupCard(bool community)
    {
        var (result, original, _) = await Extract(community, true, Post, null, selected: true, verifyWithAi: false);
        Assert.Null(result.RescheduledRegistrationSessionId);
        Assert.True(result.UnresolvedRescheduledRegistrationSession);
        Assert.Equal(original.Id, result.SameSavedItemId);
        Assert.False(result.ConfirmedScheduleChange);
    }

    [Fact]
    public async Task OnlyExplicitlyTimedSessionCarriesItsUserTimeIntoTheIndependentReview()
    {
        var (_, _, previous) = await Extract(false, false, Post, "s2", manualFirst: true);
        var sessions = previous.GetProperty("sessions");
        Assert.Equal("14:00", sessions[0].GetProperty("user_set_time").GetProperty("time").GetString());
        Assert.False(sessions[1].TryGetProperty("user_set_time", out _));
        Assert.False(previous.TryGetProperty("user_set_time", out _));
    }

    private static async Task<(AcademicCandidate Result, AcademicItem Original, JsonElement Previous)> Extract(
        bool community, bool verifyWithProgram, string body, string? alias, bool consistent = true,
        bool supplement = false, bool selected = false, bool verifyWithAi = true, bool manualFirst = false, bool chronological = false)
    {
        var source = new AcademicSource("old", "93103", Activity, new DateTimeOffset(2026, 11, 16, 1, 0, 0, TimeSpan.Zero),
            PublisherKey: new string('A', 64), IsCommunity: community);
        const string announcement = "绘本创作工坊报名截至11月21日18:00。调色场和装帧场均在11月25日14:00开始。";
        var evidence = new AcademicScheduleEvidence(source, announcement);
        // Both occurrences have identical old times. Even a calendar selection cannot identify the publisher's intent.
        var first = new AcademicRegistrationSession(new(2026, 11, 25), new(14, 0), null, null, null, evidence) { Title = "调色场" };
        var second = first with { Title = "装帧场" };
        var signup = new AcademicCandidate(Activity, AcademicItemKind.Task, announcement, Date: new(2026, 11, 21),
            Time: new(18, 0), DateRole: AcademicDateRole.Deadline, ScheduleEvidence: evidence)
            { Registration = new(Activity) { Sessions = [first, second] } };
        var original = new AcademicItem("original-workshop", signup, AcademicItemStatus.Active, [source])
            { Disposition = selected ? AcademicItemDisposition.Held : AcademicItemDisposition.Read };
        if (manualFirst) original = original.WithSessionUserTime(original.RegistrationSessionId(first), true);
        if (selected) original = original with { Participation = AcademicParticipationDecision.Participating,
            ConfirmedRegistrationSessionIds = [original.RegistrationSessionId(first)] };
        var notice = new AcademicNotice(source with { MessageId = "next", SentAtUtc = source.SentAtUtc.AddDays(1) }, body)
        {
            CatalogSavedItems = [original],
            SavedItemsForComparison = [new(Activity, signup.Kind, null, null, signup.DateRole, signup.Date, signup.Time,
                null, null, null, Activity, null, IsOfficial: !community, IsCompleted: false)
                { ItemId = original.Id, WireId = "w1", HasSessions = true }]
        };
        var clock = supplement ? "14:00" : "15:00";
        var extraction = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        {
            title = Activity, kind = "event", change = "update", target_item = community ? null : "w1",
            same_saved_item = community ? "w1" : null, date = supplement ? "2026-11-25" : "2026-11-26",
            date_quote = supplement ? "11月25日" : "11月26日", time = clock, time_quote = clock,
            date_role = "start", evidence = body, needs_review = false
        } } } });
        var verdict = JsonSerializer.Serialize(new[] { new { id = "r1", consistent, supplement, rescheduled_session = alias,
            reason = consistent ? null : "通知没有确认场次变动。" } });
        var client = new Model(extraction, verdict);
        var extractor = new AcademicNoticeExtractor(client, null, reviewSchedules: verifyWithAi);
        var results = (community, chronological) switch
        {
            (true, true) => await extractor.ExtractCommunityChronologicalAsync([notice], [], default, null, null,
                LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, (_, _) => { }, verifyWithProgram, verifyWithAi),
            (true, false) => await extractor.ExtractCommunityAsync([notice], verifyWithProgram: verifyWithProgram, verifyWithAi: verifyWithAi),
            _ => await extractor.ExtractAsync([notice], verifyWithProgram: verifyWithProgram, verifyWithAi: verifyWithAi)
        };
        if (!verifyWithAi) Assert.Empty(client.PreviousItems);
        return (Assert.Single(results[notice.Source.MessageId]), original, verifyWithAi ? Assert.Single(client.PreviousItems) : default);
    }

    private sealed class Model(string extraction, string verdict) : ILocalAiClient
    {
        internal List<JsonElement> PreviousItems { get; } = [];

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (request.AcademicSavedItemComparisons.Count != 0)
                return Task.FromResult(new AiCompletion(extraction, AiCompletionStatus.Completed, "stop"));
            var start = request.Question.LastIndexOf("\n[", StringComparison.Ordinal);
            Assert.True(start >= 0);
            using var claims = JsonDocument.Parse(request.Question[(start + 1)..]);
            PreviousItems.Add(Assert.Single(claims.RootElement.EnumerateArray()).GetProperty("previous").Clone());
            return Task.FromResult(new AiCompletion(verdict, AiCompletionStatus.Completed, "stop"));
        }
    }
}
