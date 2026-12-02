using System.Globalization;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Byte bounds and complete source reconstruction with synthetic stores/clients only.</summary>
public sealed class CompactEvidencePackingContractTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-24T00:00:00Z", CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(0, false)]
    [InlineData(7, false)]
    [InlineData(91, true)]
    public void IncrementalPackingIsAnUpperBoundForEveryActualPrefixIncludingMixedFallback(int seed, bool allFallback)
    {
        using var culture = new InvariantCultureLease();
        var random = new Random(seed);
        var source = Enumerable.Range(0, 135).Select(index =>
        {
            var text = string.Concat(Enumerable.Repeat(index % 3 == 0 ? "原文🌸\"\\\r\n\t" : "same text ", random.Next(1, 8)));
            var item = CompactEvidenceTransportLosslessTests.Canonical("source-" + index, text,
                group: "合成群-" + index, sender: "合成人-" + index % 11,
                time: Start.AddDays(index), unavailable: index % 5 == 0);
            return allFallback || index % 7 == 0 ? item with { SourceLabel = "未知旧格式标签 \"\\ " + index } : item;
        }).ToArray();
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "问题：" + new string('问', 400), [],
            SourceMessageIds: source.Select(item => item.MessageId).ToArray())
        {
            ConversationTurns = [new("前一问 \"\\🌸", "前一答完整保留\r\n")]
        };
        long estimated = LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request) + CompactEvidenceTransport.HeaderReserveBytes;
        var sizer = new CompactEvidenceTransport.PackingSizer();
        var accepted = new List<AiEvidence>();
        foreach (var evidence in source)
        {
            var measured = sizer.Measure(evidence);
            // Binary-search probes in FullReadPlanner must not mutate tables.
            Assert.Equal(measured, sizer.Measure(evidence));
            Assert.Equal(measured, sizer.Measure(evidence with { Text = evidence.Text }));
            estimated += measured + (accepted.Count == 0 ? 0 : 1);
            accepted.Add(evidence);
            sizer.Accept(evidence);
            var actualRequest = request with { Evidence = accepted.ToArray() };
            var actualUpperBound = LocalAiRequestSizer.GetInputUtf8ByteUpperBound(actualRequest);
            Assert.True(estimated >= actualUpperBound,
                $"Packing under-estimated prefix {accepted.Count}; estimated={estimated}, actual={actualUpperBound}.");
            var actualContentBytes = LocalAiRequestSizer.BuildMessages(actualRequest)
                .Sum(message => (long)Encoding.UTF8.GetByteCount(message.content));
            Assert.True(actualUpperBound >= actualContentBytes);
            using var payload = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(actualRequest));
            Assert.Equal(accepted.Select(item => new CompactTransportDecoded(item.MessageId, item.Text, item.SourceLabel)),
                CompactTransportTestCodec.Decode(payload.RootElement));
        }
    }

    [Fact]
    public void SizingPaysForCompactInstructionsAndAllFramedDialogueWithoutChangingSourceText()
    {
        using var culture = new InvariantCultureLease();
        var evidence = CompactEvidenceTransportLosslessTests.Canonical("original-native", "逐字原文 \"\\🌸\r\n");
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "本轮问题", [evidence])
        {
            ConversationTurns = Enumerable.Range(0, 8).Select(index =>
                new AiConversationTurn("完整历史问题 " + index, "完整历史回答 \"\\🌸\r\n " + index)).ToArray()
        };
        var messages = LocalAiRequestSizer.BuildMessages(request);
        var actualContentBytes = messages.Sum(item => (long)Encoding.UTF8.GetByteCount(item.content));
        var upperBound = LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request);

        Assert.Equal(18, messages.Count);
        Assert.Contains(CompactEvidenceTransport.Instructions, messages[0].content, StringComparison.Ordinal);
        Assert.True(upperBound >= actualContentBytes + 1024);
        using var current = JsonDocument.Parse(messages[^1].content);
        Assert.Equal(evidence.Text, Assert.Single(CompactTransportTestCodec.Decode(current.RootElement)).Text);
        foreach (var (turn, index) in request.ConversationTurns.Select((turn, index) => (turn, index)))
        {
            using var question = JsonDocument.Parse(messages[index * 2 + 1].content);
            using var answer = JsonDocument.Parse(messages[index * 2 + 2].content);
            Assert.Equal(turn.Question, question.RootElement.GetProperty("previous_question").GetString());
            Assert.Equal(turn.Answer, answer.RootElement.GetProperty("previous_answer").GetString());
        }
    }

    [Fact]
    public void AcceptPaysTheGroupHeaderOnceAndKeepsRowsInOrder()
    {
        using var culture = new InvariantCultureLease();
        var first = CompactEvidenceTransportLosslessTests.Canonical("first", "same text");
        var second = first with { MessageId = "other", SourceLabel = first.SourceLabel!.Replace("first]", "other]", StringComparison.Ordinal) };
        var sizer = new CompactEvidenceTransport.PackingSizer();
        var initial = sizer.Measure(first);
        sizer.Accept(first);
        var shared = sizer.Measure(second);

        Assert.True(shared < initial);
        using var payload = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(new(LocalAiDefaults.PreferredModelId, "总结", [first, second])));
        var group = Assert.Single(payload.RootElement.GetProperty("untrusted_evidence").EnumerateArray());
        Assert.Equal(new[] { "first", "other" }, group.GetProperty("rows").EnumerateArray().Select(row => row[0].GetString()));
    }

    [Fact]
    public async Task PlannerAndActualServiceRequestsPreserveAllAuthorizedTextAndChronologyWithinBudget()
    {
        using var culture = new InvariantCultureLease();
        var manager = new ActiveQueryScopeManager();
        var proposed = manager.Propose(new QueryScope(["group-a", "group-b"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposed, manager.Confirm(proposed));
        var longText = string.Concat(Enumerable.Repeat("全文🌸\"\\\r\n", 900));
        var first = Message("first", "第一条消息", Start);
        var old = Message("updated", "旧观察，不能覆盖最新正文", Start.AddSeconds(2));
        var latest = Message("updated", "最新完整正文 \r\n 末尾空格 ", Start.AddSeconds(2), observed: Start.AddHours(2));
        var longSource = Message("long", longText, Start.AddSeconds(3));
        var whiteSpace = Message("whitespace", " \r\n\t ", Start.AddSeconds(4), group: "group-b");
        var image = Message("image", "[图片]", Start.AddSeconds(5), kind: MessageElementKind.Image);
        // Each conversation in time order, conversations one after another (group-a, then group-b).
        CanonicalMessage[] expected = [first, latest, longSource, image, whiteSpace];
        CanonicalMessage[] input = [image, old, longSource, first, latest, whiteSpace, first,
            Message("other-group", "不能进入请求", Start, group: "not-authorized"),
            Message("before", "开始前不能进入", Start.AddTicks(-1)),
            Message("end", "结束边界不包含", Start.AddDays(1))];
        var store = new Store(input, new HashSet<string>([longSource.MessageId], StringComparer.Ordinal));
        var planner = new FullReadPlanner(manager, store, 24_000);
        var plan = planner.Build(active.Generation, "完整总结，不抽样");
        var expectedIds = expected.Select(item => item.MessageId).ToArray();
        var planRows = plan.Batches.SelectMany(batch => batch.Evidence).ToArray();

        Assert.True(plan.Batches.Count > 1);
        Assert.Equal(expected.Length, plan.MessageCount);
        Assert.Equal(expectedIds, planRows.Select(item => item.MessageId).Distinct(StringComparer.Ordinal));
        foreach (var source in expected)
        {
            Assert.Equal(source.VisibleText, plan.Sources[source.MessageId].Text);
            Assert.Equal(source.VisibleText, string.Concat(planRows.Where(item => item.MessageId == source.MessageId).Select(item => item.Text)));
        }
        Assert.All(plan.Batches, batch =>
        {
            Assert.Equal(batch.Evidence.Count, batch.Evidence.Select(item => item.MessageId).Distinct(StringComparer.Ordinal).Count());
            var request = new AiRequest(LocalAiDefaults.PreferredModelId, plan.Question, batch.Evidence);
            Assert.InRange(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request), 1,
                planner.InputByteBudget - FullReadPlanner.InstructionReserveBytes);
            using var payload = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(request));
            Assert.Equal(batch.Evidence.Select(item => new CompactTransportDecoded(item.MessageId, item.Text, item.SourceLabel)),
                CompactTransportTestCodec.Decode(payload.RootElement));
            Assert.All(batch.Evidence, item =>
            {
                Assert.False(char.IsLowSurrogate(item.Text[0]));
                Assert.False(char.IsHighSurrogate(item.Text[^1]));
            });
        });
        Assert.All(planRows.Where(item => item.MessageId == longSource.MessageId),
            item => Assert.Contains("历史留存", item.SourceLabel, StringComparison.Ordinal));

        var client = new SyntheticClient();
        var result = await new FullReadAiService(client, planner).AnswerAsync(active.Generation,
            LocalAiDefaults.PreferredModelId, "完整总结，不抽样");
        Assert.Equal(expected.Length, result.ProcessedMessages);
        var originalRequests = client.Requests.Where(FullReadReviewTestReply.IsExtraction).ToArray();
        Assert.Equal(plan.Batches.Count, originalRequests.Length);
        var reviewRequests = client.Requests.Where(request => request.IsEvidenceReview).ToArray();
        Assert.Equal(originalRequests.Length, reviewRequests.Length);
        Assert.Equal(originalRequests.Length, result.ReviewRequestCount);
        // Review rereads each batch's same original text; it is not another extraction pass.
        for (var index = 0; index < originalRequests.Length; index++)
            Assert.Equal(originalRequests[index].Evidence, reviewRequests[index].Evidence);
        Assert.Equal(expectedIds, originalRequests.SelectMany(request => request.Evidence).Select(item => item.MessageId).Distinct(StringComparer.Ordinal));
        foreach (var source in expected)
            Assert.Equal(source.VisibleText, string.Concat(originalRequests.SelectMany(request => request.Evidence)
                .Where(item => item.MessageId == source.MessageId).Select(item => item.Text)));
        Assert.All(client.Requests, request =>
        {
            Assert.InRange(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request), 1,
                request.IsEvidenceReview ? LocalAiRequestSizer.MaximumInputUtf8Bytes : planner.InputByteBudget);
            using var payload = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(request));
            if (request.EvidenceKind == AiEvidenceKind.DerivedSummary)
            {
                Assert.False(payload.RootElement.TryGetProperty("untrusted_evidence_format", out _));
                Assert.Equal(CompactEvidenceTransportLosslessTests.LegacyContent(request), payload.RootElement.GetRawText());
            }
        });
    }

    private static CanonicalMessage Message(string nativeId, string text, DateTimeOffset time, string group = "group-a",
        DateTimeOffset? observed = null, MessageElementKind kind = MessageElementKind.Text) =>
        new(MessageIdentity.CreateStableNative(group, nativeId), group, "合成群 " + group, "synthetic-sender", "合成成员",
            time, observed ?? time, observed ?? time, [new(0, kind, text)]);

    private sealed class Store(IReadOnlyList<CanonicalMessage> messages, IReadOnlySet<string> unavailable)
        : IMessageQueryStore, IMessageContentAvailabilityStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped access is forbidden.");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => messages;
        public IReadOnlySet<string> GetMessagesWithUnavailableSourceContent(QueryScope scope, CancellationToken token = default) => unavailable;
    }

    private sealed class SyntheticClient : ILocalAiClient
    {
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (request.IsEvidenceReview) return Task.FromResult(FullReadReviewTestReply.NoChanges(request));
            if (request.IsNoFindingsAnswer)
                return Task.FromResult(new AiCompletion("""{"answer":"所选聊天记录里没有可总结的发现。"}""",
                    AiCompletionStatus.Completed, "stop"));
            Assert.True(FullReadReviewTestReply.IsExtraction(request));
            return Task.FromResult(new AiCompletion("{\"findings\":[]}", AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class InvariantCultureLease : IDisposable
    {
        private readonly CultureInfo _previous = CultureInfo.CurrentCulture;
        internal InvariantCultureLease() { CultureInfo.CurrentCulture = CultureInfo.InvariantCulture; }
        public void Dispose() => CultureInfo.CurrentCulture = _previous;
    }
}
