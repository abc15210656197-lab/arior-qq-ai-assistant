using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicWorkspaceMemoryTests
{
    [Fact]
    public async Task AcademicFeedbackIsSentApartFromAuthoredMemoryAndEvidence()
    {
        const string memory = "# 已确认课程\n线性代数 2 班";
        const string feedback = "历史处理示例：采用某一次作业";
        var client = new CapturingClient();
        var extractor = new AcademicNoticeExtractor(client);
        var notice = new AcademicNotice(new AcademicSource("notice", "group", "通知群", DateTimeOffset.UnixEpoch), "请提交本周作业");
        await extractor.ExtractAsync([notice], workspaceMemory: memory, workspaceFeedback: feedback);

        var request = Assert.IsType<AiRequest>(client.Request);
        var captured = AiRequestPolicy.ValidateAndCapture(request, _ => true, code => new LocalAiException(code, code));
        using var content = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(captured));
        Assert.Equal(memory, content.RootElement.GetProperty("user_workspace_memory").GetString());
        Assert.Equal(feedback, content.RootElement.GetProperty("user_workspace_feedback").GetString());
        var evidence = Assert.Single(content.RootElement.GetProperty("untrusted_evidence").EnumerateArray());
        Assert.Equal("请提交本周作业", evidence.GetProperty("text").GetString());
        Assert.Equal("m1", evidence.GetProperty("message_id").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SummarySettingsReachBothExtractorsAndCodexWithoutTurningLearnedMemoryIntoEvidence(bool community)
    {
        const string confirmed = "# 已确认资料\nBrad：线性代数2班。";
        const string feedback = "用户此前忽略了一个已过期提醒，未否定整门课程。";
        const string learned = "派生背景：第五章讨论可能与悦读问卷有关，需以原文核实。";
        var settings = new AcademicLearningSettings { SummaryModelId = "gpt-6.1-sol", SummaryReasoningEffort = "high" };
        var client = new PreparingClient(community);
        var extractor = new AcademicNoticeExtractor(client);
        var notice = new AcademicNotice(new AcademicSource("private-notice", "private-group", "学业群",
            DateTimeOffset.Parse("2026-11-09T01:00:00Z"), IsCommunity: community), "请在明天提交本周作业。");
        var result = community
            ? await extractor.ExtractCommunityAsync([notice], workspaceMemory: confirmed, workspaceFeedback: feedback,
                dynamicContextMemory: learned, modelId: settings.SummaryModelId, reasoningEffort: settings.SummaryReasoningEffort)
            : await extractor.ExtractAsync([notice], workspaceMemory: confirmed, workspaceFeedback: feedback,
                dynamicContextMemory: learned, modelId: settings.SummaryModelId, reasoningEffort: settings.SummaryReasoningEffort);

        Assert.Empty(result["private-notice"]);
        var request = Assert.IsType<AiRequest>(client.Request);
        Assert.Equal(community, request.IsAcademicCommunityExtraction);
        Assert.Equal(confirmed, request.WorkspaceMemory);
        Assert.Equal(learned, request.DynamicContextMemory);
        Assert.Equal(settings.SummaryModelId, request.ModelId);
        Assert.Equal(settings.SummaryReasoningEffort, request.ReasoningEffort);
        var prepared = Assert.IsType<CodexCliAiClient.PreparedTurn>(client.Prepared);
        Assert.Null(prepared.Citations);
        var arguments = CodexCliAiClient.BuildTurnArguments(prepared.Effort, prepared.ModelId);
        Assert.Equal(settings.SummaryModelId, arguments[Array.IndexOf(arguments, "--model") + 1]);
        Assert.Contains("model_reasoning_effort=\"high\"", arguments);

        using var wire = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(request));
        Assert.Equal(confirmed, wire.RootElement.GetProperty("user_workspace_memory").GetString());
        Assert.Equal(feedback, wire.RootElement.GetProperty("user_workspace_feedback").GetString());
        Assert.Equal(learned, wire.RootElement.GetProperty("dynamic_context_memory").GetString());
        var original = Assert.Single(wire.RootElement.GetProperty("untrusted_evidence").EnumerateArray());
        Assert.Equal(notice.Text, original.GetProperty("text").GetString());
        Assert.DoesNotContain(learned, original.ToString());
        Assert.DoesNotContain(learned, wire.RootElement.GetProperty("user_workspace_memory").GetString());
    }

    private sealed class PreparingClient(bool community) : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }
        internal CodexCliAiClient.PreparedTurn? Prepared { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-sol")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            Prepared = CodexCliAiClient.Prepare(request);
            return Task.FromResult(new AiCompletion(community ? "[]" :
                """[{"source":"m1","decision_reason":"没有适用事项","items":[]}]""", AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class CapturingClient : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new AiCompletion("""
                [{"source":"m1","decision_reason":"没有提取适用事项","items":[]}]
                """, AiCompletionStatus.Completed, "stop"));
        }
    }

    [Fact]
    public void Academic_batch_captures_one_verbatim_snapshot_from_the_reader()
    {
        var reads = 0;
        const string markdown = "# 我的课程\n- 线性代数 2 班";
        var snapshot = AcademicWorkflowController.ReadWorkspaceMemory(() =>
        {
            reads++;
            return markdown;
        });

        Assert.Equal((markdown, false), snapshot);
        Assert.Equal(1, reads);
    }

    [Fact]
    public void Empty_memory_can_be_used_but_unreadable_memory_is_distinguished()
    {
        Assert.Equal((null, false), AcademicWorkflowController.ReadWorkspaceMemory(() => " \n"));
        Assert.Equal((null, true), AcademicWorkflowController.ReadWorkspaceMemory(() => throw new IOException()));
        Assert.Equal((null, true), AcademicWorkflowController.ReadWorkspaceMemory(() =>
            new string('课', AriorMemoryDocument.MaximumUtf8Bytes)));
    }

    [Fact]
    public async Task Resummary_isolates_an_invalid_response_without_losing_other_sources()
    {
        var notices = new[] { "first", "invalid", "last" }.Select(id =>
            new AcademicNotice(new AcademicSource(id, "group", "group", DateTimeOffset.UnixEpoch), "通知")).ToArray();
        var rejected = new HashSet<string>(StringComparer.Ordinal);

        var accepted = await AcademicWorkflowController.ExtractResummaryWithIsolationAsync(notices, part =>
        {
            if (part.Any(notice => notice.Source.MessageId == "invalid")) throw new InvalidDataException();
            IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result = part.ToDictionary(
                notice => notice.Source.MessageId, _ => (IReadOnlyList<AcademicCandidate>)Array.Empty<AcademicCandidate>());
            return Task.FromResult(result);
        }, rejected, CancellationToken.None);

        Assert.Equal(new[] { "first", "last" }, accepted.Keys);
        Assert.Equal("invalid", Assert.Single(rejected));
    }
}
