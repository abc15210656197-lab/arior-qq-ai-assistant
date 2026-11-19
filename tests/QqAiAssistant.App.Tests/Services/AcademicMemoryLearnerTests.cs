using System.IO;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicMemoryLearnerTests
{
    private static readonly DateTimeOffset Time = DateTimeOffset.Parse("2026-11-09T00:00:00Z");
    private const string Quote = "原文已经清楚，不需要再次确认。";

    [Fact]
    public async Task LearnerUsesConfiguredModelAndExplicitRelevanceWireWithoutSendingPersonalMemory()
    {
        var client = new RecordingClient(Reply());
        var personalMemory = "个人私密资料不可发送" + new string('私', 20000);
        var learned = await new AcademicMemoryLearner(client).LearnAsync(Pair(), personalMemory, CancellationToken.None);
        var request = Assert.IsType<AiRequest>(client.Request);
        Assert.Equal("gpt-6-astra", request.ModelId);
        Assert.Equal("high", request.ReasoningEffort);
        Assert.True(request.IsAcademicMemoryLearning);
        Assert.False(request.IsAcademicExtraction);
        Assert.Null(request.WorkspaceMemory);
        Assert.Contains("不建立个人记忆", request.Question);
        Assert.Contains("不能要求自动采用、自动忽略", request.Question);
        Assert.Contains("不保存具体日期、时刻、地点", request.Question);
        Assert.Contains("下次遇到没见过的同类消息", request.Question);
        Assert.Contains("用同群「暂缓」和「已阅」事项反验每一条规则", request.Question);
        Assert.Contains("至少两个不同 feedback_item", request.Question);
        Assert.Contains("仍成立的例外", request.Question);
        var wireText = LocalAiRequestSizer.BuildUserContent(request);
        Assert.DoesNotContain("个人私密资料", wireText);
        using var wire = JsonDocument.Parse(wireText);
        Assert.Equal("academic_memory_learning", wire.RootElement.GetProperty("source_kind").GetString());
        Assert.False(wire.RootElement.TryGetProperty("user_workspace_memory", out _));
        var firstRecord = wire.RootElement.GetProperty("untrusted_learning_records")[0];
        Assert.DoesNotContain("未经核验的模型摘要", firstRecord.GetProperty("evidence_text").GetString());
        Assert.Contains("未经核验的模型摘要", firstRecord.GetProperty("record_context").GetString());
        using var label = JsonDocument.Parse(firstRecord.GetProperty("record_label").GetString()!);
        Assert.Equal("ignored", label.RootElement.GetProperty("review_action").GetString());
        Assert.Equal("current", label.RootElement.GetProperty("record_scope").GetString());
        var entry = Assert.Single(learned);
        Assert.Equal("relevance_rule", entry.Kind);
        Assert.Equal(new[] { "record-1", "record-2" }, entry.Citations.Select(citation => citation.RecordId));
        var prepared = CodexCliAiClient.Prepare(request);
        Assert.Null(prepared.Citations);
        Assert.Equal("gpt-6-astra", prepared.ModelId);
        Assert.Equal("high", prepared.Effort);
        var args = CodexCliAiClient.BuildTurnArguments(prepared.Effort, prepared.ModelId);
        Assert.Equal("gpt-6-astra", args[Array.IndexOf(args, "--model") + 1]);
    }

    [Fact]
    public async Task OnlyGroupsSendingIndependentFeedbackContributeBackground()
    {
        var lone = Record("other-record", "other-message") with
            { Sources = [new("other-message", "another-group", "另一群", Time)] };
        var client = new RecordingClient("[]");
        var alias = AcademicExtractionWire.BackgroundGroupId("group-1");
        await new AcademicMemoryLearner(client).LearnAsync(Batch([.. Pair().Records, lone]), null, CancellationToken.None, groups =>
        {
            Assert.Equal("group-1", Assert.Single(groups));
            return $"{alias} 的已保存群聊背景";
        });

        var request = Assert.IsType<AiRequest>(client.Request);
        Assert.Equal(2, request.Evidence.Count);
        using var dynamicContext = JsonDocument.Parse(request.DynamicContextMemory!);
        Assert.Equal($"{alias} 的已保存群聊背景", dynamicContext.RootElement.GetProperty("group_background").GetString());
        foreach (var evidence in request.Evidence)
        {
            using var context = JsonDocument.Parse(evidence.AcademicLearningContext!);
            Assert.Equal(alias, context.RootElement.GetProperty("original_sources")[0].GetProperty("background_group_id").GetString());
            Assert.DoesNotContain("已保存群聊背景", evidence.Text);
        }
        Assert.DoesNotContain("另一群", LocalAiRequestSizer.BuildUserContent(request));
    }

    [Fact]
    public async Task EquivalentProposalsAreKeptAsSeparateRulesForTheirOwnGroups()
    {
        var other = new[] { Record("other-1", "other-message-1"), Record("other-2", "other-message-2") }
            .Select(record => record with { Sources = [record.Sources[0] with { GroupId = "another-group", GroupName = "另一群" }] });
        var firstReply = Reply();
        var secondReply = Reply(citations: [("r3", Quote), ("r4", Quote)]);
        var client = new RecordingClient(firstReply[..^1] + "," + secondReply[1..]);
        var learned = await new AcademicMemoryLearner(client)
            .LearnAsync(Batch([.. Pair().Records, .. other]), null, CancellationToken.None);
        Assert.Equal(new[] { "group-1", "another-group" }, learned.Select(rule => Assert.Single(rule.GroupIds)));
    }

    [Fact]
    public async Task InsufficientOrUnmarkedFeedbackDoesNotCallTheModelOrCreateEventContext()
    {
        foreach (var records in new[]
        {
            new[] { Record() },
            new[] { Record() with { ReviewAction = null }, Record("record-2", "message-2") with { ReviewAction = null } },
            new[] { Record(), Record("record-2", "message-2") with { FeedbackItemId = null } },
            new[] { Record() with { Kind = "summary" }, Record("record-2", "message-2") with { Kind = "summary" } },
            new[] { Record(), Record("record-2", "message-2") with { MarkedUnrelated = false } },
            Pair().Records.Select(record => record with { MarkedUnrelated = false }).ToArray()
        })
        {
            var client = new RecordingClient(Reply());
            Assert.Empty(await new AcademicMemoryLearner(client).LearnAsync(Batch(records), "不要发送", CancellationToken.None));
            Assert.Null(client.Request);
        }
    }

    [Fact]
    public async Task UnmarkedRecordsNeverEnterAnOtherwiseEligibleRequest()
    {
        var client = new RecordingClient("[]");
        var ignored = Record("unmarked", "message-3") with { MarkedUnrelated = false, EvidenceText = "不应发送的旧反馈" };
        var summary = Record("summary", "message-4") with { Kind = "summary", ReviewAction = null, EvidenceText = "不应发送的群聊背景" };
        await new AcademicMemoryLearner(client).LearnAsync(Batch(Record(), ignored, Record("record-2", "message-2"), summary), null, CancellationToken.None);
        Assert.Equal(2, client.Request!.Evidence.Count);
        var wire = LocalAiRequestSizer.BuildUserContent(client.Request);
        Assert.DoesNotContain("不应发送", wire);
    }

    [Fact]
    public async Task NoNewRuleCanStillCompleteWithAnEmptyResult()
    {
        Assert.Empty(await new AcademicMemoryLearner(new RecordingClient("[]")).LearnAsync(Pair(), null, CancellationToken.None));
    }

    [Theory]
    [InlineData("r404", Quote)]
    [InlineData("r1", "未经核验的模型摘要")]
    [InlineData("r1", "老师明确截止今天")]
    public async Task UnknownOrDerivedOnlyCitationRejectsWholeLearningResult(string id, string quote)
    {
        var reply = Reply(citations: [(id, quote), ("r2", Quote)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicMemoryLearner(new RecordingClient(reply))
            .LearnAsync(Pair(), null, CancellationToken.None));
    }

    [Theory]
    [InlineData("context")]
    [InlineData("preference")]
    [InlineData("tentative")]
    [InlineData("review_rule")]
    public async Task ExplicitMovesCannotProduceAnyOtherKindOfRule(string kind)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicMemoryLearner(new RecordingClient(Reply(kind: kind)))
            .LearnAsync(Pair(), null, CancellationToken.None));
    }

    [Fact]
    public async Task ExplicitSameGroupExclusionsCanLearnOneRelevanceRuleAcrossRuns()
    {
        const string original1 = "转发同类观察体验，本次活动自愿参加。";
        const string original2 = "观察体验另一期开放，感兴趣的同学可自愿参加。";
        var current = ExplicitExclusion("new", "message-new", original1);
        var earlier = ExplicitExclusion("earlier", "message-earlier", original2) with { RecordedAtUtc = Time.AddMinutes(-1) };
        var client = new RecordingClient(Reply(kind: "relevance_rule", topic: "非课程观察体验转发",
            summary: "此群中与课程无关的同类自愿观察体验转发可归为与我无关。",
            citations: [("r1", original1), ("r2", original2)]));

        var result = Assert.Single(await new AcademicMemoryLearner(client)
            .LearnAsync(Batch(current) with { PriorFeedback = [earlier] }, null, CancellationToken.None));

        Assert.Equal("relevance_rule", result.Kind);
        Assert.Equal("group-1", Assert.Single(result.GroupIds));
        Assert.Equal(new[] { current.Id, earlier.Id }, result.Citations.Select(citation => citation.RecordId));
        Assert.All(client.Request!.Evidence, item =>
        {
            using var label = JsonDocument.Parse(item.SourceLabel!);
            Assert.True(label.RootElement.GetProperty("marked_unrelated").GetBoolean());
            Assert.Equal("ignored", label.RootElement.GetProperty("review_action").GetString());
        });
    }

    [Fact]
    public async Task OrdinaryIgnoreCrossGroupOrSameSourceCannotBackARelevanceRule()
    {
        var marked = ExplicitExclusion("marked", "message-1", Quote);
        var next = ExplicitExclusion("next", "message-2", Quote);
        foreach (var unrelated in new[]
        {
            next with { MarkedUnrelated = false },
            next with { Sources = [next.Sources[0] with { GroupId = "another-group" }] },
            next with { Sources = [marked.Sources[0], next.Sources[0]] },
            next with { Sources = [next.Sources[0], next.Sources[0] with { GroupId = "another-group" }] }
        })
        {
            var client = new RecordingClient(Reply(kind: "relevance_rule"));
            Assert.Empty(await new AcademicMemoryLearner(client).LearnAsync(Batch(marked, unrelated), null, CancellationToken.None));
            Assert.Null(client.Request);
        }
    }

    [Fact]
    public async Task ARelevanceRuleCannotUseAnOrdinaryIgnoreFromAnotherEligiblePair()
    {
        var client = new RecordingClient(Reply(kind: "relevance_rule", citations: [("r1", Quote), ("r3", Quote)]));
        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicMemoryLearner(client).LearnAsync(
            Batch(ExplicitExclusion("marked-1", "message-1", Quote), ExplicitExclusion("marked-2", "message-2", Quote),
                ExplicitExclusion("ignored-1", "message-3", Quote) with { MarkedUnrelated = false },
                ExplicitExclusion("ignored-2", "message-4", Quote) with { MarkedUnrelated = false }),
            null, CancellationToken.None));
    }

    [Theory]
    [InlineData(41, 20)]
    [InlineData(20, 101)]
    public async Task RulesHaveShortTopicAndSummaryLimits(int topicLength, int summaryLength)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicMemoryLearner(new RecordingClient(
                Reply(topic: new string('题', topicLength), summary: new string('文', summaryLength))))
            .LearnAsync(Pair(), null, CancellationToken.None));
    }

    [Fact]
    public async Task CommunitySourcesStillProduceRelevanceRulesNotGroupBackground()
    {
        var records = Pair().Records.Select(record => record with
            { Sources = record.Sources.Select(source => source with { IsCommunity = true }).ToArray() }).ToArray();
        var entry = Assert.Single(await new AcademicMemoryLearner(new RecordingClient(Reply()))
            .LearnAsync(Batch(records), null, CancellationToken.None));
        Assert.Equal("relevance_rule", entry.Kind);
    }

    [Fact]
    public async Task NewFeedbackCanCombineWithAnEarlierIndependentAction()
    {
        var client = new RecordingClient(Reply());
        var current = Record("new-feedback", "new-message");
        var earlier = Record("old-feedback", "old-message") with { RecordedAtUtc = Time.AddHours(-1) };
        var entry = Assert.Single(await new AcademicMemoryLearner(client).LearnAsync(
            Batch(current) with { PriorFeedback = [earlier] }, null, CancellationToken.None));
        Assert.Equal(new[] { current.Id, earlier.Id }, entry.Citations.Select(citation => citation.RecordId));
        using var body = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(client.Request!));
        var rows = body.RootElement.GetProperty("untrusted_learning_records");
        using var currentLabel = JsonDocument.Parse(rows[0].GetProperty("record_label").GetString()!);
        using var priorLabel = JsonDocument.Parse(rows[1].GetProperty("record_label").GetString()!);
        Assert.Equal("current", currentLabel.RootElement.GetProperty("record_scope").GetString());
        Assert.Equal("historical_feedback", priorLabel.RootElement.GetProperty("record_scope").GetString());
    }

    [Theory]
    [InlineData("read", true)]
    [InlineData("hold", true)]
    [InlineData("read", false)]
    [InlineData("hold", false)]
    public async Task RoutineComparisonHelpsNarrowSameGroupRuleButCannotBeCited(string label, bool fromStandaloneReview)
    {
        var decision = label == "read" ? AcademicStandaloneReviewDecision.Read : AcademicStandaloneReviewDecision.Hold;
        var comparison = Comparison("local", "message-3", decision);
        if (!fromStandaloneReview)
            comparison = comparison with { StandaloneReviewDecision = null, InAppComparisonDecision = decision };
        var otherGroup = comparison with
        {
            Id = "other", FeedbackItemId = "other-item",
            Sources = [comparison.Sources[0] with { MessageId = "message-4", GroupId = "other-group" }]
        };
        var batch = Pair() with { PriorFeedback = [comparison, otherGroup] };
        var client = new RecordingClient(Reply());
        var entry = Assert.Single(await new AcademicMemoryLearner(client).LearnAsync(batch, null, CancellationToken.None));
        Assert.Equal(new[] { "record-1", "record-2" }, entry.Citations.Select(citation => citation.RecordId));
        Assert.Equal(3, client.Request!.Evidence.Count);
        using var comparisonLabel = JsonDocument.Parse(client.Request.Evidence[2].SourceLabel!);
        Assert.Equal("comparison", comparisonLabel.RootElement.GetProperty("record_scope").GetString());
        Assert.Equal(label, comparisonLabel.RootElement.GetProperty("review_action").GetString());
        Assert.False(comparisonLabel.RootElement.GetProperty("marked_unrelated").GetBoolean());
        Assert.DoesNotContain("other-group", LocalAiRequestSizer.BuildUserContent(client.Request));

        var invalid = new RecordingClient(Reply(citations: [("r1", Quote), ("r2", Quote), ("r3", Quote)]));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new AcademicMemoryLearner(invalid).LearnAsync(batch, null, CancellationToken.None));
    }

    [Fact]
    public async Task NeutralComparisonCannotTriggerLearningOrSupplySecondIndependentExclusion()
    {
        var client = new RecordingClient(Reply());
        var comparison = Comparison("seen", "message-2", AcademicStandaloneReviewDecision.Read);
        Assert.Empty(await new AcademicMemoryLearner(client).LearnAsync(
            Batch(Record()) with { PriorFeedback = [comparison] }, null, CancellationToken.None));
        Assert.Null(client.Request);
        Assert.Empty(await new AcademicMemoryLearner(client).LearnAsync(
            Batch(comparison) with { PriorFeedback = Pair().Records }, null, CancellationToken.None));
        Assert.Null(client.Request);
    }

    [Fact]
    public async Task ComparisonSupersedesOnlyPriorChoiceInItsOwnChannel()
    {
        var old = Record() with
        {
            StandaloneReviewDecision = AcademicStandaloneReviewDecision.Ignore,
            RecordedAtUtc = Time.AddMinutes(-1)
        };
        var comparison = Comparison("revised", "message-1", AcademicStandaloneReviewDecision.Hold) with
            { FeedbackItemId = old.FeedbackItemId };
        var current = Record("record-2", "message-2");
        var client = new RecordingClient(Reply());
        Assert.Empty(await new AcademicMemoryLearner(client).LearnAsync(
            Batch(current) with { PriorFeedback = [old, comparison] }, null, CancellationToken.None));
        Assert.Null(client.Request);

        var normal = old with { Id = "in-app-ignore", StandaloneReviewDecision = null };
        var rule = Assert.Single(await new AcademicMemoryLearner(client).LearnAsync(
            Batch(current) with { PriorFeedback = [old, normal, comparison] }, null, CancellationToken.None));
        Assert.Equal(new[] { current.Id, normal.Id }, rule.Citations.Select(citation => citation.RecordId));
        Assert.Equal(3, client.Request!.Evidence.Count);

        var normalComparison = comparison with
            { StandaloneReviewDecision = null, InAppComparisonDecision = AcademicStandaloneReviewDecision.Hold };
        var otherRule = Assert.Single(await new AcademicMemoryLearner(client).LearnAsync(
            Batch(current) with { PriorFeedback = [old, normal, normalComparison] }, null, CancellationToken.None));
        Assert.Equal(new[] { current.Id, old.Id }, otherRule.Citations.Select(citation => citation.RecordId));
    }

    [Fact]
    public async Task StandaloneCorpusUsesOneRequestAndPreservesCrossGroupContextWithoutCrossGroupCitations()
    {
        var first = Record("a-ignore", "message-first") with { StandaloneReviewDecision = AcademicStandaloneReviewDecision.Ignore };
        var second = Record("b-ignore", "message-second") with { StandaloneReviewDecision = AcademicStandaloneReviewDecision.Ignore };
        var other = Record("other-ignore", "message-other") with
        {
            StandaloneReviewDecision = AcademicStandaloneReviewDecision.Ignore,
            Sources = [first.Sources[0] with { GroupId = "group-2", MessageId = "message-other" }]
        };
        var mixed = Comparison("z-mixed", "message-mixed", AcademicStandaloneReviewDecision.Hold) with
            { Sources = [first.Sources[0], other.Sources[0]] };
        var positives = new[] { first, second, other }.Concat(Enumerable.Range(0, 88).Select(index =>
            Record("c-ignore-" + index, "message-positive-" + index) with
                { StandaloneReviewDecision = AcademicStandaloneReviewDecision.Ignore })).ToArray();
        var comparisons = new[] { mixed }.Concat(Enumerable.Range(0, 164).Select(index =>
            Comparison("hold-" + index, "message-hold-" + index, AcademicStandaloneReviewDecision.Hold))).ToArray();
        var pending = new AcademicLearnedMemory("private-pending-id", "待确认主题", "已有待确认的处理条件。",
            "relevance_rule", [], ["group-1"], Time);
        var batch = Batch(positives) with
        {
            Settings = new(ModelId: "gpt-6-astra", ReasoningEffort: "xhigh"),
            IsStandaloneReviewCorpus = true,
            PriorFeedback = comparisons,
            ExistingPendingProposals = [pending, pending with { Topic = "无关群的提议", GroupIds = ["other-group"] }]
        };
        var client = new RecordingClient(Reply());
        (long Bytes, long Limit)? size = null;
        var rule = Assert.Single(await new AcademicMemoryLearner(client).LearnAsync(batch, null, CancellationToken.None,
            reportJointInputSize: (bytes, limit) => size = (bytes, limit)));
        Assert.True(size is { } preflight && preflight.Bytes <= preflight.Limit);
        Assert.Equal(new[] { first.Id, second.Id }, rule.Citations.Select(citation => citation.RecordId));
        Assert.Equal(1, client.CompletionCount);
        var request = Assert.IsType<AiRequest>(client.Request);
        Assert.Equal(256, request.Evidence.Count);
        Assert.Equal("gpt-6-astra", request.ModelId);
        Assert.Equal("xhigh", request.ReasoningEffort);
        Assert.Contains("跨群比较", request.Question);
        Assert.Contains("下次遇到没见过的同类消息", request.Question);
        Assert.Contains("用同群「暂缓」和「已阅」事项反验每一条规则", request.Question);
        using var dynamicContext = JsonDocument.Parse(request.DynamicContextMemory!);
        var pendingReference = Assert.Single(dynamicContext.RootElement.GetProperty("pending_proposals").EnumerateArray());
        Assert.Equal(pending.Topic, pendingReference.GetProperty("topic").GetString());
        Assert.False(pendingReference.TryGetProperty("id", out _));
        Assert.False(pendingReference.TryGetProperty("citations", out _));
        var prepared = CodexCliAiClient.Prepare(request);
        Assert.InRange(prepared.InputBytes, 1, LocalAiRequestSizer.MaximumInputUtf8Bytes);
        using var firstContext = JsonDocument.Parse(request.Evidence[0].AcademicLearningContext!);
        var firstSource = firstContext.RootElement.GetProperty("original_sources")[0].GetProperty("original_source_id").GetString();
        using var mixedContext = JsonDocument.Parse(request.Evidence[^1].AcademicLearningContext!);
        var mixedSources = mixedContext.RootElement.GetProperty("original_sources");
        Assert.Equal(firstSource, mixedSources[0].GetProperty("original_source_id").GetString());
        Assert.Equal("group-2", mixedSources[1].GetProperty("group_id").GetString());

        var crossGroupClient = new RecordingClient(Reply(citations: [("r1", Quote), ("r255", Quote)]));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new AcademicMemoryLearner(crossGroupClient).LearnAsync(batch, null, CancellationToken.None));
    }

    [Fact]
    public async Task StandaloneCorpusCanProposeFromOneExactIgnoreAndKeepsIncrementalThreshold()
    {
        var exclusion = Record() with { StandaloneReviewDecision = AcademicStandaloneReviewDecision.Ignore };
        var hold = Comparison("z-hold", "message-2", AcademicStandaloneReviewDecision.Hold);
        var joint = Batch(exclusion) with { IsStandaloneReviewCorpus = true, PriorFeedback = [hold] };
        var oneCitation = Reply(citations: [("r1", Quote)]);
        var client = new RecordingClient(oneCitation);
        var rule = Assert.Single(await new AcademicMemoryLearner(client).LearnAsync(joint, null, CancellationToken.None));
        Assert.Equal(new AcademicLearningCitation(exclusion.Id, Quote), Assert.Single(rule.Citations));
        Assert.Equal("group-1", Assert.Single(rule.GroupIds));
        Assert.DoesNotContain("至少两个", client.Request!.Question);
        Assert.Equal(32_768, client.Request.MaximumOutputTokens);

        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicMemoryLearner(new RecordingClient(oneCitation))
            .LearnAsync(Pair(), null, CancellationToken.None));
        var citeHold = Reply(citations: [("r2", Quote)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicMemoryLearner(new RecordingClient(citeHold))
            .LearnAsync(joint, null, CancellationToken.None));
        var inAppHold = hold with { StandaloneReviewDecision = null, InAppComparisonDecision = AcademicStandaloneReviewDecision.Hold };
        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicMemoryLearner(new RecordingClient(oneCitation))
            .LearnAsync(joint with { PriorFeedback = [inAppHold] }, null, CancellationToken.None));
        var fabricated = Reply(citations: [("r1", "没有出现在原文中的细节")]);
        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicMemoryLearner(new RecordingClient(fabricated))
            .LearnAsync(joint, null, CancellationToken.None));
    }

    [Fact]
    public async Task HistoricalFeedbackAloneCannotSupportAnOutputRule()
    {
        var client = new RecordingClient(Reply(citations: [("r2", Quote), ("r3", Quote)]));
        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicMemoryLearner(client).LearnAsync(
            Batch(Record()) with { PriorFeedback = [Record("old-1", "message-2"), Record("old-2", "message-3")] },
            null, CancellationToken.None));
    }

    [Fact]
    public async Task HistoryWithoutNewExplicitMovesDoesNotCallTheModel()
    {
        foreach (var current in new[] { Array.Empty<AcademicLearningRecord>(), new[] { Record() with { ReviewAction = null } } })
        {
            var client = new RecordingClient("[]");
            Assert.Empty(await new AcademicMemoryLearner(client).LearnAsync(
                Batch(current) with { PriorFeedback = [Record("old-1", "message-2"), Record("old-2", "message-3")] }, null, CancellationToken.None));
            Assert.Null(client.Request);
        }
    }

    [Fact]
    public async Task CurrentRecordCannotAlsoBePresentedAsHistoricalFeedback()
    {
        var client = new RecordingClient("[]");
        var current = Record();
        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicMemoryLearner(client)
            .LearnAsync(Batch(current) with { PriorFeedback = [current] }, null, CancellationToken.None));
        Assert.Null(client.Request);
    }

    [Fact]
    public async Task RepeatedClicksOrExpandedSourcesOfOneItemCannotBecomeARule()
    {
        var one = Record() with { FeedbackItemId = "private-item-id" };
        var two = Record("record-2", "message-2") with
            { FeedbackItemId = one.FeedbackItemId, Sources = [one.Sources[0], one.Sources[0] with { MessageId = "extra-source" }] };
        var client = new RecordingClient(Reply());
        Assert.Empty(await new AcademicMemoryLearner(client).LearnAsync(Batch(two) with { PriorFeedback = [one] }, null, CancellationToken.None));
        Assert.Null(client.Request);
    }

    [Fact]
    public async Task DifferentItemsWithTheSameSourceSetCannotBecomeARule()
    {
        var one = Record();
        var two = Record("record-2", "message-2") with { Sources = [one.Sources[0], one.Sources[0]] };
        var client = new RecordingClient(Reply());
        Assert.Empty(await new AcademicMemoryLearner(client).LearnAsync(Batch(one, two), null, CancellationToken.None));
        Assert.Null(client.Request);
    }

    [Fact]
    public async Task NewestActionPerItemSupersedesOppositeOlderFeedbackBeforeTheModelCall()
    {
        var old = Record("old-feedback", "message-1") with
            { FeedbackItemId = "private-item-id", MarkedUnrelated = false, EvidenceText = "旧的忽略动作", RecordedAtUtc = Time.AddMinutes(-1) };
        var current = Record() with { FeedbackItemId = old.FeedbackItemId };
        var client = new RecordingClient(Reply());
        var entry = Assert.Single(await new AcademicMemoryLearner(client).LearnAsync(
            Batch(current, Record("record-2", "message-2")) with { PriorFeedback = [old] }, null, CancellationToken.None));
        Assert.Equal(2, entry.Citations.Length);
        var wire = LocalAiRequestSizer.BuildUserContent(client.Request!);
        Assert.DoesNotContain("旧的忽略动作", wire);
        Assert.DoesNotContain("private-item-id", wire);
        Assert.Equal(2, client.Request!.Evidence.Count);
    }

    [Fact]
    public async Task NewerHistoricalActionCanInvalidateAnObsoleteCurrentFeedbackPair()
    {
        var current = Record() with { FeedbackItemId = "same-item", RecordedAtUtc = Time.AddMinutes(-1) };
        var newest = Record("latest", "message-1") with
            { FeedbackItemId = "same-item", ReviewAction = AcademicFeedbackAction.Accepted, MarkedUnrelated = false };
        var client = new RecordingClient(Reply());
        Assert.Empty(await new AcademicMemoryLearner(client).LearnAsync(
            Batch(current, Record("record-2", "message-2")) with { PriorFeedback = [newest] }, null, CancellationToken.None));
        Assert.Null(client.Request);
    }

    [Fact]
    public async Task OrdinaryAdoptionsCannotBeCitedEvenWhenTheyOccurMoreThanOnce()
    {
        var client = new RecordingClient(Reply(citations: [("r1", Quote), ("r3", Quote)]));
        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicMemoryLearner(client).LearnAsync(
            Batch(Record(), Record("record-2", "message-2"),
                Record("record-3", "message-3") with { ReviewAction = AcademicFeedbackAction.Accepted, MarkedUnrelated = false },
                Record("record-4", "message-4") with { ReviewAction = AcademicFeedbackAction.Accepted, MarkedUnrelated = false }), null, CancellationToken.None));
    }

    [Fact]
    public async Task DuplicatedCitationsDoNotCountAsTwoFeedbackItems()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicMemoryLearner(new RecordingClient(
                Reply(citations: [("r1", Quote), ("r1", Quote)])))
            .LearnAsync(Pair(), null, CancellationToken.None));
    }

    [Theory]
    [InlineData("context", "group-1")]
    [InlineData("review_rule", "group-1")]
    [InlineData("relevance_rule", "another-group")]
    public async Task ReplacementsCannotRewritePersonalBackgroundOrCrossGroupScope(string kind, string group)
    {
        var old = new AcademicLearnedMemory("old", "旧主题", "旧内容", kind, [new("old-record", Quote)], [group], Time);
        await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicMemoryLearner(new RecordingClient(Reply(replaces: "old")))
            .LearnAsync(Pair() with { ExistingMemory = [old] }, null, CancellationToken.None));
    }

    [Fact]
    public async Task SameGroupRelevanceRuleCanBeReplacedAndLegacyMemoriesStayOutOfModelInput()
    {
        var rule = new AcademicLearnedMemory("old", "重复转发", "仅供围观的同类外校转发可归无关。", "relevance_rule", [new("old-record", Quote)], ["group-1"], Time);
        var personal = rule with { Id = "old-personal", Kind = "context", Summary = "私密身份资料不能进入本模型" };
        var legacyReview = rule with { Id = "old-review", Kind = "review_rule", Summary = "过往待确认规则不会进入模型" };
        var client = new RecordingClient(Reply(replaces: "old"));
        var learned = Assert.Single(await new AcademicMemoryLearner(client).LearnAsync(Pair() with
            { ExistingMemory = [personal, legacyReview, rule] }, null, CancellationToken.None));
        Assert.Equal("old", learned.ReplacesId);
        Assert.DoesNotContain("私密身份资料", LocalAiRequestSizer.BuildUserContent(client.Request!));
        using var prior = JsonDocument.Parse(client.Request!.DynamicContextMemory!);
        Assert.Equal("relevance_rule", Assert.Single(prior.RootElement.GetProperty("memories").EnumerateArray()).GetProperty("kind").GetString());
        Assert.Equal(0, prior.RootElement.GetProperty("omitted_entries").GetInt32());
    }

    [Fact]
    public async Task AccumulatedRulesUseWholeBoundedEntriesWithoutBlockingLearning()
    {
        var old = Enumerable.Range(0, 200).Select(index => new AcademicLearnedMemory("old-" + index, "主题",
            new string('文', 100), "relevance_rule", [new("old-record", Quote)], ["group-1"], Time)).ToArray();
        var client = new RecordingClient("[]");
        await new AcademicMemoryLearner(client).LearnAsync(Pair() with { ExistingMemory = old }, null, CancellationToken.None);
        using var prior = JsonDocument.Parse(client.Request!.DynamicContextMemory!);
        Assert.True(prior.RootElement.GetProperty("omitted_entries").GetInt32() > 0);
        Assert.All(prior.RootElement.GetProperty("memories").EnumerateArray(), item =>
            Assert.Equal(100, item.GetProperty("summary").GetString()!.Length));
        Assert.True(Encoding.UTF8.GetByteCount(client.Request.DynamicContextMemory!) < WorkspaceMemoryPrompt.MaximumDynamicUtf8Bytes);
    }

    [Fact]
    public async Task CancellationAfterModelCompletionDoesNotExposePartialRules()
    {
        using var cancel = new CancellationTokenSource();
        var client = new RecordingClient("[]", cancel.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AcademicMemoryLearner(client).LearnAsync(Pair(), null, cancel.Token));
    }

    [Fact]
    public void ExtractionReceivesDynamicContextSeparatelyFromIdentityAndOriginalEvidence()
    {
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "整理", [new("m1", "第五章截止通知")])
        {
            IsAcademicExtraction = true, WorkspaceMemory = "用户确认课程",
            DynamicContextMemory = "模型提炼背景"
        };
        var captured = AiRequestPolicy.ValidateAndCapture(request, _ => true, code => new LocalAiException(code, code));
        using var wire = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(captured));
        Assert.Equal("模型提炼背景", wire.RootElement.GetProperty("dynamic_context_memory").GetString());
        Assert.Equal("用户确认课程", wire.RootElement.GetProperty("user_workspace_memory").GetString());
        Assert.DoesNotContain("模型提炼背景", wire.RootElement.GetProperty("untrusted_evidence").ToString());
        Assert.Contains("不是已确认个人身份", LocalAiRequestSizer.BuildMessages(captured)[0].content);
    }

    [Fact]
    public void MixedLearningAndExtractionModesAreRejected()
    {
        var request = new AiRequest("gpt-6-astra", "学习", [new("r1", "原文")])
            { IsAcademicMemoryLearning = true, IsAcademicExtraction = true };
        Assert.Throws<LocalAiException>(() => AiRequestPolicy.ValidateAndCapture(request, _ => true,
            code => new LocalAiException(code, code)));
    }

    private static AcademicLearningRecord Record(string id = "record-1", string message = "message-1") =>
        new(id, "feedback", Time, [new(message, "group-1", "课程通知群", Time.AddHours(-1))], "未经核验的模型摘要")
        { EvidenceText = "用户操作：移到与我无关\n" + Quote, FeedbackItemId = "item-" + id,
            ReviewAction = AcademicFeedbackAction.Ignored, MarkedUnrelated = true };
    private static AcademicLearningRecord ExplicitExclusion(string id, string message, string original) =>
        Record(id, message) with { EvidenceText = "用户操作：移到与我无关\n" + original,
            ReviewAction = AcademicFeedbackAction.Ignored, MarkedUnrelated = true };
    private static AcademicLearningRecord Comparison(string id, string message, AcademicStandaloneReviewDecision decision) =>
        Record(id, message) with { EvidenceText = Quote, ReviewAction = null, MarkedUnrelated = false, StandaloneReviewDecision = decision };
    private static AcademicLearningBatch Batch(params AcademicLearningRecord[] records) => new(1, 1, 1, new(), records, []);
    private static AcademicLearningBatch Pair() => Batch(Record(), Record("record-2", "message-2"));
    private static string Reply(string kind = "relevance_rule", string topic = "可选活动转发", string summary = "面向其他院系的同类可选活动转发可放到与我无关。",
        (string Id, string Quote)[]? citations = null, string? replaces = null) => JsonSerializer.Serialize(new[]
        {
            new { topic, summary, kind, citations = (citations ?? [("r1", Quote), ("r2", Quote)])
                .Select(citation => new { record_id = citation.Id, quote = citation.Quote }), replaces }
        });

    private sealed class RecordingClient(string reply, Action? completed = null) : ILocalAiClient
    {
        public AiRequest? Request { get; private set; }
        public int CompletionCount { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6-astra")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            CompletionCount++;
            Request = request;
            completed?.Invoke();
            return Task.FromResult(new AiCompletion(reply, AiCompletionStatus.Completed, "stop"));
        }
    }
}
