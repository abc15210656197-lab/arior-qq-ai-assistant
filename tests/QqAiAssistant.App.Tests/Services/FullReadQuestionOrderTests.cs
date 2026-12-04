using System.Collections.Concurrent;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadQuestionOrderTests
{
    private const string Model = "gpt-6.1-terra";
    private static readonly DateTimeOffset Start = new(2026, 10, 12, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(30, 1)]
    [InlineData(30, 3)]
    public async Task PlacementReordersOnlyTheQuestionAcrossTheSameReadReviewAndArrangement(
        int messageCount, int concurrency)
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group"], Start, Start.AddDays(1)));
        var scope = manager.Apply(proposal, manager.Confirm(proposal));
        var messages = Enumerable.Range(0, messageCount).Select(Message).ToArray();
        var planner = new FullReadPlanner(manager, new Store(messages), 48_000, timeProvider: new FixedTestClock(Start));
        var before = await Run(false);
        var after = await Run(true);

        Assert.Equal(messageCount > 1, before.Result.PlannedBatchCount > 1);
        Assert.Equal(before.Result.PlannedBatchCount, after.Result.PlannedBatchCount);
        Assert.Equal(before.Result.RequestCount, after.Result.RequestCount);
        Assert.Equal(before.Result.Completion.Answer, after.Result.Completion.Answer);
        Assert.Equal(before.Result.RequestCount + before.Reviewed.RequestCount, before.Requests.Length);
        Assert.Equal(before.Requests.Length, after.Requests.Length);
        Assert.Equal(before.Reviewed.Completion.Answer, after.Reviewed.Completion.Answer);
        Assert.Equal(before.Result.PlannedBatchCount, before.Requests.Count(FullReadReviewTestReply.IsExtraction));
        Assert.Equal(before.Result.PlannedBatchCount, before.Requests.Count(request => request.IsEvidenceReview));
        Assert.Equal(messageCount > 1, before.Requests.Any(request => request.FullReadResponse == FullReadResponseKind.Arrangement));
        Assert.Equal(messages.Select(item => item.MessageId).Order(), before.Requests
            .Where(FullReadReviewTestReply.IsExtraction).SelectMany(Responsibility).Select(item => item.MessageId).Order());
        foreach (var extraction in before.Requests.Where(FullReadReviewTestReply.IsExtraction))
        {
            var review = Assert.Single(before.Requests, request => request.IsEvidenceReview &&
                Responsibility(request).First().MessageId == Responsibility(extraction).First().MessageId);
            FullReadReviewTestReply.AssertSameOriginals(extraction.Evidence, review.Evidence);
        }

        foreach (var (first, last) in before.Requests.Zip(after.Requests))
        {
            Assert.Equal(first.FullReadResponse, last.FullReadResponse);
            Assert.Equal(Model, first.ModelId);
            Assert.Equal(first.ModelId, last.ModelId);
            Assert.Equal(first.FullReadResponse == FullReadResponseKind.Arrangement ? "low" : "high", first.ReasoningEffort);
            Assert.Equal(first.ReasoningEffort, last.ReasoningEffort);
            Assert.False(first.QuestionAfterMaterial);
            Assert.True(last.QuestionAfterMaterial);
            var front = LocalAiRequestSizer.BuildMessages(first);
            var back = LocalAiRequestSizer.BuildMessages(last);
            Assert.Equal(front.SkipLast(1), back.SkipLast(1));
            Assert.Equal("user", front[^1].role);
            Assert.Equal("user", back[^1].role);
            using var frontBody = JsonDocument.Parse(front[^1].content);
            using var backBody = JsonDocument.Parse(back[^1].content);
            Assert.True(JsonElement.DeepEquals(frontBody.RootElement, backBody.RootElement));
            var frontFields = frontBody.RootElement.EnumerateObject().Select(property => property.Name).ToList();
            var backFields = backBody.RootElement.EnumerateObject().Select(property => property.Name).ToList();
            Assert.Contains("question", frontFields);
            Assert.Contains("untrusted_evidence", frontFields);
            Assert.True(frontFields.IndexOf("question") < frontFields.IndexOf("untrusted_evidence"));
            Assert.True(backFields.IndexOf("question") > backFields.IndexOf("untrusted_evidence"));
        }

        async Task<(FullReadAiResult Result, FullReadAiResult Reviewed, AiRequest[] Requests)> Run(bool questionAfterMaterial)
        {
            var client = new Client(concurrency);
            var service = new FullReadAiService(client, planner);
            var prepared = await service.PrepareWithBudgetAsync(scope.Generation, Model, "总结内容",
                reasoningEffort: "high", questionAfterMaterial: questionAfterMaterial);
            var result = await service.ExecutePreparedAsync(prepared);
            Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);
            var reviewed = await Assert.IsType<FullReadReviewSnapshot>(result.ReviewSnapshot).ReviewAsync();
            return (result, reviewed, client.Requests.OrderBy(request => request.FullReadResponse)
                .ThenBy(request => Responsibility(request).First().MessageId, StringComparer.Ordinal).ToArray());
        }
    }

    private static IEnumerable<AiEvidence> Responsibility(AiRequest request) =>
        request.Evidence.Where(item => !item.IsReadOnlyOverlapContext);

    private static CanonicalMessage Message(int index)
    {
        var sent = Start.AddMinutes(index);
        return new CanonicalMessage(MessageIdentity.CreateStableNative("group", index.ToString()), "group", "合成群",
            "author", "合成同学", sent, sent, sent,
            [new MessageElement(0, MessageElementKind.Text, $"第{index:D2}条通知。" + new string('a', 1800))]);
    }

    private sealed class Store(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => messages;
    }

    private sealed class Client(int concurrency) : ILocalAiClient, IConcurrentLocalAiClient
    {
        public ConcurrentQueue<AiRequest> Requests { get; } = new();
        public int MaxConcurrentTurns => concurrency;
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(Model)]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);
            if (request.IsEvidenceReview) return Task.FromResult(FullReadReviewTestReply.NoChanges(request));
            string answer;
            if (request.FullReadResponse == FullReadResponseKind.Arrangement)
            {
                var ids = request.Evidence.Select(item =>
                {
                    using var document = JsonDocument.Parse(item.Text);
                    return document.RootElement.GetProperty("finding_id").GetString();
                });
                answer = JsonSerializer.Serialize(new { sections = new[] { new { title = "课程通知", finding_ids = ids } } });
            }
            else
            {
                var source = Responsibility(request).First();
                var quote = source.Text[..8];
                var finding = new { text = quote, sources = new[] { new { message_id = source.MessageId, quote } } };
                answer = JsonSerializer.Serialize(new { findings = new[] { finding }, sections = Array.Empty<object>() });
            }
            return Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop"));
        }
    }
}
