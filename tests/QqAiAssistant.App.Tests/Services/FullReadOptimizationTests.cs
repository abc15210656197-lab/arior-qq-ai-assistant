using System.Globalization;
using System.Text;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadOptimizationTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-22T15:00:00Z", CultureInfo.InvariantCulture);

    [Fact]
    public void GroupedBackgroundBindingPackingRemainsUpperBoundAndPacks1703SkewedMessagesInOneBatch()
    {
        const string dynamicMemory = """
            {"user_group_note":[{"group_id":"bg_test","text":"测试群备注"}],"user_confirmed_clarifications":[{"text":"测试澄清"}]}
            """;
        var groups = new[] { "group-big", "group-small" };
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(groups, Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));

        var messages = new List<CanonicalMessage>(1703);
        for (var i = 0; i < 1538; i++)
            messages.Add(Message("group-big", $"snowluma_grp_1000000001_seq_{100000 + i}", $"今天实验提交说明第{i}条，请查收群公告。", Start.AddSeconds(i * 40)));
        for (var i = 0; i < 165; i++)
            messages.Add(Message("group-small", $"snowluma_grp_1000000002_seq_{200000 + i}", $"班会时间更新第{i}条，周五下午三点。", Start.AddSeconds(i * 300)));

        // Verify incremental PackingSizer with grouped background bindings is STILL a strict upper bound on actual wire bytes.
        var sampleEvidence = messages.Take(80).Concat(messages.Skip(1538).Take(40)).Select(ToEvidence).ToArray();
        var baseReq = new AiRequest(LocalAiDefaults.PreferredModelId, "总结一下", []) { DynamicContextMemory = dynamicMemory };
        long estimated = LocalAiRequestSizer.GetInputUtf8ByteUpperBound(baseReq) + CompactEvidenceTransport.HeaderReserveBytes;
        var sizer = new CompactEvidenceTransport.PackingSizer(includeBackgroundBindings: true);
        var accepted = new List<AiEvidence>();
        foreach (var item in sampleEvidence)
        {
            var measured = sizer.Measure(item);
            Assert.Equal(measured, sizer.Measure(item)); // pure / idempotent for binary search probes
            estimated += measured + (accepted.Count == 0 ? 0 : 1);
            accepted.Add(item);
            sizer.Accept(item);
            var actual = LocalAiRequestSizer.GetInputUtf8ByteUpperBound(baseReq with { Evidence = accepted.ToArray() });
            Assert.True(estimated >= actual, $"Under-estimated at {accepted.Count}: estimated={estimated}, actual={actual}");
        }

        // Verify all 1,703 messages pack into 1 single batch under BOTH 640 KiB byte budget and 1M Codex token budget.
        var bytePlanner = new FullReadPlanner(manager, new FullStore(messages), 640 * 1024, stableMaterialPacking: true);
        var bytePlan = bytePlanner.Build(active.Generation, "总结一下", dynamicContextMemory: dynamicMemory);
        Assert.Single(bytePlan.Batches);
        Assert.Equal(1703, bytePlan.Batches[0].MessageCount);

        var codexClient = new CodexCliAiClient();
        var tokenPlanner = bytePlanner.WithTokenBudget(codexClient, "gpt-6.1-terra", evidenceReview: false);
        var tokenPlan = tokenPlanner.Build(active.Generation, "总结一下", dynamicContextMemory: dynamicMemory);
        Assert.Single(tokenPlan.Batches);
        Assert.Equal(1703, tokenPlan.Batches[0].MessageCount);
    }

    [Fact]
    public void OneMillionCodexTokenBudgetPacksOverOneMegabyteUtf8InSingleBatchAndSplitsSafelyPastCeiling()
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group-1m"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));

        var codexClient = new CodexCliAiClient();
        Assert.Equal(RequestTokenEstimator.PlanningInputTokenBudget1M,
            codexClient.GetPlanningInputTokenBudget("gpt-6.1-terra", evidenceReview: false));
        Assert.Equal(RequestTokenEstimator.PlanningInputTokenBudget1MWithReview,
            codexClient.GetPlanningInputTokenBudget("gpt-6.1-terra", evidenceReview: true));
        Assert.Equal(RequestTokenEstimator.HardInputTokenLimit1M,
            codexClient.GetInputTokenLimit(new AiRequest("gpt-6.1-terra", "总结", [])));
        Assert.Equal(RequestTokenEstimator.PlanningInputTokenBudgetSmall,
            codexClient.GetPlanningInputTokenBudget("unknown-small-model", evidenceReview: false));

        // ~1.1 MiB UTF-8 of Chinese text (~360k Chinese chars -> ~470k estimated-upper tokens):
        // previously exceeded both 640 KiB and 900 KB byte caps, now fits cleanly in 1 batch inside 1M window.
        var mediumLarge = Enumerable.Range(0, 1200)
            .Select(i => Message("group-1m", $"m{i}", $"通知{i}：" + new string('课', 300), Start.AddSeconds(i * 30)))
            .ToArray();
        var planner = new FullReadPlanner(manager, new FullStore(mediumLarge), 640 * 1024, stableMaterialPacking: true)
            .WithTokenBudget(codexClient, "gpt-6.1-terra", evidenceReview: false);
        var singlePlan = planner.Build(active.Generation, "总结全部");
        Assert.Single(singlePlan.Batches);
        var singleReq = new AiRequest("gpt-6.1-terra", "总结全部", singlePlan.Batches[0].Evidence)
        {
            FullReadResponse = FullReadResponseKind.Findings
        };
        Assert.True(codexClient.GetInputTokenUpperBound(singleReq) <= codexClient.GetInputTokenLimit(singleReq));
        Assert.True(codexClient.GetInputUtf8ByteUpperBound(singleReq) <= codexClient.GetMaxWireUtf8Bytes("gpt-6.1-terra"));

        // ~2.2 MiB UTF-8 (~730k Chinese chars -> ~960k estimated-upper tokens): exceeds 780k token budget,
        // so it cleanly splits into 2 batches, each safely inside the 1M window.
        var overMillion = Enumerable.Range(0, 2400)
            .Select(i => Message("group-1m", $"b{i}", $"长通知{i}：" + new string('学', 300), Start.AddSeconds(i * 20)))
            .ToArray();
        var multiPlanner = new FullReadPlanner(manager, new FullStore(overMillion), 640 * 1024, stableMaterialPacking: true)
            .WithTokenBudget(codexClient, "gpt-6.1-terra", evidenceReview: false);
        var multiPlan = multiPlanner.Build(active.Generation, "总结全部");
        Assert.True(multiPlan.Batches.Count >= 2);
        Assert.Equal(overMillion.Length, multiPlan.Batches.Sum(b => b.MessageCount));
        foreach (var batch in multiPlan.Batches)
        {
            var req = new AiRequest("gpt-6.1-terra", "总结全部", batch.Evidence)
            {
                FullReadResponse = FullReadResponseKind.Findings
            };
            Assert.True(codexClient.GetInputTokenUpperBound(req) <= codexClient.GetInputTokenLimit(req));
        }
    }

    [Theory]
    [InlineData("Your input exceeds the context window of this model.", "input_too_large")]
    [InlineData("API error: context_length_exceeded", "input_too_large")]
    [InlineData("This model's maximum context length is 1000000 tokens.", "input_too_large")]
    public void CodexCliClassifiesContextWindowOverflowAsInputTooLargeForAutoSplit(string providerError, string expected) =>
        Assert.Equal(expected, CodexCliAiClient.ClassifyProviderError(providerError));

    [Fact]
    public void DeltaTailRefreshNarrowsFinishedPrefixAndFailsClosedOnGapsOrFailures()
    {
        var end = Start.AddHours(24);
        var now = end.AddSeconds(20);
        var scope = new QueryScope(["fresh", "stale-3h", "just-past-90s", "gapped", "failed"], Start, end);
        var timeline = new ArchiveCoverageTimeline("acct", Start, end, 1,
            [new("fresh", "刚同步"), new("stale-3h", "三小时前同步"), new("just-past-90s", "两分钟前同步"), new("gapped", "前段缺口"), new("failed", "有失败")],
            [],
            [
                // fresh: finished 25s ago -> 0-page reuse
                new("fresh", Start, end.AddSeconds(-15), ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None, now.AddSeconds(-25)),
                // stale-3h: finished 3h ago covering [Start, Start+21h] -> narrow refresh to Start+21h - 5m
                new("stale-3h", Start, Start.AddHours(21), ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None, now.AddHours(-3)),
                // just-past-90s: finished 120s ago covering full window -> narrow refresh to end - 5m (1 page!)
                new("just-past-90s", Start, end, ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None, now.AddSeconds(-120)),
                // gapped: missing [Start, Start+2h] -> cannot narrow
                new("gapped", Start.AddHours(2), end.AddSeconds(-10), ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None, now.AddSeconds(-15)),
                // failed: newer failure overlaps window -> fail-closed, cannot reuse or narrow
                new("failed", Start, Start.AddHours(20), ArchiveTimelineReceiptState.Finished, ArchiveTimelineReason.None, now.AddHours(-4)),
                new("failed", Start.AddHours(20), end, ArchiveTimelineReceiptState.Failed, ArchiveTimelineReason.SourceTimeout, now.AddMinutes(-10))
            ]);

        var plan = ArchiveRangeReadinessPlanner.PlanFreshQuestionRefresh(scope, now, timeline, realtimeReceivingWithoutGap: true);
        Assert.DoesNotContain("fresh", plan.ScopeKeysToRefresh);
        Assert.Equal(end.AddSeconds(-15), plan.ReusedCoveredEndUtc["fresh"]);

        Assert.Contains("stale-3h", plan.ScopeKeysToRefresh);
        Assert.Equal(Start.AddHours(21).AddMinutes(-5), plan.TailRefreshStartUtc["stale-3h"]);

        Assert.Contains("just-past-90s", plan.ScopeKeysToRefresh);
        Assert.Equal(end.AddMinutes(-5), plan.TailRefreshStartUtc["just-past-90s"]);

        Assert.Contains("gapped", plan.ScopeKeysToRefresh);
        Assert.False(plan.TailRefreshStartUtc.ContainsKey("gapped"));

        Assert.Contains("failed", plan.ScopeKeysToRefresh);
        Assert.False(plan.TailRefreshStartUtc.ContainsKey("failed"));
    }

    [Theory]
    [InlineData(false, "gpt-6.1-terra", "medium", "low")]
    [InlineData(false, "gpt-6.1-terra", "high", "low")]
    [InlineData(false, "gpt-6.1-terra", "xhigh", "low")]
    [InlineData(false, "gpt-6.1-terra", "low", "low")]
    [InlineData(false, "gpt-6-sol", "none", "none")]
    [InlineData(false, "gpt-6-sol", "medium", "low")]
    [InlineData(true, "qwen3.8-max", "none", "none")]
    [InlineData(true, "qwen3.8-max", "medium", "low")]
    public void ChatRoutingEffortClampsHeavyReasoningToLowWhilePreservingNone(bool isQwen, string model, string requested, string expected) =>
        Assert.Equal(expected, ReasoningEffortPolicy.ChatRoutingEffort(isQwen, model, requested));

    private static CanonicalMessage Message(string group, string id, string text, DateTimeOffset at) =>
        new(MessageIdentity.CreateStableNative(group, id), group, "测试群-" + group, "sender-1", "同学A",
            at, at, at, [new MessageElement(0, MessageElementKind.Text, text)]);

    private static AiEvidence ToEvidence(CanonicalMessage msg) =>
        new(msg.MessageId, msg.VisibleText,
            new MessageSearchHit(msg.MessageId, msg.GroupId, msg.GroupDisplayName, msg.SenderDisplayName,
                msg.ServerTimestampUtc, msg.VisibleText).Citation,
            AiSourceMetadataFactory.Create(msg));

    private sealed class FullStore(IReadOnlyList<CanonicalMessage> messages) : IFullScopeMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default) => messages;
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException();
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException();
    }
}
