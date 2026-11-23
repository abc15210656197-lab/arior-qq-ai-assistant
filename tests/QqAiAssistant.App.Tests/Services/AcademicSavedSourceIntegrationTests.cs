using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicSavedSourceIntegrationTests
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
        var scoped = Assert.Single(fixture.Store.Snapshot(availableGroupIds: new HashSet<string> { FirstGroup }).Items);
        Assert.Null(scoped.Value.Location);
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
            ["time"] = "19:00", ["time_quote"] = "19:00", ["location"] = "报告厅", ["location_quote"] = "在报告厅开始"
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
        Dictionary<string, object?> fields, bool match)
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
            return JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { fields } } });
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
