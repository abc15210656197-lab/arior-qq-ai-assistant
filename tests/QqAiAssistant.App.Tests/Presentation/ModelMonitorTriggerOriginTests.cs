using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelMonitorTriggerOriginTests
{
    [Fact]
    public async Task ConcurrentWorkflowTriggersStayWithTheirCallsAndSurviveCompletion()
    {
        var hub = new ModelActivityHub();
        var memoryReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var academicReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var memory = StartAsync(ModelPlanetKind.Memory, "模型监控拖动触发", new AiRequest("gpt-6.1-terra", "群聊记忆", [])
        {
            IsAcademicMemoryLearning = true,
            IsAcademicGroupBackground = true
        }, memoryReady, academicReady.Task);
        var academic = StartAsync(ModelPlanetKind.Academic, "新消息静默封批", new AiRequest("gpt-6.1-terra", "学业通知", [])
        {
            IsAcademicExtraction = true
        }, academicReady, memoryReady.Task);

        await Task.WhenAll(memory, academic);
        Assert.Null(ModelActivityHub.CurrentTriggerReason(ModelPlanetKind.Memory));
        Assert.Null(ModelActivityHub.CurrentTriggerReason(ModelPlanetKind.Academic));
        Assert.Contains(hub.GetSnapshot().RecentCalls,
            call => call.Planet == ModelPlanetKind.Memory && call.TriggerReason == "模型监控拖动触发");
        Assert.Contains(hub.GetSnapshot().RecentCalls,
            call => call.Planet == ModelPlanetKind.Academic && call.TriggerReason == "新消息静默封批");

        async Task StartAsync(ModelPlanetKind planet, string reason, AiRequest request, TaskCompletionSource ready, Task otherReady)
        {
            using var trigger = ModelActivityHub.PushTriggerReason(planet, reason);
            using var call = hub.BeginCall(TokenAuditProvider.CodexCli, request, request.ModelId, null,
                1024, 1024, 256, null, false, true, CancellationToken.None, out _);
            ready.SetResult();
            await otherReady;

            // The second workflow started while this scope and call were still active.
            Assert.Equal(reason, ModelActivityHub.CurrentTriggerReason(planet));
            Assert.Equal(reason, hub.GetSnapshot().ActiveCalls.Single(active => active.CallId == call.CallId).TriggerReason);
            call.CompleteCancelled();
        }
    }

    [Fact]
    public void DifferentPlanetDoesNotInheritTriggerAndNestedScopeRestoresPriorSource()
    {
        using var upstream = ModelActivityHub.PushTriggerReason(ModelPlanetKind.Chat, "主对话 · 发送问题");
        var hub = new ModelActivityHub();
        var request = new AiRequest("gpt-6.1-terra", "学业通知", []) { IsAcademicExtraction = true };
        using var call = hub.BeginCall(TokenAuditProvider.CodexCli, request, request.ModelId, null,
            1024, 1024, 256, null, false, true, CancellationToken.None, out _);
        Assert.Null(Assert.Single(hub.GetSnapshot().ActiveCalls).TriggerReason);

        using (ModelActivityHub.PushTriggerReason(ModelPlanetKind.Academic, "定时周期触发"))
        {
            Assert.Equal("定时周期触发", ModelActivityHub.CurrentTriggerReason(ModelPlanetKind.Academic));
            Assert.Null(ModelActivityHub.CurrentTriggerReason(ModelPlanetKind.Chat));
        }

        Assert.Equal("主对话 · 发送问题", ModelActivityHub.CurrentTriggerReason(ModelPlanetKind.Chat));
    }
}
