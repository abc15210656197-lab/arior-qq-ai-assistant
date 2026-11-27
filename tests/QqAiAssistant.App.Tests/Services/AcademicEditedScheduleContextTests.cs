using System.Text.Json;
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
    public async Task SourcedEditedEventCanBeTargetedByCatalogOrReplyContext(bool viaReply, bool validate)
    {
        using var fixture = new Fixture();
        var original = fixture.AddFirst();
        fixture.Store.SaveManual(original.Id, original.Value with { Title = "我收藏的讲座" });
        fixture.Store.SaveManual(null, new("个人安排", AcademicItemKind.Event, "", Date: Day));
        var source = original.Sources[0] with { MessageId = "later", SentAtUtc = Start.AddMinutes(5) };
        Assert.True(fixture.Store.Enqueue(source));
        var job = Assert.Single(fixture.Store.GetDueJobs(source.SentAtUtc, 1));
        var visible = fixture.Store.GetModelContextItems(job, new HashSet<string>(), 8);
        var previous = Assert.Single(visible);
        Assert.True(previous.IsManual);
        Assert.Equal(original.Id, previous.Id);
        const string post = "低碳建筑讲座改为11月25日19:00开始。";
        var notice = new AcademicNotice(source, post);
        string alias;
        if (viaReply)
        {
            notice = notice with { ExistingItems = visible, Context = [new(original.Sources[0], original.Value.Evidence,
                IsExplicitReplyContext: true)] };
            alias = AcademicExtractionWire.TargetId(1);
        }
        else
        {
            var notices = new List<AcademicNotice> { notice };
            fixture.Store.AttachSavedItemComparisons(notices, Visible);
            notice = Assert.Single(notices);
            alias = Assert.Single(notice.SavedItemsForComparison, row => row.ItemId == original.Id).WireId!;
        }
        var extractor = new AcademicNoticeExtractor(new Model(_ => JsonSerializer.Serialize(new[] { new
        {
            source = "m1", items = new[] { new { title = "低碳建筑讲座", kind = "event", evidence = post, change = "update",
                target_item = alias, date = "2026-11-25", date_quote = "11月25日", time = "19:00", time_quote = "19:00" } }
        } })));
        var result = await extractor.ExtractAsync([notice], verifyWithProgram: validate);
        var change = Assert.Single(result[source.MessageId]);
        Assert.Equal(original.Id, change.TargetItemId);
        Assert.Equal(AcademicChange.Update, change.Change);
        Assert.False(change.NeedsReview, change.ReviewReason);
    }
}
