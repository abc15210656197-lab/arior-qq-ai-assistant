using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadOverlapTests
{
    [Fact]
    public void FindingsNeedResponsibilityQuoteAndCanCarrySupplementalContext()
    {
        AiEvidence[] evidence =
        [
            new("earlier", "最初通知周二") { IsReadOnlyOverlapContext = true },
            new("current", "更正为周五") { ReadOnlyOverlapPrefix = "上一片末尾" }
        ];
        const string contextOnly = """{"findings":[{"text":"原来周二","sources":[{"message_id":"earlier","quote":"最初通知周二"}]}]}""";
        const string sliceTailOnly = """{"findings":[{"text":"只提到上一片","sources":[{"message_id":"current","quote":"上一片末尾"}]}]}""";
        const string mixed = """
            {"findings":[{"text":"由周二更正为周五","sources":[
                {"message_id":"earlier","quote":"最初通知周二"},
                {"message_id":"current","quote":"上一片末尾"},
                {"message_id":"current","quote":"更正为周五"}
            ]}]}
            """;
        var nextId = 0;
        Assert.Throws<LocalAiException>(() => FullReadFindings.Parse(contextOnly, evidence, new HashSet<string>(), ref nextId));
        Assert.Throws<LocalAiException>(() => FullReadFindings.Parse(sliceTailOnly, evidence, new HashSet<string>(), ref nextId));
        Assert.Equal(0, nextId);

        var finding = Assert.Single(FullReadFindings.Parse(mixed, evidence, new HashSet<string>(), ref nextId).Findings);
        Assert.Equal(new[] { "最初通知周二", "上一片末尾", "更正为周五" }, finding.Sources.Select(source => source.Quote));
        Assert.Equal(1, nextId);
    }

    [Fact]
    public void EvenTheFirstBatchCannotPublishAFindingWithoutItsOwnSource()
    {
        AiEvidence[] evidence = [new("current", "本批消息")];
        var readMedia = new HashSet<string>(StringComparer.Ordinal) { "other-batch" };
        const string missing = """{"findings":[{"text":"缺少来源","sources":[]}]}""";
        const string wrongBatch = """
            {"findings":[{"text":"只引用另一批已读画面","sources":[{"message_id":"other-batch","quote":null}]}]}
            """;
        var nextId = 0;
        Assert.Throws<LocalAiException>(() => FullReadFindings.Parse(missing, evidence, readMedia, ref nextId));
        Assert.Throws<LocalAiException>(() => FullReadFindings.Parse(wrongBatch, evidence, readMedia, ref nextId));
        Assert.Empty(FullReadFindings.Parse("""{"findings":[]}""", evidence, readMedia, ref nextId).Findings);
        Assert.Equal(0, nextId);
    }

    [Fact]
    public void DynamicSplitCarriesPriorAndSameGroupLeftContextWithinBudget()
    {
        var oldTarget = GroupMessage("old", "最初通知周二", "same", minute: 1);
        var left = GroupMessage("left", "支撑本段发现", "same", minute: 2);
        var right = GroupMessage("right", "更正为周五", "same", minute: 3) with { ReplyToMessageIds = ["old"] };
        var other = GroupMessage("other", "另一群", "other", minute: 5);
        var context = oldTarget with { IsReadOnlyOverlapContext = true };
        var parts = FullReadPlanner.SplitEvidence([context, left, right], items => items.Count <= 3);

        Assert.Equal(new[] { "old", "left" }, parts.Left.Select(item => item.MessageId));
        Assert.Equal(new[] { "old", "left", "right" }, parts.Right.Select(item => item.MessageId));
        Assert.Equal("right", Assert.Single(parts.Right, item => !item.IsReadOnlyOverlapContext).MessageId);
        var tight = FullReadPlanner.SplitEvidence([context, left, right], items => items.Count <= 2);
        Assert.Equal(new[] { "old", "right" }, tight.Right.Select(item => item.MessageId));

        var unrelated = FullReadPlanner.SplitEvidence([left, other], _ => true);
        Assert.Equal(other, Assert.Single(unrelated.Right));
    }

    [Fact]
    public void DynamicSplitPreservesMediaAnchorAsReadOnlyAndLongTextRemainsVerbatim()
    {
        var origin = GroupMessage("origin", "原文是附件的说明", "same", minute: 1);
        var media = GroupMessage("visual", "图片正文以画面提供", "same", minute: 1) with { FullReadAnchorMessageId = origin.MessageId };
        var splitMedia = FullReadPlanner.SplitEvidence([origin, media], _ => true);
        Assert.Equal(origin, Assert.Single(splitMedia.Left));
        Assert.Equal(media, Assert.Single(splitMedia.Right, item => !item.IsReadOnlyOverlapContext));
        var overlap = Assert.Single(splitMedia.Right, item => item.IsReadOnlyOverlapContext);
        Assert.Equal(origin.MessageId, overlap.MessageId);
        Assert.Equal(origin.Text, overlap.Text);

        var originalText = new string('甲', 600) + "😀" + new string('乙', 600);
        var longText = GroupMessage("long", originalText, "same", minute: 2) with { ReplyToMessageIds = [origin.MessageId] };
        var parts = FullReadPlanner.SplitSingleTextEvidence([overlap, longText], _ => true);
        Assert.NotNull(parts);
        var left = Assert.Single(parts.Value.Left, item => !item.IsReadOnlyOverlapContext);
        var right = Assert.Single(parts.Value.Right, item => !item.IsReadOnlyOverlapContext);
        Assert.Equal(originalText, left.Text + right.Text);
        Assert.False(char.IsHighSurrogate(left.Text[^1]));
        Assert.False(char.IsLowSurrogate(right.Text[0]));
        Assert.Equal(longText.ReplyToMessageIds, right.ReplyToMessageIds);
        Assert.Contains(parts.Value.Right, item => item.IsReadOnlyOverlapContext && item.MessageId == origin.MessageId);
        Assert.EndsWith(right.ReadOnlyOverlapPrefix!, left.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void DynamicSplitKeepsIncomingContextWithTheConversationItDescribes()
    {
        var contextA = GroupMessage("a0", "甲群上批原文", "group-a", minute: 1) with { IsReadOnlyOverlapContext = true };
        var contextB = GroupMessage("b0", "乙群上批原文", "group-b", minute: 1) with { IsReadOnlyOverlapContext = true };
        var ownA = GroupMessage("a1", "甲群正文", "group-a", minute: 2);
        var ownB = GroupMessage("b1", "乙群更正", "group-b", minute: 2) with { ReplyToMessageIds = [contextB.MessageId] };

        var parts = FullReadPlanner.SplitEvidence([contextA, contextB, ownA, ownB], _ => true);

        Assert.Equal(new[] { contextA, ownA }, parts.Left);
        Assert.Equal(new[] { contextB, ownB }, parts.Right);
    }

    [Fact]
    public void WireUsesOneAliasForSliceAndMarksPriorRowsAndReplyLinks()
    {
        AiEvidence[] evidence =
        [
            new("earlier", "今天通知") { IsReadOnlyOverlapContext = true },
            new("current", "更正内容")
            {
                ReadOnlyOverlapPrefix = "上一片有 q1a2b_1",
                ReplyToMessageIds = ["earlier"]
            }
        ];
        var question = FullReadPrompt.ExtractionQuestion("", "总结", 2, 2, default);
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, question, evidence)
            { FullReadResponse = FullReadResponseKind.Findings };
        var attempts = 0;
        var citations = CitationAliasTransport.Create(request, () => attempts++ == 0 ? "1a2b" : "2a3b");
        using var material = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(citations.WireRequest));

        var earlierAlias = citations.WireSourceId("earlier");
        var currentAlias = citations.WireSourceId("current");
        Assert.Equal("q2a3b_1", earlierAlias);
        var root = material.RootElement;
        var overlap = root.GetProperty("read_only_overlap");
        Assert.Equal(earlierAlias, Assert.Single(overlap.GetProperty("message_ids").EnumerateArray()).GetString());
        var slice = Assert.Single(overlap.GetProperty("slice_tails").EnumerateArray());
        Assert.Equal(currentAlias, slice.GetProperty("message_id").GetString());
        Assert.Equal("上一片有 q1a2b_1", slice.GetProperty("text").GetString());
        var quoteReply = Assert.Single(root.GetProperty("reply_links").EnumerateArray());
        Assert.Equal(currentAlias, quoteReply.GetProperty("message_id").GetString());
        Assert.Equal(earlierAlias, Assert.Single(quoteReply.GetProperty("reply_to_message_ids").EnumerateArray()).GetString());
        var currentRow = Assert.Single(root.GetProperty("untrusted_evidence").EnumerateArray(),
            row => row.GetProperty("message_id").GetString() == currentAlias);
        Assert.Equal("更正内容", currentRow.GetProperty("text").GetString());

        var reply = $$"""
            {"findings":[{"text":"这条是更正","sources":[
              {"message_id":"{{earlierAlias}}","quote":"今天通知"},
              {"message_id":"{{currentAlias}}","quote":"上一片有 q1a2b_1"},
              {"message_id":"{{currentAlias}}","quote":"更正内容"}
            ]}]}
            """;
        var restored = citations.Restore(new AiCompletion(reply, AiCompletionStatus.Completed, "stop"));
        var nextId = 0;
        var finding = Assert.Single(FullReadFindings.Parse(restored.Answer, evidence, new HashSet<string>(), ref nextId).Findings);
        Assert.Equal(new[] { "earlier", "current", "current" }, finding.Sources.Select(source => source.MessageId));
        Assert.Equal("上一片有 q1a2b_1", finding.Sources[1].Quote);

        var codex = CodexCliAiClient.Prepare(request);
        Assert.Contains("\"read_only_overlap\"", codex.Prompt, StringComparison.Ordinal);
        Assert.Contains("上一片有 q1a2b_1", codex.Prompt, StringComparison.Ordinal);
        Assert.Contains("\"reply_links\"", codex.Prompt, StringComparison.Ordinal);
        Assert.Contains("每项 sources 至少包含一条本批责任区来源", codex.Prompt, StringComparison.Ordinal);
        Assert.Contains("""{"findings":[],"sections":[]}""", codex.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void AppendReuseRequiresTheSameSliceAndReadOnlyMarkers()
    {
        var earlier = new AiEvidence("earlier", "旧消息") { IsReadOnlyOverlapContext = true };
        var current = new AiEvidence("current", "本片正文") { ReadOnlyOverlapPrefix = "上一片末尾" };
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "第一次", [earlier, current])
            { FullReadResponse = FullReadResponseKind.Findings };
        var alias = CitationAliasTransport.Create(request, () => "1a2b");
        Assert.NotNull(alias.TryReuseForContinuation(request with { Question = "追问" }));
        Assert.Null(alias.TryReuseForContinuation(request with { Evidence = [earlier, current with { ReadOnlyOverlapPrefix = "另一片末尾" }] }));
        Assert.Null(alias.TryReuseForContinuation(request with { Evidence = [earlier with { IsReadOnlyOverlapContext = false }, current] }));
    }

    private static AiEvidence GroupMessage(string id, string text, string group, int minute) =>
        new(id, text, Metadata: new(group, "合成同学",
            DateTimeOffset.UnixEpoch.AddMinutes(minute), []) { GroupId = group });
}
