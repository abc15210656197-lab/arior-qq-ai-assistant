using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicImageQuoteReviewTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 11, 6, 0, 0, TimeSpan.Zero);
    private const string PaperText = "模型设计课程，请见附图。";
    private const string ModelAnswer = """
        [{"source":"m1","items":[{"title":"交模型设计小结","kind":"task","change":"create",
         "evidence":"请在11月13日19:00前交模型设计小结","date":"2026-11-13","time":"19:00",
         "date_role":"deadline"}]}]
        """;

    [Theory]
    [InlineData(true, "模型引述与本机识别的图片文字未能对应，请打开 QQ 原消息查看图片。")]
    [InlineData(false, "模型所引文字与这条通知不符，请对照实际原文确认。")]
    public async Task TheSameUnverifiedTimingKeepsItsSuggestionAndNamesTheActualSourceType(bool imageOnly, string expectedReason)
    {
        var source = new AcademicSource("original", "group", "课程群", Sent);
        var notice = new AcademicNotice(source, PaperText);
        var pixels = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        var id = new string('a', 64);
        using var asset = new HarnessImageAsset(id, "attachment_" + id + "_1", "image/png", pixels, 1024);
        if (imageOnly)
        {
            notice = notice with { Text = "", MediaReferences = [new(source, 0, AcademicMediaKind.Image)] };
            var reader = new AcademicNoticeMediaReader((_, _, _) =>
                Task.FromResult(new AcademicMediaText(PaperText, null, [asset])));
            notice = Assert.Single(await reader.AttachAsync([notice], _ => AcademicReadingOptions.OfficialDefaults, default));
        }

        var model = new FixedClient();
        var result = await new AcademicNoticeExtractor(model).ExtractAsync([notice]);
        var item = Assert.Single(result[source.MessageId]);
        Assert.True(item.NeedsReview);
        Assert.Equal(expectedReason, item.ReviewReason);
        Assert.Null(item.Date);
        Assert.Null(item.Time);
        var proposal = Assert.Single(item.ScheduleProposals!.Value);
        Assert.Equal(expectedReason, proposal.Reason);
        Assert.Equal("交模型设计小结", proposal.Title);
        Assert.Equal(new DateOnly(2026, 11, 13), proposal.Date);
        Assert.Equal(new TimeOnly(19, 0), proposal.Time);
        Assert.Equal(source, proposal.Evidence.Source);
        Assert.Equal(PaperText, proposal.Evidence.Quote);
        var request = Assert.IsType<AiRequest>(model.Request);
        if (imageOnly)
        {
            var submittedImage = Assert.Single(request.AcademicImages);
            Assert.Equal("m1", submittedImage.AcademicEvidenceAlias);
            Assert.Contains("第 1 张图像 · 原文编号 m1",
                CodexCliAiClient.Prepare(request, request.AcademicImages).Prompt, StringComparison.Ordinal);
        }
        else
            Assert.Empty(request.AcademicImages);
    }

    private sealed class FixedClient : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new AiCompletion(ModelAnswer, AiCompletionStatus.Completed, "stop"));
        }
    }
}
