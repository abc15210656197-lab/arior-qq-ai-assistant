using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicSavedSourceIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoricalReadPreservesTheEditedOccurrenceAndStillEnrichesItsSibling(bool resummary)
    {
        using var fixture = new Fixture();
        var source = new AcademicSource("sessions", FirstGroup, "通知群", Start);
        const string text = "实践报名：两场均为9时开始，11时结束。";
        var citation = new AcademicScheduleEvidence(source, text);
        var first = new AcademicRegistrationSession(Day, new(9, 0), new(11, 0), null, null, citation) { Title = "第一场" };
        var second = first with { Title = "第二场", Date = Day.AddDays(1), EndTime = null };
        var proposal = new AcademicScheduleProposal(true, first.Title!, first.Date, first.Time, first.EndTime, null,
            citation, "核对结束时刻。");
        var signup = new AcademicCandidate("实践报名", AcademicItemKind.Task, text)
        {
            Registration = new("实践") { Sessions = [first, second] }, ScheduleProposals = [proposal]
        };
        fixture.Receive(new(source, text), signup);
        var id = Assert.Single(fixture.Store.Snapshot().Items).Id;
        fixture.Store.SetParticipation(id, true);
        fixture.Store.SetRegistrationSession(id, first, true);
        fixture.Store.ResolveScheduleProposal(id, proposal.Id, true, Visible,
            new(first.Title!, first.Date, first.Time, null, null));
        var edited = Assert.Single(fixture.Reopen().Snapshot().Items);
        var userSlot = Assert.Single(edited.GetRegistrationSessions(), slot => slot.Title == first.Title);
        Assert.NotNull(edited.UserTimeFor(edited.RegistrationSessionId(userSlot)));
        var extracted = signup with
        {
            ScheduleProposals = null,
            Registration = signup.Registration! with { Sessions = [first, second with { EndTime = new(11, 0) }] }
        };
        if (resummary)
        {
            var version = fixture.Store.Snapshot().AuthorizationVersion;
            fixture.Store.StartResummary(version, force: true);
            var batch = fixture.Store.GetResummaryBatch(Visible, version, 1);
            fixture.Store.ApplyResummaryBatch([(Assert.Single(batch.Targets), extracted)], version);
        }
        else
        {
            var batch = fixture.Store.GetItemRecheckBatch(id, Visible, Start.AddHours(1))!;
            fixture.Store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), extracted)], Visible, Start.AddHours(1));
        }
        var refreshed = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(userSlot, Assert.Single(refreshed.GetRegistrationSessions(), slot => slot.Title == first.Title));
        Assert.True(refreshed.IsRegistrationSessionSelected(userSlot));
        Assert.Equal(new TimeOnly(11, 0), Assert.Single(refreshed.GetRegistrationSessions(), slot => slot.Title == second.Title).EndTime);
        Assert.Equal(1, refreshed.GetCalendarItems().Count(row => row.RegistrationItemId == id));
    }

    [Fact]
    public void RecheckCannotChangeTheLengthOfAUserPlacedEventByFillingAnOldMissingEndTime()
    {
        using var fixture = new Fixture();
        var original = fixture.AddFirst();
        fixture.Store.SetItemDisposition(original.Id, AcademicItemDisposition.Held);
        fixture.Store.PlaceHeldItem(original.Id, Day, new(16, 0));
        var batch = fixture.Store.GetItemRecheckBatch(original.Id, Visible, Start.AddHours(1))!;
        var recovered = original.Value with { EndTime = new(20, 0), Details = "活动说明有所补充。" };
        fixture.Store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), recovered)], Visible, Start.AddHours(1));
        var stored = Assert.Single(fixture.Reopen().Snapshot().Items);
        var calendar = Assert.Single(stored.GetCalendarItems());
        Assert.Equal(recovered.Details, stored.Value.Details);
        Assert.Equal(new TimeOnly(16, 0), calendar.Value.Time);
        Assert.Null(calendar.Value.EndTime);
    }

    [Fact]
    public void RecheckCannotChangeTheLengthOfAUserPlacedEventThroughALegacyClockRepair()
    {
        using var fixture = new Fixture();
        var source = new AcademicSource("old-clock", FirstGroup, "通知群", Start);
        const string text = "11月24日活动的时间为18时到20时。";
        fixture.Receive(new(source, text), new AcademicCandidate("活动", AcademicItemKind.Event, text, Date: Day)
            .RequireReview(AcademicCandidate.UngroundedTimeReviewReason));
        var store = fixture.Store;
        var id = Assert.Single(store.Snapshot().Items).Id;
        store.SetItemDisposition(id, AcademicItemDisposition.Held);
        store.PlaceHeldItem(id, Day, new(15, 0));
        var old = Assert.Single(store.GetScheduleRepairItems([FirstGroup])!);
        var recovered = old.Value.ClearReview() with { Time = new(18, 0), EndTime = new(20, 0) };
        Assert.True(store.ApplyScheduleRepairs([FirstGroup], [(old, recovered)]));
        var reopened = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Null(reopened.Value.Time);
        var appointment = Assert.Single(reopened.GetCalendarItems());
        Assert.Equal(new TimeOnly(15, 0), appointment.Value.Time);
        Assert.Null(appointment.Value.EndTime);
    }
}
