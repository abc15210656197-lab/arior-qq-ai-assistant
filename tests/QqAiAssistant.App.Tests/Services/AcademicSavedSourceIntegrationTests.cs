using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicSavedSourceIntegrationTests
{
    private const string Account = "72001";
    private const string FirstGroup = "72002";
    private const string NextGroup = "72003";
    private static readonly HashSet<string> Visible = [FirstGroup, NextGroup];
    private static readonly DateTimeOffset Start = new(2026, 11, 22, 3, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Day = new(2026, 11, 24);
    private static readonly string Publisher = new('A', 64);
    private static readonly string OtherPublisher = new('B', 64);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelMatchedRepostKeepsOneCardAndAddsTheMissingVenueFromItsOwnSource(bool community)
    {
        using var fixture = new Fixture(community);
        var (store, original) = (fixture.Store, fixture.AddFirst());
        store.SetItemDisposition(original.Id, AcademicItemDisposition.Held);
        var notice = fixture.Notice("低碳建筑分享安排在图书馆报告厅。");
        var candidate = await Extract(notice, community, new()
        {
            ["title"] = "低碳建筑分享", ["location"] = "图书馆报告厅", ["location_quote"] = "安排在图书馆报告厅",
            ["date"] = null, ["time"] = null
        }, match: true);
        Assert.Equal(original.Id, candidate.SameSavedItemId);
        Assert.False(candidate.NeedsReview);
        Assert.Null(candidate.Date);
        fixture.Receive(notice, candidate);

        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal(AcademicItemDisposition.Held, saved.GetDisposition());
        Assert.Equal(2, saved.Sources.Count);
        Assert.Equal(new TimeOnly(18, 30), saved.Value.Time);
        Assert.Equal(FirstGroup, saved.Value.ScheduleEvidence?.Source.GroupId);
        Assert.Equal(NextGroup, saved.Value.LocationEvidence?.Source.GroupId);
        Assert.Equal("图书馆报告厅", saved.Value.Location);
        Assert.Empty(saved.PendingScheduleProposals);
        var row = new AcademicDrawer.AcademicDrawerRow(saved, null);
        Assert.Equal(FirstGroup, row.ScheduleEvidence?.Source.GroupId);
        Assert.Equal(NextGroup, Assert.Single(row.LinkedScheduleEvidence, entry => entry.Heading == "地点依据").Source.GroupId);
        Assert.Equal(original.Sources[0], Assert.Single(row.LinkedScheduleEvidence, entry => entry.Heading == "此前通知").Source);
        Assert.Equal(notice.Source, Assert.Single(row.LinkedScheduleEvidence, entry => entry.Heading == "本次更新").Source);
        var scoped = Assert.Single(fixture.Store.Snapshot(availableGroupIds: new HashSet<string> { FirstGroup }).Items);
        Assert.Null(scoped.Value.Location);
        Assert.Empty(scoped.PreviousValues ?? []);
    }

    [Fact]
    public void AModelMatchedImageKeepsTheOriginalLinkWithoutQuotingUnverifiedOcr()
    {
        using var fixture = new Fixture();
        var original = fixture.AddFirst();
        var notice = fixture.Notice("[图片]");
        fixture.Receive(notice, new("低碳建筑分享", AcademicItemKind.Event, "尚未核实的识别文字",
            Details: "图片补充了入场说明。")
        {
            SameSavedItemId = original.Id,
            EvidenceUnverified = true
        });
        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal(original.Value.Time, saved.Value.Time);
        var row = new AcademicDrawer.AcademicDrawerRow(saved, null);
        var reference = Assert.Single(row.LinkedScheduleEvidence, entry => entry.Heading == "本次更新");
        Assert.Equal(notice.Source, reference.Source);
        Assert.True(reference.HasOriginal);
        Assert.Empty(reference.Quote);
        Assert.Equal("图片补充了入场说明。", reference.Annotation);
    }

    [Fact]
    public void ModelMatchedSignupDeadlineUpdatesTheReadItemAndPreservesTheActivitySession()
    {
        using var fixture = new Fixture();
        const string title = "古籍展导览报名";
        const string originalQuote = "古籍展导览接受报名，11月24日下午在图书馆举行。";
        var source = new AcademicSource("signup", NextGroup, "跨院群", Start.AddMinutes(1));
        var activityEvidence = new AcademicScheduleEvidence(source, "11月24日下午");
        fixture.Receive(new(source, originalQuote), new(title, AcademicItemKind.Task, originalQuote,
            Date: Day, Location: "图书馆", DateRole: AcademicDateRole.Start, ScheduleEvidence: activityEvidence));
        var original = Assert.Single(fixture.Store.Snapshot().Items);
        fixture.Store.SetItemDisposition(original.Id, AcademicItemDisposition.Read);
        Assert.Equal("下午", AcademicDrawer.ScheduleTimeLabel(original.Value));

        var notice = fixture.Notice("报名截止到11月23日中午12点。");
        Assert.Equal(original.Id, Assert.Single(notice.SavedItemsForComparison).ItemId);
        var cutoffEvidence = new AcademicScheduleEvidence(notice.Source, notice.Text);
        var session = new AcademicRegistrationSession(Day, null, null, "图书馆", null, activityEvidence);
        fixture.Receive(notice, new(title, AcademicItemKind.Task, cutoffEvidence.Quote,
            Date: Day.AddDays(-1), Time: new(12, 0), DateRole: AcademicDateRole.Deadline, ScheduleEvidence: cutoffEvidence)
        {
            SameSavedItemId = original.Id,
            Registration = new("古籍展导览", session)
        });

        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal(AcademicItemDisposition.Read, saved.GetDisposition());
        Assert.Equal((Day.AddDays(-1), new TimeOnly(12, 0), AcademicDateRole.Deadline),
            (saved.Value.Date, saved.Value.Time, saved.Value.DateRole));
        Assert.Equal(cutoffEvidence, saved.Value.ScheduleEvidence);
        Assert.Equal(session, Assert.Single(saved.GetRegistrationSessions()));
        Assert.Contains("下午", new AcademicDrawer.AcademicDrawerRow(saved, null).RegistrationSessionLabel);
        Assert.Equal(new[] { source, notice.Source }, saved.Sources);
        Assert.Empty(saved.PendingScheduleProposals);
        var followUp = Assert.Single(saved.PreviousValues!).FollowUp;
        Assert.NotNull(followUp);
        Assert.Equal(originalQuote, followUp.Previous?.Quote);
        Assert.Equal(cutoffEvidence, followUp.Current);
    }

    [Fact]
    public async Task ModelMatchedMaterialOnlyMessageAddsItsOwnImageLinkAndKeepsTheOriginalItem()
    {
        using var fixture = new Fixture();
        var original = fixture.AddFirst();
        var notice = fixture.Notice("[图片][图片]") with { IsImageText = true };
        var alias = Assert.Single(notice.SavedItemsForComparison).WireId;
        var extractor = new AcademicNoticeExtractor(new Model(_ => JsonSerializer.Serialize(new[]
        {
            new { source = "m1", disposition = "actionable", items = new[]
            {
                new { title = original.Value.Title, kind = "event", change = "create", same_saved_item = alias,
                    source_only = true, evidence = "", summary = "补发咨询群二维码。" }
            } }
        })));

        var result = await extractor.ExtractAsync([notice]);
        var candidate = Assert.Single(result[notice.Source.MessageId]);
        Assert.True(candidate.SourceOnly);
        fixture.Receive(notice, candidate);

        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal(original.Value, saved.Value);
        var row = new AcademicDrawer.AcademicDrawerRow(saved, null);
        var update = Assert.Single(row.LinkedScheduleEvidence, evidence => evidence.Heading == "本次更新");
        Assert.Equal(notice.Source, update.Source);
        Assert.True(update.HasOriginal);
        Assert.Empty(update.Quote);
        Assert.Equal("补发咨询群二维码。", update.Annotation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelectionNoticeWithAModelMatchCitesTheSignupWithoutDuplicatingTheSelectedSession(bool sameTime)
    {
        using var fixture = new Fixture();
        var source = new AcademicSource("signup", FirstGroup, "学院通知", Start.AddMinutes(1));
        const string oldQuote = "11月24日18:30在图书馆举行古籍展导览。";
        var selected = new AcademicRegistrationSession(Day, new(18, 30), null, "图书馆", null, new(source, oldQuote))
            { Title = "古籍展导览" };
        fixture.Receive(new(source, oldQuote), new("古籍展导览报名", AcademicItemKind.Task, oldQuote,
            Date: Day.AddDays(-1), Time: new(12, 0), DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("古籍展导览") { Sessions = [selected] }
        });
        var original = Assert.Single(fixture.Store.Snapshot().Items);
        fixture.Store.SetParticipation(original.Id, true);
        fixture.Store.SetRegistrationSession(original.Id, selected, true);
        var time = sameTime ? "18:30" : "19:30";
        var notice = fixture.Notice($"古籍导览入选名单已公布，11月24日{time}开始。");
        const string summary = "这次通知公布了入选名单。";
        const string review = "不能到场时的联系期限需要核实。";
        var extracted = await Extract(notice, false, new()
        {
            ["title"] = "古籍导览", ["date"] = "2026-11-24", ["date_quote"] = "11月24日",
            ["time"] = time, ["time_quote"] = time, ["date_role"] = "start", ["summary"] = summary,
            ["needs_review"] = true, ["review_reason"] = review
        }, match: true);
        Assert.Equal(original.Id, extracted.SameSavedItemId);
        Assert.True(extracted.NeedsReview);
        fixture.Receive(notice, extracted);

        var items = fixture.Reopen().Snapshot().Items;
        if (!sameTime)
        {
            Assert.Equal(2, items.Count);
            Assert.Contains(items, item => item.Id != original.Id && item.GetDisposition() == AcademicItemDisposition.Pending);
            return;
        }

        var saved = Assert.Single(items);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal(AcademicItemDisposition.Held, saved.GetDisposition());
        Assert.Equal(Day.AddDays(-1), saved.Value.Date);
        Assert.Equal(new TimeOnly(12, 0), saved.Value.Time);
        var occurrence = Assert.Single(saved.GetCalendarItems(), item => item.Value.Kind == AcademicItemKind.Event);
        Assert.Equal(selected.Time, occurrence.Value.Time);
        var row = new AcademicDrawer.AcademicDrawerRow(occurrence, null);
        var before = Assert.Single(row.LinkedScheduleEvidence, entry => entry.Heading == "此前通知");
        var after = Assert.Single(row.LinkedScheduleEvidence, entry => entry.Heading == "本次更新");
        Assert.Equal((source, oldQuote), (before.Source, before.Quote));
        Assert.Equal((notice.Source, notice.Text), (after.Source, after.Quote));
        Assert.Equal(summary + "\n" + review, after.Annotation);
        Assert.Empty(row.Sources);
        Assert.Empty(saved.PendingScheduleProposals);
        var scoped = Assert.Single(fixture.Store.Snapshot(availableGroupIds: new HashSet<string> { FirstGroup }).Items);
        Assert.Empty(scoped.PreviousValues ?? []);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMatchedReminderKeepsTheManualScheduleAndCitesTheModelConclusion(bool community)
    {
        using var fixture = new Fixture(community);
        fixture.Store.SaveManual(null, new("龙舟体验", AcademicItemKind.Event, "", Date: Day, Time: new(9, 30),
            Location: "莫愁湖公园北门", DateRole: AcademicDateRole.Start));
        var original = Assert.Single(fixture.Store.Snapshot().Items);
        var notice = fixture.Notice("龙舟体验在莫愁湖北门集合。");
        Assert.Equal(original.Value.Location, Assert.Single(notice.SavedItemsForComparison).Location);
        const string reason = "集合地点与已保存的安排一致；本人是否需要到场仍不确定。";
        var candidate = await Extract(notice, community, new()
        {
            ["title"] = "龙舟体验", ["location"] = "莫愁湖北门", ["location_quote"] = "莫愁湖北门集合"
        }, match: true, decisionReason: reason);
        fixture.Receive(notice, candidate);
        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal((Day, new TimeOnly(9, 30), "莫愁湖公园北门"), (saved.Value.Date, saved.Value.Time, saved.Value.Location));
        Assert.Empty(saved.PendingScheduleProposals);
        var row = new AcademicDrawer.AcademicDrawerRow(saved, null);
        var update = Assert.Single(row.LinkedScheduleEvidence, entry => entry.Heading == "本次更新");
        Assert.Equal(notice.Source, update.Source);
        Assert.Equal(notice.Text, update.Quote);
        Assert.Contains(reason, update.Annotation);
        Assert.DoesNotContain(row.LinkedScheduleEvidence, entry => entry.Heading == "此前通知");
    }

    [Fact]
    public async Task AModelMatchedConflictKeepsBothSourcesAndThePriorTimeUntilConfirmed()
    {
        using var fixture = new Fixture();
        var original = fixture.AddFirst("展厅");
        var notice = fixture.Notice("低碳建筑分享定于11月24日19:00在报告厅开始。");
        var candidate = await Extract(notice, false, new()
        {
            ["title"] = "低碳建筑分享", ["date"] = "2026-11-24", ["date_quote"] = "11月24日",
            ["time"] = "19:00", ["time_quote"] = "19:00", ["location"] = "报告厅", ["location_quote"] = "在报告厅开始",
            ["conflicting_saved_location"] = "展厅"
        }, match: true);
        fixture.Receive(notice, candidate);
        var saved = Assert.Single(fixture.Store.Snapshot().Items);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal(2, saved.Sources.Count);
        Assert.Equal(new TimeOnly(18, 30), saved.Value.Time);
        Assert.Equal("展厅", saved.Value.Location);
        var timing = Assert.Single(saved.PendingScheduleProposals, suggestion => suggestion.Time is not null);
        var venue = Assert.Single(saved.PendingScheduleProposals, suggestion => suggestion.Location is not null);
        Assert.Equal(new TimeOnly(19, 0), timing.Time);
        Assert.Equal("在报告厅开始", venue.Evidence.Quote);
        fixture.Store.ResolveScheduleProposal(saved.Id, venue.Id, accept: true, Visible);
        var after = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(new TimeOnly(18, 30), after.Value.Time);
        Assert.Equal(FirstGroup, after.Value.ScheduleEvidence?.Source.GroupId);
        Assert.Equal("报告厅", after.Value.Location);
        Assert.Equal(NextGroup, after.Value.LocationEvidence?.Source.GroupId);
        Assert.Equal(timing.Id, Assert.Single(after.PendingScheduleProposals).Id);
    }

    [Fact]
    public async Task A_later_conflicting_time_the_review_confirmed_moves_the_item_and_keeps_the_old_value_in_its_history()
    {
        using var fixture = new Fixture();
        var original = fixture.AddFirst();
        var notice = fixture.Notice("低碳建筑分享定于11月24日19:00开始。");
        var candidate = await Extract(notice, false, new()
        {
            ["title"] = "低碳建筑分享", ["date"] = "2026-11-24", ["date_quote"] = "11月24日", ["time"] = "19:00", ["time_quote"] = "19:00"
        }, match: true);
        fixture.Receive(notice, candidate with { ConfirmedScheduleChange = true });

        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal(new TimeOnly(19, 0), saved.Value.Time);
        Assert.Equal(NextGroup, saved.Value.ScheduleEvidence?.Source.GroupId);
        Assert.DoesNotContain(saved.PendingScheduleProposals, suggestion => suggestion.Time is not null);
        Assert.Equal(new TimeOnly(18, 30), Assert.Single(saved.PreviousValues ?? []).Value.Time);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task OrdinaryGroupMovesItsOwnExplicitCorrectionAndKeepsOtherConflictsForReview(
        bool samePublisher, bool explicitCorrection, bool expectedMove)
    {
        using var fixture = new Fixture(community: true);
        var original = fixture.AddFirst(communitySource: true);
        var notice = fixture.Notice(explicitCorrection
            ? "低碳建筑讲座改为11月24日19:00开始。"
            : "低碳建筑讲座据说11月24日19:00开始。", samePublisher ? Publisher : OtherPublisher);
        var candidate = await Extract(notice, true, new()
        {
            ["title"] = "低碳建筑讲座", ["date"] = "2026-11-24", ["date_quote"] = "11月24日",
            ["time"] = "19:00", ["time_quote"] = "19:00", ["change"] = explicitCorrection ? "update" : "create"
        }, match: true);
        fixture.Receive(notice, candidate);
        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal(2, saved.Sources.Count);
        Assert.Equal(expectedMove ? new TimeOnly(19, 0) : new TimeOnly(18, 30), saved.Value.Time);
        Assert.Equal(expectedMove ? 0 : 1, saved.PendingScheduleProposals.Count);
    }

    [Fact]
    public async Task MissingVenueAndUnmatchedSameDayEventDoNotCreateReviewSuggestions()
    {
        using var fixture = new Fixture();
        fixture.AddFirst();
        var notice = fixture.Notice("低碳建筑讲座定于11月24日19:00开始，地点后续通知。");
        var candidate = await Extract(notice, false, new()
        {
            ["title"] = "低碳建筑讲座", ["date"] = "2026-11-24", ["date_quote"] = "11月24日",
            ["time"] = "19:00", ["time_quote"] = "19:00", ["location"] = "凭空生成的地点", ["location_quote"] = "地点后续通知"
        }, match: false);
        Assert.Null(candidate.Location);
        Assert.Null(candidate.LocationEvidence);
        Assert.False(candidate.NeedsReview);
        fixture.Receive(notice, candidate);
        var saved = fixture.Store.Snapshot().Items;
        Assert.Equal(2, saved.Count);
        Assert.All(saved, item => Assert.Empty(item.PendingScheduleProposals));
        Assert.All(saved, item => Assert.Equal(AcademicItemStatus.Active, item.Status));
    }

    private static async Task<AcademicCandidate> Extract(AcademicNotice notice, bool community,
        Dictionary<string, object?> fields, bool match, string? decisionReason = null)
    {
        var extractor = new AcademicNoticeExtractor(new Model(request =>
        {
            using var wire = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(request, new()));
            var saved = Assert.Single(wire.RootElement.GetProperty("saved_items_for_comparison").EnumerateArray());
            var matchId = saved.GetProperty("item_id").GetString();
            Assert.False(string.IsNullOrWhiteSpace(matchId));
            fields["same_saved_item"] = match ? matchId : null;
            fields["kind"] = "event";
            fields.TryAdd("change", "create");
            fields["evidence"] = notice.Text;
            return JsonSerializer.Serialize(new[] { new { source = "m1", decision_reason = decisionReason, items = new[] { fields } } });
        }));
        var result = community ? await extractor.ExtractCommunityAsync([notice]) : await extractor.ExtractAsync([notice]);
        return Assert.Single(result[notice.Source.MessageId]);
    }

    private sealed class Model(Func<AiRequest, string> reply) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(reply(request), AiCompletionStatus.Completed, "stop"));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly bool _community;
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"saved-source-{Guid.NewGuid():N}.db");
        private EncryptedMessageArchive? _archive;
        public EncryptedMessageArchive Archive => _archive ?? throw new InvalidOperationException();
        public AcademicWorkflowStore Store { get; private set; } = null!;

        public Fixture(bool community = false)
        {
            _community = community;
            Reopen();
            Store.Enable(community ? [FirstGroup] : [FirstGroup, NextGroup], Start);
            if (community) Store.SetCommunityScope([NextGroup], Start);
        }

        public AcademicWorkflowStore Reopen()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount(Account);
            return Store = new(_archive, Account);
        }

        public AcademicItem AddFirst(string? venue = null, bool communitySource = false)
        {
            var source = communitySource
                ? new AcademicSource("first", NextGroup, "跨院群", Start.AddMinutes(1), IsCommunity: true) { PublisherKey = Publisher }
                : new AcademicSource("first", FirstGroup, "学院通知", Start.AddMinutes(1));
            var quote = "低碳建筑讲座定于11月24日18:30开始。" + (venue is null ? "" : "地点：" + venue);
            var timing = new AcademicScheduleEvidence(source, "11月24日18:30");
            var candidate = new AcademicCandidate("低碳建筑讲座", AcademicItemKind.Event, quote, Date: Day, Time: new(18, 30),
                Location: venue, DateRole: AcademicDateRole.Start, ScheduleEvidence: timing)
                { LocationEvidence = venue is null ? null : new(source, venue) };
            Receive(new(source, quote), candidate);
            return Assert.Single(Store.Snapshot().Items);
        }

        public AcademicNotice Notice(string text, string? publisher = null)
        {
            var rows = new List<AcademicNotice>
            {
                new(new AcademicSource("repost", NextGroup, "跨院群", Start.AddMinutes(2), IsCommunity: _community)
                    { PublisherKey = publisher }, text)
            };
            Store.AttachSavedItemComparisons(rows, Visible);
            return Assert.Single(rows);
        }

        public void Receive(AcademicNotice notice, AcademicCandidate candidate)
        {
            if (notice.Source.IsCommunity)
            {
                var snapshot = Store.Snapshot();
                Assert.True(Store.TryApplyCommunityBatch(snapshot.CommunityAuthorizationVersion, snapshot.CommunityThroughUtc!.Value,
                    notice.Source.SentAtUtc.AddMinutes(1), [(notice.Source, [candidate])], [notice]));
                return;
            }
            Assert.True(Store.Enqueue(notice.Source));
            Store.Apply(Assert.Single(Store.GetDueJobs(notice.Source.SentAtUtc, 1)), [candidate], notice.Source.SentAtUtc);
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
