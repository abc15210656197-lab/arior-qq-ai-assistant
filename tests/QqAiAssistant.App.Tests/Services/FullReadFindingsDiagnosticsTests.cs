using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadFindingsDiagnosticsTests
{
    private const string ValidSource = """{"message_id":"private-source-one","quote":"private-original-one"}""";
    private const string ValidFinding = """
        {"text":"private-finding-one","sources":[{"message_id":"private-source-one","quote":"private-original-one"}]}
        """;
    private static readonly AiEvidence[] Evidence =
    [
        new("private-source-one", "private-original-one"),
        new("private-source-two", "private-original-two")
    ];
    private static readonly IReadOnlySet<string> NoMedia = new HashSet<string>(StringComparer.Ordinal);

    [Theory]
    [InlineData("""{"message_id":"private-unknown-id","quote":"private-unknown-quote"}""", "未知 source")]
    [InlineData("""{"message_id":"private-source-one","quote":"private-original-two"}""", "quote 非该来源的连续原文")]
    [InlineData("""{"message_id":"private-source-one","quote":null}""", "未读媒体使用 quote:null")]
    [InlineData("""{"message_id":"private-source-one","quote":" "}""", "quote 为空")]
    [InlineData("""{"message_id":" ","quote":"private-original-one"}""", "message_id 为空")]
    [InlineData("""{"message_id":"[private-source-one]","quote":"private-original-one"}""", "message_id 格式不符")]
    [InlineData("""{"message_id":"private-source-one","quote":13}""", "schema 结构不符")]
    [InlineData("""{"message_id":"private-source-one","private-field-name":"private-field-value"}""", "schema 结构不符")]
    [InlineData("""{"message_id":"private-source-one","quote":"private-original-one","quote":"private-original-one"}""", "schema 结构不符")]
    [InlineData("""{"message_id":"private-source-one","quote":"private-\u0001-quote"}""", "文本含不支持的控制字符")]
    public void SourceFailuresReportOneBasedPositionWithoutDisclosingAnyModelOrSourceContent(string source, string reason)
    {
        var json = $$"""
            {"findings":[{{ValidFinding}},{"text":"private-finding-two","sources":[{{ValidSource}},{{source}}]}]}
            """;
        var nextId = 7;

        var error = Assert.Throws<LocalAiException>(() => FullReadFindings.Parse(json, Evidence, NoMedia, ref nextId));

        Assert.Equal("full_read_invalid_findings", error.Code);
        Assert.Contains("findings 第 2 项 / sources 第 2 条", error.Message);
        Assert.Contains(reason, error.Message);
        Assert.DoesNotContain("private-", error.Message);
        Assert.Equal(7, nextId);
    }

    [Theory]
    [InlineData("""{"text":" ","sources":[]}""", "text 为空")]
    [InlineData("""{"text":"private-text","sources":[]}""", "sources 为空")]
    [InlineData("""{"text":"private-text [message_id:private-source-one]","sources":[]}""", "text 内含引用标记")]
    [InlineData("""{"text":null,"sources":[]}""", "schema 结构不符")]
    [InlineData("""{"text":"private-text","sources":null}""", "schema 结构不符")]
    [InlineData("""{"text":"private-\u0001-text","sources":[]}""", "文本含不支持的控制字符")]
    [InlineData("""{"text":"private-text","private-field-name":"private-field-value"}""", "schema 结构不符")]
    public void FindingFailuresIdentifyTheFindingAndLeaveTheWholeReplyUnaccepted(string row, string reason)
    {
        var json = $$"""{"findings":[{{ValidFinding}},{{row}}]}""";
        var nextId = 11;

        var error = Assert.Throws<LocalAiException>(() => FullReadFindings.Parse(json, Evidence, NoMedia, ref nextId));

        Assert.Equal("full_read_invalid_findings", error.Code);
        Assert.Contains("findings 第 2 项", error.Message);
        Assert.DoesNotContain("sources 第", error.Message);
        Assert.Contains(reason, error.Message);
        Assert.DoesNotContain("private-", error.Message);
        Assert.Equal(11, nextId);
    }

    [Theory]
    [InlineData("private-malformed-json", "JSON 格式无效")]
    [InlineData("""{"findings":[],"private-field-name":"private-field-value"}""", "schema 结构不符")]
    [InlineData("""{"findings":null}""", "schema 结构不符")]
    [InlineData("""{"findings":[],"findings":[]}""", "schema 结构不符")]
    public void RootFailuresNeverCopyRawJsonOrItsUnknownFieldNames(string json, string reason)
    {
        var nextId = 0;

        var error = Assert.Throws<LocalAiException>(() => FullReadFindings.Parse(json, Evidence, NoMedia, ref nextId));

        Assert.Equal("full_read_invalid_findings", error.Code);
        Assert.Contains("回复根节点", error.Message);
        Assert.Contains(reason, error.Message);
        Assert.DoesNotContain("private-", error.Message);
        Assert.Equal(0, nextId);
    }

    [Fact]
    public void AQuoteCannotJoinSeparatelySuppliedFragmentsOfTheSameSource()
    {
        var fragments = new[] { new AiEvidence("private-source-one", "private-original-"),
            new AiEvidence("private-source-one", "one") };
        var nextId = 0;

        var error = Assert.Throws<LocalAiException>(() => FullReadFindings.Parse(
            $$"""{"findings":[{{ValidFinding}}]}""", fragments, NoMedia, ref nextId));

        Assert.Contains("findings 第 1 项 / sources 第 1 条", error.Message);
        Assert.Contains("quote 非该来源的连续原文", error.Message);
        Assert.Equal(0, nextId);
    }

    [Fact]
    public void DeliveredMediaStillAcceptsNullQuoteAndFindingsRemainUnchanged()
    {
        var readMedia = new HashSet<string>(StringComparer.Ordinal) { "private-delivered-media" };
        var nextId = 5;
        var json = $$"""
            {"findings":[{{ValidFinding}},{"text":"private-media-finding","sources":[{"message_id":"private-delivered-media","quote":null}]}],
             "sections":[{"title":"private-topic","finding_ids":["2","1"]}]}
            """;

        var result = FullReadFindings.Parse(json,
            [.. Evidence, new AiEvidence("private-delivered-media", "[已提供画面]")], readMedia, ref nextId);

        Assert.Equal(7, nextId);
        Assert.Equal(new[] { "private-finding-one", "private-media-finding" }, result.Findings.Select(item => item.Text));
        Assert.Equal("private-original-one", Assert.Single(result.Findings[0].Sources).Quote);
        Assert.Null(Assert.Single(result.Findings[1].Sources).Quote);
        Assert.Equal(new[] { "f000007", "f000006" }, Assert.Single(result.Sections).FindingIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DuplicateVerifiedCitationsAreMergedLocallyButCanBeRejectedInStrictParsing(bool mediaCitation)
    {
        const string mediaId = "private-delivered-media";
        const string media = """{"message_id":"private-delivered-media","quote":null}""";
        var duplicate = mediaCitation ? media : ValidSource;
        var unchanged = mediaCitation ? ValidSource : media;
        var json = $$"""
            {"findings":[{{ValidFinding}},{"text":"private-finding-two","sources":[{{duplicate}},{{unchanged}},{{duplicate}}]}]}
            """;
        AiEvidence[] evidence = [.. Evidence, new(mediaId, "[已提供画面]")];
        var readMedia = new HashSet<string>(StringComparer.Ordinal) { mediaId };
        var nextId = 7;

        var strict = Assert.Throws<LocalAiException>(() => FullReadFindings.Parse(
            json, evidence, readMedia, ref nextId, rejectDuplicateCitations: true));
        Assert.Equal("full_read_invalid_findings", strict.Code);
        Assert.Contains("findings 第 2 项 / sources 第 3 条", strict.Message);
        Assert.Contains("完全重复", strict.Message);
        Assert.DoesNotContain("private-", strict.Message);
        Assert.Equal(7, nextId);

        var batch = FullReadFindings.ParseExtraction(json, evidence, readMedia, ref nextId, out var omitted);

        Assert.Equal(0, omitted);
        Assert.Equal(9, nextId);
        var sources = batch.Findings[1].Sources;
        Assert.Equal(2, sources.Count);
        Assert.Equal(mediaCitation ? mediaId : "private-source-one", sources[0].MessageId);
        Assert.Equal(mediaCitation ? "private-source-one" : mediaId, sources[1].MessageId);
    }

    [Fact]
    public void ExtractionDiscardsMismatchedQuotesAndUnsupportedFindingsWithoutLosingGroundedFindings()
    {
        const string mismatched = """{"message_id":"private-source-two","quote":"fabricated quote"}""";
        var json = $$"""
            {"findings":[{{ValidFinding}},{"text":"unsupported finding","sources":[{{mismatched}}]},
             {"text":"partially grounded finding","sources":[{{mismatched}},{{ValidSource}}]}],
             "sections":[{"title":"topic","finding_ids":["3","2","1"]}]}
            """;
        var nextId = 5;

        var batch = FullReadFindings.ParseExtraction(json, Evidence, NoMedia, ref nextId, out var omitted);

        Assert.Equal(1, omitted);
        Assert.Equal(7, nextId);
        Assert.Equal(new[] { "f000007", "f000006" }, Assert.Single(batch.Sections).FindingIds);
        Assert.False(batch.Findings[0].HasUnverifiedQuotes);
        var retained = batch.Findings[1];
        Assert.Equal("partially grounded finding", retained.Text);
        Assert.True(retained.HasUnverifiedQuotes);
        Assert.Equal(new FullReadFindingSource("private-source-one", "private-original-one"), Assert.Single(retained.Sources));
        var rendered = FullReadFindings.RenderFinding(retained);
        Assert.Contains("部分引文未能对应原文", rendered);
        Assert.Contains("[message_id:private-source-one]", rendered);
        Assert.DoesNotContain("private-source-two", rendered);
        Assert.DoesNotContain("fabricated quote", rendered);
    }

    [Theory]
    [InlineData("""{"message_id":"private-unknown-id","quote":"private-original-one"}""")]
    [InlineData("""{"message_id":"private-source-one","quote":null}""")]
    [InlineData("""{"message_id":"overlap","quote":"overlap text"}""")]
    [InlineData("""{"message_id":"private-source-one","quote":15}""")]
    public void ExtractionOmitsAnInvalidRowAndRetainsAnIndependentGroundedRow(string invalidSource)
    {
        var json = $$"""
            {"findings":[{"text":"invalid finding","sources":[{{invalidSource}}]},{{ValidFinding}}]}
            """;
        AiEvidence[] evidence = [.. Evidence, new("overlap", "overlap text") { IsReadOnlyOverlapContext = true }];
        var nextId = 0;

        var batch = FullReadFindings.ParseExtraction(json, evidence, NoMedia, ref nextId, out var omitted);

        Assert.Equal(1, omitted);
        Assert.Equal(1, nextId);
        Assert.Equal("private-finding-one", Assert.Single(batch.Findings).Text);
    }

    [Fact]
    public void ExtractionKeepsThreeVerifiedSourcesWhenTheFourthContainsAnEscapedControlCharacter()
    {
        var json = $$"""
            {"findings":[{"text":"retained finding","sources":[{{ValidSource}},
             {"message_id":"private-source-two","quote":"private-original-two"},
             {"message_id":"private-source-three","quote":"private-original-three"},
             {"message_id":"private-source-four","quote":"private-\u0001-original-four"}]}]}
            """;
        AiEvidence[] evidence = [.. Evidence, new("private-source-three", "private-original-three"),
            new("private-source-four", "private-original-four")];
        var nextId = 0;

        var error = Assert.Throws<LocalAiException>(() => FullReadFindings.Parse(json, evidence, NoMedia, ref nextId));
        Assert.Contains("sources 第 4 条", error.Message);
        Assert.Contains("文本含不支持的控制字符", error.Message);
        Assert.Equal(0, nextId);

        var batch = FullReadFindings.ParseExtraction(json, evidence, NoMedia, ref nextId, out var omitted);

        Assert.Equal(0, omitted);
        var finding = Assert.Single(batch.Findings);
        Assert.True(finding.HasUnverifiedQuotes);
        Assert.Equal(new[] { "private-source-one", "private-source-two", "private-source-three" },
            finding.Sources.Select(source => source.MessageId));
    }

    [Fact]
    public void ExtractionRemovesUnknownSourcesWithoutLosingAValidSourceInTheSameFinding()
    {
        const string unknown = """{"message_id":"out-of-scope-id","quote":"out-of-scope text"}""";
        var json = $$"""
            {"findings":[{"text":"unsupported","sources":[{{unknown}}]},
                         {"text":"retained","sources":[{{ValidSource}},{{unknown}}]}]}
            """;
        var nextId = 0;

        var batch = FullReadFindings.ParseExtraction(json, Evidence, NoMedia, ref nextId, out var omitted);

        Assert.Equal(1, omitted);
        var finding = Assert.Single(batch.Findings);
        Assert.True(finding.HasUnverifiedQuotes);
        Assert.Equal("retained", finding.Text);
        Assert.Equal("private-source-one", Assert.Single(finding.Sources).MessageId);
        Assert.DoesNotContain("out-of-scope", FullReadFindings.RenderFinding(finding));
    }
}
