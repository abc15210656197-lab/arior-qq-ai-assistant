using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadEvidenceReviewTests
{
    private static readonly AiEvidence[] Evidence =
    [
        new("source-one", "合成通知：周五开放，须提前预约。仅预约成功者可参加。"),
        new("source-two", "合成提醒：周六 18:00 截止，提交后保留回执。"),
        new("image-marker", "合成附件：[图片]。正文未说明图片内容。")
    ];
    private static readonly IReadOnlySet<string> NoMedia = new HashSet<string>(StringComparer.Ordinal);
    private const string Original = """
        {"findings":[
          {"text":"**开放条件**\r\n周五开放。\n\t须提前预约；仅预约成功者可参加。  ","sources":[
            {"message_id":"source-one","quote":"周五开放，须提前预约。"},
            {"message_id":"source-one","quote":"仅预约成功者可参加。"}]},
          {"text":"提交时间及回执要求：周六 18:00 截止，提交后保留回执。","sources":[
            {"message_id":"source-two","quote":"周六 18:00 截止，提交后保留回执。"}]}],
         "sections":[{"title":"提交","finding_ids":["2"]},{"title":"开放","finding_ids":["1"]}]}
        """;

    [Fact]
    public void PlanKeepsStableFindingKeysTextSourcesAndExistingTopics()
    {
        var plan = Plan();

        Assert.Equal(new[] { "f000101", "f000102" }, plan.Items.Select(item => item.Key));
        Assert.Equal(new[] { "开放", "提交" }, plan.Items.Select(item => item.Topic));
        Assert.All(plan.Items, item => Assert.True(item.Editable));
        for (var index = 0; index < plan.Items.Count; index++)
        {
            var finding = plan.Draft.Findings[index];
            Assert.Equal(finding.Text, plan.Items[index].Text);
            Assert.Equal(finding.Sources.Select(source => (source.MessageId, source.Quote)),
                plan.Items[index].Sources.Select(source => (source.MessageId, (string?)source.Quote)));
        }
        Assert.Contains("\r\n", plan.Items[0].Text);
        Assert.EndsWith("  ", plan.Items[0].Text);
    }

    [Fact]
    public void EmptyRevisionKeepsEveryUntouchedFactVerbatimWhileExplicitPlacementsChooseOrder()
    {
        var plan = Plan();
        var nextId = 102;
        var result = FullReadFindings.ApplyEvidenceReview(plan, Reply(placements:
            [("f000102", "第一组"), ("f000101", "第二组")]), Evidence, ref nextId);

        Assert.Equal(102, nextId);
        Assert.Equal((0, 0, 0), (result.Added, result.Replaced, result.Excluded));
        Assert.Equal(new[] { "f000102", "f000101" }, result.Batch.Findings.Select(item => item.Id));
        Assert.Same(plan.Draft.Findings[1], result.Batch.Findings[0]);
        Assert.Same(plan.Draft.Findings[0], result.Batch.Findings[1]);
        Assert.Equal(new[] { "第一组", "第二组" }, result.Batch.Sections.Select(section => section.Title));
        Assert.Equal(new[] { "f000102", "f000101" }, result.Batch.Sections.SelectMany(section => section.FindingIds));
    }

    [Fact]
    public void ReplacementRetainsItsKeyAdditionAllocatesOnceAndPlacementDoesNotSortByEitherKey()
    {
        var plan = Plan();
        var nextId = 102;
        var reply = Reply(changes:
        [
            Change("a9", "新增预约资格条件。", ("source-one", "仅预约成功者可参加。")),
            Change("f000102", "提交后保留回执。", ("source-two", "提交后保留回执。")),
            Change("a1", "新增开放时间。", ("source-one", "周五开放"))
        ], placements:
        [
            ("a1", "操作"), ("f000102", "操作"), ("a9", "条件"), ("f000101", "原通知")
        ]);

        var result = FullReadFindings.ApplyEvidenceReview(plan, reply, Evidence, ref nextId);

        Assert.Equal(104, nextId);
        Assert.Equal((2, 1, 0), (result.Added, result.Replaced, result.Excluded));
        Assert.Equal(new[] { "f000104", "f000102", "f000103", "f000101" }, result.Batch.Findings.Select(item => item.Id));
        Assert.Equal("提交后保留回执。", result.Batch.Findings[1].Text);
        Assert.Equal(new FullReadFindingSource("source-two", "提交后保留回执。"), Assert.Single(result.Batch.Findings[1].Sources));
        Assert.Same(plan.Draft.Findings[0], result.Batch.Findings[3]);
        Assert.Equal(new[] { "f000104", "f000102" }, result.Batch.Sections[0].FindingIds);
        Assert.Equal("提交时间及回执要求：周六 18:00 截止，提交后保留回执。", plan.Draft.Findings[1].Text);
    }

    [Theory]
    [InlineData("unsupported")]
    [InlineData("outside_question")]
    public void ExclusionRequiresOneOfTheExplicitClosedReasons(string reason)
    {
        var plan = Plan();
        var nextId = 102;
        var result = FullReadFindings.ApplyEvidenceReview(plan,
            Reply(excluded: [("f000102", reason)], placements: [("f000101", "保留")]), Evidence, ref nextId);

        Assert.Equal(102, nextId);
        Assert.Equal((0, 0, 1), (result.Added, result.Replaced, result.Excluded));
        Assert.Same(plan.Draft.Findings[0], Assert.Single(result.Batch.Findings));
    }

    [Fact]
    public void RemovingAllFindingsRequiresAnExplicitValidExclusionForEachOriginal()
    {
        var plan = Plan();
        var nextId = 102;
        var result = FullReadFindings.ApplyEvidenceReview(plan,
            Reply(excluded: [("f000101", "unsupported"), ("f000102", "outside_question")], placements: []), Evidence, ref nextId);

        Assert.Empty(result.Batch.Findings);
        Assert.Empty(result.Batch.Sections);
        Assert.Equal(2, result.Excluded);
        Assert.Equal(102, nextId);
        AssertRejected(plan, Reply(placements: []));
        AssertRejected(plan, Reply(excluded: [("f000101", "unsupported")], placements: []));
    }

    [Theory]
    [InlineData("redundant")]
    [InlineData("shorten")]
    [InlineData("outside-question")]
    [InlineData("Unsupported")]
    [InlineData(" unsupported")]
    [InlineData("")]
    public void UnrecognizedExclusionReasonsCannotSilentlyRemoveAValidOriginal(string reason) =>
        AssertRejected(Plan(), Reply(excluded: [("f000102", reason)], placements: [("f000101", "保留")]));

    [Theory]
    [InlineData("f999999")]
    [InlineData("1")]
    [InlineData("a0")]
    [InlineData("a01")]
    [InlineData("a-1")]
    [InlineData("A1")]
    [InlineData("a1000000")]
    [InlineData("a1 ")]
    public void UnknownOriginalKeysAndMalformedAdditionKeysAreRejected(string key) =>
        AssertRejected(Plan(), Reply(changes: [Change(key, "新增事实", ("source-one", "周五开放"))]));

    [Theory]
    [InlineData("duplicate-change")]
    [InlineData("duplicate-addition")]
    [InlineData("duplicate-exclusion")]
    [InlineData("changed-and-excluded")]
    [InlineData("unknown-exclusion")]
    [InlineData("addition-exclusion")]
    public void DuplicateConflictingAndUnknownRevisionKeysFailAtomically(string scenario)
    {
        var originalChange = Change("f000101", "更新开放事实", ("source-one", "周五开放"));
        var addition = Change("a1", "新增事实", ("source-one", "仅预约成功者可参加。"));
        var reply = scenario switch
        {
            "duplicate-change" => Reply(changes: [originalChange, originalChange]),
            "duplicate-addition" => Reply(changes: [addition, addition]),
            "duplicate-exclusion" => Reply(excluded: [("f000102", "unsupported"), ("f000102", "outside_question")]),
            "changed-and-excluded" => Reply(changes: [originalChange], excluded: [("f000101", "unsupported")]),
            "unknown-exclusion" => Reply(excluded: [("f999999", "unsupported")]),
            "addition-exclusion" => Reply(changes: [addition], excluded: [("a1", "unsupported")]),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        AssertRejected(Plan(), reply);
    }

    [Theory]
    [InlineData("missing-original")]
    [InlineData("missing-addition")]
    [InlineData("duplicate-placement")]
    [InlineData("unknown-placement")]
    [InlineData("excluded-placement")]
    [InlineData("numeric-placement")]
    [InlineData("empty-topic")]
    [InlineData("control-topic")]
    public void EveryRemainingKeyNeedsExactlyOneValidPlacementIncludingNewAdditions(string scenario)
    {
        var change = Change("a1", "新增事实", ("source-one", "仅预约成功者可参加。"));
        var placements = new List<(string Key, string Topic)> { ("f000101", "开放"), ("f000102", "提交"), ("a1", "条件") };
        (string Key, string Reason)[] excluded = [];
        switch (scenario)
        {
            case "missing-original": placements.RemoveAt(0); break;
            case "missing-addition": placements.RemoveAt(2); break;
            case "duplicate-placement": placements[1] = placements[0]; break;
            case "unknown-placement": placements[1] = ("f999999", "提交"); break;
            case "excluded-placement": excluded = [("f000102", "unsupported")]; break;
            case "numeric-placement": placements[1] = ("2", "提交"); break;
            case "empty-topic": placements[0] = ("f000101", ""); break;
            case "control-topic": placements[0] = ("f000101", "开放\n条件"); break;
        }
        AssertRejected(Plan(), Reply(changes: [change], excluded: excluded, placements: placements.ToArray()));
    }

    [Theory]
    [InlineData("""{"findings":[],"exclude":[]}""")]
    [InlineData("""{"findings":[],"exclude":[],"placements":[],"extra":true}""")]
    [InlineData("""{"findings":[],"exclude":[],"placements":[],"placements":[]}""")]
    [InlineData("""{"findings":null,"exclude":[],"placements":[]}""")]
    [InlineData("""{"findings":[],"exclude":[],"placements":[{"key":"f000101","topic":"开放","extra":true}]}""")]
    public void MissingUnexpectedAndDuplicateFieldsAreNotAcceptedAsAReview(string json) => AssertRejected(Plan(), json);

    [Theory]
    [InlineData("source-one", "合成概括而不是连续原话", "quote 非该来源的连续原文")]
    [InlineData("source-two", "周五开放", "quote 非该来源的连续原文")]
    [InlineData("outside-scope", "周五开放", "未知 source")]
    [InlineData("[source-one]", "周五开放", "message_id 格式不符")]
    [InlineData("source-one", "", "quote 为空")]
    [InlineData("source-one", null, "未读媒体使用 quote:null")]
    public void ReplacementsAndAdditionsMustCiteActualContinuousTextFromTheNamedSource(string source, string? quote, string reason)
    {
        foreach (var key in new[] { "f000101", "a1" })
        {
            var placements = key == "a1"
                ? new[] { ("f000101", "开放"), ("f000102", "提交"), ("a1", "新增") }
                : null;
            var error = AssertRejected(Plan(), Reply(changes: [Change(key, "合成校订事实", (source, quote))], placements: placements),
                "full_read_invalid_findings");
            Assert.Contains(reason, error.Message);
        }
    }

    [Theory]
    [InlineData("""{"key":"f000101","text":"改写事实","sources":[]}""")]
    [InlineData("""{"key":"f000101","text":" ","sources":[{"message_id":"source-one","quote":"周五开放"}]}""")]
    [InlineData("""{"key":"f000101","text":"改写事实","sources":[{"message_id":"source-one"}]}""")]
    [InlineData("""{"key":"f000101","text":"改写事实","sources":[{"message_id":"source-one","quote":42}]}""")]
    [InlineData("""{"key":"f000101","text":"改写事实","sources":[{"message_id":"source-one","quote":"周五开放","extra":true}]}""")]
    [InlineData("""{"key":"f000101","text":"改写事实 [message_id:source-one]","sources":[{"message_id":"source-one","quote":"周五开放"}]}""")]
    public void RevisedFactsKeepTheOriginalStrictTextAndSourceSchema(string change)
    {
        var reply = $$"""
            {"findings":[{{change}}],"exclude":[],"placements":[{"key":"f000101","topic":"开放"},{"key":"f000102","topic":"提交"}]}
            """;
        AssertRejected(Plan(), reply, "full_read_invalid_findings");
    }

    [Fact]
    public void InvalidLaterSourceRejectsAllChangesAndDoesNotAllocateAnEarlierValidAddition()
    {
        var plan = Plan();
        var reply = Reply(changes:
        [
            Change("a1", "有效新增", ("source-one", "周五开放")),
            Change("f000102", "无效修改", ("source-two", "不在原文中"))
        ], placements: [("f000101", "开放"), ("a1", "开放"), ("f000102", "提交")]);

        AssertRejected(plan, reply, "full_read_invalid_findings");
        Assert.Equal(2, plan.Draft.Findings.Count);
        Assert.Equal("f000101", plan.Draft.Findings[0].Id);
    }

    [Fact]
    public void SplitOriginalTextSupportsEachActualFragmentWithoutJoiningQuotesAcrossFragments()
    {
        AiEvidence[] split =
        [
            new("split-source", "第一片段：装配前核对序列号。"),
            new("split-source", "第二片段：完成后记录校准值。")
        ];
        var nextId = 200;
        var draft = FullReadFindings.Parse("""
            {"findings":[{"text":"核对序列号。","sources":[{"message_id":"split-source","quote":"装配前核对序列号。"}]}]}
            """, split, NoMedia, ref nextId);
        var plan = FullReadFindings.PrepareEvidenceReview(draft, split);
        var result = FullReadFindings.ApplyEvidenceReview(plan,
            Reply(changes: [Change("a3", "完成后记录校准值。", ("split-source", "完成后记录校准值。"))],
                placements: [("a3", "记录"), ("f000201", "核对")]), split, ref nextId);

        Assert.Equal(new[] { "f000202", "f000201" }, result.Batch.Findings.Select(finding => finding.Id));
        Assert.Same(draft.Findings[0], result.Batch.Findings[1]);
        var numberBeforeRejection = nextId;
        var invalid = Reply(changes: [Change("a4", "拼接引用", ("split-source", "序列号。第二片段"))],
            placements: [("f000201", "核对"), ("a4", "错误")]);
        var error = Assert.Throws<LocalAiException>(() => FullReadFindings.ApplyEvidenceReview(plan, invalid, split, ref nextId));
        Assert.Equal("full_read_invalid_findings", error.Code);
        Assert.Equal(numberBeforeRejection, nextId);
    }

    [Fact]
    public void MediaAndMixedFindingsAreLockedAndTheirOriginalObjectsSurviveTopicChanges()
    {
        var plan = MediaPlan();
        Assert.Equal(new[] { false, false, true }, plan.Items.Select(item => item.Editable));
        Assert.Empty(plan.Items[0].Sources);
        Assert.Empty(plan.Items[1].Sources);
        Assert.Single(plan.Items[2].Sources);
        var nextId = 303;
        var result = FullReadFindings.ApplyEvidenceReview(plan, Reply(placements:
            [("f000303", "文字"), ("f000302", "混合"), ("f000301", "媒体")]), Evidence, ref nextId);

        Assert.Equal(303, nextId);
        Assert.Same(plan.Draft.Findings[1], result.Batch.Findings[1]);
        Assert.Same(plan.Draft.Findings[0], result.Batch.Findings[2]);
        Assert.Null(result.Batch.Findings[2].Sources[0].Quote);
    }

    [Theory]
    [InlineData("f000301", false)]
    [InlineData("f000301", true)]
    [InlineData("f000302", false)]
    [InlineData("f000302", true)]
    public void TextOnlyReviewCannotEditOrExcludeLockedMediaEvenWithAValidTextCitation(string key, bool exclude)
    {
        var plan = MediaPlan();
        var reply = exclude
            ? Reply(excluded: [(key, "unsupported")], placements: [("f000303", "文字")])
            : Reply(changes: [Change(key, "试图替换媒体", ("source-one", "周五开放"))],
                placements: [("f000301", "媒体"), ("f000302", "混合"), ("f000303", "文字")]);
        AssertRejected(plan, reply, nextId: 303);
    }

    [Theory]
    [InlineData("read-image", null, "未知 source")]
    [InlineData("read-image", "图片中的文字", "未知 source")]
    [InlineData("image-marker", null, "未读媒体使用 quote:null")]
    [InlineData("image-marker", "图片包含流程图", "quote 非该来源的连续原文")]
    public void RevisionsCannotIntroduceMediaOnlyCitationsOrInventAnUnreadImageQuotation(string source, string? quote, string reason)
    {
        var error = AssertRejected(MediaPlan(), Reply(changes:
            [Change("a1", "新增媒体解释", (source, quote))], placements:
            [("f000301", "媒体"), ("f000302", "混合"), ("f000303", "文字"), ("a1", "新增")]),
            "full_read_invalid_findings", 303);
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public void LiteralUnreadAttachmentMarkerCanBeReportedWithoutTreatingItAsDeliveredMedia()
    {
        var plan = Plan();
        var nextId = 102;
        var result = FullReadFindings.ApplyEvidenceReview(plan, Reply(changes:
            [Change("a1", "消息带有图片标记，正文未说明图片内容。", ("image-marker", "[图片]。正文未说明图片内容。"))],
            placements: [("f000101", "开放"), ("f000102", "提交"), ("a1", "附件状态")]), Evidence, ref nextId);

        var source = Assert.Single(result.Batch.Findings[^1].Sources);
        Assert.Equal("image-marker", source.MessageId);
        Assert.Equal("[图片]。正文未说明图片内容。", source.Quote);
        Assert.Equal(103, nextId);
    }

    [Fact]
    public void AdditionIdOverflowFailsWithoutReturningARevisionOrAdvancingTheCounter()
    {
        var plan = Plan();
        var nextId = int.MaxValue;
        var json = Reply(changes: [Change("a1", "新增事实", ("source-one", "周五开放"))],
            placements: [("f000101", "开放"), ("f000102", "提交"), ("a1", "新增")]);
        Assert.Throws<LocalAiException>(() => FullReadFindings.ApplyEvidenceReview(plan, json, Evidence, ref nextId));
        Assert.Equal(int.MaxValue, nextId);
    }

    private static FullReadEvidenceReviewPlan Plan()
    {
        var nextId = 100;
        var draft = FullReadFindings.Parse(Original, Evidence, NoMedia, ref nextId);
        return FullReadFindings.PrepareEvidenceReview(draft, Evidence);
    }

    private static FullReadEvidenceReviewPlan MediaPlan()
    {
        var nextId = 300;
        AiEvidence[] extractionEvidence = [.. Evidence, new("read-image", "[图片]")];
        var draft = FullReadFindings.Parse("""
            {"findings":[
              {"text":"已读图片中的合成事实。","sources":[{"message_id":"read-image","quote":null}]},
              {"text":"图文混合的合成事实。","sources":[{"message_id":"source-one","quote":"周五开放"},{"message_id":"read-image","quote":null}]},
              {"text":"仅文字的合成事实。","sources":[{"message_id":"source-two","quote":"提交后保留回执。"}]}]}
            """, extractionEvidence, new HashSet<string>(StringComparer.Ordinal) { "read-image" }, ref nextId);
        return FullReadFindings.PrepareEvidenceReview(draft, Evidence);
    }

    private static object Change(string key, string text, params (string Id, string? Quote)[] sources) =>
        new { key, text, sources = sources.Select(source => new { message_id = source.Id, quote = source.Quote }).ToArray() };

    private static string Reply(object[]? changes = null, (string Key, string Reason)[]? excluded = null,
        (string Key, string Topic)[]? placements = null) => JsonSerializer.Serialize(new
    {
        findings = changes ?? [],
        exclude = (excluded ?? []).Select(row => new { key = row.Key, reason = row.Reason }).ToArray(),
        placements = (placements ?? [("f000101", "开放"), ("f000102", "提交")])
            .Select(row => new { key = row.Key, topic = row.Topic }).ToArray()
    });

    private static LocalAiException AssertRejected(FullReadEvidenceReviewPlan plan, string json,
        string code = "full_read_invalid_evidence_review", int nextId = 102)
    {
        var before = nextId;
        var draft = plan.Draft.Findings.ToArray();
        var error = Assert.Throws<LocalAiException>(() => FullReadFindings.ApplyEvidenceReview(plan, json, Evidence, ref nextId));
        Assert.Equal(code, error.Code);
        Assert.Equal(before, nextId);
        Assert.Equal(draft.Length, plan.Draft.Findings.Count);
        for (var index = 0; index < draft.Length; index++) Assert.Same(draft[index], plan.Draft.Findings[index]);
        return error;
    }
}
