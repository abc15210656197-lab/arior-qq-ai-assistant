using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Synthetic recognized-image text and fake model replies only; no storage, network or real archive.</summary>
public sealed class AcademicRecognizedQuoteTests
{
    // Shaped like local recognition of a projected slide: spaced dot, capital I for 1, capital O for o.
    private const string Recognized = "0\nStudy the listening materials in Session 2 · 2 ,  and\ncomplete the relevant listening exercises in the\n" +
        "textbook.\nPrepare a I.5-minute speech describing ONE\ncommunity issue and proposing feasible ways tO\naddress it.\nHOMEWORK";

    [Fact]
    public void A_correct_quote_of_the_image_is_found_in_its_misrecognized_text_and_the_recognized_span_is_returned()
    {
        var span = AcademicQuoteGrounding.FindInRecognizedText(Recognized,
            "Study the listening materials in Session 2.2, and complete the relevant listening exercises in the textbook.", 1200);

        Assert.Equal("Study the listening materials in Session 2 · 2 ,  and\ncomplete the relevant listening exercises in the\ntextbook.", span);
        Assert.Equal("Prepare a I.5-minute speech", AcademicQuoteGrounding.FindInRecognizedText(Recognized, "Prepare a 1.5-minute speech", 1200));
        Assert.Equal("ways tO\naddress it.", AcademicQuoteGrounding.FindInRecognizedText(Recognized, "ways to address it.", 1200));
    }

    [Theory]
    [InlineData("listening")]          // occurs twice: not a unique place in the text
    [InlineData("HOMEWO")]             // shorter than the minimum
    [InlineData("Submit the speech draft to Xuexitong.")] // not in the recognized text at all
    public void Ambiguous_short_or_absent_quotes_stay_unverified(string quote) =>
        Assert.Null(AcademicQuoteGrounding.FindInRecognizedText(Recognized, quote, 1200));

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Only_text_recognized_from_an_image_gets_the_tolerant_comparison(bool isImageText, bool expectProposalFallback)
    {
        const string quote = "Prepare a 1.5-minute speech describing ONE community issue and proposing feasible ways to address it.";
        var notice = new AcademicNotice(new("m-slide", "30001", "合成课程群", new DateTimeOffset(2026, 11, 16, 8, 0, 0, TimeSpan.Zero)),
            Recognized, "合成发件人") { IsImageText = isImageText };
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", disposition = "actionable", decision_reason = "作业。", items = new[]
                { new { title = "Prepare a 1.5-minute speech", kind = "task", evidence = quote, change = "create" } } }
        });

        var result = await new AcademicNoticeExtractor(new FakeClient(new AiCompletion(reply, AiCompletionStatus.Completed, "stop")))
            .ExtractAsync([notice]);

        var candidate = Assert.Single(result["m-slide"]);
        if (expectProposalFallback)
            Assert.Equal(Recognized, candidate.Evidence);
        else
            Assert.Equal("Prepare a I.5-minute speech describing ONE\ncommunity issue and proposing feasible ways tO\naddress it.", candidate.Evidence);
    }

    private sealed class FakeClient(AiCompletion completion) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(completion);
    }
}
