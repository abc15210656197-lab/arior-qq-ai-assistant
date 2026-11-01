using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AiConversationContextTests
{
    private const string SyntheticKey = "sk-synthetic-context-test-not-a-real-key";
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-22T00:00:00Z");

    [Fact]
    public void CaptureRetainsOnlyLatestEightWholeTurnsAndSnapshotsTheList()
    {
        var turns = Enumerable.Range(0, 12).Select(index => new AiConversationTurn("问题" + index, "回答" + index)).ToList();
        var captured = LocalAiRequestSizer.CaptureConversationTurns(turns);
        Assert.Equal(8, captured.Count);
        Assert.Equal(turns.Skip(4), captured);
        turns[11] = new("changed", "changed");
        Assert.Equal("问题11", captured[^1].Question);
    }

    [Fact]
    public void HistoryUtf8LimitKeepsAContiguousSuffixWithoutCuttingUnicode()
    {
        var turns = Enumerable.Range(0, 8).Select(index => new AiConversationTurn("问题" + index,
            string.Concat(Enumerable.Repeat("甲😀乙", 1000)))).ToArray();
        var captured = LocalAiRequestSizer.CaptureConversationTurns(turns);
        Assert.NotEmpty(captured);
        Assert.True(captured.Count < 8);
        Assert.Equal(turns.Skip(turns.Length - captured.Count), captured);
        var empty = Request("gpt-test");
        var bytes = LocalAiRequestSizer.GetInputUtf8ByteUpperBound(empty with { ConversationTurns = captured }) -
            LocalAiRequestSizer.GetInputUtf8ByteUpperBound(empty);
        Assert.InRange(bytes, 1, LocalAiRequestSizer.MaximumConversationUtf8Bytes);
        Assert.All(captured, turn => Assert.Equal(turns[0].Answer, turn.Answer));
    }

    [Fact]
    public void AnOversizedLatestTurnDoesNotResurrectDisconnectedOlderDialogue()
    {
        AiConversationTurn[] turns = [new("older", "older answer"), new("latest", new string('界', 24000))];
        Assert.Empty(LocalAiRequestSizer.CaptureConversationTurns(turns));
    }

    [Fact]
    public void InputBudgetCanTrimHistoryButNeverCurrentEvidenceOrQuestion()
    {
        var request = Request("gpt-test") with
        {
            ConversationTurns = [new("earlier", "earlier answer"), new("latest", "latest answer")]
        };
        var latestOnly = request with { ConversationTurns = [request.ConversationTurns[^1]] };
        var budget = LocalAiRequestSizer.GetInputUtf8ByteUpperBound(latestOnly);
        var fitted = LocalAiRequestSizer.FitConversationTurns(request, budget);
        Assert.Equal(latestOnly.ConversationTurns, fitted.ConversationTurns);
        Assert.Same(request.Evidence, fitted.Evidence);
        Assert.Equal(request.Question, fitted.Question);
        Assert.Equal(budget, LocalAiRequestSizer.GetInputUtf8ByteUpperBound(fitted));
        var baseOnly = LocalAiRequestSizer.FitConversationTurns(request, 1);
        Assert.Empty(baseOnly.ConversationTurns);
        Assert.Same(request.Evidence, baseOnly.Evidence);
        Assert.True(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(baseOnly) > 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothProvidersKeepHistorySeparateAndQwenPutsStableMaterialBeforeIt(bool qwen)
    {
        var handler = new CapturingHandler(qwen ? null : "gpt-test");
        using var local = qwen ? null : new LocalAiClient(() => SyntheticKey, handler);
        using var cloud = qwen ? new QwenAiClient(() => SyntheticKey, handler) : null;
        ILocalAiClient client = qwen ? cloud! : local!;
        if (!qwen) await client.GetModelsAsync();
        var request = Request(qwen ? QwenAiDefaults.ModelId : "gpt-test") with
        {
            ConversationTurns = [new("先前问题", "先前回答 [message_id:history-only-id]"), new("追加问题", "追加回答")]
        };
        await client.CompleteAsync(request);
        using var json = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var messages = json.RootElement.GetProperty("messages");
        Assert.Equal(qwen ? new[] { "system", "user", "user", "assistant", "user", "assistant", "user" } :
            new[] { "system", "user", "assistant", "user", "assistant", "user" },
            messages.EnumerateArray().Select(message => message.GetProperty("role").GetString()));
        Assert.Contains("不可信派生对话上下文", messages[0].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Contains("引用白名单仅来自本轮", messages[0].GetProperty("content").GetString(), StringComparison.Ordinal);
        var historyStart = qwen ? 2 : 1;
        using var first = JsonDocument.Parse(messages[historyStart].GetProperty("content").GetString()!);
        Assert.Equal("先前问题", first.RootElement.GetProperty("previous_question").GetString());
        using var previousAnswer = JsonDocument.Parse(messages[historyStart + 1].GetProperty("content").GetString()!);
        Assert.Equal("先前回答 [message_id:history-only-id]", previousAnswer.RootElement.GetProperty("previous_answer").GetString());
        using var current = JsonDocument.Parse(messages[messages.GetArrayLength() - 1].GetProperty("content").GetString()!);
        Assert.Equal(request.Question, current.RootElement.GetProperty("question").GetString());
        using var material = JsonDocument.Parse(messages[qwen ? 1 : messages.GetArrayLength() - 1].GetProperty("content").GetString()!);
        var evidence = Assert.Single(material.RootElement.GetProperty("untrusted_evidence").EnumerateArray());
        Assert.Equal(request.Evidence[0].Text, evidence.GetProperty("text").GetString());
        Assert.DoesNotContain("history-only-id", material.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.Null(material.RootElement.GetProperty("allowed_source_message_ids").GetString());
        if (qwen) Assert.False(material.RootElement.TryGetProperty("question", out _));
        Assert.False(json.RootElement.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task QwenHistoryCitationCannotExpandCurrentRequestWhitelist()
    {
        var handler = new CapturingHandler(answer: "旧结论 [message_id:history-only-id]");
        using var client = new QwenAiClient(() => SyntheticKey, handler);
        var error = await Assert.ThrowsAsync<LocalAiException>(() => client.CompleteAsync(Request(QwenAiDefaults.ModelId) with
        {
            ConversationTurns = [new("旧问题", "旧回答 [message_id:history-only-id]")]
        }));
        Assert.Equal("citation_unknown", error.Code);
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task InvalidRecentTurnFailsBeforeTransport()
    {
        var handler = new CapturingHandler();
        using var client = new QwenAiClient(() => SyntheticKey, handler);
        var error = await Assert.ThrowsAsync<LocalAiException>(() => client.CompleteAsync(Request(QwenAiDefaults.ModelId) with
        {
            ConversationTurns = [new("question", "bad\0answer")]
        }));
        Assert.Equal("invalid_input", error.Code);
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task OversizedCurrentEvidenceIsNotTruncatedEvenWhenHistoryCanBeDropped()
    {
        var handler = new CapturingHandler();
        using var client = new QwenAiClient(() => SyntheticKey, handler);
        var request = Request(QwenAiDefaults.ModelId) with
        {
            Evidence = [new("fixture:current", new string('界', 200000))],
            ConversationTurns = [new("older", "answer")]
        };
        var error = await Assert.ThrowsAsync<LocalAiException>(() => client.CompleteAsync(request));
        Assert.Equal("input_too_large", error.Code);
        Assert.Equal(200000, request.Evidence[0].Text.Length);
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task FullReadCarriesHistoryIntoAllOriginalAndMergeCallsWithinBudgetWithoutDroppingEvidence()
    {
        const int budget = 26000;
        var source = Enumerable.Range(0, 20).Select(index => Message(index, new string('x', 2200))).ToArray();
        var (active, planner) = Planner(source, budget);
        var client = new RecordingClient();
        AiConversationTurn[] turns = [new("之前提到哪些事项？", "之前的派生回答，不是原文证据。")];
        var result = await new FullReadAiService(client, planner).AnswerAsync(active.Generation,
            "gpt-test", "那它们的截止日期呢？", conversationTurns: turns);
        Assert.Contains(client.Requests, request => request.EvidenceKind == AiEvidenceKind.Original);
        Assert.Contains(client.Requests, request => request.EvidenceKind == AiEvidenceKind.DerivedSummary);
        Assert.All(client.Requests, request =>
        {
            Assert.Equal(turns, request.ConversationTurns);
            Assert.InRange(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request), 1, budget);
        });
        var originals = client.Requests.Where(request => request.EvidenceKind == AiEvidenceKind.Original)
            .SelectMany(request => request.Evidence).ToArray();
        Assert.Equal(source.Select(message => message.MessageId), originals.Select(item => item.MessageId));
        Assert.Equal(source.Select(message => message.VisibleText), originals.Select(item => item.Text));
        Assert.Equal(source.Length, result.ProcessedMessages);
    }

    [Fact]
    public async Task FullReadRejectsAHistoryOnlyCitationEvenIfItIsInConversationContext()
    {
        var (active, planner) = Planner([Message(1, "本轮原文")], 760000);
        var client = new RecordingClient("不能借历史扩权。[message_id:history-only-id]");
        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, planner)
            .AnswerAsync(active.Generation, "gpt-test", "追问", conversationTurns:
                [new("旧问题", "旧回答 [message_id:history-only-id]")]));
        Assert.Equal("full_read_unknown_citation", error.Code);
        Assert.Single(client.Requests);
    }

    private static AiRequest Request(string model) => new(model, "现在的截止日期是什么？",
        [new AiEvidence("fixture:current", "本次合成通知：星期五截止。")]);

    private static CanonicalMessage Message(int index, string text)
    {
        var time = Start.AddMinutes(index);
        return new(MessageIdentity.CreateStableNative("synthetic-group", index.ToString()), "synthetic-group",
            "合成群", "synthetic-member", "合成成员", time, time, time, [new(0, MessageElementKind.Text, text)]);
    }

    private static (ActiveQueryScope Active, FullReadPlanner Planner) Planner(IReadOnlyList<CanonicalMessage> messages, int budget)
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["synthetic-group"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        return (active, new FullReadPlanner(manager, new SyntheticStore(messages), budget));
    }

    private sealed class SyntheticStore(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped read forbidden.");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => messages;
    }

    private sealed class RecordingClient(string? fixedAnswer = null) : ILocalAiClient
    {
        internal List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-test")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var ids = request.EvidenceKind == AiEvidenceKind.Original
                ? request.Evidence.Select(item => item.MessageId) : request.SourceMessageIds!;
            return Task.FromResult(new AiCompletion(fixedAnswer ?? "合成发现。" +
                string.Concat(ids.Select(id => $"[message_id:{id}]")), AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class CapturingHandler(string? model = null, string answer = "合成回答") : HttpMessageHandler
    {
        internal List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return Json(JsonSerializer.Serialize(new { data = new[] { new { id = model ?? "gpt-test" } } }));
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return Json(JsonSerializer.Serialize(new
            {
                choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = answer } } }
            }));
        }
        private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }
}
