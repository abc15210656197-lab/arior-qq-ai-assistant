using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicUserTimeTests : IDisposable
{
    private const string Account = "87578";
    private static readonly DateTimeOffset Sent = new(2026, 11, 15, 2, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Day = new(2026, 11, 20);
    private static readonly AcademicSource Source = new("original", "87579", "学院通知", Sent);
    private static readonly AcademicCandidate Event = new("说明会", AcademicItemKind.Event, "11月20日10点说明会",
        Date: Day, Time: new(10, 0), EndTime: new(11, 0), ScheduleEvidence: new(Source, "11月20日10点"));
    private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-user-time-{Guid.NewGuid():N}.db");
    private readonly EncryptedMessageArchive _archive;
    private readonly AcademicWorkflowStore _store;
    private readonly string _id;

    public AcademicUserTimeTests()
    {
        _archive = EncryptedMessageArchive.OpenForTests(_path, RandomNumberGenerator.GetBytes(32));
        _archive.BindAccount(Account);
        _store = new(_archive, Account);
        _store.Enable([Source.GroupId], Sent);
        Assert.True(_store.Enqueue(Source));
        _store.Apply(Assert.Single(_store.GetDueJobs(Sent, 1)), [Event], Sent);
        _id = Assert.Single(_store.Snapshot().Items).Id;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OldUserEditsRecoverOnlyWhenBeforeAndAfterShowATimeChange(bool changedTime)
    {
        _store.SaveManual(_id, Event with { Title = "我的说明会", Time = changedTime ? new(9, 45) : Event.Time });
        var (payload, _) = _archive.ReadAcademicWorkflowState(Account);
        var legacy = JsonNode.Parse(payload!)!;
        legacy["Items"]![0]!.AsObject().Remove("UserSetPrimaryTime");
        _archive.WriteAcademicWorkflowState(Account, payload, legacy.ToJsonString(), [], []);
        var restored = Assert.Single(new AcademicWorkflowStore(_archive, Account).Snapshot().Items);
        Assert.Equal(changedTime ? new AcademicUserTime(Day, new(9, 45), Event.EndTime) : null, restored.UserTimeFor());
        Assert.True(restored.IsManual);
    }

    [Theory]
    [InlineData("我想改到9点。", "改到9点", true)]
    [InlineData("按通知导入。", "改到9点", false)]
    [InlineData("按通知导入。", null, false)]
    public void ChatPreviewSeparatesUserInstructionFromReportedTime(string message, string? quote, bool expected)
    {
        var item = Assert.Single(_store.Snapshot().Items);
        var raw = JsonSerializer.Serialize(new { proposals = new[] { new { action = "update", target_item_id = _id,
            title = "说明会", kind = "event", time = "09:00", user_time_quote = quote } } });
        var proposal = Assert.Single(AcademicChatImportService.ParseModelReply(raw, message, [item]).Proposals);
        _store.ApplyChatImportProposal(proposal, AcademicItemDisposition.Held, Sent.AddMinutes(1));
        var saved = Assert.Single(new AcademicWorkflowStore(_archive, Account).Snapshot().Items);
        Assert.Equal(new TimeOnly(9, 0), saved.Value.Time);
        Assert.Equal(expected, saved.UserTimeFor() is not null);
    }

    [Fact]
    public void EditingTitleThroughChatPreservesAnExplicitCalendarPlacement()
    {
        _store.SetItemDisposition(_id, AcademicItemDisposition.Held);
        _store.PlaceHeldItem(_id, Day.AddDays(1), new(11, 15));
        var proposal = new AcademicChatImportProposal("rename", AcademicChatProposalAction.Update, _id, "说明会",
            AcademicItemKind.Event, "重新命名", null, null, null, null, null, null, "只改标题", null);
        _store.ApplyChatImportProposal(proposal, AcademicItemDisposition.Held, Sent.AddMinutes(1));
        var saved = Assert.Single(new AcademicWorkflowStore(_archive, Account).Snapshot().Items);
        Assert.Equal(new AcademicUserTime(Day.AddDays(1), new(11, 15), new(12, 15)), saved.UserTimeFor());
        Assert.Equal(Event.Time, saved.Value.Time);
    }

    [Fact]
    public void UserCanChangeOnlyTheEndTimeThroughChat()
    {
        const string instruction = "结束时间改成11点30分。";
        var item = Assert.Single(_store.Snapshot().Items);
        var raw = JsonSerializer.Serialize(new { proposals = new[] { new { action = "update", target_item_id = _id,
            title = "说明会", kind = "event", end_time = "11:30", evidence = instruction, user_time_quote = instruction } } });
        var proposal = Assert.Single(AcademicChatImportService.ParseModelReply(raw, instruction, [item]).Proposals);
        _store.ApplyChatImportProposal(proposal, AcademicItemDisposition.Pending, Sent.AddMinutes(1));
        var saved = Assert.Single(new AcademicWorkflowStore(_archive, Account).Snapshot().Items);
        Assert.Equal(new AcademicUserTime(Day, Event.Time, new(11, 30)), saved.UserTimeFor());
    }

    [Fact]
    public void HistoricalPlacementAtAnotherTimeDoesNotEstablishWhoSetIt()
    {
        var card = Assert.Single(_store.Snapshot().Items) with { Disposition = AcademicItemDisposition.Held,
            CalendarPlacement = new(Day.AddDays(1), new(11, 15)) };
        Assert.Null(card.UserTimeFor());
        Assert.True(card.HasUnattributedCalendarPlacement);
        Assert.Equal(new TimeOnly(11, 15), card.GetCalendarItem()!.Value.Time);
    }

    [Fact]
    public void HistoricalManualFormRetainsItsTimeWithoutAnEditRecord()
    {
        _store.SaveManual(null, Event with { Title = "我录入的活动", Evidence = "", ScheduleEvidence = null });
        var (payload, _) = _archive.ReadAcademicWorkflowState(Account);
        var legacy = JsonNode.Parse(payload!)!;
        legacy["Items"]!.AsArray().Single(entry => entry!["IsManual"]!.GetValue<bool>())!
            .AsObject().Remove("UserSetPrimaryTime");
        _archive.WriteAcademicWorkflowState(Account, payload, legacy.ToJsonString(), [], []);
        var saved = new AcademicWorkflowStore(_archive, Account).Snapshot().Items.Single(item => item.IsManual);
        Assert.Equal(new AcademicUserTime(Day, Event.Time, Event.EndTime), saved.UserTimeFor());
    }

    [Fact]
    public void EditingOnlyTheCaptionOfAVenueSuggestionKeepsThePublishedSchedule()
    {
        var proposal = new AcademicScheduleProposal(false, "标题", null, null, null, "入口",
            Event.ScheduleEvidence!, "入口有更新。");
        var alternate = Event with { Title = "另外一场", ScheduleProposals = [proposal] };
        var second = Source with { MessageId = "new", SentAtUtc = Sent.AddMinutes(2) };
        Assert.True(_store.Enqueue(second));
        _store.Apply(Assert.Single(_store.GetDueJobs(second.SentAtUtc, 1)), [alternate], second.SentAtUtc);
        var id = _store.Snapshot().Items.Single(item => item.Id != _id).Id;
        _store.ResolveScheduleProposal(id, proposal.Id, true, new HashSet<string> { Source.GroupId },
            new("更完整的标题", null, null, null, "入口"));
        var saved = new AcademicWorkflowStore(_archive, Account).Snapshot().Items.Single(item => item.Id == id);
        Assert.Equal((Event.Date, Event.Time, Event.EndTime), (saved.Value.Date, saved.Value.Time, saved.Value.EndTime));
        Assert.Null(saved.UserTimeFor());
    }

    public void Dispose()
    {
        _archive.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
    }
}
