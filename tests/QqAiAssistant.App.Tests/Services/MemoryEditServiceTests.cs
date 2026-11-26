using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class MemoryEditServiceTests
{
    private const string Original = "已确认背景。[message_id:old-original]\n保留字面编号 q123456789abc_1，不能把它当新来源。";
    private const string DraftWithReferences = "报名日期为11月14日，课名是微积分 2。[1][message_id:old-original]\n[课程说明](https://example.com/rules)";
    private const string Edited = "报名日期已更新为11月15日，课名是微积分 2。[2][message_id:old-original]\n[课程说明](https://example.com/rules)";
    private static string Reply(string text = Edited) => JsonSerializer.Serialize(new { text, explanation = "已按你的要求修改。" });

    [Fact]
    public async Task Proposal_sends_only_the_selected_draft_and_explicit_edit_instruction()
    {
        var client = new RecordingClient(Reply());
        var proposal = await MemoryEditService.ProposeAsync(client, "gpt-6-astra", "xhigh", "这个群的背景",
            DraftWithReferences, "把第一句话说清楚。", CancellationToken.None);
        AssertCleanText(proposal.Text, "11月15日");
        var request = Assert.IsType<AiRequest>(client.Request);
        Assert.True(request.IsMemoryEditing);
        Assert.Equal("xhigh", request.ReasoningEffort);
        AssertCleanText(Assert.Single(request.Evidence).Text, "11月14日");
        Assert.Empty(request.SourceMessageIds!);
        Assert.Empty(request.ConversationTurns);
        Assert.Null(request.WorkspaceMemory);
        Assert.Null(request.DynamicContextMemory);
        using var question = JsonDocument.Parse(request.Question);
        Assert.Equal("这个群的背景", question.RootElement.GetProperty("target").GetString());
        Assert.Equal("把第一句话说清楚。", question.RootElement.GetProperty("edit_instruction").GetString());
        Assert.Equal(MemoryEditService.Instructions, LocalAiRequestSizer.BuildMessages(request)[0].content);
    }

    [Fact]
    public void Codex_and_harness_preparation_preserve_literal_citations_and_exclude_other_context()
    {
        var request = Request("gpt-6-astra", "xhigh");
        var prepared = CodexCliAiClient.Prepare(request);
        Assert.Null(prepared.Citations);
        Assert.False(prepared.DetailedAnswer);
        Assert.Contains(MemoryEditService.Instructions, prepared.Prompt);
        Assert.Contains("[message_id:old-original]", prepared.Prompt);
        var harness = HarnessLocalAiClient.BuildText(request, "不得发送的其他群压缩记忆");
        Assert.DoesNotContain("不得发送的其他群压缩记忆", harness);
        using var body = JsonDocument.Parse(harness);
        Assert.Equal(Original, body.RootElement.GetProperty("untrusted_evidence")[0].GetProperty("text").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Provider_roundtrip_uses_edit_json_contract_and_excludes_references_from_memory_text(bool qwen)
    {
        var model = qwen ? QwenAiDefaults.ModelId : "gpt-6-astra";
        // Both providers confirm the model against the service's own list before the edit.
        var handler = new FakeHttpHandler([Json(JsonSerializer.Serialize(new { data = new[] { new { id = model } } })), Completion(Reply())]);
        ILocalAiClient client = qwen
            ? new QwenAiClient(() => "sk-synthetic-memory-test-only", handler)
            : new LocalAiClient(() => "synthetic-memory-test-only", handler);
        using ((IDisposable)client)
        {
            var result = await MemoryEditService.ProposeAsync(client, model, qwen ? "none" : "xhigh",
                "合成记忆", DraftWithReferences, "按要求调整语句", CancellationToken.None);
            AssertCleanText(result.Text, "11月15日");
        }
        using var wire = JsonDocument.Parse(Assert.Single(handler.Bodies, body => body.Length != 0));
        var messages = wire.RootElement.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal(MemoryEditService.Instructions, messages[0].GetProperty("content").GetString());
        using var user = JsonDocument.Parse(messages[1].GetProperty("content").GetString()!);
        AssertCleanText(user.RootElement.GetProperty("untrusted_evidence")[0].GetProperty("text").GetString()!, "11月14日");
        Assert.Equal("memory-draft", user.RootElement.GetProperty("untrusted_evidence")[0].GetProperty("message_id").GetString());
        Assert.Equal(0, user.RootElement.GetProperty("allowed_source_message_ids").GetArrayLength());
        Assert.False(user.RootElement.TryGetProperty("user_workspace_memory", out _));
        Assert.False(user.RootElement.TryGetProperty("dynamic_context_memory", out _));
    }

    [Fact]
    public void Parsed_explanation_is_plain_text_without_citation_markers()
    {
        var proposal = MemoryEditService.Parse(JsonSerializer.Serialize(new
        {
            text = Edited,
            explanation = "已调整[课程说明](https://example.com/new)的写法。[3]"
        }));

        AssertCleanText(proposal.Text, "11月15日");
        Assert.Equal("已调整课程说明的写法。", proposal.Explanation);
    }

    private static void AssertCleanText(string text, string date)
    {
        var firstLine = date == "11月14日" ? $"报名日期为{date}" : $"报名日期已更新为{date}";
        Assert.Equal(firstLine + "，课名是微积分 2。\n课程说明", text);
    }

    [Theory]
    [InlineData("history")]
    [InlineData("workspace")]
    [InlineData("dynamic")]
    [InlineData("feedback")]
    [InlineData("second_evidence")]
    [InlineData("wrong_evidence_id")]
    [InlineData("attachment")]
    [InlineData("source_ids")]
    [InlineData("learning")]
    public void Edit_mode_rejects_unrelated_context_or_mixed_output_protocols(string contamination)
    {
        var request = Request("gpt-6-astra", "xhigh");
        request = contamination switch
        {
            "history" => request with { ConversationTurns = [new("旧问题", "旧答案")] },
            "workspace" => request with { WorkspaceMemory = "其他个人记忆" },
            "dynamic" => request with { DynamicContextMemory = "其他群记忆" },
            "feedback" => request with { WorkspaceFeedback = "旧反馈" },
            "second_evidence" => request with { Evidence = [.. request.Evidence, new("second", "另一个正文")] },
            "wrong_evidence_id" => request with { Evidence = [new("other-draft", Original)] },
            "attachment" => request with { Evidence = [request.Evidence[0] with { LocalAttachment = new("doc", "附件", false) }] },
            "source_ids" => request with { SourceMessageIds = ["old-original"] },
            "learning" => request with { IsAcademicMemoryLearning = true },
            _ => throw new InvalidOperationException()
        };
        Assert.Equal("invalid_input", Assert.Throws<LocalAiException>(() =>
            AiRequestPolicy.ValidateAndCapture(request, _ => true, code => new(code, "synthetic"))).Code);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("```json\n{\"text\":\"x\",\"explanation\":\"y\"}\n```")]
    [InlineData("{\"text\":\"x\",\"explanation\":\"y\",\"save\":true}")]
    [InlineData("{\"text\":\"x\",\"text\":\"y\",\"explanation\":\"z\"}")]
    [InlineData("{\"text\":null,\"explanation\":\"y\"}")]
    [InlineData("{\"text\":\"x\",\"explanation\":{\"nested\":true}}")]
    [InlineData("{\"text\":\"\\u0000\",\"explanation\":\"x\"}")]
    [InlineData("{\"text\":\"\\ud800\",\"explanation\":\"x\"}")]
    public void Malformed_or_ambiguous_outputs_cannot_become_a_proposal(string response) =>
        Assert.Throws<InvalidDataException>(() => MemoryEditService.Parse(response));

    [Fact]
    public void Parsed_output_accepts_exact_utf8_boundary_and_empty_body_but_rejects_overflow()
    {
        var text = new string('字', AriorMemoryDocument.MaximumUtf8Bytes / 3)
            + new string('x', AriorMemoryDocument.MaximumUtf8Bytes % 3);
        Assert.Equal(AriorMemoryDocument.MaximumUtf8Bytes, Encoding.UTF8.GetByteCount(text));
        Assert.Equal(text, MemoryEditService.Parse(Reply(text)).Text);
        Assert.Equal("", MemoryEditService.Parse(Reply("")).Text);
        Assert.Throws<InvalidDataException>(() => MemoryEditService.Parse(Reply(text + "x")));
        Assert.Throws<InvalidDataException>(() => MemoryEditService.Parse(JsonSerializer.Serialize(new { text = "x", explanation = new string('a', 2001) })));
    }

    [Theory]
    [InlineData("instruction")]
    [InlineData("text")]
    [InlineData("unicode")]
    [InlineData("target")]
    public async Task Invalid_input_is_rejected_before_model_lookup_or_completion(string kind)
    {
        var client = new RecordingClient(Reply());
        await Assert.ThrowsAsync<ArgumentException>(() => MemoryEditService.ProposeAsync(client, "gpt-6-astra", "xhigh",
            kind == "target" ? "bad\0target" : "群记忆", kind switch
            { "text" => new string('字', AriorMemoryDocument.MaximumUtf8Bytes / 3 + 1), "unicode" => "\ud800", _ => Original },
            kind == "instruction" ? " " : "保留原意", CancellationToken.None));
        Assert.Equal(0, client.ModelCalls);
        Assert.Null(client.Request);
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("refused")]
    [InlineData("wrong_finish")]
    public async Task Incomplete_or_refused_completion_cannot_be_applied(string outcome)
    {
        var client = new RecordingClient(Reply())
        {
            Status = outcome == "incomplete" ? AiCompletionStatus.Incomplete : outcome == "refused" ? AiCompletionStatus.Refused : AiCompletionStatus.Completed,
            FinishReason = outcome == "wrong_finish" ? "length" : "stop"
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => MemoryEditService.ProposeAsync(client, "gpt-6-astra", "xhigh",
            "群记忆", Original, "按要求改写", CancellationToken.None));
    }

    [Fact]
    public async Task Cancellation_after_a_client_ignores_the_token_still_discards_its_proposal()
    {
        using var cancellation = new CancellationTokenSource();
        var client = new RecordingClient(Reply()) { OnComplete = cancellation.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MemoryEditService.ProposeAsync(client, "gpt-6-astra", "xhigh",
            "群记忆", Original, "按要求改写", cancellation.Token));
    }

    private static AiRequest Request(string model, string effort) => new(model, "{\"target\":\"群记忆\",\"edit_instruction\":\"改写\"}",
        [new("memory-draft", Original)], AiEvidenceKind.DerivedSummary, [])
        { IsMemoryEditing = true, ReasoningEffort = effort, MaximumOutputTokens = 8192 };
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Completion(string answer) => Json(JsonSerializer.Serialize(new
    { choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = answer } } } }));

    private sealed class FakeHttpHandler(HttpResponseMessage[] replies) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _replies = new(replies);
        internal List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(token));
            return _replies.Dequeue();
        }
    }
    private sealed class RecordingClient(string reply) : ILocalAiClient
    {
        internal AiRequest? Request;
        internal int ModelCalls;
        internal AiCompletionStatus Status = AiCompletionStatus.Completed;
        internal string FinishReason = "stop";
        internal Action? OnComplete;
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
        {
            ModelCalls++;
            return Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6-astra")]);
        }
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            OnComplete?.Invoke();
            return Task.FromResult(new AiCompletion(reply, Status, FinishReason));
        }
    }
}
