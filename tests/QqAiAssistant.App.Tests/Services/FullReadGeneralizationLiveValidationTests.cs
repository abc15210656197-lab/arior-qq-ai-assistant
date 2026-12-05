using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadGeneralizationLiveValidationFactAttribute : FactAttribute
{
    public FullReadGeneralizationLiveValidationFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_GENERALIZATION_VALIDATION") != "1")
            Skip = "Explicit opt-in only: two independent real Codex questions over a fixed synthetic input file; no QQ archive access.";
    }
}

/// <summary>
/// Reads only synthetic-input.json, never the independently frozen expected results.
/// Each question gets an isolated scope, one extraction and at most one quote repair.
/// The runner explicitly requests one review when the completed answer contains findings.
/// Success here means structural completion only; a separate reviewer assesses semantic quality.
/// </summary>
public sealed class FullReadGeneralizationLiveValidationTests(ITestOutputHelper output)
{
    private const string DefaultInputPath = @"D:\QQ-AI-Assistant\Audit\20261111-generalization\synthetic-input.json";
    private const string Model = "gpt-6.1-terra";
    private const string Effort = "medium";
    private static readonly TimeSpan QuestionTimeout = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [Fact]
    public void PromptRegressionMaterialCanBePlannedOfflineWithEverySourceAndReply()
    {
        var inputPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "FullReadPromptRegression", "synthetic-input.json");
        var fixture = JsonSerializer.Deserialize<SyntheticInput>(File.ReadAllBytes(inputPath), JsonOptions)
            ?? throw new InvalidDataException("The prompt regression input must contain one JSON object.");
        var material = CaptureMaterial(fixture);
        var manager = new ActiveQueryScopeManager();
        var scope = new QueryScope(material.Messages.Select(message => message.GroupId),
            material.Messages.Min(message => message.ServerTimestampUtc), fixture.AsOf.AddTicks(1));
        var proposal = manager.Propose(scope);
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var store = new SyntheticStore(material.Messages);
        var planner = new FullReadPlanner(manager, store, timeProvider: new FixedTimeProvider(fixture.AsOf));

        var plan = planner.Build(active.Generation, "总结", workspaceMemory: fixture.Background);

        Assert.Equal(12, plan.MessageCount);
        Assert.Equal(3, material.Messages.Select(message => message.GroupId).Distinct().Count());
        var evidence = Assert.Single(plan.Batches).Evidence.ToDictionary(item => item.MessageId);
        Assert.Equal(material.Mapping.Select(item => item.CanonicalId).Order(), evidence.Keys.Order());
        foreach (var item in material.Mapping)
        {
            Assert.Equal(item.ConversationId, evidence[item.CanonicalId].Metadata?.GroupId);
            Assert.Equal(item.ReplyToCanonicalIds, evidence[item.CanonicalId].ReplyToMessageIds);
        }
        Assert.Single(material.Mapping, item => item.Kind == "image");
        Assert.Equal(1, store.ScopedReads);
        Assert.Equal(0, store.UnscopedReads);
    }

    [FullReadGeneralizationLiveValidationFact]
    public async Task IndependentSummaryAndOpenItemsCompleteStructurallyOnSyntheticMaterial()
    {
        // Also guard direct invocation, rather than relying only on test discovery's Skip value.
        Assert.Equal("1", Environment.GetEnvironmentVariable("QQAI_RUN_GENERALIZATION_VALIDATION"));
        var outputRoot = Environment.GetEnvironmentVariable("QQAI_GENERALIZATION_VALIDATION_OUTPUT");
        Assert.False(string.IsNullOrWhiteSpace(outputRoot),
            "Set QQAI_GENERALIZATION_VALIDATION_OUTPUT to the synthetic validation artifact root.");
        Assert.True(Path.IsPathFullyQualified(outputRoot!), "The artifact root must be an absolute path.");

        var inputPath = Environment.GetEnvironmentVariable("QQAI_GENERALIZATION_VALIDATION_INPUT") ?? DefaultInputPath;
        Assert.True(Path.IsPathFullyQualified(inputPath));
        var inputBytes = await File.ReadAllBytesAsync(inputPath);
        var inputHash = Convert.ToHexString(SHA256.HashData(inputBytes));
        var fixture = JsonSerializer.Deserialize<SyntheticInput>(inputBytes, JsonOptions)
            ?? throw new InvalidDataException("The synthetic input must contain one JSON object.");
        var material = CaptureMaterial(fixture);
        var runId = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(Path.GetFullPath(outputRoot!), runId);
        Assert.False(Directory.Exists(directory), "A validation run must never reuse an artifact directory.");
        Directory.CreateDirectory(directory);

        // Save provenance, exact input bytes and the identity mapping before any model request.
        await WriteBytesNewAsync(directory, "00-synthetic-input.json", inputBytes);
        await WriteJsonNewAsync(directory, "01-input-manifest.json", new
        {
            RunId = runId,
            InputPath = inputPath,
            InputSha256 = inputHash,
            InputByteCount = inputBytes.Length,
            SyntheticAsOf = fixture.AsOf,
            MessageCount = material.Messages.Count,
            ConversationCount = material.Messages.Select(message => message.GroupId).Distinct(StringComparer.Ordinal).Count(),
            Provenance = "Explicitly synthetic validation material, identities and reply relationships; not actual QQ messages.",
            ExpectedResultsRead = false,
            ProductionArchiveRead = false,
            ProductionWorkflowStateWritten = false,
            SemanticQualityAssessed = false,
            Model,
            ReasoningEffort = Effort,
            MaximumRequestsPerQuestion = 3,
            MaximumQuestionSeconds = QuestionTimeout.TotalSeconds,
            CanonicalIdMapping = material.Mapping,
            ReplyRepresentation = "Only fixture-authored replyToIds become canonical ReplyReference metadata. The displayed [合成回复] prefix is generated metadata, not part of the input text.",
            ImageBoundary = "Image rows remain text placeholders; no image/file tools, media content, or external sources are provided."
        });
        await WriteJsonNewAsync(directory, "02-canonical-messages.json", material.Messages);
        output.WriteLine("Synthetic generalization artifacts: " + directory);

        var questions = new[]
        {
            (Directory: "01-summary", Question: "总结"),
            (Directory: "02-open-items", Question: "只列截至提问时间仍需办理、尚未完成的事项")
        };
        var outcomes = new List<QuestionOutcome>();
        foreach (var question in questions)
        {
            // These are two separately requested questions, not retries of a failed question.
            outcomes.Add(await RunQuestionAsync(directory, question.Directory, question.Question,
                fixture, material.Messages, inputHash));
        }

        await WriteJsonNewAsync(directory, "99-run-report.json", new
        {
            RunId = runId,
            InputSha256 = inputHash,
            SyntheticAsOf = fixture.AsOf,
            Model,
            ReasoningEffort = Effort,
            SemanticQualityAssessed = false,
            EvaluationBoundary = "Only completion, scope, source identity, request count and usage structure are checked. No expected facts, coverage keywords or correctness scores are loaded or asserted.",
            Questions = outcomes,
            ActualModelCalls = outcomes.Sum(item => item.ActualModelCalls),
            AllQuestionsStructurallyCompleted = outcomes.All(item => item.StructurallyCompleted)
        });
        Assert.All(outcomes, outcome => Assert.True(outcome.StructurallyCompleted,
            outcome.Question + ": " + outcome.Failure));
    }

    private async Task<QuestionOutcome> RunQuestionAsync(string runDirectory, string name, string question,
        SyntheticInput fixture, IReadOnlyList<CanonicalMessage> messages, string inputHash)
    {
        var directory = Path.Combine(runDirectory, name);
        Directory.CreateDirectory(directory);
        var startedAt = DateTimeOffset.UtcNow;
        var watch = Stopwatch.StartNew();
        using var timeout = new CancellationTokenSource(QuestionTimeout);
        var manager = new ActiveQueryScopeManager();
        var scope = new QueryScope(messages.Select(message => message.GroupId),
            messages.Min(message => message.ServerTimestampUtc), fixture.AsOf.AddTicks(1));
        var proposal = manager.Propose(scope);
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var store = new SyntheticStore(messages);
        var planner = new FullReadPlanner(manager, store, timeProvider: new FixedTimeProvider(fixture.AsOf));
        var client = new BoundedRecordingClient(directory, output);
        var callbackAttempts = 0;
        var service = new FullReadAiService(client, planner, token =>
        {
            token.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref callbackAttempts) > 3)
                throw new InvalidOperationException("Synthetic validation permits at most three model requests per question.");
            return Task.CompletedTask;
        });
        FullReadAiResult? result = null;
        FullReadAiResult? reviewed = null;
        Exception? failure = null;
        AiQuestionBudgetStatus? failureBudget = null;
        var structurallyCompleted = false;
        try
        {
            var prepared = await service.PrepareAsync(active.Generation, Model, question, timeout.Token,
                conversationTurns: [], budgetSettings: new AiQuestionBudgetSettings(), reasoningEffort: Effort,
                attachmentEvidence: [], workspaceMemory: fixture.Background, dynamicContextMemory: null);
            await WriteJsonNewAsync(directory, "00-preparation.json", new
            {
                Question = question,
                SyntheticAsOf = fixture.AsOf,
                Scope = scope,
                prepared.Preview,
                prepared.ReasoningEffort,
                InputSha256 = inputHash,
                ConversationTurns = Array.Empty<AiConversationTurn>(),
                WorkspaceMemory = fixture.Background
            });
            // This runner is deliberately one original request, not a multi-batch benchmark.
            Assert.Equal(1, prepared.Preview.OriginalBatchCount);
            Assert.Equal(1, prepared.Preview.KnownOriginalRequests);
            Assert.Equal(messages.Count, prepared.Preview.MessageCount);
            result = await service.ExecutePreparedAsync(prepared, cancellationToken: timeout.Token);

            // Preserve the complete returned object even if a subsequent structural assertion fails.
            await WriteJsonNewAsync(directory, "result.json", new
            {
                Question = question,
                Model,
                ReasoningEffort = Effort,
                SyntheticAsOf = fixture.AsOf,
                StartedAtUtc = startedAt,
                CompletedAtUtc = DateTimeOffset.UtcNow,
                ElapsedSeconds = watch.Elapsed.TotalSeconds,
                InputSha256 = inputHash,
                SemanticQualityAssessed = false,
                Result = result
            });
            await WriteTextNewAsync(directory, "answer.md", RenderResult(question, fixture.AsOf, startedAt,
                watch.Elapsed, result));

            Assert.Equal(AiCompletionStatus.Completed, result.Completion.Status);
            Assert.Equal("stop", result.Completion.FinishReason);
            Assert.False(string.IsNullOrWhiteSpace(result.Completion.Answer));
            Assert.Equal(messages.Count, result.TotalMessages);
            Assert.Equal(messages.Count, result.ProcessedMessages);
            Assert.InRange(result.RequestCount, 1, 3);
            Assert.Equal(0, result.ReviewRequestCount);
            Assert.Equal(client.Calls, result.RequestCount);
            Assert.Equal(result.RequestCount, result.UsageReportedRequests);
            Assert.NotNull(result.TokenUsage);
            Assert.True(result.FindingCount is >= 0);
            var allowedIds = messages.Select(message => message.MessageId).ToHashSet(StringComparer.Ordinal);
            Assert.All(result.SourceEvidence, source => Assert.Contains(source.MessageId, allowedIds));
            if (result.FindingCount > 0)
            {
                var snapshot = Assert.IsType<FullReadReviewSnapshot>(result.ReviewSnapshot);
                client.AllowManualReview();
                reviewed = await snapshot.ReviewAsync(timeout.Token);
                await WriteJsonNewAsync(directory, "review-result.json", reviewed);
                Assert.Equal(1, reviewed.ReviewRequestCount);
                Assert.Equal(1, reviewed.RequestCount);
                Assert.Equal(1, reviewed.UsageReportedRequests);
                Assert.Equal(result.RequestCount + reviewed.RequestCount, client.Calls);
                Assert.Equal(messages.Count, reviewed.ProcessedMessages);
                Assert.All(reviewed.SourceEvidence, source => Assert.Contains(source.MessageId, allowedIds));
            }
            else
            {
                Assert.Null(result.ReviewSnapshot);
            }
            Assert.Equal(1, store.ScopedReads);
            Assert.Equal(0, store.UnscopedReads);
            structurallyCompleted = true;
        }
        catch (Exception exception)
        {
            failure = exception;
            failureBudget = (exception as IAiQuestionBudgetFailure)?.BudgetStatus;
            // No automatic rerun. Any returned synthetic raw response is already preserved by the client.
            await WriteJsonNewAsync(directory, "failure.json", new
            {
                Question = question,
                Type = exception.GetType().FullName,
                Code = exception is LocalAiException local ? local.Code
                    : exception is AiQuestionBudgetException budget ? budget.Code : null,
                exception.Message,
                TimedOut = timeout.IsCancellationRequested,
                BudgetStatus = failureBudget,
                ActualModelCalls = client.Calls,
                BeforeRequestAttempts = callbackAttempts,
                CompletedResultSaved = result is not null,
                SemanticQualityAssessed = false
            });
        }
        finally
        {
            watch.Stop();
            manager.Revoke();
        }
        var usage = new AiTokenUsageAccumulator();
        usage.Add(result?.TokenUsage);
        usage.Add(reviewed?.TokenUsage);
        var outcome = new QuestionOutcome(question, structurallyCompleted, startedAt, DateTimeOffset.UtcNow,
            watch.Elapsed.TotalSeconds, client.Calls, callbackAttempts, usage.Usage,
            result?.BudgetStatus, reviewed?.BudgetStatus, failureBudget,
            failure is null ? null : failure.GetType().Name + ": " + failure.Message);
        await WriteJsonNewAsync(directory, "receipt.json", outcome);
        output.WriteLine($"{name}: structural completion={structurallyCompleted}; calls={client.Calls}; {watch.Elapsed.TotalSeconds:F1}s");
        return outcome;
    }

    private static CapturedMaterial CaptureMaterial(SyntheticInput input)
    {
        if (input.AsOf == default || input.Background is null || input.Messages is not { Length: > 0 })
            throw new InvalidDataException("Synthetic input requires asOf, background and a nonempty messages array.");
        var byInputId = new Dictionary<string, SyntheticMessage>(StringComparer.Ordinal);
        var identities = new Dictionary<string, MessageIdentity>(StringComparer.Ordinal);
        foreach (var message in input.Messages)
        {
            if (message is null || string.IsNullOrWhiteSpace(message.Id) || string.IsNullOrWhiteSpace(message.ConversationId) ||
                string.IsNullOrWhiteSpace(message.ConversationName) || string.IsNullOrWhiteSpace(message.SenderId) ||
                string.IsNullOrWhiteSpace(message.SenderName) || string.IsNullOrEmpty(message.Text) ||
                message.At == default || message.At > input.AsOf || message.Kind is not ("text" or "image"))
                throw new InvalidDataException("A synthetic message has missing fields, an unknown kind or a timestamp after asOf.");
            if (!byInputId.TryAdd(message.Id, message))
                throw new InvalidDataException("Synthetic input message IDs must be unique.");
            identities.Add(message.Id, MessageIdentity.CreateStableNative(message.ConversationId, message.Id));
        }

        var messages = new List<CanonicalMessage>(input.Messages.Length);
        var mapping = new List<CanonicalIdMapping>(input.Messages.Length);
        foreach (var message in input.Messages)
        {
            var replyIds = message.ReplyToIds ?? [];
            if (replyIds.Distinct(StringComparer.Ordinal).Count() != replyIds.Length)
                throw new InvalidDataException("Synthetic replyToIds must not contain duplicate targets.");
            var elements = new List<MessageElement>();
            foreach (var targetId in replyIds)
            {
                if (!byInputId.TryGetValue(targetId, out var target) || targetId == message.Id ||
                    target.ConversationId != message.ConversationId || target.At > message.At)
                    throw new InvalidDataException("Synthetic replies must name an existing earlier message in the same conversation.");
                elements.Add(new(elements.Count, MessageElementKind.ReplyReference, "[合成回复]\n",
                    new Dictionary<string, string> { ["message_id"] = identities[targetId].MessageId }));
            }
            elements.Add(new(elements.Count, message.Kind == "image" ? MessageElementKind.Image : MessageElementKind.Text,
                message.Text));
            // Opaque fixture conversation IDs are intentionally not presented as live QQ account identities.
            messages.Add(new(identities[message.Id], message.ConversationId, message.ConversationName,
                message.SenderId, message.SenderName, message.At, message.At, message.At, elements));
            mapping.Add(new(message.Id, identities[message.Id].MessageId, message.ConversationId, message.Kind,
                message.Text, replyIds, replyIds.Select(id => identities[id].MessageId).ToArray()));
        }
        return new(messages.AsReadOnly(), mapping.AsReadOnly());
    }

    private static string RenderResult(string question, DateTimeOffset asOf, DateTimeOffset started,
        TimeSpan elapsed, FullReadAiResult result)
    {
        var text = new StringBuilder("# 合成材料验证结果\n\n");
        text.Append("问题：").AppendLine(question).AppendLine();
        text.Append("合成提问时间：").AppendLine(asOf.ToString("O"));
        text.Append("实际开始时间：").AppendLine(started.ToString("O"));
        text.Append("模型：").Append(Model).Append(" / ").AppendLine(Effort);
        text.Append("耗时：").Append(elapsed.TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture))
            .Append(" 秒；模型请求：").AppendLine(result.RequestCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        text.Append("用量：").AppendLine(JsonSerializer.Serialize(result.TokenUsage, JsonOptions));
        text.AppendLine("本测试只检查结构完成，尚未评价语义准确性或覆盖率。材料、身份和回复关系均为合成构造。");
        text.AppendLine().AppendLine("## 完整回答").AppendLine().AppendLine(result.Completion.Answer);
        text.AppendLine().AppendLine("## 范围与完成说明").AppendLine().AppendLine(result.Notice);
        text.AppendLine().AppendLine("## 引用").AppendLine().AppendLine(result.Citations);
        text.AppendLine().AppendLine("完整 FullReadAiResult、保留来源和用量记录见同目录 result.json；原始请求及模型响应也仅包含该合成材料。");
        return text.ToString();
    }

    private static async Task WriteBytesNewAsync(string directory, string name, byte[] content)
    {
        await using var stream = new FileStream(Path.Combine(directory, name), FileMode.CreateNew,
            FileAccess.Write, FileShare.Read, 4096, useAsync: true);
        await stream.WriteAsync(content);
    }
    private static Task WriteTextNewAsync(string directory, string name, string value) =>
        WriteBytesNewAsync(directory, name, Encoding.UTF8.GetBytes(value));
    private static Task WriteJsonNewAsync(string directory, string name, object value) =>
        WriteBytesNewAsync(directory, name, JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions));

    private sealed record SyntheticInput(DateTimeOffset AsOf, string Background, SyntheticMessage[] Messages);
    private sealed record SyntheticMessage(string Id, string ConversationId, string ConversationName,
        string SenderId, string SenderName, DateTimeOffset At, string Text, string Kind, string[]? ReplyToIds = null);
    private sealed record CanonicalIdMapping(string InputId, string CanonicalId, string ConversationId,
        string Kind, string OriginalText, IReadOnlyList<string> ReplyToInputIds, IReadOnlyList<string> ReplyToCanonicalIds);
    private sealed record CapturedMaterial(IReadOnlyList<CanonicalMessage> Messages, IReadOnlyList<CanonicalIdMapping> Mapping);
    private sealed record QuestionOutcome(string Question, bool StructurallyCompleted, DateTimeOffset StartedAtUtc,
        DateTimeOffset CompletedAtUtc, double ElapsedSeconds, int ActualModelCalls, int BeforeRequestAttempts,
        AiTokenUsage? TokenUsage, AiQuestionBudgetStatus? BudgetStatus,
        AiQuestionBudgetStatus? ManualReviewBudgetStatus, AiQuestionBudgetStatus? FailureBudgetStatus, string? Failure);

    private sealed class FixedTimeProvider(DateTimeOffset asOf) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => asOf.ToUniversalTime();
    }

    private sealed class SyntheticStore(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public int ScopedReads { get; private set; }
        public int UnscopedReads { get; private set; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages()
        {
            UnscopedReads++;
            throw new InvalidOperationException("Unscoped reads are forbidden in synthetic validation.");
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope)
        {
            ScopedReads++;
            return messages.Where(message => scope.Contains(message.GroupId, message.ServerTimestampUtc)).ToArray();
        }
    }

    private sealed class BoundedRecordingClient(string directory, ITestOutputHelper output)
        : ILocalAiClient, ILocalAiRequestInputSizer
    {
        private readonly CodexCliAiClient _inner = new();
        public int Calls { get; private set; }
        private bool _repaired;
        private bool _reviewed;
        private bool _noFindingsAnswer;
        private bool _manualReviewRequested;
        internal void AllowManualReview() => _manualReviewRequested = true;
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            _inner.GetModelsAsync(cancellationToken);
        public long GetInputUtf8ByteUpperBound(AiRequest request) => _inner.GetInputUtf8ByteUpperBound(request);

        public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var allowed = Calls == 0 ? FullReadReviewTestReply.IsExtraction(request)
                : _reviewed || _noFindingsAnswer ? false
                : _manualReviewRequested ? request.IsEvidenceReview
                : request.IsNoFindingsAnswer ||
                  request.FullReadResponse == FullReadResponseKind.Findings && request.IsQuoteRepair && !_repaired;
            if (Calls >= 3 || !allowed)
                throw new InvalidOperationException("Only one extraction, one optional quote repair and either an explicitly requested review or a no-findings answer are permitted.");
            _repaired |= request.IsQuoteRepair;
            _reviewed |= request.IsEvidenceReview;
            _noFindingsAnswer |= request.IsNoFindingsAnswer;
            Assert.Equal(Model, request.ModelId);
            Assert.Equal(request.IsQuoteRepair || request.IsNoFindingsAnswer ? "none" : Effort, request.ReasoningEffort);
            Assert.Empty(request.ConversationTurns);
            Assert.Null(request.DynamicContextMemory);
            var requestNumber = Calls + 1;
            var prefix = $"request-{requestNumber:D2}";
            await WriteJsonNewAsync(directory, prefix + ".json", new
            {
                Request = request,
                request.IsQuoteRepair,
                request.QuoteRepairTargets,
                request.IsEvidenceReview,
                request.ReviewFindings
            });
            var started = DateTimeOffset.UtcNow;
            var watch = Stopwatch.StartNew();
            Calls++;
            output.WriteLine($"{Path.GetFileName(directory)} {prefix}: {request.FullReadResponse}{(request.IsQuoteRepair ? " (quote repair)" : "")} started.");
            try
            {
                var response = await _inner.CompleteAsync(request, cancellationToken);
                await WriteJsonNewAsync(directory, prefix + "-response.json", new
                {
                    StartedAtUtc = started,
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                    ElapsedSeconds = watch.Elapsed.TotalSeconds,
                    Completion = response
                });
                return response;
            }
            catch (Exception exception)
            {
                await WriteJsonNewAsync(directory, prefix + "-failure.json", new
                {
                    StartedAtUtc = started,
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                    ElapsedSeconds = watch.Elapsed.TotalSeconds,
                    Type = exception.GetType().FullName,
                    Code = exception is LocalAiException local ? local.Code : null,
                    exception.Message,
                    Canceled = cancellationToken.IsCancellationRequested
                });
                throw;
            }
        }
    }
}
