using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicSavedSourceIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManualSessionTimeConflictAdoptsOnlyTheMatchedOccurrence(bool participate)
    {
        using var fixture = new Fixture();
        const string announcement = "报名截止到11月24日12时。测绘场11月25日9至10时，制图场11月26日15至17时。";
        var source = new AcademicSource("survey", FirstGroup, "学院通知", Start);
        var evidence = new AcademicScheduleEvidence(source, announcement);
        var first = new AcademicRegistrationSession(Day.AddDays(1), new(9, 0), new(10, 0), null, null, evidence)
            { Title = "测绘场" };
        var other = first with { Title = "制图场", Date = Day.AddDays(2), Time = new(15, 0), EndTime = new(17, 0) };
        var proposal = new AcademicScheduleProposal(true, first.Title!, first.Date, first.Time, first.EndTime, null,
            evidence, "请核对结束时间。");
        var signup = new AcademicCandidate("地理实习报名", AcademicItemKind.Task, announcement, Date: Day, Time: new(12, 0),
            DateRole: AcademicDateRole.Deadline, ScheduleEvidence: evidence)
        {
            Registration = new("地理实习") { Sessions = [first, other] },
            ScheduleProposals = [proposal]
        };
        fixture.Receive(new(source, announcement), signup);
        var original = Assert.Single(fixture.Store.Snapshot().Items);
        if (participate)
        {
            fixture.Store.SetParticipation(original.Id, true);
            fixture.Store.SetRegistrationSession(original.Id, first, true);
            fixture.Store.SetRegistrationSession(original.Id, other, true);
        }
        var userEnd = new TimeOnly(10, 20);
        fixture.Store.ResolveScheduleProposal(original.Id, proposal.Id, true, Visible,
            new(first.Title!, first.Date, first.Time, userEnd, first.Location));
        var edited = Assert.Single(fixture.Reopen().Snapshot().Items);
        var chosen = Assert.Single(edited.GetRegistrationSessions(), slot => slot.Title == first.Title);
        Assert.Equal(userEnd, chosen.EndTime);
        var slotId = edited.RegistrationSessionId(chosen);

        const string correction = "测绘场改为11月27日10点到11点。";
        var revisedSource = source with { MessageId = "new-slot", SentAtUtc = Start.AddMinutes(5) };
        var revisedEvidence = new AcademicScheduleEvidence(revisedSource, correction);
        var publication = new AcademicCandidate(first.Title!, AcademicItemKind.Event, correction,
            Date: Day.AddDays(3), Time: new(10, 0), EndTime: new(11, 0), DateRole: AcademicDateRole.Start,
            ScheduleEvidence: revisedEvidence)
        {
            SameSavedItemId = original.Id, RescheduledRegistrationSessionId = slotId,
            ConfirmedScheduleChange = true, ScheduleChangeAffectsPlans = true
        };
        fixture.Receive(new(revisedSource, correction), publication);
        var pending = Assert.Single(fixture.Reopen().Snapshot().Items);
        var reminder = Assert.Single(pending.UserScheduleUpdates ?? []);
        Assert.Equal(slotId, reminder.SessionId);
        Assert.Equal(userEnd, reminder.Previous.EndTime);
        Assert.Equal(revisedEvidence, reminder.CurrentEvidence);
        Assert.True(reminder.ReminderPending);
        AssertCalendar(pending, chosen);

        fixture.Store.AcknowledgeUserScheduleUpdate(original.Id, reminder.Key);
        var seen = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.False(Assert.Single(seen.UserScheduleUpdates ?? []).ReminderPending);
        AssertCalendar(seen, chosen);

        fixture.Store.AdoptUserScheduleUpdate(original.Id, reminder.Key);
        fixture.Store.AdoptUserScheduleUpdate(original.Id, reminder.Key);
        var adopted = Assert.Single(fixture.Reopen().Snapshot().Items);
        var revised = Assert.Single(adopted.GetRegistrationSessions(), slot => slot.Title == first.Title);
        Assert.Equal((publication.Date, publication.Time, publication.EndTime), ((DateOnly?)revised.Date, revised.Time, revised.EndTime));
        Assert.Equal(revisedEvidence, revised.Evidence);
        AssertCalendar(adopted, revised);

        // A repeated notice may have been reviewed while the old session ID was still current.
        var repeatSource = revisedSource with { MessageId = "resend-slot", SentAtUtc = Start.AddMinutes(7) };
        fixture.Receive(new(repeatSource, correction), publication with { ScheduleEvidence = new(repeatSource, correction) });
        var repeated = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.DoesNotContain(repeated.UserScheduleUpdates ?? [], entry => entry.ReminderPending);
        AssertCalendar(repeated, revised);

        void AssertCalendar(AcademicItem item, AcademicRegistrationSession expected)
        {
            Assert.Equal(original.Id, item.Id);
            Assert.Equal(edited.Participation, item.Participation);
            Assert.Equal(edited.GetDisposition(), item.GetDisposition());
            Assert.Equal((signup.Date, signup.Time, signup.DateRole), (item.Value.Date, item.Value.Time, item.Value.DateRole));
            Assert.Equal(2, item.GetRegistrationSessions().Count);
            var actual = Assert.Single(item.GetRegistrationSessions(), slot => slot.Title == expected.Title);
            Assert.Equal((expected.Date, expected.Time, expected.EndTime), (actual.Date, actual.Time, actual.EndTime));
            Assert.Contains(other, item.GetRegistrationSessions());
            Assert.Equal(participate, item.IsRegistrationSessionSelected(actual));
            Assert.Equal(participate, item.IsRegistrationSessionSelected(other));
            var calendar = item.GetCalendarItems().ToArray();
            if (!participate)
            {
                Assert.Empty(calendar);
                return;
            }
            var previous = edited.GetCalendarItems().ToArray();
            Assert.Equal(previous.Length, calendar.Length);
            var deadline = calendar.SingleOrDefault(row => row.Id == item.Id)?.Value;
            var previousDeadline = previous.SingleOrDefault(row => row.Id == item.Id)?.Value;
            Assert.Equal((previousDeadline?.Date, previousDeadline?.Time), (deadline?.Date, deadline?.Time));
            foreach (var slot in new[] { expected, other })
            {
                var child = Assert.Single(calendar, row => row.RegistrationItemId == item.Id && row.Value.Title == slot.Title);
                Assert.Equal(((DateOnly?)slot.Date, slot.Time, slot.EndTime), (child.Value.Date, child.Value.Time, child.Value.EndTime));
            }
        }
    }
}
