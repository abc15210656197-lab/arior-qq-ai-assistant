using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicWorkflowScheduleProposalTests : IDisposable
{
    private const string Group = "21201";
    private static readonly HashSet<string> Visible = [Group];
    private static readonly DateTimeOffset Sent = new(2026, 11, 18, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Date = new(2026, 11, 24);
    private static readonly AcademicSource Source = new("notice", Group, "科学交流", Sent);
    private static readonly AcademicScheduleEvidence Evidence = new(Source, "11月24日下午在理科楼举行，图文中的具体时段需要核对。");

    private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-proposal-" + Guid.NewGuid().ToString("N") + ".db");
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private EncryptedMessageArchive? _archive;

    [Fact]
    public void ASelectedSessionIsShownToTheModelAndIdenticalSuggestionsDoNotReturnToReview()
    {
        var store = Open();
        var selected = new AcademicRegistrationSession(Date, new(14, 0), new(15, 30), "理科楼", null, Evidence)
            { Title = "矿物测绘交流" };
        var duplicate = Proposal(true) with { EndTime = null };
        var moved = duplicate with { Time = new TimeOnly(15, 0) };
        var changedVenue = duplicate with { Location = "图书馆" };
        var item = Seed(store, new AcademicCandidate("开放日报名", AcademicItemKind.Task, Evidence.Quote)
        {
            Registration = new("开放日") { Sessions = [selected] }, ScheduleProposals = [duplicate, moved, changedVenue]
        });
        Assert.Equal(3, item.PendingScheduleProposals.Count);
        store.SetParticipation(item.Id, true);
        store.SetRegistrationSession(item.Id, selected, true);
        var saved = Assert.Single(Open().Snapshot().Items);
        Assert.Equal(new[] { moved.Id, changedVenue.Id }, saved.PendingScheduleProposals.Select(proposal => proposal.Id));
        var calendar = Assert.Single(saved.GetCalendarItems());
        Assert.Equal((selected.Date, selected.Time, selected.Location), (calendar.Value.Date!.Value, calendar.Value.Time, calendar.Value.Location));

        store = Open();
        var reminders = new List<AcademicNotice> { new(Source with { MessageId = "reminder", SentAtUtc = Sent.AddMinutes(1) },
            "开放日的矿物测绘交流在理科楼举行。") };
        store.AttachSavedItemComparisons(reminders, Visible);
        var comparison = Assert.Single(reminders[0].SavedItemsForComparison);
        Assert.Equal(item.Id, comparison.ItemId);
        Assert.True(comparison.HasSessions);
        Assert.Empty(comparison.ScheduledSessions);
        var round1Request = new AiRequest("gpt-6.1-terra", "整理通知", [new("m1", reminders[0].Text)])
            { IsAcademicExtraction = true, AcademicSavedItemComparisons = [comparison] };
        var round1Wire = AcademicExtractionWire.BuildUserContent(round1Request, new());
        Assert.Contains("\"has_sessions\":true", round1Wire, StringComparison.Ordinal);
        Assert.DoesNotContain("\"scheduled_sessions\"", round1Wire, StringComparison.Ordinal);

        var detail = Assert.Single(store.ResolveSavedItemDetails(reminders[0], [comparison.WireId ?? comparison.ItemId!], Visible, out var rejected));
        Assert.Equal(0, rejected);
        var slot = Assert.Single(detail.ScheduledSessions);
        Assert.Equal((selected.Title, selected.Date, selected.Time), (slot.Title, slot.Date, slot.Time));
        var round2Request = round1Request with { AcademicExpandedSavedItems = [new("m1", detail)] };
        var round2Wire = AcademicExtractionWire.BuildUserContent(round2Request, new());
        Assert.Contains("\"expanded_saved_items\"", round2Wire, StringComparison.Ordinal);
        Assert.Contains("\"scheduled_sessions\"", round2Wire, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AcceptingOneProgrammeSlotDoesNotEnrolOrMoveTheParent(bool alreadyRead)
    {
        var store = Open();
        var proposed = Proposal(true);
        var prior = new AcademicRegistrationSession(Date, new(9, 0), new(10, 0), "教学楼", null,
            new(Source, "11月24日上午9点至10点在教学楼举行。")) { Title = "标本鉴定" };
        var item = Seed(store, new AcademicCandidate("开放日报名", AcademicItemKind.Task, Evidence.Quote)
        {
            Registration = new("开放日") { Sessions = [prior] }, ScheduleProposals = [proposed]
        });
        if (alreadyRead)
        {
            store.SetParticipation(item.Id, true);
            store.SetRegistrationSession(item.Id, prior, true);
            store.SetItemDisposition(item.Id, AcademicItemDisposition.Read);
        }
        store.ResolveScheduleProposal(item.Id, proposed.Id, true, Visible);
        store = Open();
        store.ResolveScheduleProposal(item.Id, proposed.Id, true, Visible);
        var saved = Assert.Single(store.Snapshot().Items);
        var sessions = saved.GetRegistrationSessions();
        Assert.Equal(2, sessions.Count);
        var accepted = Assert.Single(sessions, s => s.Title == proposed.Title);
        Assert.Equal((proposed.Date, proposed.Time, proposed.EndTime, proposed.Location),
            ((DateOnly?)accepted.Date, accepted.Time, accepted.EndTime, accepted.Location));
        Assert.True(accepted.Evidence.IsUserCorrected);
        Assert.Equal(Evidence.Quote, accepted.Evidence.Quote);
        Assert.False(saved.IsRegistrationSessionSelected(accepted));
        Assert.Equal(alreadyRead, saved.IsRegistrationSessionSelected(prior));
        Assert.Equal(alreadyRead ? AcademicItemDisposition.Read : AcademicItemDisposition.Pending, saved.GetDisposition());
        Assert.Equal(alreadyRead ? AcademicParticipationDecision.Participating : (AcademicParticipationDecision?)null, saved.Participation);
        Assert.Empty(saved.GetCalendarItems());
        Assert.Empty(saved.PendingScheduleProposals);
        Assert.Contains(proposed.Id, saved.ReviewedScheduleProposalIds!.Value);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReviewingTheMainSchedulePersistsOnlyTheChosenDetails(bool accept, bool edit)
    {
        var store = Open();
        var proposal = Proposal(false);
        var original = new AcademicCandidate("理科楼讲座", AcademicItemKind.Event, Evidence.Quote, Date: Date.AddDays(-1),
            Time: new(10, 0), EndTime: new(11, 0), Location: "原教室", DateRole: AcademicDateRole.Start)
        { ScheduleProposals = [proposal] };
        var item = Seed(store, original);
        store.SetItemDisposition(item.Id, AcademicItemDisposition.Read);
        var correction = edit ? new AcademicScheduleCorrection(proposal.Title, Date.AddDays(1), new(16, 0), new(17, 0), "校史馆") : null;
        store.ResolveScheduleProposal(item.Id, proposal.Id, accept, Visible, correction);
        var saved = Assert.Single(Open().Snapshot().Items);
        Assert.Equal(accept ? correction?.Date ?? proposal.Date : original.Date, saved.Value.Date);
        Assert.Equal(accept ? correction?.Time ?? proposal.Time : original.Time, saved.Value.Time);
        Assert.Equal(accept ? correction?.EndTime ?? proposal.EndTime : original.EndTime, saved.Value.EndTime);
        Assert.Equal(accept ? correction?.Location ?? proposal.Location : original.Location, saved.Value.Location);
        if (accept)
        {
            var confirmed = Assert.IsType<AcademicScheduleEvidence>(saved.Value.ScheduleEvidence);
            Assert.True(confirmed.IsUserCorrected);
            Assert.Equal(proposal.Evidence.Quote, confirmed.Quote);
        }
        Assert.Equal(AcademicItemDisposition.Read, saved.GetDisposition());
        Assert.Empty(saved.GetCalendarItems());
        Assert.Empty(saved.PendingScheduleProposals);
        Assert.Contains(proposal.Id, saved.ReviewedScheduleProposalIds!.Value);
    }

    [Fact]
    public void AcceptingOnlyAVenueRetainsTheExistingScheduleAndItsProof()
    {
        var store = Open();
        var venue = Proposal(false) with { Date = null, Time = null, EndTime = null };
        var oldProof = new AcademicScheduleEvidence(Source, "11月23日10:00至11:00举行交流。");
        var value = new AcademicCandidate("场馆交流", AcademicItemKind.Event, oldProof.Quote, Date: Date.AddDays(-1),
            Time: new(10, 0), EndTime: new(11, 0), DateRole: AcademicDateRole.Start, ScheduleEvidence: oldProof)
            { ScheduleProposals = [venue] };
        var item = Seed(store, value);
        store.ResolveScheduleProposal(item.Id, venue.Id, true, Visible);
        var saved = Assert.Single(Open().Snapshot().Items);
        Assert.Equal(venue.Location, saved.Value.Location);
        Assert.Equal((value.Date, value.Time, value.EndTime, oldProof),
            (saved.Value.Date, saved.Value.Time, saved.Value.EndTime, saved.Value.ScheduleEvidence));
        Assert.Empty(saved.PendingScheduleProposals);
    }

    [Fact]
    public void AnUnanchoredClockRequiresADateBeforeTheSuggestionCanBeAccepted()
    {
        var store = Open();
        var clock = Proposal(false) with { Date = null };
        var item = Seed(store, new AcademicCandidate("模型制作", AcademicItemKind.Event, Evidence.Quote)
            { ScheduleProposals = [clock] });
        Assert.Throws<ArgumentException>(() => store.ResolveScheduleProposal(item.Id, clock.Id, true, Visible));
        var saved = Assert.Single(Open().Snapshot().Items);
        Assert.Null(saved.Value.Date);
        Assert.Null(saved.Value.Time);
        Assert.Equal(clock.Id, Assert.Single(saved.PendingScheduleProposals).Id);
    }

    [Fact]
    public void AnUnparsedSessionClockIsPreservedUntilTheUserGivesTheIntendedTime()
    {
        var store = Open();
        var proposal = Proposal(true) with { Time = null, EndTime = null, UnparsedModelTiming = "下午" };
        var distinct = proposal with { UnparsedModelTiming = "傍晚" };
        var item = Seed(store, new AcademicCandidate("开放日报名", AcademicItemKind.Task, Evidence.Quote)
            { Registration = new("开放日"), ScheduleProposals = [proposal, distinct] });

        Assert.NotEqual(proposal.Id, distinct.Id);
        Assert.Throws<ArgumentException>(() => store.ResolveScheduleProposal(item.Id, proposal.Id, true, Visible));
        var pending = Assert.Single(Open().Snapshot().Items);
        Assert.Empty(pending.GetRegistrationSessions());
        Assert.Contains(pending.PendingScheduleProposals, entry => entry.Id == proposal.Id && entry.UnparsedModelTiming == "下午");

        var edit = new AcademicScheduleCorrection(proposal.Title, proposal.Date, new(16, 0), new(17, 0), proposal.Location);
        Open().ResolveScheduleProposal(item.Id, proposal.Id, true, Visible, edit);
        var saved = Assert.Single(Open().Snapshot().Items);
        Assert.Equal(new TimeOnly(16, 0), Assert.Single(saved.GetRegistrationSessions()).Time);
        Assert.Equal(distinct.Id, Assert.Single(saved.PendingScheduleProposals).Id);
        Assert.Empty(saved.GetCalendarItems());
    }

    [Fact]
    public void ConfirmingOnlyTheDateRolePreservesTheClockAndUpdatesItsMeaning()
    {
        var store = Open();
        var proposal = Proposal(false) with
            { Date = null, Time = null, EndTime = null, Location = null, DateRole = AcademicDateRole.Deadline };
        var notice = new AcademicCandidate("提交交流材料", AcademicItemKind.Task, Evidence.Quote,
            Date: Date, Time: new(12, 0), DateRole: AcademicDateRole.Start) { ScheduleProposals = [proposal] };
        var item = Seed(store, notice);
        store.ResolveScheduleProposal(item.Id, proposal.Id, true, Visible);
        var saved = Assert.Single(Open().Snapshot().Items);
        Assert.Equal((notice.Date, notice.Time), (saved.Value.Date, saved.Value.Time));
        Assert.Equal(AcademicDateRole.Deadline, saved.Value.DateRole);
        Assert.Empty(saved.PendingScheduleProposals);
    }

    [Theory]
    [InlineData("end")]
    [InlineData("date")]
    [InlineData("start")]
    [InlineData("venue")]
    public void OnlyAnExplicitEndTimeCorrectionKeepsTheExistingSlotChoice(string change)
    {
        var store = Open();
        var old = new AcademicRegistrationSession(Date, new(14, 0), new(15, 30), "理科楼", null, Evidence)
            { Title = "矿物测绘交流" };
        var proposal = Proposal(true) with
        {
            Date = change == "date" ? Date.AddDays(1) : old.Date,
            Time = change == "start" ? new(14, 30) : old.Time,
            EndTime = change == "end" ? new(16, 0) : old.EndTime,
            Location = change == "venue" ? "校史馆" : old.Location
        };
        var item = Seed(store, new AcademicCandidate("开放日报名", AcademicItemKind.Task, Evidence.Quote)
            { Registration = new("开放日") { Sessions = [old] }, ScheduleProposals = [proposal] });
        store.SetParticipation(item.Id, true);
        store.SetRegistrationSession(item.Id, old, true);
        store.ResolveScheduleProposal(item.Id, proposal.Id, true, Visible);

        var saved = Assert.Single(Open().Snapshot().Items);
        var sessions = saved.GetRegistrationSessions();
        var updated = Assert.Single(sessions, s => s.Date == proposal.Date && s.Time == proposal.Time &&
            s.EndTime == proposal.EndTime && s.Location == proposal.Location);
        Assert.Equal(change == "end", saved.IsRegistrationSessionSelected(updated));
        if (change != "end")
        {
            Assert.Contains(old, sessions);
            Assert.True(saved.IsRegistrationSessionSelected(old));
        }
        Assert.Single(sessions, saved.IsRegistrationSessionSelected);
        var card = Assert.Single(saved.GetCalendarItems(), c => c.RegistrationItemId == item.Id);
        Assert.Equal(old.Date, card.Value.Date);
        Assert.Equal(old.Time, card.Value.Time);
        Assert.Equal(old.Location, card.Value.Location);
        Assert.Equal(change == "end" ? proposal.EndTime : old.EndTime, card.Value.EndTime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HiddenOrNoLongerAuthorisedGroupsCannotResolveAProposal(bool revoke)
    {
        var store = Open();
        var proposal = Proposal(false);
        var item = Seed(store, new AcademicCandidate("地学讲座", AcademicItemKind.Event, Evidence.Quote)
            { ScheduleProposals = [proposal] });
        if (revoke) store.Enable(["21202"], Sent.AddMinutes(1));
        IReadOnlySet<string> scope = revoke ? Visible : new HashSet<string> { "21202" };
        Assert.Throws<InvalidOperationException>(() => store.ResolveScheduleProposal(item.Id, proposal.Id, true, scope));
        var saved = Assert.Single(Open().Snapshot().Items);
        Assert.Null(saved.Value.Date);
        Assert.Equal(proposal.Id, Assert.Single(saved.PendingScheduleProposals).Id);
        Assert.Empty(saved.GetCalendarItems());
    }

    [Fact]
    public void LaterRecheckKeepsADismissedSuggestionClosedAndShowsANewOne()
    {
        var store = Open();
        var dismissed = Proposal(false);
        var notice = new AcademicCandidate("矿物测绘交流", AcademicItemKind.Event, Evidence.Quote)
            { ScheduleProposals = [dismissed] };
        var item = Seed(store, notice);
        store.ResolveScheduleProposal(item.Id, dismissed.Id, false, Visible);
        store = Open();
        var alternative = dismissed with { Date = Date.AddDays(3), Location = "展厅" };
        var rechecked = notice with { ScheduleProposals = [dismissed, alternative] };
        var now = Sent.AddMinutes(1);
        var batch = store.GetItemRecheckBatch(item.Id, Visible, now)!;
        var target = Assert.Single(batch.Targets);
        store.ApplyItemRecheckBatch(batch, [(target, rechecked)], Visible, now);

        var saved = Assert.Single(Open().Snapshot().Items);
        Assert.Equal(alternative.Id, Assert.Single(saved.PendingScheduleProposals).Id);
        Assert.Contains(dismissed.Id, saved.ReviewedScheduleProposalIds!.Value);
        Assert.Null(saved.Value.Date);
        Assert.Empty(saved.GetCalendarItems());
    }

    private static AcademicScheduleProposal Proposal(bool session) => new(session, "矿物测绘交流", Date,
        new(14, 0), new(15, 30), "理科楼", Evidence, "须核对图片中的时段");

    private static AcademicItem Seed(AcademicWorkflowStore store, AcademicCandidate value)
    {
        store.Enable([Group], Sent.AddDays(-1));
        Assert.True(store.Enqueue(Source));
        store.Apply(Assert.Single(store.GetDueJobs(Sent, 1)), [value], Sent);
        return Assert.Single(store.Snapshot().Items);
    }

    private AcademicWorkflowStore Open()
    {
        _archive?.Dispose();
        _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
        _archive.BindAccount("21200");
        return new(_archive, "21200");
    }

    public void Dispose()
    {
        _archive?.Dispose();
        CryptographicOperations.ZeroMemory(_key);
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
    }
}
