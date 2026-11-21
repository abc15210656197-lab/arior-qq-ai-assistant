using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicApproximateOccurrenceTests
{
    private const string Topic = "校园观鸟";
    private static readonly DateTimeOffset Sent = new(2026, 11, 20, 8, 39, 46, TimeSpan.Zero);

    [Theory]
    [InlineData(true, "这周末", null, false)]
    [InlineData(false, "下周", "下周六在操场集合。", true)]
    [InlineData(true, "周末", "周末举行，地点另行通知。", false)]
    public async Task ConfirmedQuestionSuppliesABroadPeriodOnlyWhenTheModelDidNotWriteASummary(
        bool chronological, string period, string? modelSummary, bool needsReview)
    {
        var candidate = await Extract($"请问我们{period}还有{Topic}吗？", "有的有的", chronological, modelSummary);

        var item = new AcademicItem("synthetic", candidate, AcademicItemStatus.Review, []);
        var synopsis = AcademicItemSynopsis.Display(item);
        Assert.Contains(Topic, synopsis);
        if (modelSummary is null) Assert.Contains(period + "举行", synopsis);
        else
        {
            Assert.Equal(modelSummary, candidate.Details);
            Assert.Contains(modelSummary, synopsis);
        }
        Assert.Equal(needsReview, candidate.NeedsReview);
        Assert.Null(candidate.Date);
        Assert.Null(candidate.DateOptions);
        Assert.Null(candidate.Time);
        Assert.Null(candidate.Location);
    }

    [Theory]
    [InlineData("请问这周末还有校园观鸟吗？", "可能有", true, 45, null)]
    [InlineData("请问这周末还有校园观鸟吗？", "有的有的", true, 1800, null)]
    [InlineData("请问这周末还有校园观鸟吗？", "有的有的", false, 45, "合成问题")]
    [InlineData("请问这周末还有植物辨认吗？", "有的有的", true, 45, null)]
    [InlineData("请问这周末还有校园观鸟的名额吗？", "有的有的", true, 45, null)]
    [InlineData("校园观鸟是这周末还是下周末？", "有的有的", true, 45, null)]
    public async Task UnverifiedAssociationPreservesTheModelTextButDoesNotSupplyACalendarDate(string question, string answer,
        bool citeQuestion, int separationSeconds, string? alternative)
    {
        var candidate = await Extract(question, answer, true, "这周末举行。", citeQuestion, separationSeconds, alternative);

        Assert.Equal("这周末举行。", candidate.Details);
        Assert.Null(candidate.Date);
        Assert.Null(candidate.Time);
        Assert.Null(candidate.ScheduleEvidence);
        Assert.True(candidate.NeedsReview);
    }

    private static async Task<AcademicCandidate> Extract(string question, string answer,
        bool chronological, string? modelSummary, bool citeQuestion = true, int separationSeconds = 45,
        string? alternative = null)
    {
        var earlier = Notice("question", question, Sent.AddSeconds(-separationSeconds));
        var notice = Notice("answer", answer, Sent);
        var evidence = new List<AcademicNotice> { earlier };
        if (alternative is not null)
            evidence.Add(Notice("alternative", $"请问周末还有{alternative}吗？", Sent.AddSeconds(-10)));
        var anchorAlias = chronological ? $"m{evidence.Count + 1}" : "m1";
        var questionAlias = chronological ? "m1" : "m2";
        var citations = new List<object> { new { source = anchorAlias, quote = answer } };
        if (citeQuestion) citations.Add(new { source = questionAlias, quote = question });
        var response = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = anchorAlias,
                disposition = "actionable",
                items = new[]
                {
                    new
                    {
                        title = answer,
                        kind = "event",
                        change = "create",
                        display_title = Topic,
                        display_title_sources = citations,
                        evidence = answer,
                        summary = modelSummary
                    }
                }
            }
        });
        var extractor = new AcademicNoticeExtractor(new Stub(response));
        var result = chronological
            ? await extractor.ExtractCommunityChronologicalAsync([notice], evidence, default, null, null,
                LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, (_, _) => { })
            : await extractor.ExtractCommunityAsync([notice with { Context = [earlier with { IsBackgroundOnlyContext = true }] }],
                recheckExisting: true);
        return Assert.Single(result[notice.Source.MessageId]);
    }

    private static AcademicNotice Notice(string id, string text, DateTimeOffset at) =>
        new(new(id, "group", "合成社团群", at, IsCommunity: true), text, "合成发布人");

    private sealed class Stub(string answer) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop"));
    }
}
