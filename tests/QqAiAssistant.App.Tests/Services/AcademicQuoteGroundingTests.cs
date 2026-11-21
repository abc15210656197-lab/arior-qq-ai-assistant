using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicQuoteGroundingTests
{
    private const string Original = "旧书装帧课于9月14日14：15–15：45在松林楼201举行。";
    private const string Reformatted = "旧书装帧课于9月14日14:15–15:45在松林楼201举行。";
    private static readonly AcademicSource Source = new("binding-notice", "reading-club", "社区读书会",
        new DateTimeOffset(2026, 9, 12, 2, 0, 0, TimeSpan.Zero));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuoteFormattingKeepsTheVerbatimOriginalAndConfirmedTiming(bool community)
    {
        var result = await Extract(Reformatted, "14:15", community);

        Assert.Equal(Original, result.Evidence);
        Assert.Equal("旧书装帧课", result.DisplayTitle ?? result.Title);
        Assert.Equal("14:15开始，参加者可携带自己的旧书。", result.Details);
        Assert.Equal(new DateOnly(2026, 9, 14), result.Date);
        Assert.Equal(new TimeOnly(14, 15), result.Time);
        Assert.Equal(new TimeOnly(15, 45), result.EndTime);
        Assert.Empty(result.ScheduleProposals ?? []);
        if (!community) Assert.False(result.NeedsReview);
    }

    [Fact]
    public async Task ARealConflictInAReformattedQuoteRemainsAPendingProposal()
    {
        var result = await Extract(Reformatted, "14:35", false);

        Assert.True(result.NeedsReview);
        Assert.NotEqual(new TimeOnly(14, 35), result.Time);
        var proposal = Assert.Single(result.ScheduleProposals ?? []);
        Assert.Equal(new TimeOnly(14, 35), proposal.Time);
        Assert.Equal(Original, proposal.Evidence.Quote);
        Assert.Equal(Source, proposal.Evidence.Source);
    }

    [Fact]
    public async Task ChangingADigitInAQuoteCannotConfirmTheProposedTime()
    {
        var result = await Extract(Reformatted.Replace("14:15", "14:25", StringComparison.Ordinal), "14:25", false);

        Assert.True(result.NeedsReview);
        Assert.Null(result.Time);
        var proposal = Assert.Single(result.ScheduleProposals ?? []);
        Assert.Equal(new TimeOnly(14, 25), proposal.Time);
        Assert.Equal(Original, proposal.Evidence.Quote);
        Assert.Equal(Source, proposal.Evidence.Source);
    }

    [Theory]
    [InlineData(false, "以下仅为本机识别文字")]
    [InlineData(true, "若本轮另附对应原图")]
    public async Task ImageOnlySourceLabelDistinguishesPossibleVisualMaterialFromOcrOnly(bool withImage, string label)
    {
        var id = new string('a', 64);
        using var image = new HarnessImageAsset(id, $"attachment_{id}_1", "image/jpeg", new byte[] { 1, 2, 3 }, 100);
        var notice = new AcademicNotice(Source, Original)
        {
            IsImageText = true,
            VisualImages = withImage ? [image] : []
        };
        var client = new Client("""[{"source":"m1","items":[]}]""");
        await new AcademicNoticeExtractor(client).ExtractAsync([notice]);

        var request = Assert.IsType<AiRequest>(client.Request);
        Assert.Contains(label, Assert.Single(request.Evidence).SourceLabel, StringComparison.Ordinal);
        Assert.Equal(withImage ? 1 : 0, request.AcademicImages.Count);
    }

    [Theory]
    [InlineData("请把报告\r\n交到教务处（东侧）；不要上传。", "请把报告交到教务处(东侧);不要上传。")]
    [InlineData("请填写 Homework\r\n  3 问卷。", "请填写 Homework 3 问卷。")]
    public void AFormattingMatchReturnsTheOriginalContiguousSpan(string original, string quote)
    {
        Assert.Equal(original, AcademicQuoteGrounding.Find($"无关内容：{original}其他内容。", quote, 1200));
    }

    [Theory]
    [InlineData("签到时间14：15。离场时间14：15。", "14:15")]
    [InlineData("签到时间14：15。", "4:15")]
    [InlineData("截止时间1 4：15。", "14:15")]
    [InlineData("请不要提交申请。", "请提交申请。")]
    [InlineData("请完成第一小题，再完成第二小题。", "请完成第一小题…第二小题。")]
    public void AmbiguousOrSubstantivelyDifferentTextIsNotEvidence(string original, string quote)
    {
        Assert.Null(AcademicQuoteGrounding.Find(original, quote, 1200));
    }

    private static async Task<AcademicCandidate> Extract(string evidence, string modelStart, bool community)
    {
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new
            {
                title = "旧书装帧课", display_title = "旧书装帧课", kind = "event", change = "create", evidence,
                needs_review = false, date = "2026-09-14", date_quote = "9月14日", time = modelStart,
                time_quote = modelStart, end_time = "15:45", end_time_quote = "15:45", location = "松林楼201",
                summary = "14:15开始，参加者可携带自己的旧书。",
                display_title_sources = new[] { new { source = "m1", quote = evidence } }
            } } }
        });
        var notice = new AcademicNotice(Source with { IsCommunity = community }, Original);
        var extractor = new AcademicNoticeExtractor(new Client(reply));
        var result = community ? await extractor.ExtractCommunityAsync([notice]) : await extractor.ExtractAsync([notice]);
        return Assert.Single(result[Source.MessageId]);
    }

    private sealed class Client(string reply) : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new AiCompletion(reply, AiCompletionStatus.Completed, "stop"));
        }
    }
}
