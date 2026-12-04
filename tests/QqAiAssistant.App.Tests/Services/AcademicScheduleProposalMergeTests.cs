using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicScheduleProposalMergeTests : IDisposable
{
    private const string Account = "41001";
    private const string Library = "41002";
    private const string College = "41003";
    private static readonly DateTimeOffset Start = new(2026, 11, 6, 4, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Day = new(2026, 11, 9);
    private static readonly IReadOnlySet<string> Visible = new HashSet<string> { Library, College };
    private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"schedule-proposals-{Guid.NewGuid():N}.db");
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private EncryptedMessageArchive? _archive;

    [Fact]
    public void RecheckPreservesARejectionAndShowsOnlyNewSuggestionsAfterReopening()
    {
        var store = Open();
        store.Enable([Library], Start);
        var source = new AcademicSource("release", Library, "图书馆通知", Start.AddMinutes(1));
        var notice = new AcademicCandidate("领取资料", AcademicItemKind.Task, "到馆领取资料，时刻以进一步通知为准。");
        var item = Receive(store, source, notice);
        Recheck(store, item.Id, notice);
        Assert.Empty(Assert.Single(store.Snapshot().Items).PendingScheduleProposals);

        var morning = Suggest(source, new(9, 0));
        var afternoon = Suggest(source, new(15, 0));
        Recheck(store, item.Id, notice with { ScheduleProposals = [morning] });
        Assert.Equal(morning.Id, Assert.Single(Assert.Single(store.Snapshot().Items).PendingScheduleProposals).Id);
        store.ResolveScheduleProposal(item.Id, morning.Id, accept: false, Visible);
        store = Open();
        Assert.Empty(Assert.Single(store.Snapshot().Items).PendingScheduleProposals);

        Recheck(store, item.Id, notice with { ScheduleProposals = [morning, afternoon] });
        var saved = Assert.Single(Open().Snapshot().Items);
        Assert.Equal(item.Id, saved.Id);
        Assert.Equal(afternoon.Id, Assert.Single(saved.PendingScheduleProposals).Id);
        Assert.Null(saved.Value.Time);
        Assert.Empty(saved.GetCalendarItems());
    }

    [Fact]
    public void ConflictingRecheckKeepsTheSavedTimeUntilTheUserCorrectsIt()
    {
        var store = Open();
        store.Enable([Library], Start);
        var source = new AcademicSource("book-talk", Library, "图书馆通知", Start.AddMinutes(1));
        var notice = new AcademicCandidate("馆藏讲座", AcademicItemKind.Event, "11月9日10:00参加馆藏讲座。",
            Date: Day, Time: new(10, 0), Location: "展厅", DateRole: AcademicDateRole.Start);
        var id = Receive(store, source, notice).Id;
        store.SetItemDisposition(id, AcademicItemDisposition.Read);
        var revised = notice with { Time = new(14, 0), Evidence = "11月9日14:00参加馆藏讲座。" };
        Recheck(store, id, revised, conflicts: 1);
        var before = Assert.Single(store.Snapshot().Items);
        var proposal = Assert.Single(before.PendingScheduleProposals);
        Assert.Equal(notice.Time, before.Value.Time);
        Assert.Equal(revised.Time, proposal.Time);
        Assert.Equal(source, proposal.Evidence.Source);

        var corrected = new TimeOnly(13, 45);
        store.ResolveScheduleProposal(id, proposal.Id, accept: true, Visible,
            new AcademicScheduleCorrection(notice.Title, Day, corrected, null, notice.Location));
        Recheck(store, id, revised);
        var after = Assert.Single(Open().Snapshot().Items);
        Assert.Equal(corrected, after.Value.Time);
        Assert.Equal(AcademicItemDisposition.Read, after.GetDisposition());
        Assert.Empty(after.PendingScheduleProposals);
    }

    [Fact]
    public void EndTimeConflictShowsTheExistingCardAndAcceptsInPlaceWithHistory()
    {
        var store = Open();
        store.Enable([College], Start);
        var source = new AcademicSource("diao-20", College, "2026级健雄书院通知群", Start.AddMinutes(1));
        var notice = new AcademicCandidate("第二十届“大挑”宣传动员会", AcademicItemKind.Event,
            "12月6日19:00–20:30举行第二十届“大挑”宣传动员会。", Date: new DateOnly(2026, 12, 6),
            Time: new(19, 0), EndTime: new(20, 30), Location: "仙林校区杜厦图书馆报告厅", DateRole: AcademicDateRole.Start);
        var id = Receive(store, source, notice).Id;
        store.SetItemDisposition(id, AcademicItemDisposition.Read);
        var revised = notice with { EndTime = new(21, 0), Evidence = "12月6日19:00–21:00举行第二十届“大挑”宣传动员会。" };
        Recheck(store, id, revised, conflicts: 1);

        store = Open();
        var before = Assert.Single(store.Snapshot().Items);
        var proposal = Assert.Single(before.PendingScheduleProposals);
        Assert.Contains("结束时间", proposal.Reason);
        var conflict = Assert.IsType<AcademicScheduleProposalConflict>(before.GetScheduleProposalConflict(proposal));
        Assert.Equal(id, conflict.OriginalItemId);
        Assert.Equal(notice.Title, conflict.OriginalTitle);
        Assert.Equal(notice.Date, conflict.OriginalDate);
        Assert.Equal(notice.Time, conflict.OriginalTime);
        Assert.Equal(notice.EndTime, conflict.OriginalEndTime);
        Assert.Equal(notice.Location, conflict.OriginalLocation);
        Assert.Equal("结束时间", Assert.Single(conflict.ChangedFields));

        store.ResolveScheduleProposal(id, proposal.Id, accept: true, Visible);
        var after = Assert.Single(Open().Snapshot().Items);
        Assert.Equal(id, after.Id);
        Assert.Equal(revised.EndTime, after.Value.EndTime);
        Assert.Equal(notice.EndTime, after.PreviousValues![0].Value.EndTime);
        Assert.Equal(AcademicItemDisposition.Read, after.GetDisposition());
        Assert.Empty(after.PendingScheduleProposals);
    }

    [Fact]
    public void LegacyConflictFillsTheVenueOnTheSameRegistrationSlot()
    {
        var store = Open();
        store.Enable([College], Start);
        var source = new AcademicSource("diao-20-registration", College, "2026级健雄书院通知群", Start.AddMinutes(1));
        var title = "第二十届“大挑”宣传动员会";
        var date = new DateOnly(2026, 12, 6);
        var evidence = new AcademicScheduleEvidence(source, "12月6日19:00–20:30拟举行第二十届“大挑”宣传动员会。");
        var slot = new AcademicRegistrationSession(date, new(19, 0), new(20, 30), null, null, evidence) { Title = title };
        var updatedEvidence = new AcademicScheduleEvidence(source, "12月6日19:00–21:00在仙林校区杜厦图书馆报告厅举行。");
        var proposal = new AcademicScheduleProposal(true, title, date, new(19, 0), new(21, 0),
            "仙林校区杜厦图书馆报告厅", updatedEvidence, "这条安排和已有时间或地点不同，请核对。");
        var notice = new AcademicCandidate(title + "报名", AcademicItemKind.Task, "请在11月9日前报名。",
            Date: Day, DateRole: AcademicDateRole.Deadline)
        {
            Registration = new(title) { Sessions = [slot] },
            ScheduleProposals = [proposal]
        };
        var id = Receive(store, source, notice).Id;
        store.SetParticipation(id, true);
        store.SetRegistrationSession(id, slot, true);

        store = Open();
        var before = Assert.Single(store.Snapshot().Items);
        var pending = Assert.Single(before.PendingScheduleProposals);
        var conflict = Assert.IsType<AcademicScheduleProposalConflict>(before.GetScheduleProposalConflict(pending));
        Assert.Equal(id, conflict.OriginalItemId);
        Assert.Equal(title, conflict.OriginalTitle);
        Assert.Equal(date, conflict.OriginalDate);
        Assert.Equal(slot.EndTime, conflict.OriginalEndTime);
        Assert.Null(conflict.OriginalLocation);
        Assert.Equal("结束时间", Assert.Single(conflict.ChangedFields));

        store.ResolveScheduleProposal(id, proposal.Id, accept: true, Visible);
        var after = Assert.Single(Open().Snapshot().Items);
        Assert.Equal(id, after.Id);
        Assert.Equal(Day, after.Value.Date);
        var accepted = Assert.Single(after.GetRegistrationSessions());
        Assert.Equal(proposal.EndTime, accepted.EndTime);
        Assert.Equal(proposal.Location, accepted.Location);
        Assert.True(after.IsRegistrationSessionSelected(accepted));
        Assert.Equal(slot.EndTime, Assert.Single(after.PreviousValues![0].Value.Registration!.GetSessions()).EndTime);
        Assert.Empty(after.PendingScheduleProposals);
    }

    [Fact]
    public void MergedNoticesShowOnlySuggestionsFromVisibleGroups()
    {
        var store = Open();
        store.Enable([Library, College], Start);
        var first = new AcademicSource("notice-a", Library, "图书馆通知", Start.AddMinutes(1));
        var second = new AcademicSource("notice-b", College, "书院通知", Start.AddMinutes(2));
        var notice = new AcademicCandidate("本科生暂停图书外借", AcademicItemKind.Event,
            "11月9日全天面向本科生暂停图书外借。", Date: Day, Audience: "本科生") { ScheduleWording = "全天" };
        var morning = Suggest(first, new(10, 0));
        var evening = Suggest(second, new(18, 0));
        var original = Receive(store, first, notice with { ScheduleProposals = [morning] });
        var merged = Receive(store, second, notice with { ScheduleProposals = [evening] });
        Assert.Equal(original.Id, merged.Id);
        Assert.Equal(2, merged.Sources.Count);
        Assert.Equal(2, merged.PendingScheduleProposals.Count);

        store = Open();
        foreach (var proposal in new[] { morning, evening })
        {
            var allowed = new HashSet<string> { proposal.Evidence.Source.GroupId };
            var visible = Assert.Single(store.Snapshot(availableGroupIds: allowed).Items);
            Assert.Equal(proposal, Assert.Single(visible.PendingScheduleProposals));
            Assert.Equal(proposal, Assert.Single(visible.Value.ScheduleProposals!.Value));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReopeningAStoreRejectsCorruptSuggestionOrReviewIdentity(bool damageReviewedIds)
    {
        var store = Open();
        store.Enable([Library], Start);
        var source = new AcademicSource("counter-hours", Library, "图书馆通知", Start.AddMinutes(1));
        var notice = new AcademicCandidate("领取资料", AcademicItemKind.Task, "领取时间以通知为准。")
        {
            ScheduleProposals = [Suggest(source, new(9, 0))]
        };
        Receive(store, source, notice);

        var archive = _archive!;
        var (payload, _) = archive.ReadAcademicWorkflowState(Account);
        var state = JsonNode.Parse(payload!)!.AsObject();
        var item = Assert.Single(state["Items"]!.AsArray())!.AsObject();
        if (damageReviewedIds)
            item["ReviewedScheduleProposalIds"] = new JsonArray(JsonValue.Create("invalid-review-identifier"));
        else
            item["Value"]!["ScheduleProposals"]!.AsArray()[0] = null;
        archive.WriteAcademicWorkflowState(Account, payload, state.ToJsonString(), [], []);

        Assert.Throws<InvalidDataException>(() => Open());
    }

    private static AcademicScheduleProposal Suggest(AcademicSource source, TimeOnly time) =>
        new(false, "领取资料", Day, time, null, "图书馆大厅",
            new(source, "时刻仍以进一步通知为准。"), "具体领取时段尚待确认。");

    private static AcademicItem Receive(AcademicWorkflowStore store, AcademicSource source, AcademicCandidate candidate)
    {
        Assert.True(store.Enqueue(source));
        store.Apply(Assert.Single(store.GetDueJobs(source.SentAtUtc, 1)), [candidate], source.SentAtUtc);
        return Assert.Single(store.Snapshot().Items);
    }

    private static void Recheck(AcademicWorkflowStore store, string id, AcademicCandidate result, int conflicts = 0)
    {
        var now = Start.AddMinutes(5);
        var batch = Assert.IsType<AcademicItemRecheckBatch>(store.GetItemRecheckBatch(id, Visible, now));
        var applied = store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), result)], Visible, now);
        Assert.NotNull(applied);
        Assert.Equal(0, applied.Skipped);
        Assert.Equal(conflicts, applied.Conflicted);
    }

    private AcademicWorkflowStore Open()
    {
        _archive?.Dispose();
        _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
        _archive.BindAccount(Account);
        return new(_archive, Account);
    }

    public void Dispose()
    {
        _archive?.Dispose();
        CryptographicOperations.ZeroMemory(_key);
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            File.Delete(_path + suffix);
    }
}
