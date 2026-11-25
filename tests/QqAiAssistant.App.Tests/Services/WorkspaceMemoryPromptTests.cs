using System.Text.Json;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class WorkspaceMemoryPromptTests
{
    private const string Memory = "# 背景\n‘实训’是项目名称。\n答复格式：\"先结论\"。";
    private static AiRequest Request(string? memory = null) =>
        new(LocalAiDefaults.PreferredModelId, "请总结", [new AiEvidence("source1", "授权的 QQ 原文。")])
        { WorkspaceMemory = memory };

    [Fact]
    public void EachInteractiveTransportKeepsMemoryOutsideAuthorizedEvidence()
    {
        var request = Request(Memory);
        var generic = LocalAiRequestSizer.BuildMessages(request);
        Assert.Contains(WorkspaceMemoryPrompt.Instructions, generic[0].content);
        using var genericJson = JsonDocument.Parse(generic[^1].content);
        Assert.Equal(Memory, genericJson.RootElement.GetProperty("user_workspace_memory").GetString());
        Assert.Single(genericJson.RootElement.GetProperty("untrusted_evidence").EnumerateArray());
        Assert.False(genericJson.RootElement.TryGetProperty("allowed_source_message_ids", out _));

        var direct = CodexCliAiClient.Prepare(request);
        Assert.Contains(WorkspaceMemoryPrompt.Instructions, direct.Prompt);
        Assert.Contains("user_workspace_memory", direct.Prompt);
        // Plain-text sectioned prompt preserves raw newlines and quotes without JSON double-escaping.
        Assert.Contains(Memory, direct.Prompt, StringComparison.Ordinal);
        Assert.True(direct.InputBytes > CodexCliAiClient.Prepare(Request()).InputBytes);

        var qwen = QwenWireCachePolicy.BuildMessages(request);
        Assert.Equal(2, qwen.Count);
        Assert.Contains(WorkspaceMemoryPrompt.Instructions, qwen[0].content);
        using var qwenJson = JsonDocument.Parse(qwen[^1].content);
        Assert.Equal(Memory, qwenJson.RootElement.GetProperty("user_workspace_memory").GetString());
        Assert.Equal(request.Question, qwenJson.RootElement.GetProperty("question").GetString());
        Assert.DoesNotContain(Memory, qwenJson.RootElement.GetProperty("untrusted_evidence").GetRawText(), StringComparison.Ordinal);

        using var harnessJson = JsonDocument.Parse(HarnessLocalAiClient.BuildText(request, "旧问答摘要"));
        var body = harnessJson.RootElement;
        Assert.Equal(Memory, body.GetProperty("user_workspace_memory").GetString());
        Assert.Equal("旧问答摘要", body.GetProperty("untrusted_derived_conversation_memory_not_source").GetString());
        Assert.False(body.GetProperty("current_authorized_material").TryGetProperty("user_workspace_memory", out _));
    }

    [Fact]
    public void BlankMemoryKeepsWireAndSystemGuidanceUnchanged()
    {
        Assert.Equal(LocalAiRequestSizer.BuildMessages(Request()), LocalAiRequestSizer.BuildMessages(Request("  \n")));
        Assert.Equal(QwenWireCachePolicy.BuildMessages(Request()), QwenWireCachePolicy.BuildMessages(Request("  \n")));
        Assert.Equal(HarnessLocalAiClient.BuildText(Request(), null), HarnessLocalAiClient.BuildText(Request("  \n"), null));
    }

    [Fact]
    public void LiteralInWorkspaceMemoryCannotBecomeACitationAlias()
    {
        const string memoryLiteral = "q0123456789ab_1";
        var nonces = new Queue<string>(["0123456789ab", "111111111111"]);
        var aliases = CitationAliasTransport.Create(Request(memoryLiteral), nonces.Dequeue);
        Assert.Equal("q111111111111_1", Assert.Single(aliases.WireRequest.Evidence).MessageId);
        Assert.Equal(memoryLiteral, aliases.WireRequest.WorkspaceMemory);
        var completion = aliases.Restore(new AiCompletion("概念 " + memoryLiteral + " [message_id:" + memoryLiteral + "]",
            AiCompletionStatus.Completed, "stop"));
        Assert.Contains(memoryLiteral, completion.Answer);
        Assert.DoesNotContain("[message_id:", completion.Answer);
        Assert.Equal(1, completion.DroppedCitations);
    }
}
