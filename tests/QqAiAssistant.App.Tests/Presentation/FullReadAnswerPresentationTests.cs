using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class FullReadAnswerPresentationTests
{
    [Fact]
    public void OverviewAndExpandableDraftShareCitationNumbersAndCopyEveryOriginal()
    {
        FullReadFinding[] findings =
        [
            new("f000001", "报名开放。", [new("source-a", "报名开放")]),
            new("f000002", "另一群转发报名开放。", [new("source-b", "转发报名开放")]),
            new("f000003", "补充地点。", [new("source-c", "补充地点")])
        ];
        var draft = new FullReadAnswerDraft(findings,
            [new("报名", ["f000001"]), new("报名", ["f000002", "f000003"])],
            [new("两群通知均确认开放报名。", ["f000002", "f000001"])],
            [new("f000001", ["f000002"])]);
        AiEvidence[] sources = [new("source-a", "报名开放"), new("source-b", "转发报名开放"), new("source-c", "补充地点")];

        var document = AnswerPresentationBuilder.Build(draft, sources);

        var overview = Assert.Single(document.Sections);
        Assert.Equal("综合总览", overview.Heading);
        Assert.Equal([1, 2], CitationNumbers(overview));
        Assert.Equal(["source-b", "source-a", "source-c"], document.Citations.Select(citation => citation.MessageId));
        var presentationDraft = Assert.IsType<PresentationFullReadDraft>(document.FullReadDraft);
        Assert.Equal(3, presentationDraft.Count);
        var section = Assert.Single(presentationDraft.Sections);
        Assert.Equal("报名", section.Heading);
        Assert.Equal(2, section.Findings.Count);
        Assert.Equal([2], CitationNumbers(Assert.Single(section.Findings[0].Sections)));
        var forward = Assert.Single(section.Findings[0].Duplicates);
        Assert.Equal([1], CitationNumbers(Assert.Single(forward.Sections)));
        Assert.Equal([3], CitationNumbers(Assert.Single(section.Findings[1].Sections)));
        Assert.Contains("两群通知均确认开放报名。 [1] [2]", document.CopyText);
        Assert.Contains("报名开放。 [2]", document.CopyText);
        Assert.Contains("另一群转发报名开放。 [1]", document.CopyText);
        Assert.Contains("补充地点。 [3]", document.CopyText);
        Assert.Contains("原文出处", document.CopyText);
        Assert.DoesNotContain("message_id", document.CopyText);
    }

    private static IEnumerable<int> CitationNumbers(PresentationSection section) =>
        section.Blocks.SelectMany(block => block.Inlines).Select(inline => inline.CitationNumber).OfType<int>();
}
