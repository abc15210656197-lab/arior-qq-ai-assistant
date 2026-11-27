using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicSavedSourceIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogTimeProvenanceDistinguishesEditedTimeFromSameGroupPublication(bool community)
    {
        using var fixture = new Fixture(community);
        var item = fixture.AddFirst(communitySource: community);
        var source = Assert.Single(item.Sources);
        var userStart = new TimeOnly(17, 45);
        fixture.Store.SaveManual(item.Id, item.Value with { Time = userStart });

        var store = fixture.Reopen();
        using var wire = await CatalogTimeProvenanceWire(store, item.Id, source);
        var compact = Assert.Single(wire.RootElement.GetProperty("saved_items_for_comparison").EnumerateArray());
        var detail = Assert.Single(wire.RootElement.GetProperty("expanded_saved_items").EnumerateArray());
        Assert.Equal(AcademicExtractionWire.ShortGroupCode(source.GroupId), compact.GetProperty("g").GetString());
        if (community) Assert.False(compact.GetProperty("official").GetBoolean());
        Assert.Equal(!community, detail.GetProperty("official").GetBoolean());
        foreach (var row in new[] { compact, detail })
        {
            var manual = row.GetProperty("user_set_time");
            Assert.Equal("2026-11-24", manual.GetProperty("date").GetString());
            Assert.Equal("17:45", manual.GetProperty("time").GetString());
        }
        var perNotice = wire.RootElement.GetProperty("prior_schedule_evidence_by_notice");
        var oldQuote = Assert.Single(perNotice.GetProperty("m1").EnumerateArray());
        Assert.Equal(compact.GetProperty("item_id").GetString(), oldQuote.GetProperty("item_id").GetString());
        foreach (var citation in new[] { oldQuote, detail.GetProperty("prior_schedule_evidence") })
        {
            Assert.False(string.IsNullOrWhiteSpace(citation.GetProperty("sent_at").GetString()));
            Assert.Contains("18:30", citation.GetProperty("quote").GetString(), StringComparison.Ordinal);
        }
        var other = source with { GroupId = community ? FirstGroup : NextGroup, IsCommunity = false };
        using var otherWire = await CatalogTimeProvenanceWire(store, item.Id, other);
        Assert.Equal(wire.RootElement.GetProperty("saved_items_for_comparison").GetRawText(),
            otherWire.RootElement.GetProperty("saved_items_for_comparison").GetRawText());
        Assert.False(otherWire.RootElement.TryGetProperty("prior_schedule_evidence_by_notice", out _));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CatalogTimeProvenanceOmitsOtherGroupsOrLaterPublications(bool sameGroup, bool earlierPublication)
    {
        using var fixture = new Fixture();
        var item = fixture.AddFirst();
        var source = Assert.Single(item.Sources);
        fixture.Store.SaveManual(item.Id, item.Value with { Time = new(17, 45) });
        var trigger = source with { GroupId = sameGroup ? source.GroupId : NextGroup };
        using var wire = await CatalogTimeProvenanceWire(fixture.Reopen(), item.Id, trigger,
            earlierPublication ? source.SentAtUtc.AddMinutes(1) : source.SentAtUtc.AddMinutes(-1));
        foreach (var key in new[] { "saved_items_for_comparison", "expanded_saved_items" })
        {
            var row = Assert.Single(wire.RootElement.GetProperty(key).EnumerateArray());
            Assert.Equal("17:45", row.GetProperty("user_set_time").GetProperty("time").GetString());
            Assert.False(row.TryGetProperty("prior_schedule_evidence", out _));
        }
        Assert.False(wire.RootElement.TryGetProperty("prior_schedule_evidence_by_notice", out _));
    }

    [Fact]
    public async Task CatalogTimeProvenanceLimitsTheOldPublicationToLaterNoticesInOneBatch()
    {
        using var fixture = new Fixture();
        var item = fixture.AddFirst();
        var publication = Assert.Single(item.Sources);
        fixture.Store.SaveManual(item.Id, item.Value with { Time = new(17, 45) });
        var notices = new List<AcademicNotice>
        {
            new(publication with { MessageId = "earlier", SentAtUtc = publication.SentAtUtc.AddMinutes(-1) }, "请留意安排。"),
            new(publication with { MessageId = "later", SentAtUtc = publication.SentAtUtc.AddMinutes(1) }, "请核对时间。")
        };
        fixture.Reopen().AttachSavedItemComparisons(notices, Visible);
        AiRequest? request = null;
        var extractor = new AcademicNoticeExtractor(new Model(input =>
        {
            request = input;
            return """[{"source":"m1","disposition":"background","items":[]},{"source":"m2","disposition":"background","items":[]}]""";
        }));
        await extractor.ExtractAsync(notices);
        using var wire = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(Assert.IsType<AiRequest>(request),
            new JsonSerializerOptions()));
        var perNotice = wire.RootElement.GetProperty("prior_schedule_evidence_by_notice");
        Assert.False(perNotice.TryGetProperty("m1", out _));
        Assert.Contains("18:30", Assert.Single(perNotice.GetProperty("m2").EnumerateArray()).GetProperty("quote").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task CatalogTimeProvenanceLeavesUntouchedSchedulesCompact()
    {
        using var fixture = new Fixture();
        var item = fixture.AddFirst();
        using var wire = await CatalogTimeProvenanceWire(fixture.Store, item.Id, Assert.Single(item.Sources));
        foreach (var name in new[] { "saved_items_for_comparison", "expanded_saved_items" })
        {
            var row = Assert.Single(wire.RootElement.GetProperty(name).EnumerateArray());
            Assert.False(row.TryGetProperty("user_set_time", out _));
            Assert.False(row.TryGetProperty("prior_schedule_evidence", out _));
        }
        Assert.False(wire.RootElement.TryGetProperty("prior_schedule_evidence_by_notice", out _));
    }

    [Fact]
    public async Task CatalogTimeProvenanceDescribesOnlyTheManuallyChangedRegistrationSlot()
    {
        using var fixture = new Fixture();
        var source = new AcademicSource("studio", FirstGroup, "学院通知", Start);
        var evidence = new AcademicScheduleEvidence(source, "模型课14:00至15:00，实作课16:00至17:00。");
        var first = new AcademicRegistrationSession(Day, new(14, 0), new(15, 0), null, null, evidence) { Title = "模型课" };
        var second = first with { Title = "实作课", Time = new(16, 0), EndTime = new(17, 0) };
        var proposal = new AcademicScheduleProposal(true, first.Title!, first.Date, first.Time, first.EndTime, null,
            evidence, "请核对结束时间。");
        var signup = new AcademicCandidate("课程预约", AcademicItemKind.Task, evidence.Quote, Date: Day.AddDays(-1),
            DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("课程") { Sessions = [first, second] },
            ScheduleProposals = [proposal]
        };
        fixture.Receive(new(source, evidence.Quote), signup);
        var id = Assert.Single(fixture.Store.Snapshot().Items).Id;
        fixture.Store.ResolveScheduleProposal(id, proposal.Id, true, Visible,
            new(first.Title!, first.Date, first.Time, new(15, 20), first.Location));

        using var wire = await CatalogTimeProvenanceWire(fixture.Reopen(), id, source);
        var detail = Assert.Single(wire.RootElement.GetProperty("expanded_saved_items").EnumerateArray());
        Assert.False(detail.TryGetProperty("user_set_time", out _));
        var sessions = detail.GetProperty("sessions").EnumerateArray().ToArray();
        var adjusted = Assert.Single(sessions, row => row.GetProperty("title").GetString() == first.Title);
        var unchanged = Assert.Single(sessions, row => row.GetProperty("title").GetString() == second.Title);
        var manual = adjusted.GetProperty("user_set_time");
        Assert.Equal("14:00", manual.GetProperty("time").GetString());
        Assert.Equal("15:20", manual.GetProperty("end_time").GetString());
        Assert.Contains("15:00", adjusted.GetProperty("prior_schedule_evidence").GetProperty("quote").GetString(),
            StringComparison.Ordinal);
        Assert.False(unchanged.TryGetProperty("user_set_time", out _));
        Assert.False(unchanged.TryGetProperty("prior_schedule_evidence", out _));
        var quote = Assert.Single(wire.RootElement.GetProperty("prior_schedule_evidence_by_notice").GetProperty("m1").EnumerateArray());
        Assert.Equal(first.Title, quote.GetProperty("session_title").GetString());
    }

    private static async Task<JsonDocument> CatalogTimeProvenanceWire(AcademicWorkflowStore store, string id, AcademicSource source,
        DateTimeOffset? at = null)
    {
        var trigger = source with { MessageId = "followup", SentAtUtc = at ?? source.SentAtUtc.AddMinutes(2) };
        var notices = new List<AcademicNotice> { new(trigger, "请核对这项活动。") };
        store.AttachSavedItemComparisons(notices, Visible);
        var notice = Assert.Single(notices);
        var alias = Assert.Single(notice.SavedItemsForComparison, row => row.ItemId == id).WireId!;
        var detail = Assert.Single(store.ResolveSavedItemDetails(notice, [alias], Visible, out var rejected));
        Assert.Equal(0, rejected);
        notices[0] = notice with { ExpandedSavedItems = [detail] };
        AiRequest? request = null;
        var model = new Model(input =>
        {
            request = input;
            return """[{"source":"m1","disposition":"background","items":[]}]""";
        });
        var extractor = new AcademicNoticeExtractor(model);
        if (source.IsCommunity) await extractor.ExtractCommunityAsync(notices);
        else await extractor.ExtractAsync(notices);
        return JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(Assert.IsType<AiRequest>(request),
            new JsonSerializerOptions()));
    }
}
