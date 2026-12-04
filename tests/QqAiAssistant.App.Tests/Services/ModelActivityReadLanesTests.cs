using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ModelActivityReadLanesTests
{
    [Fact]
    public async Task Three_concurrent_readers_keep_their_slots_through_gaps_and_replacements()
    {
        var hub = new ModelActivityHub();
        using var run = hub.BeginReadRun();
        using var first = run.EnterLane();
        using var firstCall = BeginCall(hub);
        using var second = run.EnterLane();
        using var secondCall = BeginCall(hub);
        Assert.Empty(hub.GetSnapshot().ReadLanes);

        using var third = run.EnterLane();
        using (var ordinary = BeginCall(hub, FullReadResponseKind.None))
            Assert.Empty(hub.GetSnapshot().ReadLanes);

        await Task.Yield();
        using var thirdCall = BeginCall(hub);
        var original = hub.GetSnapshot().ReadLanes;
        Assert.Equal(new[] { 1, 2, 3 }, original.Select(lane => lane.Number));
        Assert.Equal(3, original.Select(lane => lane.CallId).Distinct().Count());
        Assert.All(original, lane => Assert.NotNull(lane.CallId));

        using (var otherRun = hub.BeginReadRun())
        {
            using var otherFirst = otherRun.EnterLane();
            using var otherFirstCall = BeginCall(hub);
            using var otherSecond = otherRun.EnterLane();
            using var otherSecondCall = BeginCall(hub);
            Assert.Equal(original, hub.GetSnapshot().ReadLanes);
            using var otherThird = otherRun.EnterLane();
            using var otherThirdCall = BeginCall(hub);
            var both = hub.GetSnapshot().ReadLanes;
            Assert.Equal(6, both.Select(lane => lane.NodeKey).Distinct().Count());
            Assert.Equal(original, both.Take(3));
        }
        Assert.Equal(original, hub.GetSnapshot().ReadLanes);

        firstCall.CompleteCancelled();
        secondCall.CompleteCancelled();
        thirdCall.CompleteCancelled();
        var suspended = hub.GetSnapshot();
        Assert.Empty(suspended.ActiveCalls);
        Assert.Equal(original.Select(lane => lane.NodeKey), suspended.ReadLanes.Select(lane => lane.NodeKey));
        Assert.All(suspended.ReadLanes, lane => Assert.Null(lane.CallId));

        Assert.NotNull(third);
        third.Dispose();
        using var replacement = run.EnterLane();
        using var replacementCall = BeginCall(hub, quoteRepair: true);
        var resumed = hub.GetSnapshot();
        Assert.Equal(original.Select(lane => lane.NodeKey), resumed.ReadLanes.Select(lane => lane.NodeKey));
        Assert.Null(resumed.ReadLanes[0].CallId);
        Assert.Null(resumed.ReadLanes[1].CallId);
        Assert.Equal(Assert.Single(resumed.ActiveCalls).CallId, resumed.ReadLanes[2].CallId);
        Assert.NotEqual(original[2].CallId, resumed.ReadLanes[2].CallId);

        replacementCall.CompleteCancelled();
        run.Dispose();
        using var arrangement = BeginCall(hub, FullReadResponseKind.Arrangement);
        var arranging = hub.GetSnapshot();
        Assert.Empty(arranging.ReadLanes);
        Assert.Equal(TokenAuditCallKind.ChatFullReadArrangement, Assert.Single(arranging.ActiveCalls).CallKind);
    }

    private static ModelActivityLease BeginCall(ModelActivityHub hub, FullReadResponseKind response = FullReadResponseKind.Findings,
        bool quoteRepair = false) =>
        hub.BeginCall(TokenAuditProvider.CodexCli, new AiRequest("gpt-6.1-terra", "测试", [])
            {
                FullReadResponse = response,
                QuoteRepairTargets = quoteRepair ? [new("q1", "m1", "原始材料", "需核对的引用")] : []
            },
            "gpt-6.1-terra", null, 100, 0, 0, null, false, true, CancellationToken.None, out _);
}
