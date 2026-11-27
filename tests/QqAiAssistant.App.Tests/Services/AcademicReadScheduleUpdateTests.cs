using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicSavedSourceIntegrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReadActivityTimeChangeUsesOneCardAndOnlyTheRequestedReminder(bool ordinaryGroup, bool affectsPlans)
    {
        using var fixture = new Fixture(ordinaryGroup);
        var original = fixture.AddFirst(communitySource: ordinaryGroup);
        fixture.Store.SetItemDisposition(original.Id, AcademicItemDisposition.Held);
        fixture.Store.SetItemDisposition(original.Id, AcademicItemDisposition.Read);
        var notice = fixture.Notice("分享时间调整到19:00。", Publisher);
        var change = new AcademicCandidate(original.Value.Title, AcademicItemKind.Event, notice.Text,
            Date: Day, Time: new(19, 0), DateRole: AcademicDateRole.Start, ScheduleEvidence: new(notice.Source, notice.Text))
        {
            SameSavedItemId = original.Id, ConfirmedScheduleChange = !ordinaryGroup,
            ExplicitScheduleCorrection = ordinaryGroup, ScheduleChangeAffectsPlans = affectsPlans
        };
        fixture.Receive(notice, change);
        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        var update = Assert.IsType<AcademicReadScheduleUpdate>(saved.ReadScheduleUpdate);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal(AcademicItemDisposition.Read, saved.GetDisposition());
        Assert.Equal(AcademicItemDisposition.Held, saved.ReadReturnDisposition);
        Assert.Null(saved.Participation);
        Assert.Empty(saved.GetCalendarItems());
        Assert.Equal(new TimeOnly(19, 0), saved.CalendarPlacement?.Time);
        Assert.Equal(original.Value.Time, update.Previous.Time);
        Assert.Equal(saved.Value.Time, update.Current.Time);
        Assert.Equal(original.Value.ScheduleEvidence, update.PreviousEvidence);
        Assert.Equal(change.ScheduleEvidence, update.CurrentEvidence);
        Assert.Equal(affectsPlans, update.ReminderPending);
        if (!ordinaryGroup)
        {
            Assert.Null(Assert.Single(fixture.Store.Snapshot(availableGroupIds: new HashSet<string> { FirstGroup }).Items).ReadScheduleUpdate);
            if (affectsPlans) Assert.Throws<InvalidOperationException>(() => fixture.Store.AcknowledgeScheduleUpdate(saved.Id,
                update.Key, new HashSet<string> { FirstGroup }));
        }

        fixture.Store.AcknowledgeScheduleUpdate(saved.Id, update.Key);
        fixture.Store.AcknowledgeScheduleUpdate(saved.Id, update.Key);
        var repeat = notice.Source with { MessageId = "repeat", SentAtUtc = notice.Source.SentAtUtc.AddMinutes(3) };
        fixture.Receive(new(repeat, notice.Text), change with { ScheduleEvidence = new(repeat, notice.Text) });
        var repeated = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(update.Key, repeated.ReadScheduleUpdate?.Key);
        Assert.False(repeated.ReadScheduleUpdate!.ReminderPending);
        Assert.Empty(repeated.GetCalendarItems());

        var second = repeat with { MessageId = "latest", SentAtUtc = repeat.SentAtUtc.AddMinutes(3) };
        fixture.Receive(new(second, "现改为20:00。"), change with { Time = new(20, 0), Evidence = "现改为20:00。",
            ScheduleEvidence = new(second, "现改为20:00。"), ScheduleChangeAffectsPlans = true });
        fixture.Store.AcknowledgeScheduleUpdate(saved.Id, update.Key);
        var latest = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.True(latest.ReadScheduleUpdate!.ReminderPending);
        Assert.Equal(new TimeOnly(19, 0), latest.ReadScheduleUpdate.Previous.Time);
        Assert.Equal(change.ScheduleEvidence, latest.ReadScheduleUpdate.PreviousEvidence);
        Assert.Equal(new TimeOnly(20, 0), latest.ReadScheduleUpdate.Current.Time);
        fixture.Store.RestoreReadItem(saved.Id);
        var restored = Assert.Single(Assert.Single(fixture.Reopen().Snapshot().Items).GetCalendarItems());
        Assert.Equal(original.Id, restored.Id);
        Assert.Equal(new TimeOnly(20, 0), restored.Value.Time);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitOfficialUpdateFindsTheCurrentOrLegacyReadEvent(bool legacy)
    {
        using var fixture = new Fixture();
        var original = fixture.AddFirst();
        if (legacy) fixture.Store.Dismiss(original.Id);
        else fixture.Store.SetItemDisposition(original.Id, AcademicItemDisposition.Read);
        fixture.Reopen();
        var source = original.Sources[0] with { MessageId = "newtime", SentAtUtc = Start.AddMinutes(4) };
        Assert.True(fixture.Store.Enqueue(source));
        var job = Assert.Single(fixture.Store.GetDueJobs(source.SentAtUtc, 1));
        var targets = fixture.Store.GetModelContextItems(job, new HashSet<string>(), 8);
        Assert.Equal(original.Id, Assert.Single(targets).Id);
        var candidate = new AcademicCandidate(original.Value.Title, AcademicItemKind.Event, "原来的分享会改到19点。",
            Date: Day, Time: new(19, 0), DateRole: AcademicDateRole.Start, Change: AcademicChange.Update)
            { TargetItemId = original.Id, ScheduleChangeAffectsPlans = true };
        fixture.Store.ApplyBatch([(job, [candidate])], source.SentAtUtc,
            new Dictionary<string, IReadOnlyList<AcademicItem>> { [source.MessageId] = targets });
        var updated = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(original.Id, updated.Id);
        Assert.Equal(AcademicItemDisposition.Read, updated.GetDisposition());
        Assert.Empty(updated.GetCalendarItems());
        Assert.Equal(new TimeOnly(19, 0), updated.Value.Time);
        Assert.True(updated.ReadScheduleUpdate!.ReminderPending);
        Assert.Equal(source, updated.ReadScheduleUpdate.CurrentEvidence.Source);
        Assert.Equal(candidate.Evidence, updated.ReadScheduleUpdate.CurrentEvidence.Quote);
        Assert.Null(updated.Participation);
    }

    [Fact]
    public void TwoOfficialNoticesUsingTheSameSnapshotKeepOneAcknowledgmentAndBothCitations()
    {
        using var fixture = new Fixture();
        var original = fixture.AddFirst();
        fixture.Store.SetItemDisposition(original.Id, AcademicItemDisposition.Read);
        var sources = new[] { "firstCorrection", "secondCorrection" }.Select((id, index) => original.Sources[0] with
            { MessageId = id, SentAtUtc = Start.AddMinutes(3 + index) }).ToArray();
        foreach (var source in sources) Assert.True(fixture.Store.Enqueue(source));
        var jobs = fixture.Store.GetDueJobs(Start.AddMinutes(6), 8).ToArray();
        var context = jobs.ToDictionary(job => job.Source.MessageId,
            job => fixture.Store.GetModelContextItems(job, new HashSet<string>(), 8));
        var change = new AcademicCandidate(original.Value.Title, AcademicItemKind.Event, "改到明晚19时。",
            Date: Day.AddDays(1), Time: new(19, 0), Change: AcademicChange.Update)
            { TargetItemId = original.Id, ScheduleChangeAffectsPlans = true };
        fixture.Store.ApplyBatch(jobs.Select(job => (job, (IReadOnlyList<AcademicCandidate>)[change])).ToArray(),
            Start.AddMinutes(6), context);
        var item = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(3, item.Sources.Count);
        Assert.Equal(original.Id, item.Id);
        Assert.True(item.ReadScheduleUpdate!.ReminderPending);
        Assert.Equal(original.Value.Date, item.ReadScheduleUpdate.Previous.Date);
        Assert.Equal(Day.AddDays(1), item.Value.Date);
    }

    [Fact]
    public void ReadActivityMovesItsAlreadySelectedDirectRegistrationWithoutAddingParticipation()
    {
        using var fixture = new Fixture();
        var source = new AcademicSource("schedule", FirstGroup, "学院通知", Start);
        var evidence = new AcademicScheduleEvidence(source, "11月24日9时开始。");
        fixture.Receive(new(source, evidence.Quote), new("导览", AcademicItemKind.Event, evidence.Quote, Date: Day,
            Time: new(9, 0), ScheduleEvidence: evidence) { Registration = new("导览") });
        var original = Assert.Single(fixture.Store.Snapshot().Items);
        fixture.Store.SetParticipation(original.Id, true);
        var first = Assert.Single(original.GetRegistrationSessions());
        fixture.Store.SetRegistrationSession(original.Id, first, true);
        fixture.Store.SetItemDisposition(original.Id, AcademicItemDisposition.Read);
        var notice = fixture.Notice("导览改为10时。");
        fixture.Receive(notice, new("导览", AcademicItemKind.Event, notice.Text, Date: Day, Time: new(10, 0),
            ScheduleEvidence: new(notice.Source, notice.Text)) { SameSavedItemId = original.Id,
            ConfirmedScheduleChange = true, ScheduleChangeAffectsPlans = true });
        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(AcademicItemDisposition.Read, saved.GetDisposition());
        Assert.Empty(saved.GetCalendarItems());
        var moved = Assert.Single(saved.GetRegistrationSessions());
        Assert.Equal(new TimeOnly(10, 0), moved.Time);
        Assert.True(saved.IsRegistrationSessionSelected(moved));
        fixture.Store.RestoreReadItem(original.Id);
        var row = Assert.Single(Assert.Single(fixture.Reopen().Snapshot().Items).GetCalendarItems());
        Assert.Equal(new TimeOnly(10, 0), row.Value.Time);
        Assert.Equal(original.Id, row.Id);
    }

    [Fact]
    public void LegacyReadSignupRemainsAvailableForMatchingItsOriginalCard()
    {
        using var fixture = new Fixture();
        var source = new AcademicSource("signup", FirstGroup, "学院通知", Start);
        var value = new AcademicCandidate("导览报名", AcademicItemKind.Task, "导览报名截止11月24日。",
            Date: Day, DateRole: AcademicDateRole.Deadline) { Registration = new("导览") };
        fixture.Receive(new(source, value.Evidence), value);
        var original = Assert.Single(fixture.Store.Snapshot().Items);
        fixture.Store.Dismiss(original.Id);
        fixture.Reopen();
        var notice = fixture.Notice("导览报名补充说明。");
        Assert.Equal(original.Id, Assert.Single(notice.SavedItemsForComparison).ItemId);
        var item = Assert.Single(fixture.Store.Snapshot().Items);
        Assert.Equal(AcademicItemDisposition.Read, item.GetDisposition());
        Assert.Empty(item.GetCalendarItems());
    }
}
