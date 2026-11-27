using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicScheduleUpdateImpactTests
{
    private const string Title = "城市摄影交流会";
    private const string Post = "城市摄影交流会改为11月26日14:00开始。";
    private const string SavedId = "saved-photo";
    private static readonly DateOnly EarlierDay = new(2026, 11, 25);

    private static AcademicNotice Notice(bool community, bool legacyRead = false)
    {
        var source = new AcademicSource("new", "80123", "摄影群", new DateTimeOffset(2026, 11, 22, 2, 0, 0, TimeSpan.Zero))
            { IsCommunity = community };
        var previous = new AcademicCandidate(Title, AcademicItemKind.Event, "城市摄影交流会11月25日14:00开始。",
            Date: EarlierDay, Time: new(14, 0), DateRole: AcademicDateRole.Start);
        var saved = new AcademicItem(SavedId, previous, legacyRead ? AcademicItemStatus.Dismissed : AcademicItemStatus.Active,
            [source with { MessageId = "old", SentAtUtc = source.SentAtUtc.AddDays(-1) }])
            { Disposition = legacyRead ? null : AcademicItemDisposition.Read };
        return new(source, Post)
        {
            CatalogSavedItems = [saved],
            SavedItemsForComparison = [new(Title, previous.Kind, null, null, previous.DateRole, previous.Date, previous.Time,
                null, null, null, null, null, !community, false) { ItemId = SavedId }]
        };
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public async Task BothExtractionModesCarryTheModelsImpactDecision(bool community, bool verifyWithProgram, bool legacyRead)
    {
        var notice = Notice(community, legacyRead);
        var extraction = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        {
            title = Title, kind = "event", evidence = Post, change = "update",
            target_item = community ? null : SavedId, same_saved_item = community ? SavedId : null,
            date = "2026-11-26", date_quote = "11月26日", time = "14:00", time_quote = "14:00",
            schedule_change_affects_plans = true
        } } } });
        var extractor = new AcademicNoticeExtractor(new Model(extraction));
        var result = community ? await extractor.ExtractCommunityAsync([notice], verifyWithProgram: verifyWithProgram)
            : await extractor.ExtractAsync([notice], verifyWithProgram: verifyWithProgram);
        var item = Assert.Single(result[notice.Source.MessageId]);
        Assert.True(item.ScheduleChangeAffectsPlans);
        Assert.Equal(SavedId, item.TargetItemId ?? item.SameSavedItemId);
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, null, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, true, false, false)]
    public void IndependentReviewDecidesImpactEvenWhenTheExtractedTimeDiffers(
        bool consistent, bool? impact, bool supplement, bool expected)
    {
        var notice = Notice(true);
        var candidate = new AcademicCandidate(Title, AcademicItemKind.Event, Post, Date: EarlierDay.AddDays(1),
            Time: new(14, 0), DateRole: AcademicDateRole.Start)
            { SameSavedItemId = SavedId, ExplicitScheduleCorrection = true, ScheduleChangeAffectsPlans = true };
        var reviewed = AcademicNoticeExtractor.ApplyScheduleVerdict(candidate, notice, new()
            { Consistent = consistent, Supplement = supplement, ScheduleChangeAffectsPlans = impact });
        Assert.Equal(expected, reviewed.ScheduleChangeAffectsPlans);
        Assert.Equal(consistent && !supplement, reviewed.ExplicitScheduleCorrection);
        var persisted = JsonSerializer.Deserialize<AcademicCandidate>(JsonSerializer.Serialize(reviewed));
        Assert.Equal(expected, persisted!.ScheduleChangeAffectsPlans);
    }

    private sealed class Model(string extraction) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(extraction, AiCompletionStatus.Completed, "stop"));
    }
}
