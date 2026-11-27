using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicSavedSourceIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UserTimeTitleOnlyEditLetsTheOriginalReadCardFollowTheNewGroupTime(bool explicitTarget)
    {
        using var fixture = new Fixture();
        var first = fixture.AddFirst();
        const string personalTitle = "我想听的讲座";
        fixture.Store.SaveManual(first.Id, new(personalTitle, first.Value.Kind, "",
            Date: first.Value.Date, Time: first.Value.Time));
        fixture.Store.SetItemDisposition(first.Id, AcademicItemDisposition.Read);
        fixture.Reopen();

        ReceiveUserTimeCorrection(fixture, first, explicitTarget, 1, new(19, 0));
        var item = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(first.Id, item.Id);
        Assert.Equal(personalTitle, item.Value.Title);
        Assert.Equal(new TimeOnly(19, 0), item.Value.Time);
        Assert.Equal(AcademicItemDisposition.Read, item.GetDisposition());
        Assert.Empty(item.GetCalendarItems());
        Assert.DoesNotContain(item.UserScheduleUpdates ?? [], update => update.CanAdopt);
        Assert.Null(item.Participation);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void UserTimeIsKeptUntilExplicitAdoptionAndRepeatedNoticesDoNotResetIt(bool explicitTarget, bool read)
    {
        using var fixture = new Fixture();
        var first = fixture.AddFirst();
        // The published start is 18:30 and the user deliberately chooses 18:00.
        // A future notice at 19:00 must never be converted to 18:30 by preserving this difference.
        var personal = new TimeOnly(18, 0);
        var published = new TimeOnly(19, 0);
        fixture.Store.SaveManual(first.Id, new(first.Value.Title, first.Value.Kind, "", Date: Day, Time: personal));
        fixture.Store.SetItemDisposition(first.Id, read ? AcademicItemDisposition.Read : AcademicItemDisposition.Held);
        fixture.Reopen();
        var source = ReceiveUserTimeCorrection(fixture, first, explicitTarget, 1, published);

        var item = Assert.Single(fixture.Reopen().Snapshot().Items);
        var proposal = Assert.Single(item.UserScheduleUpdates ?? [], update => update.CanAdopt);
        Assert.True(proposal.ReminderPending);
        Assert.Equal(personal, proposal.Previous.Time);
        Assert.Equal(published, proposal.Current.Time);
        Assert.Equal(source, proposal.CurrentEvidence.Source);
        Assert.Contains("19:00", proposal.CurrentEvidence.Quote);
        Assert.Equal(personal, item.Value.Time);
        Assert.Equal(first.Id, item.Id);
        Assert.Null(item.Participation);
        if (read) Assert.Empty(item.GetCalendarItems());
        else Assert.Equal(personal, Assert.Single(item.GetCalendarItems()).Value.Time);

        fixture.Store.AcknowledgeUserScheduleUpdate(first.Id, proposal.Key);
        ReceiveUserTimeCorrection(fixture, first, explicitTarget, 2, published);
        var seen = Assert.Single(fixture.Reopen().Snapshot().Items);
        var same = Assert.Single(seen.UserScheduleUpdates ?? [], update => update.CanAdopt);
        Assert.False(same.ReminderPending);
        Assert.Equal(proposal.Key, same.Key);
        Assert.Equal(personal, seen.Value.Time);

        fixture.Store.AdoptUserScheduleUpdate(item.Id, same.Key);
        fixture.Store.AdoptUserScheduleUpdate(item.Id, same.Key);
        ReceiveUserTimeCorrection(fixture, first, explicitTarget, 3, published);
        var accepted = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(first.Id, accepted.Id);
        Assert.Equal(published, accepted.Value.Time);
        Assert.DoesNotContain(accepted.UserScheduleUpdates ?? [], update => update.CanAdopt || update.ReminderPending);
        Assert.Null(accepted.Participation);
        Assert.Equal(read ? AcademicItemDisposition.Read : AcademicItemDisposition.Held, accepted.GetDisposition());
        if (read) Assert.Empty(accepted.GetCalendarItems());
        else Assert.Equal(published, Assert.Single(accepted.GetCalendarItems()).Value.Time);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UserTimeOnTheWeekCalendarStaysAtItsChosenDayUntilTheLatestNoticeIsAdopted(bool moveWeekItem)
    {
        using var fixture = new Fixture();
        var first = fixture.AddFirst();
        var personalDay = Day.AddDays(-1);
        var personalTime = new TimeOnly(15, 15);
        fixture.Store.SetItemDisposition(first.Id, AcademicItemDisposition.Held);
        if (moveWeekItem) fixture.Store.RescheduleWeekItem(first.Id, personalDay, personalTime);
        else fixture.Store.PlaceHeldItem(first.Id, personalDay, personalTime);
        fixture.Reopen();

        ReceiveUserTimeCorrection(fixture, first, false, 1, new(18, 45));
        var item = Assert.Single(fixture.Reopen().Snapshot().Items);
        var firstProposal = Assert.Single(item.UserScheduleUpdates ?? [], update => update.CanAdopt);
        var projected = Assert.Single(item.GetCalendarItems());
        Assert.Equal((personalDay, personalTime), (projected.Value.Date, projected.Value.Time));
        Assert.Equal((personalDay, personalTime), (firstProposal.Previous.Date, firstProposal.Previous.Time));

        var finalDay = Day.AddDays(2);
        var finalTime = new TimeOnly(20, 0);
        ReceiveUserTimeCorrection(fixture, first, false, 2, finalTime, finalDay);
        fixture.Store.AdoptUserScheduleUpdate(first.Id, firstProposal.Key);
        var waiting = Assert.Single(fixture.Reopen().Snapshot().Items);
        var latest = Assert.Single(waiting.UserScheduleUpdates ?? [], update => update.CanAdopt);
        Assert.NotEqual(firstProposal.Key, latest.Key);
        var unchanged = Assert.Single(waiting.GetCalendarItems()).Value;
        Assert.Equal((personalDay, personalTime), (unchanged.Date, unchanged.Time));
        fixture.Store.AdoptUserScheduleUpdate(first.Id, latest.Key);
        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        var slot = Assert.Single(saved.GetCalendarItems());
        Assert.Equal((finalDay, finalTime), (slot.Value.Date, slot.Value.Time));
        Assert.Equal(first.Id, slot.Id);
        Assert.Null(saved.Participation);
    }

    [Fact]
    public void SharedOfficialSnapshotProducesOneAdoptableAlternativeForTwoMatchingCorrections()
    {
        using var fixture = new Fixture();
        var original = fixture.AddFirst();
        var personal = new TimeOnly(17, 0);
        fixture.Store.SaveManual(original.Id, new(original.Value.Title, original.Value.Kind, "", Date: Day, Time: personal));
        var sources = new[] { "batch1", "batch2" }.Select((id, index) => original.Sources[0] with
            { MessageId = id, SentAtUtc = Start.AddMinutes(10 + index) }).ToArray();
        foreach (var source in sources) Assert.True(fixture.Store.Enqueue(source));
        var jobs = fixture.Store.GetDueJobs(Start.AddMinutes(12), 5);
        Assert.Equal(2, jobs.Count);
        var context = jobs.ToDictionary(job => job.Source.MessageId,
            job => fixture.Store.GetModelContextItems(job, new HashSet<string>(), 8));
        Assert.All(context.Values, items => Assert.Equal(original.Id, Assert.Single(items).Id));
        var changes = jobs.Select(job => (job, (IReadOnlyList<AcademicCandidate>)[
            new(original.Value.Title, original.Value.Kind, "活动改为19时。", Date: Day, Time: new(19, 0),
                Change: AcademicChange.Update, ScheduleEvidence: new(job.Source, "活动改为19时。"))
                { TargetItemId = original.Id, ConfirmedScheduleChange = true, ScheduleChangeAffectsPlans = true }
        ])).ToArray();
        fixture.Store.ApplyBatch(changes, Start.AddMinutes(12), context);
        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal(personal, saved.Value.Time);
        var option = Assert.Single(saved.UserScheduleUpdates ?? []);
        Assert.True(option.ReminderPending && option.CanAdopt);
        Assert.Equal(new TimeOnly(19, 0), option.Current.Time);
        Assert.All(sources, source => Assert.Contains(source, saved.Sources));
    }

    [Fact]
    public void OldAdoptionButtonCannotReplaceANewerUserEdit()
    {
        using var fixture = new Fixture();
        var original = fixture.AddFirst();
        fixture.Store.SaveManual(original.Id, new(original.Value.Title, original.Value.Kind, "", Date: Day, Time: new(18, 0)));
        ReceiveUserTimeCorrection(fixture, original, false, 1, new(19, 0));
        var proposal = Assert.Single(Assert.Single(fixture.Store.Snapshot().Items).UserScheduleUpdates ?? []);
        var newPersonal = new TimeOnly(16, 45);
        fixture.Store.SaveManual(original.Id, new(original.Value.Title, original.Value.Kind, "", Date: Day, Time: newPersonal));
        var error = Record.Exception(() => fixture.Store.AdoptUserScheduleUpdate(original.Id, proposal.Key));
        Assert.True(error is null or InvalidOperationException, error?.ToString());
        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal(newPersonal, saved.Value.Time);
        Assert.Null(saved.Participation);
    }

    [Fact]
    public void HistoricalPlacementWithNoProvenanceKeepsTheExistingSlotUntilAdoption()
    {
        using var fixture = new Fixture();
        var first = fixture.AddFirst();
        var oldTime = new TimeOnly(16, 0);
        fixture.Store.SetItemDisposition(first.Id, AcademicItemDisposition.Held);
        fixture.Store.PlaceHeldItem(first.Id, Day, oldTime);
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState(Account);
        var legacy = JsonNode.Parse(payload!)!;
        var record = legacy["Items"]!.AsArray().Single()!.AsObject();
        Assert.True(record.Remove("UserSetPlacementTime"));
        fixture.Archive.WriteAcademicWorkflowState(Account, payload, legacy.ToJsonString(), [], []);
        fixture.Reopen();

        var published = new TimeOnly(20, 0);
        var source = ReceiveUserTimeCorrection(fixture, first, false, 1, published);
        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        var comparison = Assert.Single(saved.UserScheduleUpdates ?? []);
        Assert.True(comparison.PreviousTimeSourceUnrecorded);
        Assert.Equal(oldTime, comparison.Previous.Time);
        Assert.Equal(oldTime, Assert.Single(saved.GetCalendarItems()).Value.Time);
        Assert.Null(saved.UserTimeFor());
        Assert.Equal(source, comparison.CurrentEvidence.Source);
        fixture.Store.AdoptUserScheduleUpdate(saved.Id, comparison.Key);
        var adopted = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(first.Id, adopted.Id);
        Assert.Equal(published, Assert.Single(adopted.GetCalendarItems()).Value.Time);
    }

    private static AcademicSource ReceiveUserTimeCorrection(Fixture fixture, AcademicItem original,
        bool explicitTarget, int sequence, TimeOnly time, DateOnly? date = null)
    {
        var schedule = date ?? Day;
        var source = original.Sources[0] with { MessageId = $"correction-{sequence}", SentAtUtc = Start.AddMinutes(5 * sequence) };
        var text = $"发布方更正，活动时间改为{schedule:MM月dd日} {time:HH:mm}。";
        var candidate = new AcademicCandidate(original.Value.Title, original.Value.Kind, text,
            Date: schedule, Time: time, ScheduleEvidence: new(source, text), DateRole: AcademicDateRole.Start)
            { ConfirmedScheduleChange = true, ScheduleChangeAffectsPlans = true };
        if (explicitTarget)
        {
            Assert.True(fixture.Store.Enqueue(source));
            var job = Assert.Single(fixture.Store.GetDueJobs(source.SentAtUtc, 1));
            var catalog = fixture.Store.GetModelContextItems(job, new HashSet<string>(), 8);
            Assert.Contains(catalog, entry => entry.Id == original.Id);
            fixture.Store.ApplyBatch([(job, [candidate with { Change = AcademicChange.Update, TargetItemId = original.Id }])],
                source.SentAtUtc, new Dictionary<string, IReadOnlyList<AcademicItem>> { [source.MessageId] = catalog });
        }
        else fixture.Receive(new(source, text), candidate with { SameSavedItemId = original.Id });
        return source;
    }
}
