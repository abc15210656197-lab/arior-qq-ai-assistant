using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicGroupBackgroundScaleTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task OneHundredThousandBodiesAreReadWithoutSamplingWithAstraXhigh()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var client = new CallbackClient(request =>
        {
            Assert.Equal("gpt-6-astra", request.ModelId);
            Assert.Equal("xhigh", request.ReasoningEffort);
            Assert.True(CodexCliAiClient.Prepare(request).InputBytes <= LocalAiRequestSizer.MaximumInputUtf8Bytes);
            foreach (var item in request.Evidence) Assert.True(seen.Add(item.Text));
            return "[]";
        });
        var messages = Enumerable.Range(0, 100_000).Select(index => new AcademicNotice(
            new("m" + index, "g", "群聊", Sent.AddSeconds(index)), "归档消息" + index)).ToArray();

        var result = await new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh")
            .ReadBatchAsync("g", messages, null);

        Assert.Equal(100_000, result.ReadMessageCount);
        Assert.Equal(100_000, seen.Count);
        Assert.Contains("归档消息0", seen);
        Assert.Contains("归档消息99999", seen);
        Assert.True(client.CallCount >= 196);
    }

    [Fact]
    public async Task AllThousandBatchNotesAndSourcesReachBoundedHierarchy()
    {
        var seenNotes = new HashSet<string>(StringComparer.Ordinal);
        var seenSources = new HashSet<string>(StringComparer.Ordinal);
        var client = new CallbackClient(request =>
        {
            Assert.True(CodexCliAiClient.Prepare(request).InputBytes <= LocalAiRequestSizer.MaximumInputUtf8Bytes);
            using var context = JsonDocument.Parse(request.Evidence[0].AcademicLearningContext!);
            using var notes = JsonDocument.Parse(context.RootElement.GetProperty("derived_batch_notes").GetString()!);
            foreach (var note in notes.RootElement.EnumerateArray())
                seenNotes.Add(note.GetProperty("derived_summary").GetString()!);
            foreach (var evidence in request.Evidence) seenSources.Add(evidence.Text);
            return Reply(request);
        });
        var batches = Enumerable.Range(0, 1000).Select(index => new AcademicGroupBackgroundBatch(
            "第" + index + "片的重要背景", [], [new("m" + index, "通知原文" + index, Sent.AddDays(index))], 100)).ToArray();

        var result = await new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh")
            .SynthesizeAsync("g", "群聊", batches, "我是普通同学");

        Assert.Equal(100_000, result.ReadMessageCount);
        Assert.All(batches, batch => Assert.Contains(batch.Summary, seenNotes));
        Assert.All(batches.SelectMany(batch => batch.Citations), citation => Assert.Contains(citation.Quote, seenSources));
        Assert.Equal(144, client.CallCount); // 125 + 16 + 2 + 1 nodes, with no Cartesian expansion.
    }

    [Fact]
    public async Task InterruptedPageReusesTheSplitAndValidatedChildrenWithoutCallingTheModelAgainForThem()
    {
        var checkpoint = new ReadCheckpoint();
        using var cancellation = new CancellationTokenSource();
        var messages = new[]
        {
            new AcademicNotice(new("m1", "g", "群聊", Sent), "第一条通知"),
            new AcademicNotice(new("m2", "g", "群聊", Sent.AddMinutes(1)), "第二条通知")
        };
        var first = new CallbackClient(request =>
        {
            if (request.Evidence.Count == 2) throw new LocalAiException("input_too_large", "Synthetic split required.");
            if (request.Evidence[0].Text == "第二条通知") cancellation.Cancel();
            return Reply(request);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new AcademicGroupBackgroundReader(first, "gpt-6-astra", "xhigh")
                .ReadBatchAsync("g", messages, "用户资料", cancellation.Token, checkpoint));
        Assert.Equal(3, first.CallCount);
        Assert.Equal(2, checkpoint.Nodes.Count);

        var resumed = new CallbackClient(request =>
        {
            Assert.Equal("第二条通知", Assert.Single(request.Evidence).Text);
            return Reply(request);
        });
        var result = await new AcademicGroupBackgroundReader(resumed, "gpt-6-astra", "xhigh")
            .ReadBatchAsync("g", messages, "用户资料", CancellationToken.None, checkpoint);

        Assert.Equal(1, resumed.CallCount);
        Assert.Equal(2, result.ReadMessageCount);
        Assert.Equal(new[] { "m1", "m2" }, result.Citations.Select(citation => citation.MessageId));
    }

    [Fact]
    public async Task RejectedLargeBatchSplitsAndPreservesEveryOriginalMessage()
    {
        var checkpoint = new ReadCheckpoint();
        var seen = new List<string>();
        var messages = Enumerable.Range(0, 128).Select(index => new AcademicNotice(
            new("m" + index, "g", "群聊", Sent.AddSeconds(index)), "原始消息" + index)).ToArray();
        var client = new CallbackClient(request =>
        {
            if (request.Evidence.Count == 128) return "[模型输出被截断";
            Assert.Equal(64, request.Evidence.Count);
            seen.AddRange(request.Evidence.Select(item => item.Text));
            return Reply(request);
        });
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh");
        var result = await reader.ReadBatchAsync("g", messages, null, CancellationToken.None, checkpoint);
        Assert.Equal(3, client.CallCount);
        Assert.Equal(messages.Select(message => message.Text), seen);
        Assert.Equal(128, result.ReadMessageCount);
        Assert.Equal(3, checkpoint.Nodes.Count);

        await reader.ReadBatchAsync("g", messages, null, CancellationToken.None, checkpoint);
        Assert.Equal(3, client.CallCount);
    }

    [Fact]
    public async Task SixtyFourMessagesReceiveSpecificCorrectionAndKeepTheValidatedCheckpoint()
    {
        var checkpoint = new ReadCheckpoint();
        var messages = Enumerable.Range(0, 64).Select(index => new AcademicNotice(
            new("m" + index, "g", "群聊", Sent.AddSeconds(index)), "独立原文" + index)).ToArray();
        var attempts = 0;
        string? originalInstructions = null;
        var client = new CallbackClient(request =>
        {
            Assert.Equal(messages.Select(message => message.Text), request.Evidence.Select(evidence => evidence.Text));
            if (++attempts == 1)
            {
                originalInstructions = request.Question;
                return TooManyCitations(request);
            }
            Assert.NotNull(originalInstructions);
            Assert.StartsWith(originalInstructions, request.Question);
            var correction = request.Question[originalInstructions.Length..];
            Assert.Contains("citations", correction, StringComparison.Ordinal);
            Assert.Contains("8", correction, StringComparison.Ordinal);
            return ReplyForEverySource(request);
        });
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh");

        var result = await reader.ReadBatchAsync("g", messages, null, default, checkpoint);

        Assert.Equal(2, client.CallCount);
        Assert.Equal(64, result.ReadMessageCount);
        Assert.Equal(messages.Select(message => message.Source.MessageId), result.Citations.Select(citation => citation.MessageId));
        var saved = Assert.IsType<AcademicGroupBackgroundBatch>(Assert.Single(checkpoint.Nodes).Value.Batch);
        Assert.Equal(64, saved.ReadMessageCount);
        Assert.Equal(64, saved.Citations.Length);
        await reader.ReadBatchAsync("g", messages, null, default, checkpoint);
        Assert.Equal(2, client.CallCount);
    }

    [Fact]
    public async Task FailedSmallBatchCorrectionSplitsToEightAndSavesEverySourceWithoutTruncation()
    {
        var checkpoint = new ReadCheckpoint();
        var messages = Enumerable.Range(0, 16).Select(index => new AcademicNotice(
            new("m" + index, "g", "群聊", Sent.AddSeconds(index)), "独立原文" + index)).ToArray();
        var parentAttempts = 0;
        var childBodies = new List<string>();
        var client = new CallbackClient(request =>
        {
            if (request.Evidence.Count == 16)
            {
                parentAttempts++;
                return TooManyCitations(request);
            }
            Assert.Equal(8, request.Evidence.Count);
            childBodies.AddRange(request.Evidence.Select(evidence => evidence.Text));
            return ReplyForEverySource(request);
        });
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh");

        var result = await reader.ReadBatchAsync("g", messages, null, default, checkpoint);

        Assert.Equal(2, parentAttempts);
        Assert.Equal(4, client.CallCount);
        Assert.Equal(messages.Select(message => message.Text), childBodies);
        Assert.Equal(16, result.ReadMessageCount);
        Assert.Equal(messages.Select(message => message.Source.MessageId), result.Citations.Select(citation => citation.MessageId));
        Assert.Equal(3, checkpoint.Nodes.Count);
        Assert.Single(checkpoint.Nodes.Values, node => node.Batch is null);
        Assert.Equal(16, checkpoint.Nodes.Values.Sum(node => node.Batch?.ReadMessageCount ?? 0));
        await reader.ReadBatchAsync("g", messages, null, default, checkpoint);
        Assert.Equal(4, client.CallCount);
    }

    [Fact]
    public async Task RepeatedInvalidLeafStopsAfterOneCorrectionWithoutMarkingItRead()
    {
        var checkpoint = new ReadCheckpoint();
        var messages = Enumerable.Range(0, 8).Select(index => new AcademicNotice(
            new("m" + index, "g", "群聊", Sent.AddSeconds(index)), "独立原文" + index)).ToArray();
        var client = new CallbackClient(_ => """[{"topic":"无效主题","summary":"不能跳过的内容","kind":"context","citations":[{"record_id":"r1","quote":"独立原文0"}],"replaces":null}]""");

        var error = await Assert.ThrowsAsync<LocalAiException>(() =>
            new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh")
                .ReadBatchAsync("g", messages, null, default, checkpoint));

        Assert.Equal("background_invalid_fields", error.Code);
        var detail = Assert.IsType<string>(AcademicGroupBackgroundReader.DescribeValidationFailure(error));
        Assert.Contains("topic", detail, StringComparison.Ordinal);
        Assert.Equal(2, client.CallCount);
        Assert.Empty(checkpoint.Nodes);
    }

    [Fact]
    public async Task MergeRetriesAnInvalidQuoteBeforeSavingTheValidatedResult()
    {
        var checkpoint = new Checkpoint();
        string? originalInstructions = null;
        var attempts = 0;
        var client = new CallbackClient(request =>
        {
            Assert.Equal("通知原文0", Assert.Single(request.Evidence).Text);
            if (++attempts == 1)
            {
                originalInstructions = request.Question;
                return """[{"topic":"事项判断","summary":"通知","kind":"context","citations":[{"record_id":"r1","quote":"虚构的原文"}],"replaces":null}]""";
            }
            Assert.NotNull(originalInstructions);
            Assert.StartsWith(originalInstructions, request.Question);
            Assert.False(string.IsNullOrWhiteSpace(request.Question[originalInstructions.Length..]));
            Assert.DoesNotContain("虚构的原文", request.Question, StringComparison.Ordinal);
            return Reply(request);
        });
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh");

        var result = await reader.SynthesizeAsync("g", "群聊", Batches(1), null, checkpoint: checkpoint);

        Assert.Equal(2, client.CallCount);
        Assert.Single(checkpoint.Nodes);
        Assert.Equal("通知原文0", Assert.Single(result.Citations).Quote);
    }

    [Fact]
    public async Task CompletedMergeNodesSurviveCancellationAndResume()
    {
        using var cancellation = new CancellationTokenSource();
        var checkpoint = new Checkpoint();
        var first = new CallbackClient(request =>
        {
            if (checkpoint.Nodes.Count == 1) cancellation.Cancel();
            return Reply(request);
        });
        var batches = Batches(17);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new AcademicGroupBackgroundReader(first, "gpt-6-astra", "xhigh")
                .SynthesizeAsync("g", "群聊", batches, "用户资料", cancellation.Token, checkpoint));
        Assert.Single(checkpoint.Nodes);

        var resumed = new CallbackClient(Reply);
        var result = await new AcademicGroupBackgroundReader(resumed, "gpt-6-astra", "xhigh")
            .SynthesizeAsync("g", "群聊", batches, "用户资料", checkpoint: checkpoint);

        Assert.Equal(1700, result.ReadMessageCount);
        Assert.Equal(3, resumed.CallCount); // two missing first-level nodes, then the final merge.
        Assert.Equal(4, checkpoint.Nodes.Count);
        var finished = new CallbackClient(_ => throw new InvalidOperationException("A finished merge must use its checkpoints."));
        var readback = await new AcademicGroupBackgroundReader(finished, "gpt-6-astra", "xhigh")
            .SynthesizeAsync("g", "群聊", batches, "用户资料", checkpoint: checkpoint);
        Assert.Equal(result, readback);
        Assert.Equal(0, finished.CallCount);
    }

    [Fact]
    public async Task ChangedProfileAndModelCannotReuseOldMergeResults()
    {
        var checkpoint = new Checkpoint();
        var batches = Batches(1);
        var client = new CallbackClient(Reply);
        await new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh")
            .SynthesizeAsync("g", "群聊", batches, "未报名", checkpoint: checkpoint);
        await new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh")
            .SynthesizeAsync("g", "群聊", batches, "已报名", checkpoint: checkpoint);
        await new AcademicGroupBackgroundReader(client, "gpt-6-astra", "high")
            .SynthesizeAsync("g", "群聊", batches, "已报名", checkpoint: checkpoint);
        await new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "high")
            .SynthesizeAsync("g", "群聊", batches, "已报名", checkpoint: checkpoint);

        Assert.Equal(4, client.CallCount);
        Assert.Equal(4, checkpoint.Nodes.Count);
        Assert.All(checkpoint.Nodes.Keys, key => Assert.Matches("^[0-9A-F]{64}$", key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorruptCheckpointCountOrQuoteCannotMarkSynthesisComplete(bool changeCount)
    {
        var checkpoint = new Checkpoint();
        var batches = Batches(1);
        var client = new CallbackClient(Reply);
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh");
        await reader.SynthesizeAsync("g", "群聊", batches, null, checkpoint: checkpoint);
        var key = Assert.Single(checkpoint.Nodes).Key;
        var saved = checkpoint.Nodes[key];
        checkpoint.Nodes[key] = changeCount ? saved with { ReadMessageCount = 0 }
            : saved with { Citations = [new("m0", "伪造引用", Sent)] };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.SynthesizeAsync("g", "群聊", batches, null, checkpoint: checkpoint));
        Assert.Equal(1, client.CallCount);
    }

    [Fact]
    public async Task EveryMergeUsesWholeArchiveNewestTimeRatherThanItsLocalChunkTime()
    {
        var batches = Batches(17);
        var newest = batches[^1].Citations[0].SentAtUtc;
        var client = new CallbackClient(request =>
        {
            using var context = JsonDocument.Parse(request.Evidence[0].AcademicLearningContext!);
            Assert.Equal(newest, context.RootElement.GetProperty("archive_latest_source_at").GetDateTimeOffset());
            return Reply(request);
        });

        await new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh")
            .SynthesizeAsync("g", "群聊", batches, null);

        Assert.Equal(4, client.CallCount);
    }

    [Fact]
    public async Task QuietGroupUsesPersistedRunDateDuringBothReadingAndSynthesis()
    {
        var firstRun = Sent.AddMonths(3);
        var checkpoint = new Checkpoint();
        var dates = new List<DateTimeOffset>();
        var client = new CallbackClient(request =>
        {
            using var context = JsonDocument.Parse(request.Evidence[0].AcademicLearningContext!);
            dates.Add(context.RootElement.GetProperty("summary_as_of").GetDateTimeOffset());
            Assert.Contains("summary_as_of", request.Question, StringComparison.Ordinal);
            return Reply(request);
        });
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh", firstRun);
        var batch = await reader.ReadBatchAsync("g",
            [new(new("m1", "g", "长期安静的群", Sent), "本周报名截止")], null);
        await reader.SynthesizeAsync("g", "长期安静的群", [batch], null, checkpoint: checkpoint);
        Assert.Equal(new[] { firstRun, firstRun }, dates);

        await new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh", firstRun.AddDays(1))
            .SynthesizeAsync("g", "长期安静的群", [batch], null, checkpoint: checkpoint);
        Assert.Equal(3, client.CallCount);
        Assert.Equal(firstRun.AddDays(1), dates[^1]);
    }

    [Theory]
    [InlineData("summary")]
    [InlineData("citations")]
    [InlineData("citation")]
    [InlineData("questions")]
    [InlineData("clarifications")]
    public async Task MalformedSavedBatchFailsAsInvalidDataBeforeCallingModel(string missing)
    {
        var batch = Batches(1)[0];
        batch = missing switch
        {
            "summary" => batch with { Summary = null! },
            "citations" => batch with { Citations = null! },
            "citation" => batch with { Citations = [null!] },
            "questions" => batch with { Questions = null! },
            _ => batch with { Clarifications = null! }
        };
        var client = new CallbackClient(Reply);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh")
                .SynthesizeAsync("g", "群聊", [batch], null));

        Assert.Equal(0, client.CallCount);
    }

    private static AcademicGroupBackgroundBatch[] Batches(int count) => Enumerable.Range(0, count)
        .Select(index => new AcademicGroupBackgroundBatch("背景" + index, [],
            [new("m" + index, "通知原文" + index, Sent.AddDays(index))], 100)).ToArray();

    private static string Reply(AiRequest request) => JsonSerializer.Serialize(new[] { new
    {
        topic = "事项判断", summary = "最近正在办理活动报名，旧通知保留为历史背景。", kind = "context",
        citations = new[] { new { record_id = "r1", quote = request.Evidence[0].Text } }, replaces = (string?)null
    } });

    private static string TooManyCitations(AiRequest request) => JsonSerializer.Serialize(new[] { new
    {
        topic = "事项判断", summary = "包含多处依据的原始通知", kind = "context",
        citations = Enumerable.Range(0, 9).Select(index => new
            { record_id = "r" + (index + 1), quote = request.Evidence[index].Text }).ToArray(),
        replaces = (string?)null
    } });

    private static string ReplyForEverySource(AiRequest request) => JsonSerializer.Serialize(
        request.Evidence.Select((evidence, index) => new { record_id = "r" + (index + 1), quote = evidence.Text })
            .Chunk(8).Select(citations => new
            { topic = "事项判断", summary = "本批原文中的通知事项", kind = "context", citations, replaces = (string?)null }));

    private sealed class Checkpoint : IAcademicGroupBackgroundSynthesisCheckpoint
    {
        internal Dictionary<string, AcademicGroupBackgroundBatch> Nodes { get; } = new(StringComparer.Ordinal);
        public AcademicGroupBackgroundBatch? Read(string key) => Nodes.GetValueOrDefault(key);
        public void Save(string key, AcademicGroupBackgroundBatch batch) => Nodes.Add(key, batch);
    }

    private sealed class ReadCheckpoint : IAcademicGroupBackgroundReadCheckpoint
    {
        internal Dictionary<string, AcademicGroupBackgroundReadCheckpoint> Nodes { get; } = new(StringComparer.Ordinal);
        public AcademicGroupBackgroundReadCheckpoint? Read(string key) => Nodes.GetValueOrDefault(key);
        public void Save(string key, AcademicGroupBackgroundReadCheckpoint checkpoint) => Nodes.Add(key, checkpoint);
    }

    private sealed class CallbackClient(Func<AiRequest, string> response) : ILocalAiClient
    {
        internal int CallCount { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6-astra")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult(new AiCompletion(response(request), AiCompletionStatus.Completed, "stop"));
        }
    }
}
