using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicSavedSourceIntegrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MatchedResultNoticeAndQrMessageStayWithTheReadOrDeclinedSignup(bool community, bool declined)
    {
        using var fixture = new Fixture(community);
        var signup = new AcademicSource("signup", FirstGroup, "报名通知", Start);
        const string announcement = "课程报名截止到11月24日17:00。";
        var evidence = new AcademicScheduleEvidence(signup, announcement);
        var session = new AcademicRegistrationSession(Day.AddDays(1), new(9, 0), null, "报告厅", null, evidence);
        fixture.Receive(new(signup, announcement), new("课程报名", AcademicItemKind.Task, announcement,
            Date: Day, Time: new(17, 0), DateRole: AcademicDateRole.Deadline, ScheduleEvidence: evidence)
            { Registration = new("课程", session) });
        var original = Assert.Single(fixture.Store.Snapshot().Items);
        if (declined) fixture.Store.SetParticipation(original.Id, participate: false);
        else fixture.Store.SetItemDisposition(original.Id, AcademicItemDisposition.Read);

        var expected = new List<AcademicSource>();
        foreach (var (id, text) in new[] { ("result", "入选结果已公布，其他同学也可以旁听。"), ("qr", "扫描该二维码可以查询。[图片]") })
        {
            var source = new AcademicSource(id, NextGroup, "通知群", Start.AddMinutes(3 + expected.Count * 2), IsCommunity: community);
            var notices = new List<AcademicNotice> { new(source, text) };
            fixture.Store.AttachSavedItemComparisons(notices, Visible);
            var extractor = new AcademicNoticeExtractor(new Model(request =>
            {
                using var input = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(request, new()));
                var saved = Assert.Single(input.RootElement.GetProperty("saved_items_for_comparison").EnumerateArray());
                return JsonSerializer.Serialize(new[] { new { source = "m1", disposition = "actionable", items = new[]
                {
                    new { title = text, kind = "notice", change = "create", evidence = text, summary = text,
                        needs_review = true, review_reason = "旧通知允许延期提交，新的报名截止时间不清楚。",
                        same_saved_item = saved.GetProperty("item_id").GetString() }
                } } });
            }));
            var result = community ? await extractor.ExtractCommunityAsync(notices) : await extractor.ExtractAsync(notices);
            var candidate = Assert.Single(result[id]);
            Assert.Equal(original.Id, candidate.SameSavedItemId);
            Assert.False(candidate.SourceOnly);
            fixture.Receive(notices[0], candidate);
            expected.Add(source);
        }

        var savedItem = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(original.Id, savedItem.Id);
        Assert.Equal(declined ? AcademicItemDisposition.Unrelated : AcademicItemDisposition.Read, savedItem.GetDisposition());
        if (declined)
        {
            Assert.Equal(AcademicParticipationDecision.Declined, savedItem.Participation);
            Assert.Empty(savedItem.GetCalendarItems());
            Assert.Empty(fixture.Store.ReadFeedback());
        }
        Assert.Equal(AcademicDateRole.Deadline, savedItem.Value.DateRole);
        Assert.Equal(Day, savedItem.Value.Date);
        Assert.Equal(new TimeOnly(17, 0), savedItem.Value.Time);
        Assert.Equal(session, Assert.Single(savedItem.GetRegistrationSessions()));
        var references = new AcademicDrawer.AcademicDrawerRow(savedItem, null).LinkedScheduleEvidence
            .Where(reference => reference.Heading == "本次更新").ToArray();
        Assert.Equal(expected, references.Select(reference => reference.Source).OrderBy(source => source.SentAtUtc));
        Assert.All(references, reference => Assert.True(reference.HasOriginal));

        var separate = new AcademicSource("unrelated", NextGroup, "通知群", Start.AddMinutes(10), IsCommunity: community);
        const string nextAnnouncement = "第二期课程报名现已开放，截止时间顺延一周。";
        fixture.Receive(new(separate, nextAnnouncement), new("第二期课程报名", AcademicItemKind.Task, nextAnnouncement,
            Date: Day.AddDays(7), Time: new(17, 0), DateRole: AcademicDateRole.Deadline) { Registration = new("第二期课程") });
        var other = Assert.Single(fixture.Reopen().Snapshot().Items, item => item.Id != original.Id);
        Assert.Equal(AcademicItemDisposition.Pending, other.GetDisposition());
        Assert.Null(other.Participation);
        Assert.Empty(other.GetCalendarItems());
    }

    [Fact]
    public void HistoricalLinksUseModelIdentityAndRecordedSourcesEvenWhenLedgerContainsSkippedRows()
    {
        using var fixture = new Fixture();
        var parent = fixture.AddFirst();
        var report = new AcademicSource("report", NextGroup, "跨院群", Start.AddMinutes(2));
        const string title = "课程入选结果及旁听提醒";
        fixture.Receive(new(report, title), new(title, AcademicItemKind.Notice, title));
        var qr = report with { MessageId = "qr", SentAtUtc = Start.AddMinutes(3) };
        const string qrTitle = "课程入选结果查询二维码";
        fixture.Receive(new(qr, qrTitle), new(qrTitle, AcademicItemKind.Notice, qrTitle));
        var items = fixture.Reopen().Snapshot().Items;
        var reportId = items.Single(item => item.Sources.Contains(report)).Id;
        var qrId = items.Single(item => item.Sources.Contains(qr)).Id;
        var raw = JsonSerializer.Serialize(new[] { Row("m1", "入选结果", title), Row("m2", "扫描该二维码可以查询", qrTitle) });
        var reportEntry = new AcademicProcessingRunEntry(report.MessageId, report.SentAtUtc, null, title,
            AcademicProcessingEntryOutcome.Notice, null, [title]);
        var qrEntry = reportEntry with { MessageId = qr.MessageId, SentAtUtc = qr.SentAtUtc, ItemTitles = [qrTitle] };
        var skipped = reportEntry with { MessageId = "other", Outcome = AcademicProcessingEntryOutcome.Background, ItemTitles = [] };
        var run = new AcademicProcessingRunRecord("run", Start, Start.AddMinutes(4), AcademicProcessingRunMode.Official,
            NextGroup, "跨院群", null, AcademicProcessingRunStatus.Succeeded, 3, 0, 0, 2, 1, null,
            [reportEntry, skipped, qrEntry]) { RawModelOutput = raw };
        var links = AcademicHistoricalItemLinks.Build(items, [run]);
        Assert.Equal(2, links.Count);
        Assert.Equal(parent.Id, links[reportId]);
        Assert.Equal(parent.Id, links[qrId]);
        Assert.Empty(AcademicHistoricalItemLinks.Build(items.Where(item => item.Id != parent.Id).ToArray(), [run]));
        Assert.Empty(AcademicHistoricalItemLinks.Build(items, [run with { RawModelOutput = raw[..^5] }]));
        Assert.Empty(AcademicHistoricalItemLinks.Build(items, [run with { GroupId = FirstGroup }]));
        Assert.Empty(AcademicHistoricalItemLinks.Build([.. items, parent with { Id = parent.Id[..8] + new string('f', 24) }], [run]));
        var ambiguous = AcademicHistoricalItemLinks.Build(items, [run with { Entries = [reportEntry, qrEntry, qrEntry with { MessageId = "other" }] }]);
        Assert.Equal(reportId, Assert.Single(ambiguous).Key);

        object Row(string source, string shortTitle, string displayTitle) => new { source, items = new[]
            { new { title = shortTitle, display_title = displayTitle, kind = "notice", change = "create", same_saved_item = parent.Id[..8] } } };
    }
}
