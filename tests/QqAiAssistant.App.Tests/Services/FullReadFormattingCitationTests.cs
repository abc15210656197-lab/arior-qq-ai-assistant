using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadFormattingCitationTests
{
    private static readonly IReadOnlySet<string> NoMedia = new HashSet<string>(StringComparer.Ordinal);

    [Fact]
    public void FormattingDifferencesRecoverTheOriginalQuoteWithoutARepairRequest()
    {
        const string original = "活动地点：科学楼\r\n报告厅。";
        var reply = Reply("活动地点:科学楼报告厅。");
        AiEvidence[] evidence = [new("source", "另一段独立文字。"), new("source", original)];
        var nextId = 0;

        var finding = Assert.Single(FullReadFindings.ParseExtraction(reply, evidence, NoMedia, ref nextId, out var omitted).Findings);

        Assert.Equal("地点已公布", finding.Text);
        Assert.Equal(original, Assert.Single(finding.Sources).Quote);
        Assert.Equal(0, omitted);
        Assert.False(finding.HasUnverifiedQuotes);
    }

    [Theory]
    [InlineData("截止：周五 18:00。", "不相干的内容。", "截止:周五 19:00。")]
    [InlineData("活动地点：科学楼", "报告厅。", "活动地点:科学楼报告厅。")]
    [InlineData("活动地点：科学楼\n报告厅。", "活动地点：科学楼\r\n报告厅。", "活动地点:科学楼报告厅。")]
    public void FormattingFallbackCannotChangeTimesJoinFragmentsOrPickAnAmbiguousOriginal(
        string first, string second, string quote)
    {
        AiEvidence[] evidence = [new("source", first), new("source", second)];
        var nextId = 0;
        var reply = Reply(quote);

        Assert.Throws<LocalAiException>(() => FullReadFindings.Parse(reply, evidence, NoMedia, ref nextId));
        Assert.Empty(FullReadFindings.ParseExtraction(reply, evidence, NoMedia, ref nextId, out var omitted).Findings);
        Assert.Equal(1, omitted);
        Assert.Equal(0, nextId);
    }

    private static string Reply(string quote) => JsonSerializer.Serialize(new
    {
        findings = new[] { new { text = "地点已公布", sources = new[] { new { message_id = "source", quote } } } }
    });
}
