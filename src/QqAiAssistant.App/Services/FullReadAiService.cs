using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

internal enum FullReadProgressKind
{
    Unspecified,
    ScopeKnown,
    BatchPrepared,
    BatchSent,
    BatchCompleted,
    BatchFailed,
    ProducerCompleted,
    ArrangementStarted
}

public sealed record FullReadProgress(int ProcessedMessages, int TotalMessages, int BatchIndex,
    int BatchCount, string Stage)
{
    public int ReceivedCharacters { get; init; }
    public string PreviewText { get; init; } = string.Empty;
    internal int SealedBatchCount { get; init; }
    internal int DispatchedBatchIndex { get; init; }
    internal FullReadPreparationPreview? Preparation { get; init; }
    internal FullReadProgressKind Kind { get; init; }
    internal int? OriginalMessageTotal { get; init; }
    internal int SentOriginalMessageCount { get; init; }
    internal long? EstimatedInputTokens { get; init; }
    internal long? ReportedInputTokens { get; init; }
    internal bool Reused { get; init; }
    internal bool SkippedLocally { get; init; }
}

public sealed record FullReadStageTimings
{
    public long ReadPhaseMs { get; init; }
    public long CriticalExtractionMs { get; init; }
    public long CriticalQuoteRepairMs { get; init; }
    public long CriticalReviewMs { get; init; }
    public long TotalExtractionMs { get; init; }
    public long TotalQuoteRepairMs { get; init; }
    public long TotalReviewMs { get; init; }
    public long ArrangementMs { get; init; }
    public long NoFindingsAnswerMs { get; init; }
    public int ExtractionRequests { get; init; }
    public int QuoteRepairRequests { get; init; }
    public int ReviewRequests { get; init; }
    public int ArrangementRequests { get; init; }
    public int NoFindingsAnswerRequests { get; init; }
    public bool UsedParallelBatches { get; init; }
}

public sealed record FullReadAiResult(AiCompletion Completion, string Notice, string Citations,
    int TotalMessages, int ProcessedMessages, int RequestCount)
{
    public IReadOnlyList<AiEvidence> SourceEvidence { get; init; } = [];
    public AiTokenUsage? TokenUsage { get; init; }
    public int UsageReportedRequests { get; init; }
    public AiQuestionBudgetStatus? BudgetStatus { get; init; }
    public int? FindingCount { get; init; }
    public int? PresentedFindingCount { get; init; }
    public int ReviewRequestCount { get; init; }
    public int ReviewAddedFindings { get; init; }
    public int ReviewReplacedFindings { get; init; }
    public int ReviewExcludedFindings { get; init; }
    public int PlannedBatchCount { get; init; }
    public int OriginalReadParts { get; init; }
    public FullReadStageTimings? StageTimings { get; init; }
    public FullReadReviewSnapshot? ReviewSnapshot { get; init; }
    public FullReadAnswerDraft? AnswerDraft { get; init; }
    internal FullReadPreparationPreview? StreamingPreparation { get; init; }
    internal TimeSpan StreamingPlanningDuration { get; init; }
    internal int ReusedReadParts { get; init; }
    internal IReadOnlySet<string> ReusedVisualSourceIds { get; init; } = System.Collections.Frozen.FrozenSet<string>.Empty;
}

/// <summary>
/// Reads every planned source segment before producing a range-wide answer. Validated findings
/// remain immutable derived material; the model can organise their IDs but cannot rewrite them.
/// This service never widens scope, samples messages, or treats a partial run as complete.
/// </summary>
public sealed partial class FullReadAiService(ILocalAiClient client, FullReadPlanner planner,
    Func<CancellationToken, Task>? beforeModelRequest = null)
{
    public const int MaximumModelRequests = 512;
    // Split until a single responsibility item. The per-run request cap bounds the total.
    public const int MaximumOutputSplitDepth = int.MaxValue;
    private static readonly Regex CitationPattern = new(@"\[message_id:([^\[\]\r\n]+)\]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    private readonly ILocalAiClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly FullReadPlanner _planner = FitPlanner(client, planner ?? throw new ArgumentNullException(nameof(planner)));
    private readonly Func<CancellationToken, Task>? _beforeModelRequest = beforeModelRequest;
    private ILocalAiClient? BaseClient { get; init; }
    private ILocalAiClient ReviewClient => BaseClient ?? _client;

    // A client whose request carries more than the generic sizer counts (a harness question: text
    // escaped again, engine prompt, tool rounds) gets smaller batches from the start; Fits still checks
    // its exact count before every request.
    private static FullReadPlanner FitPlanner(ILocalAiClient? client, FullReadPlanner planner)
    {
        var fitted = client is ILocalAiRequestInputLimit limit
            ? planner.WithInputByteBudget(limit.GetPlanningInputByteBudget(planner.InputByteBudget)) : planner;
        return fitted.WithVisualBudget(client as ILocalAiVisualBudget)
            .WithTokenBudget(client as ILocalAiTokenBudget);
    }

    public FullReadAiService WithClient(ILocalAiClient questionClient) =>
        new(questionClient, _planner, _beforeModelRequest) { BaseClient = ReviewClient };

    /// <summary>Originals one request of this client may carry; a targeted selection larger than this is read in batches instead.</summary>
    internal int InputByteBudget => _planner.InputByteBudget;

    public async Task<FullReadAiResult> AnswerAsync(Guid generation, string model, string question,
        IProgress<FullReadProgress>? progress = null, CancellationToken cancellationToken = default,
        IReadOnlyList<AiConversationTurn>? conversationTurns = null, AiQuestionBudgetSettings? budgetSettings = null,
        string? reasoningEffort = null, IReadOnlyList<AiEvidence>? attachmentEvidence = null, string? workspaceMemory = null,
        string? dynamicContextMemory = null, bool rejectDuplicateCitations = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new FullReadProgress(0, 0, 0, 0, "loading"));
        var prepared = await PrepareAsync(generation, model, question, cancellationToken,
            conversationTurns, budgetSettings, reasoningEffort, attachmentEvidence, workspaceMemory, dynamicContextMemory,
            rejectDuplicateCitations).ConfigureAwait(false);
        return await ExecutePreparedAsync(prepared, progress, cancellationToken).ConfigureAwait(false);
    }

    public Task<PreparedFullReadAnswer> PrepareAsync(Guid generation, string model, string question,
        CancellationToken cancellationToken = default, IReadOnlyList<AiConversationTurn>? conversationTurns = null,
        AiQuestionBudgetSettings? budgetSettings = null, string? reasoningEffort = null,
        IReadOnlyList<AiEvidence>? attachmentEvidence = null, string? workspaceMemory = null, string? dynamicContextMemory = null,
        bool rejectDuplicateCitations = false) =>
        PrepareWithBudgetAsync(generation, model, question, cancellationToken, conversationTurns, budgetSettings,
            reasoningEffort, attachmentEvidence, workspaceMemory, dynamicContextMemory, rejectDuplicateCitations: rejectDuplicateCitations);

    internal async Task<PreparedFullReadAnswer> PrepareWithBudgetAsync(Guid generation, string model, string question,
        CancellationToken cancellationToken = default, IReadOnlyList<AiConversationTurn>? conversationTurns = null,
        AiQuestionBudgetSettings? budgetSettings = null, string? reasoningEffort = null,
        IReadOnlyList<AiEvidence>? attachmentEvidence = null, string? workspaceMemory = null, string? dynamicContextMemory = null,
        AiQuestionBudgetLedger? questionBudget = null, bool questionAfterMaterial = false,
        bool meteredByHarness = false, bool rejectDuplicateCitations = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        // Freeze the caller's material selection before the first asynchronous archive read.
        var capturedAttachments = FullReadPlanner.CaptureAttachmentEvidence(attachmentEvidence);
        var capturedConversation = LocalAiRequestSizer.CaptureConversationTurns(conversationTurns);
        var activePlanner = _planner.WithTokenBudget(_client as ILocalAiTokenBudget, model);
        var plan = await Task.Run(() => activePlanner.Build(generation, question, cancellationToken, capturedConversation,
                capturedAttachments, workspaceMemory, dynamicContextMemory, questionAfterMaterial),
            cancellationToken).ConfigureAwait(false);
        EnsureCurrent(plan, cancellationToken);
        // Same condition as execution: offered QQ images/files are readable material even without text.
        var hasRequests = plan.EvidenceUnitCount != 0 && (plan.TextMessageCount != 0 || plan.AttachmentUnitCount != 0 || Media.Any);
        if (hasRequests && (plan.Batches.Count == 0 || plan.Batches.Count > MaximumModelRequests))
            throw Error("resource_limit");
        var budget = questionBudget ?? (budgetSettings is null ? null : new AiQuestionBudgetLedger(budgetSettings, InputByteUpperBound));
        long inputs = 0;
        long outputs = 0;
        if (hasRequests)
        {
            for (var index = 0; index < plan.Batches.Count; index++)
            {
                EnsureCurrent(plan, cancellationToken);
                var request = OriginalRequest(plan, model, index, reasoningEffort);
                if (budget is not null) request = request with { MaximumOutputTokens = budget.Settings.MaximumOutputTokens };
                inputs = checked(inputs + (budget?.InputReservation(request) ??
                    checked(InputByteUpperBound(request) + AiQuestionBudgetSettings.InputFramingReserve)));
                if (budget is not null) outputs = checked(outputs + budget.Settings.MaximumOutputTokens);
            }
        }
        EnsureCurrent(plan, cancellationToken);
        return new PreparedFullReadAnswer(this, plan, model, new(plan.EvidenceUnitCount, plan.Batches.Count,
            hasRequests ? plan.Batches.Count : 0, inputs, outputs, hasRequests && plan.Batches.Count > 1,
            budget?.Settings.TokenLimit, budget?.Settings.MaximumOutputTokens)
            {
                MayComposeNoFindingsAnswer = hasRequests && !ChatQuestionRouting.IsStandaloneSummary(plan.Question)
            }, meteredByHarness ? null : budget, reasoningEffort,
            budgetSettings ?? (questionBudget?.Settings.TokenLimit > 0 ? questionBudget.Settings : null))
        { RejectDuplicateCitations = rejectDuplicateCitations };
    }

    private bool IsPureVisualEvidence(IReadOnlyList<AiEvidence> batchEvidence) =>
        _client is ILocalAiVisualBudget visual &&
        batchEvidence.Count > 0 &&
        batchEvidence.All(item => item.IsReadOnlyOverlapContext || visual.TryGetVisualWeight(item.MessageId, out _, out _));

    public async Task<FullReadAiResult> ExecutePreparedAsync(PreparedFullReadAnswer prepared,
        IProgress<FullReadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        prepared.BeginExecution(this);
        return await ExecuteWithBudgetAsync(new(prepared.ModelId, prepared.Plan.Question, prepared.Budget,
            prepared.ReasoningEffort, prepared.ReviewBudgetSettings, prepared.RejectDuplicateCitations, Prepared: prepared), progress,
            cancellationToken).ConfigureAwait(false);
    }

    internal Task<FullReadAiResult> AnswerStreamingAsync(Guid generation, string model, string question,
        IProgress<FullReadProgress>? progress, CancellationToken cancellationToken,
        IReadOnlyList<AiConversationTurn>? conversationTurns = null, AiQuestionBudgetSettings? budgetSettings = null,
        string? reasoningEffort = null, IReadOnlyList<AiEvidence>? attachmentEvidence = null, string? workspaceMemory = null,
        string? dynamicContextMemory = null, AiQuestionBudgetLedger? questionBudget = null, bool questionAfterMaterial = false,
        bool meteredByHarness = false,
        Func<AiEvidence, CancellationToken, IAsyncEnumerable<AiEvidence>>? prepareForMessage = null,
        Func<CancellationToken, IAsyncEnumerable<AiEvidence>>? prepareIndependentAttachments = null,
        Func<FullReadPlan, bool, CancellationToken, AiAppendSession?>? prepareScopeAppendSession = null,
        Func<IReadOnlyList<AiEvidence>, CancellationToken, IAsyncDisposable>? beginMediaPrefetch = null,
        RetryCheckpoint? retry = null, bool rejectDuplicateCitations = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        cancellationToken.ThrowIfCancellationRequested();
        if (retry?.ScopeGeneration != generation) retry = null;
        var capturedAttachments = FullReadPlanner.CaptureAttachmentEvidence(attachmentEvidence);
        var capturedConversation = LocalAiRequestSizer.CaptureConversationTurns(conversationTurns);
        var activePlanner = _planner.WithTokenBudget(_client as ILocalAiTokenBudget, model);
        var budget = questionBudget ?? (budgetSettings is null ? null : new AiQuestionBudgetLedger(budgetSettings, InputByteUpperBound));
        var reviewBudgetSettings = budgetSettings ?? (questionBudget?.Settings.TokenLimit > 0 ? questionBudget.Settings : null);
        return ExecuteWithBudgetAsync(new(model, question.Trim(), meteredByHarness ? null : budget,
            reasoningEffort, reviewBudgetSettings, rejectDuplicateCitations,
            Produce: (emit, token) => activePlanner.BuildStreamingAsync(generation, question,
                prepareForMessage ?? ((_, _) => AsyncEnumerable.Empty<AiEvidence>()), emit, token, capturedConversation,
                capturedAttachments, workspaceMemory, dynamicContextMemory, questionAfterMaterial, prepareIndependentAttachments,
                beginMediaPrefetch, retry?.QuestionTime,
                onPreparingBatches: () => progress?.Report(new(0, 0, 0, 0, "preparing_batches")),
                onScopeKnown: progress is null ? null : count => progress.Report(new(0, 0, 0, 0, "scope_known")
                {
                    Kind = FullReadProgressKind.ScopeKnown,
                    OriginalMessageTotal = count
                })),
            PrepareScopeAppendSession: prepareScopeAppendSession, Retry: retry), progress, cancellationToken);
    }

    private sealed record ReadExecution(string Model, string Question, AiQuestionBudgetLedger? Budget,
        string? ReasoningEffort, AiQuestionBudgetSettings? ReviewBudgetSettings, bool RejectDuplicateCitations,
        PreparedFullReadAnswer? Prepared = null,
        Func<Func<FullReadPlan, FullReadBatch, CancellationToken, ValueTask>, CancellationToken, Task<FullReadPlan>>? Produce = null,
        Func<FullReadPlan, bool, CancellationToken, AiAppendSession?>? PrepareScopeAppendSession = null,
        RetryCheckpoint? Retry = null);

    private async Task<FullReadAiResult> ExecuteWithBudgetAsync(ReadExecution execution,
        IProgress<FullReadProgress>? progress, CancellationToken cancellationToken)
    {
        var budget = execution.Budget;
        try { return await ExecuteCoreAsync(execution, progress, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException exception) when (budget is not null)
        {
            budget.MarkInterrupted();
            throw new AiQuestionBudgetCanceledException(budget.Snapshot, exception, cancellationToken);
        }
        catch (AiQuestionBudgetException exception) when (budget is not null)
        {
            // A parallel reservation error may have been captured while a sibling was still
            // running. The producer has joined its readers by the time the error surfaces.
            budget.MarkInterrupted();
            var status = budget.Snapshot;
            if (status == exception.BudgetStatus) throw;
            throw new AiQuestionBudgetException(exception.Code,
                exception.Message.Replace(exception.BudgetStatus.Summary, "", StringComparison.Ordinal).TrimEnd() +
                " " + status.Summary, status, exception);
        }
        catch (Exception exception) when (budget is not null)
        {
            budget.MarkInterrupted();
            var code = exception is LocalAiException local ? local.Code : "full_read_request_failed";
            var message = exception switch
            {
                NoActiveScopeException or StaleScopeException => "授权范围已变化，全量阅读已停止。",
                AttachmentReadException attachment => attachment.Message,
                LocalAiException safe => safe.Message,
                _ => Error("request_failed").Message
            };
            throw new AiQuestionBudgetException(code, message + " " + budget.Snapshot.Summary,
                budget.Snapshot, exception);
        }
    }

    /// <summary>The QQ images/files this question's harness actually offers; prompts must state exactly this.</summary>
    private HarnessMediaOffer Media => _client is IHarnessQuestionSession question ? question.MediaOffer :
        _client is CodexCliAiClient directCodex ? directCodex.MaterialMediaOffer : default;

    private long InputByteUpperBound(AiRequest request) => _client is ILocalAiRequestInputSizer provider
        ? provider.GetInputUtf8ByteUpperBound(request)
        : LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request);

    private int ConversationFitByteBudget(string model) =>
        _client is ILocalAiTokenBudget tokenBudget
            ? (int)Math.Min(int.MaxValue, tokenBudget.GetMaxWireUtf8Bytes(model))
            : _planner.InputByteBudget;

    private string? AuxiliaryEffort(string model, string? requestedEffort, bool preferNone) =>
        ReasoningEffortPolicy.FullReadAuxiliaryEffort(
            _client is QwenAiClient or IHarnessQuestionSession { UsesQwenReasoningPolicy: true },
            model, requestedEffort, preferNone);

    private AiRequest OriginalRequest(FullReadPlan plan, string model, int index, string? reasoningEffort,
        AiAppendSession? appendSession = null) =>
        OriginalRequest(plan, model, index, plan.Batches[index].Evidence, plan.Batches.Count, reasoningEffort, appendSession);

    private AiRequest OriginalRequest(FullReadPlan plan, string model, int index, IReadOnlyList<AiEvidence> evidence,
        int count, string? reasoningEffort, AiAppendSession? appendSession = null)
    {
        var batchGroupIds = evidence.Select(item => item.Metadata?.GroupId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Cast<string>()
            .ToHashSet(StringComparer.Ordinal);
        var scopedDynamicMemory = batchGroupIds.Count > 0
            ? DynamicContextMemoryFilter.FilterForGroups(plan.DynamicContextMemory, batchGroupIds)
            : plan.DynamicContextMemory;
        var batchMedia = _client switch
        {
            CodexCliAiClient codex => codex.FullReadMaterialOffer(evidence),
            IHarnessQuestionSession harness => harness.FullReadMaterialOffer(evidence),
            _ => default
        };
        var hasAttachedMaterial = _client is CodexCliAiClient && !batchMedia.Any ||
            evidence.Any(item => item.FullReadAnchorMessageId is not null || item.LocalAttachment is not null ||
                _client is ILocalAiVisualBudget visuals && visuals.TryGetVisualWeight(item.MessageId, out _, out _, model));
        return LocalAiRequestSizer.FitConversationTurns(new AiRequest(model,
            FullReadPrompt.ExtractionQuestion(plan.Background, plan.Question, index + 1, count, batchMedia,
                directMaterial: hasAttachedMaterial), evidence)
            {
                ConversationTurns = plan.ConversationTurns,
                ReasoningEffort = reasoningEffort,
                WorkspaceMemory = plan.WorkspaceMemory,
                DynamicContextMemory = scopedDynamicMemory,
                GroupBackgroundScope = plan.GroupBackgroundScope,
                QuestionAfterMaterial = plan.QuestionAfterMaterial,
                FullReadResponse = FullReadResponseKind.Findings,
                IsStandaloneArchiveSummary = ChatQuestionRouting.IsStandaloneSummary(plan.Question),
                AppendSession = appendSession
            }, ConversationFitByteBudget(model));
    }

    private async Task<FullReadAiResult> ExecuteCoreAsync(ReadExecution execution,
        IProgress<FullReadProgress>? progress, CancellationToken cancellationToken)
    {
        var prepared = execution.Prepared;
        FullReadPlan plan = prepared is null ? null! : prepared.Plan;
        var model = execution.Model;
        var budget = execution.Budget;
        var totalUnits = prepared?.Plan.EvidenceUnitCount ?? 0;
        var plannedCount = prepared?.Plan.Batches.Count ?? 0;
        var sealedCount = 0;
        var locallyCheckedBatches = 0;
        var scopeAppendSession = prepared?.ScopeAppendSession;
        var planningElapsed = TimeSpan.Zero;
        FullReadPreparationPreview? streamingPreparation = null;
        var stateGate = new Lock();
        var batchProgress = new Dictionary<int, ReadBatchProgress>();
        var sentOriginalMessages = new HashSet<string>(StringComparer.Ordinal);
        var highestDispatchedBatch = 0;
        var arrangementDispatched = 0;
        var requestCount = 0;
        var processedMessages = 0;
        var findingNumber = 0;
        var originalReadParts = 0;
        var reusedReadParts = 0;
        var reusedVisualSourceIds = new HashSet<string>(StringComparer.Ordinal);
        var correctedQuotes = 0;
        var usage = new AiTokenUsageAccumulator();
        var droppedCitations = 0;
        var examDates = ExamScheduleEvidence.ForQuestion(execution.Question);
        var isStandaloneSummary = ChatQuestionRouting.IsStandaloneSummary(execution.Question);
        string? previousUserQuestion = null;
        string? noFindingsAnswer = null;
        var noFindingsAnswerNotice = string.Empty;
        var maxConcurrency = _client is IConcurrentLocalAiClient concurrent && _beforeModelRequest is null
            ? Math.Clamp(concurrent.MaxConcurrentTurns, 1, 4) : 1;
        using var monitorReadRun = maxConcurrency == 3 ? ModelActivityHub.Current?.BeginReadRun() : null;

        // A long original message may span several batches. Count it as processed only
        // after all of its fragments have completed, not once per fragment or at first sight.
        var remainingFragments = new Dictionary<string, int>(StringComparer.Ordinal);
        string? openSourceId = null;
        var findings = new List<FullReadFinding>();
        var sections = new List<FullReadFindingSection>();
        var originalBatches = new List<ReviewBatch>();
        var readTiming = default(BatchTiming);
        var usedParallelBatches = false;
        var readPhaseSw = Stopwatch.StartNew();
        if (execution.Produce is { } produce)
        {
            var streamed = await ReadAsProducedAsync(produce).ConfigureAwait(false);
            plan = streamed.Plan;
            EnsureCurrent(plan, cancellationToken);
            totalUnits = plan.EvidenceUnitCount;
            if (FinishIfNoMaterial() is { } local) return local;
            if (streamed.Results.Count != plan.Batches.Count) throw Error("invalid_plan");
            foreach (var read in streamed.Results)
                AddRead(read.Value, usedParallelBatches);
        }
        else
        {
            EnsureCurrent(plan, cancellationToken);
            ReportReadProgress(0, "scope_known", FullReadProgressKind.ScopeKnown);
            if (FinishIfNoMaterial(reportProducerCompleted: true) is { } local) return local;
            if (plannedCount == 0 || plannedCount > MaximumModelRequests)
                throw Error("resource_limit");
            foreach (var batch in plan.Batches)
            {
                EnsureCurrent(plan, cancellationToken);
                foreach (var evidence in batch.Evidence.Where(item => !item.IsReadOnlyOverlapContext))
                    remainingFragments[evidence.MessageId] = remainingFragments.GetValueOrDefault(evidence.MessageId) + 1;
                sealedCount = batch.Index;
                ReportPrepared(plan, batch, plannedCount, cancellationToken);
            }
            ReportReadProgress(0, "planned", FullReadProgressKind.ProducerCompleted);

            usedParallelBatches = maxConcurrency > 1 && plannedCount > 1;
            var batchResults = new BatchReadResult[plannedCount];
            if (usedParallelBatches)
            {
                AiQuestionBudgetException? unknownUsageStop = null;
                await Parallel.ForEachAsync(Enumerable.Range(0, plannedCount),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Min(plannedCount, maxConcurrency),
                        CancellationToken = cancellationToken
                    }, async (index, token) =>
                    {
                        if (Volatile.Read(ref unknownUsageStop) is not null) return;
                        try { await ReadPreparedBatchAsync(index, token).ConfigureAwait(false); }
                        catch (AiQuestionBudgetException error) when (error.Code == "full_read_token_usage_unknown")
                        {
                            Interlocked.CompareExchange(ref unknownUsageStop, error, null);
                        }
                    }).ConfigureAwait(false);
                if (unknownUsageStop is not null) throw unknownUsageStop;
            }
            else
            {
                for (var index = 0; index < plannedCount; index++)
                    await ReadPreparedBatchAsync(index, cancellationToken).ConfigureAwait(false);
            }
            foreach (var read in batchResults)
                AddRead(read, usedParallelBatches);

            async ValueTask ReadPreparedBatchAsync(int index, CancellationToken token)
            {
                using var monitorLane = monitorReadRun?.EnterLane();
                EnsureCurrent(plan, token);
                var batch = plan.Batches[index];
                ReportReadProgress(batch.Index, "reading");
                BatchReadResult read;
                try
                {
                    read = await ReadOriginalAsync(index, batch.Evidence, 0, plannedCount,
                        wholeRange: plannedCount == 1, token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException && !token.IsCancellationRequested)
                {
                    ReportReadProgress(batch.Index, "batch_failed", FullReadProgressKind.BatchFailed);
                    throw;
                }
                lock (stateGate) MarkProcessed(batch);
                EnsureCurrent(plan, token);
                ReportReadProgress(batch.Index, "reading", FullReadProgressKind.BatchCompleted, reused: read.ReusedOnly);
                EnsureCurrent(plan, token);
                batchResults[index] = read;
            }
        }
        monitorReadRun?.Dispose();
        readPhaseSw.Stop();

        if (readTiming.ExtractionRequests > 0)
            DiagnosticEvents.Record(DiagnosticOperation.AskAiExtraction, DiagnosticOutcome.Succeeded,
                milliseconds: readTiming.CriticalExtractionMs, count: originalReadParts,
                pages: readTiming.ExtractionRequests, tokens: readTiming.ExtractionTokens);
        if (readTiming.QuoteRepairRequests > 0)
            DiagnosticEvents.Record(DiagnosticOperation.AskAiQuoteRepair, DiagnosticOutcome.Succeeded,
                milliseconds: readTiming.CriticalQuoteRepairMs, count: correctedQuotes,
                pages: readTiming.QuoteRepairRequests, tokens: readTiming.QuoteRepairTokens);
        // This check catches an invalid planner contract without presenting a partial run
        // as a full read. Non-text placeholders are also included in the original plan.
        if (processedMessages != totalUnits || remainingFragments.Values.Any(value => value != 0))
            throw Error("invalid_plan");

        var arrangement = await ArrangeAsync(model, plan, findings, sections, originalReadParts,
            execution.ReasoningEffort, maxConcurrency, CompleteCheckedAsync,
            (index, count) => progress?.Report(new FullReadProgress(processedMessages, totalUnits, index, count, "reducing")),
            cancellationToken, CanUseLocalAnswerAfterUnknownUsage).ConfigureAwait(false);
        var noFindingsAnswerMs = 0L;
        var noFindingsAnswerRequests = 0;
        if (findings.Count == 0 && !isStandaloneSummary)
        {
            var requestsBeforeAnswer = requestCount;
            var answerTimer = Stopwatch.StartNew();
            noFindingsAnswer = await ComposeNoFindingsAnswerAsync().ConfigureAwait(false);
            noFindingsAnswerMs = answerTimer.ElapsedMilliseconds;
            noFindingsAnswerRequests = requestCount - requestsBeforeAnswer;
        }
        var stageTimings = new FullReadStageTimings
        {
            ReadPhaseMs = readPhaseSw.ElapsedMilliseconds,
            CriticalExtractionMs = readTiming.CriticalExtractionMs,
            CriticalQuoteRepairMs = readTiming.CriticalQuoteRepairMs,
            TotalExtractionMs = readTiming.TotalExtractionMs,
            TotalQuoteRepairMs = readTiming.TotalQuoteRepairMs,
            ArrangementMs = arrangement.ElapsedMs,
            NoFindingsAnswerMs = noFindingsAnswerMs,
            ExtractionRequests = readTiming.ExtractionRequests,
            QuoteRepairRequests = readTiming.QuoteRepairRequests,
            ArrangementRequests = arrangement.Requests,
            NoFindingsAnswerRequests = noFindingsAnswerRequests,
            UsedParallelBatches = usedParallelBatches
        };
        var result = Finish(findings, arrangement, stageTimings);
        return result with
        {
            ReviewSnapshot = CreateReviewSnapshot(plan, execution.ReviewBudgetSettings, result, originalBatches, ReadMediaSourceIds()),
            StreamingPreparation = streamingPreparation,
            StreamingPlanningDuration = planningElapsed
        };

        FullReadAiResult? FinishIfNoMaterial(bool reportProducerCompleted = false)
        {
            if (totalUnits == 0)
            {
                ReportLocalProduction();
                return FinishLocal("当前所选会话和时间内没有已归档消息；不是模型故障。请改变参考时间，或先同步该区段。不会自动扩大范围。",
                    "local_empty_scope");
            }
            if (plan.TextMessageCount == 0 && plan.AttachmentUnitCount == 0 && !Media.Any)
            {
                ReportLocalProduction();
                return FinishLocal($"所选范围已归档 {plan.MessageCount} 条消息，但只有图片、附件或其他非文字占位，没有可供总结的文字正文。" +
                    "本题没有可读取的QQ图片或文件（可能是提问时未勾选关联、范围内没有，或当前模型不支持看图），不能据此推测其内容。",
                    "local_no_text");
            }
            return null;

            void ReportLocalProduction()
            {
                if (reportProducerCompleted)
                    ReportReadProgress(0, "planned", FullReadProgressKind.ProducerCompleted);
            }
        }

        async Task<(FullReadPlan Plan, SortedDictionary<int, BatchReadResult> Results)> ReadAsProducedAsync(
            Func<Func<FullReadPlan, FullReadBatch, CancellationToken, ValueTask>, CancellationToken, Task<FullReadPlan>> produce)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var active = new List<Task<(int Index, BatchReadResult Read)>>(maxConcurrency);
            var ordered = new SortedDictionary<int, BatchReadResult>();
            ExceptionDispatchInfo? firstFailure = null;
            var plannedRequests = 0;
            long inputs = 0;
            long outputs = 0;
            var planningSw = Stopwatch.StartNew();
            progress?.Report(new(0, 0, 0, 0, "loading"));

            try
            {
                // Keeping the producer off the UI thread also permits synchronous archive enumeration.
                var finalPlan = await Task.Run(() => produce(EmitAsync, stop.Token), stop.Token).ConfigureAwait(false);
                EnsureCurrent(finalPlan, stop.Token);
                if (finalPlan.Batches.Count != sealedCount) throw Error("invalid_plan");
                plan ??= finalPlan;
                planningElapsed = planningSw.Elapsed;
                Volatile.Write(ref plannedCount, sealedCount);
                lock (stateGate)
                {
                    totalUnits = finalPlan.EvidenceUnitCount;
                    CloseOpenSource();
                }
                var settings = budget?.Settings ?? execution.ReviewBudgetSettings;
                streamingPreparation = new FullReadPreparationPreview(totalUnits, plannedCount, plannedRequests,
                    inputs, outputs, plannedRequests > 1, settings?.TokenLimit, settings?.MaximumOutputTokens)
                {
                    MayComposeNoFindingsAnswer = plannedRequests != 0 && !isStandaloneSummary
                };
                ReportReadProgress(0, "planned", FullReadProgressKind.ProducerCompleted, streamingPreparation);
                while (active.Count > 0)
                    await CollectOneAsync().ConfigureAwait(false);
                EnsureCurrent(finalPlan, stop.Token);
                return (finalPlan, ordered);
            }
            catch (Exception exception)
            {
                RecordFailure(exception);
                // A producer error also shuts down reads already in flight. Drain them before the
                // view model disposes its scoped media and provider session.
                try { await Task.WhenAll(active).ConfigureAwait(false); }
                catch { }
                firstFailure!.Throw();
                throw;
            }

            async ValueTask EmitAsync(FullReadPlan stagePlan, FullReadBatch batch, CancellationToken token)
            {
                EnsureCurrent(stagePlan, token);
                Volatile.Read(ref firstFailure)?.Throw();
                if (batch.Index != sealedCount + 1) throw Error("invalid_plan");
                if (batch.Index > MaximumModelRequests) throw Error("resource_limit");
                plan ??= stagePlan;
                var final = batch.CutReason == FullReadCutReason.EndOfMaterials;
                if (final) Volatile.Write(ref plannedCount, batch.Index);
                lock (stateGate)
                {
                    totalUnits = Math.Max(totalUnits, stagePlan.EvidenceUnitCount);
                    sealedCount = batch.Index;
                    foreach (var evidence in batch.Evidence.Where(item => !item.IsReadOnlyOverlapContext))
                    {
                        if (!string.Equals(openSourceId, evidence.MessageId, StringComparison.Ordinal))
                        {
                            CloseOpenSource();
                            if (remainingFragments.ContainsKey(evidence.MessageId)) throw Error("invalid_plan");
                            openSourceId = evidence.MessageId;
                        }
                        remainingFragments[evidence.MessageId] = remainingFragments.GetValueOrDefault(evidence.MessageId) + 1;
                    }
                }
                var wholeRange = final && batch.Index == 1;
                var countForPrompt = wholeRange ? 1 : Volatile.Read(ref plannedCount);
                ReportPrepared(stagePlan, batch, countForPrompt, token);
                if (batch.Index == 1)
                    scopeAppendSession = execution.PrepareScopeAppendSession?.Invoke(stagePlan, wholeRange, token);
                if (stagePlan.TextMessageCount == 0 && !batch.HasAttachedMaterial && !Media.Any)
                {
                    locallyCheckedBatches++;
                    lock (stateGate) MarkProcessed(batch);
                    ordered.Add(batch.Index, new([], 0, default));
                    ReportReadProgress(batch.Index, "reading", FullReadProgressKind.BatchCompleted, skippedLocally: true);
                    return;
                }

                var request = OriginalRequest(stagePlan, model, batch.Index - 1, batch.Evidence,
                    countForPrompt, execution.ReasoningEffort);
                var identity = execution.Retry is null ? null :
                    IdentifyRetryRead(request with { AppendSession = wholeRange ? scopeAppendSession : null },
                        budget, token, execution.RejectDuplicateCitations);
                EnsureCurrent(stagePlan, token);
                if (await RestoreReadAsync(request, identity, wholeRange, token).ConfigureAwait(false) is { } saved)
                {
                    lock (stateGate) MarkProcessed(batch);
                    ordered.Add(batch.Index, saved);
                    ReportReadProgress(batch.Index, "reading", FullReadProgressKind.BatchCompleted, reused: true);
                    return;
                }

                // At most one sealed batch can wait on active readers. A worker slot is held only
                // by a fully prepared batch, never by a task waiting on the media producer.
                if (active.Count == maxConcurrency)
                    await CollectOneAsync().ConfigureAwait(false);
                EnsureCurrent(stagePlan, token);
                if (budget is not null) request = request with { MaximumOutputTokens = budget.Settings.MaximumOutputTokens };
                inputs = checked(inputs + (budget?.InputReservation(request) ??
                    checked(InputByteUpperBound(request) + AiQuestionBudgetSettings.InputFramingReserve)));
                if ((budget?.Settings ?? execution.ReviewBudgetSettings) is { } settings)
                    outputs = checked(outputs + settings.MaximumOutputTokens);
                plannedRequests++;
                usedParallelBatches |= active.Any(task => !task.IsCompleted);
                active.Add(ReadBatchAsync(batch, countForPrompt, wholeRange, request, identity, token));
            }

            async Task<(int Index, BatchReadResult Read)> ReadBatchAsync(FullReadBatch batch,
                int countForPrompt, bool wholeRange, AiRequest request, RetryReadIdentity? identity, CancellationToken token)
            {
                using var monitorLane = monitorReadRun?.EnterLane();
                try
                {
                    ReportReadProgress(batch.Index, "reading");
                    var result = await ReadOriginalAsync(batch.Index - 1, batch.Evidence, 0,
                        countForPrompt, wholeRange, token, request, identity).ConfigureAwait(false);
                    lock (stateGate) MarkProcessed(batch);
                    EnsureCurrent(plan, token);
                    ReportReadProgress(batch.Index, "reading", FullReadProgressKind.BatchCompleted, reused: result.ReusedOnly);
                    return (batch.Index, result);
                }
                catch (Exception exception)
                {
                    RecordFailure(exception, batch.Index);
                    throw;
                }
            }

            async Task CollectOneAsync()
            {
                var finished = await Task.WhenAny(active).ConfigureAwait(false);
                var result = await finished.ConfigureAwait(false);
                active.Remove(finished);
                ordered.Add(result.Index, result.Read);
            }

            void RecordFailure(Exception exception, int batchIndex = 0)
            {
                if (Interlocked.CompareExchange(ref firstFailure, ExceptionDispatchInfo.Capture(exception), null) is not null)
                    return;
                try
                {
                    if (batchIndex > 0 && exception is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
                        ReportReadProgress(batchIndex, "batch_failed", FullReadProgressKind.BatchFailed);
                }
                finally
                {
                    // The budget already gates every new dispatch. Let requests that were already sent
                    // report their receipts before the failed/incomplete result is recorded.
                    if (exception is not AiQuestionBudgetException { Code: "full_read_token_usage_unknown" })
                        stop.Cancel();
                }
            }

            void CloseOpenSource()
            {
                if (openSourceId is { } source && remainingFragments[source] == 0)
                    processedMessages++;
                openSourceId = null;
            }
        }

        void ReportPrepared(FullReadPlan stagePlan, FullReadBatch batch, int count, CancellationToken token)
        {
            if (progress is null) return;
            var estimate = batch.EstimatedInputTokens;
            if (!estimate.HasValue)
            {
                var request = OriginalRequest(stagePlan, model, batch.Index - 1, batch.Evidence, count, execution.ReasoningEffort);
                estimate = LocalAiRequestSizer.BuildMessages(request)
                    .Sum(message => RequestTokenEstimator.EstimateUpperTokens(message.content, token));
            }
            lock (stateGate) batchProgress.Add(batch.Index, new(estimate.Value));
            ReportReadProgress(batch.Index, "prepared_segment", FullReadProgressKind.BatchPrepared);
        }

        void ReportReadProgress(int index, string stage, FullReadProgressKind kind = FullReadProgressKind.Unspecified,
            FullReadPreparationPreview? preview = null, bool reused = false, bool skippedLocally = false)
        {
            if (progress is null) return;
            FullReadProgress update;
            lock (stateGate)
                update = CaptureReadProgress(index, stage, kind, preview, reused, skippedLocally);
            progress.Report(update);
        }

        FullReadProgress CaptureReadProgress(int index, string stage, FullReadProgressKind kind,
            FullReadPreparationPreview? preview = null, bool reused = false, bool skippedLocally = false)
        {
            batchProgress.TryGetValue(index, out var batch);
            return new(processedMessages, totalUnits, index, Volatile.Read(ref plannedCount), stage)
            {
                Kind = kind,
                SealedBatchCount = sealedCount,
                Preparation = preview,
                OriginalMessageTotal = plan?.MessageCount,
                SentOriginalMessageCount = sentOriginalMessages.Count,
                DispatchedBatchIndex = kind == FullReadProgressKind.BatchSent ? highestDispatchedBatch : 0,
                EstimatedInputTokens = batch?.EstimatedInputTokens,
                ReportedInputTokens = kind == FullReadProgressKind.BatchCompleted && batch is { SentAttempts: > 0 } &&
                    batch.ReportedAttempts == batch.SentAttempts ? batch.ReportedInputTokens : null,
                Reused = reused && batch is { SentAttempts: 0 },
                SkippedLocally = skippedLocally
            };
        }

        void MarkProcessed(FullReadBatch batch)
        {
            foreach (var evidence in batch.Evidence)
                if (!evidence.IsReadOnlyOverlapContext && --remainingFragments[evidence.MessageId] == 0 &&
                    !string.Equals(evidence.MessageId, openSourceId, StringComparison.Ordinal))
                    processedMessages++;
        }

        void AddRead(BatchReadResult read, bool parallel)
        {
            foreach (var batch in read.Batches)
            {
                var (batchFindings, batchSections) = RenumberFindings(batch.Draft.Findings, batch.Draft.Sections, ref findingNumber);
                findings.AddRange(batchFindings);
                sections.AddRange(batchSections);
                originalBatches.Add(batch with { Draft = new(batchFindings, batchSections) });
            }
            originalReadParts += read.Batches.Count;
            correctedQuotes += read.CorrectedQuotes;
            readTiming = parallel ? BatchTiming.CombineParallel(readTiming, read.Timing)
                : BatchTiming.CombineSequential(readTiming, read.Timing);
        }

        async Task<string?> ComposeNoFindingsAnswerAsync()
        {
            EnsureCurrent(plan, cancellationToken);
            if (CanUseLocalAnswerAfterUnknownUsage()) return null;
            var harnessSession = _client as IHarnessQuestionSession;
            var harnessStatus = harnessSession?.BudgetStatus;
            var requestsBeforeComposition = requestCount;
            if (requestCount >= MaximumModelRequests || harnessStatus is { StartedRequests: >= HarnessQuestionBudget.MaximumCallsPerQuestion })
            {
                noFindingsAnswerNotice = "本题已达调用次数上限，已根据分段检查结果显示本地结论。";
                return null;
            }
            if (harnessStatus is { State: not HarnessBudgetState.Open } ||
                harnessStatus is { RemainingTokens: <= AiQuestionBudgetSettings.InputFramingReserve })
            {
                noFindingsAnswerNotice = "本题剩余用量不足以生成答复，已根据分段检查结果显示本地结论。";
                return null;
            }

            (IReadOnlySet<string>? visuals, IReadOnlySet<string>? files) = _client switch
            {
                IHarnessQuestionSession harness => (harness.ReadVisualSourceIds, harness.ReadFileSourceIds),
                CodexCliAiClient codex => (codex.ReadVisualSourceIds, codex.ReadFileSourceIds),
                _ => (null, null)
            };
            var request = new AiRequest(model, FullReadPrompt.NoFindingsQuestion(plan, previousUserQuestion,
                visuals?.Count(plan.Sources.ContainsKey) ?? 0, files?.Count(plan.Sources.ContainsKey) ?? 0,
                originalReadParts, reviewRequests: 0), [])
            {
                FullReadResponse = FullReadResponseKind.NoFindingsAnswer,
                ReasoningEffort = AuxiliaryEffort(model, execution.ReasoningEffort, preferNone: true),
                // The proxy and signed CLI do not send an output limit. Keep their usual reservation.
                MaximumOutputTokens = _client is CodexCliAiClient or LocalAiClient
                    ? null : FullReadPrompt.NoFindingsAnswerMaximumOutputTokens
            };
            string? answer = null;
            try
            {
                var response = await CompleteCheckedAsync(request, 0, plan.Batches.Count, cancellationToken).ConfigureAwait(false);
                if (response.PublicWebSources.Count == 0)
                    answer = FullReadPrompt.ParseNoFindingsAnswer(response.Answer);
            }
            catch (AiQuestionBudgetException exception) when (exception.Code == "full_read_token_budget_exceeded")
            {
                noFindingsAnswerNotice = "本题剩余用量不足以生成答复，已根据分段检查结果显示本地结论。";
                return null;
            }
            catch (Exception exception) when (exception is AiQuestionBudgetException or LocalAiException or CliProxyRuntimeException)
            {
                EnsureCurrent(plan, cancellationToken);
                if (harnessStatus is not null && harnessSession?.BudgetStatus is { State: HarnessBudgetState.BudgetExceeded } after)
                {
                    // Composition runs after all reading tasks have joined. A rejected reservation never starts a gateway call.
                    if (after.StartedRequests == harnessStatus.StartedRequests && requestCount == requestsBeforeComposition + 1)
                        requestCount--;
                    noFindingsAnswerNotice = "本题模型用量已达预算限制，已根据分段检查结果显示本地结论。";
                    return null;
                }
            }
            if (answer is null)
                noFindingsAnswerNotice = "模型未能给出可用答复，已根据分段检查结果显示本地结论。";
            return answer;
        }

        bool CanUseLocalAnswerAfterUnknownUsage() => budget?.HasVerifiedCompletionWithUnknownUsage == true ||
            _client is IHarnessQuestionSession { BudgetStatus.HasCompletedReplyWithUnknownUsage: true };

        async Task<(AiCompletion Completion, long ElapsedMs)> CompleteTimedAsync(AiRequest request, int batchIndex,
            int batchCount, CancellationToken localToken)
        {
            var sw = Stopwatch.StartNew();
            var completion = await CompleteCheckedAsync(request, batchIndex, batchCount, localToken).ConfigureAwait(false);
            sw.Stop();
            return (completion, sw.ElapsedMilliseconds);
        }

        // A single segment's transient citation-alias formatting or out-of-whitelist hiccup should not
        // cancel all other in-flight parallel segments and throw away prior work. Retry that segment once
        // while keeping strict citation validation and scope/budget checks intact.
        async Task<(AiCompletion Completion, long ElapsedMs, int Attempts)> CompleteExtractionTimedAsync(AiRequest request,
            int batchIndex, int batchCount, CancellationToken localToken)
        {
            var sw = Stopwatch.StartNew();
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var completion = await CompleteCheckedAsync(request, batchIndex, batchCount, localToken).ConfigureAwait(false);
                    RememberPreviousQuestion(request);
                    sw.Stop();
                    return (completion, sw.ElapsedMilliseconds, attempt);
                }
                catch (LocalAiException exception) when (attempt == 1 &&
                    exception.Code is "full_read_citation_unknown" or "full_read_citation_format_invalid")
                {
                    EnsureCurrent(plan, localToken);
                    int currentProcessed;
                    lock (stateGate) currentProcessed = processedMessages;
                    progress?.Report(new FullReadProgress(currentProcessed, totalUnits, batchIndex, batchCount, "retrying_citation"));
                }
            }
        }

        void RememberPreviousQuestion(AiRequest request)
        {
            if (!isStandaloneSummary && request.ConversationTurns.LastOrDefault()?.Question is { Length: <= 512 } priorQuestion &&
                !priorQuestion.Any(char.IsControl))
                Interlocked.CompareExchange(ref previousUserQuestion, priorQuestion, null);
        }

        async Task<BatchReadResult?> RestoreReadAsync(AiRequest request, RetryReadIdentity? identity, bool wholeRange,
            CancellationToken token)
        {
            if (identity is null || execution.Retry?.Find(identity.Key) is not { } saved) return null;
            if (!await RetryImagesMatchAsync(identity.Images, token).ConfigureAwait(false)) return null;
            EnsureCurrent(plan, token);
            RememberPreviousQuestion(request);
            lock (stateGate)
            {
                reusedReadParts++;
                reusedVisualSourceIds.UnionWith(saved.DeliveredVisualSources);
            }
            return new([new(request with { AppendSession = null }, saved.Draft, wholeRange,
                !IsPureVisualEvidence(request.Evidence), false)], saved.CorrectedQuotes, default, ReusedOnly: true);
        }

        async Task<BatchReadResult> ReadOriginalAsync(int index, IReadOnlyList<AiEvidence> evidence,
            int depth, int count, bool wholeRange, CancellationToken localToken,
            AiRequest? sealedRequest = null, RetryReadIdentity? sealedIdentity = null)
        {
            var scopeSession = wholeRange && depth == 0 ? scopeAppendSession : null;
            // The CLI pool bounds retained threads. Media-equipped clients and question-bound
            // harness clients are released after answering and review reopens their text-only base.
            var keepBatchSession = _client is CodexCliAiClient && ReferenceEquals(_client, ReviewClient);
            var batchSession = scopeSession ?? new AiAppendSession("batch:" + Guid.NewGuid().ToString("N"), keepBatchSession);
            var retainSession = false;
            try
            {
                var request = sealedRequest is null
                    ? OriginalRequest(plan, model, index, evidence, count, execution.ReasoningEffort, batchSession)
                    : sealedRequest with { AppendSession = batchSession };
                var identity = sealedIdentity;
                if (sealedRequest is null && execution.Retry is not null)
                    identity = IdentifyRetryRead(request, budget, localToken, execution.RejectDuplicateCitations);
                EnsureCurrent(plan, localToken);
                if (sealedRequest is null &&
                    await RestoreReadAsync(request, identity, wholeRange, localToken).ConfigureAwait(false) is { } saved)
                    return saved;
                AiCompletion response;
                long extractionMs;
                int extractionAttempts;
                try
                {
                    (response, extractionMs, extractionAttempts) = await CompleteExtractionTimedAsync(request, index + 1, Volatile.Read(ref plannedCount), localToken).ConfigureAwait(false);
                }
                catch (LocalAiException exception) when (exception.Code is "full_read_output_limit" or "full_read_input_too_large" &&
                    depth < MaximumOutputSplitDepth)
                {
                    var partialCount = count == 1 ? 0 : count;
                    bool FitsPart(IReadOnlyList<AiEvidence> items) => Fits(ApplyBudget(
                        OriginalRequest(plan, model, index, items, partialCount, execution.ReasoningEffort), budget));
                    var split = evidence.Count(item => !item.IsReadOnlyOverlapContext) >= 2
                        ? FullReadPlanner.SplitEvidence(evidence, FitsPart, plan.Sources)
                        : exception.Code == "full_read_input_too_large" && !IsPureVisualEvidence(evidence)
                            ? FullReadPlanner.SplitSingleTextEvidence(evidence, FitsPart)
                            : null;
                    if (split is not { } parts) throw;
                    var (leftEvidence, rightEvidence) = parts;
                    BatchReadResult left;
                    BatchReadResult right;
                    // A live batch owns one reader slot through retries. Its child reads run in
                    // order so recursive fallback cannot multiply concurrent model calls.
                    var splitInParallel = execution.Produce is null && maxConcurrency > 1;
                    if (splitInParallel)
                    {
                        var halves = await Task.WhenAll(
                            ReadOriginalAsync(index, leftEvidence, depth + 1, partialCount, wholeRange: false, localToken),
                            ReadOriginalAsync(index, rightEvidence, depth + 1, partialCount, wholeRange: false, localToken)).ConfigureAwait(false);
                        left = halves[0];
                        right = halves[1];
                    }
                    else
                    {
                        left = await ReadOriginalAsync(index, leftEvidence, depth + 1, partialCount, wholeRange: false, localToken).ConfigureAwait(false);
                        right = await ReadOriginalAsync(index, rightEvidence, depth + 1, partialCount, wholeRange: false, localToken).ConfigureAwait(false);
                    }
                    return new([.. left.Batches, .. right.Batches], left.CorrectedQuotes + right.CorrectedQuotes,
                        splitInParallel ? BatchTiming.CombineParallel(left.Timing, right.Timing)
                            : BatchTiming.CombineSequential(left.Timing, right.Timing), left.ReusedOnly && right.ReusedOnly);
                }

                var extractionTokens = response.Usage?.TotalTokens ?? 0;
                long quoteRepairMs = 0;
                var quoteRepairRequests = 0;
                long quoteRepairTokens = 0;
                var localFindingNumber = 0;
                var localCorrectedQuotes = 0;
                var readMedia = ReadMediaSourceIds();
                FullReadFindingBatch parsed;
                try
                {
                    parsed = FullReadFindings.Parse(response.Answer, evidence, readMedia, ref localFindingNumber,
                        execution.RejectDuplicateCitations);
                }
                catch (LocalAiException exception) when (exception.Code == "full_read_invalid_findings")
                {
                    var repair = FullReadFindings.PrepareQuoteRepair(response.Answer, evidence, readMedia,
                        execution.RejectDuplicateCitations);
                    if (repair is null) throw;
                    EnsureCurrent(plan, localToken);
                    var repairRequest = repair.CreateRequest(request) with
                    {
                        ReasoningEffort = AuxiliaryEffort(model, request.ReasoningEffort, preferNone: true)
                    };
                    var (correction, repairElapsedMs) = await CompleteTimedAsync(repairRequest, index + 1, Volatile.Read(ref plannedCount), localToken).ConfigureAwait(false);
                    quoteRepairMs += repairElapsedMs;
                    quoteRepairRequests++;
                    quoteRepairTokens += correction.Usage?.TotalTokens ?? 0;
                    EnsureCurrent(plan, localToken);
                    parsed = FullReadFindings.ApplyAvailableQuoteRepairs(repair, correction.Answer, evidence, readMedia,
                        ref localFindingNumber, out localCorrectedQuotes, execution.RejectDuplicateCitations);
                }
                EnsureCurrent(plan, localToken);
                if (identity is { } confirmed && confirmed.Images.All(image => readMedia.Contains(image.SourceEvidenceId)) &&
                    parsed.Findings.All(finding => !finding.HasUnverifiedQuotes))
                    execution.Retry?.Save(confirmed.Key, parsed, localCorrectedQuotes,
                        confirmed.Images.Select(image => image.SourceEvidenceId).ToArray());
                var canReviewText = !IsPureVisualEvidence(evidence);
                retainSession = keepBatchSession && canReviewText && parsed.Findings.Count > 0;
                return new([new(request with
                    {
                        AppendSession = ReferenceEquals(_client, ReviewClient) ? batchSession : null
                    }, parsed, wholeRange, canReviewText, retainSession && scopeSession is null)],
                    localCorrectedQuotes,
                    new(extractionMs, quoteRepairMs, extractionMs, quoteRepairMs, extractionAttempts,
                        quoteRepairRequests, extractionTokens, quoteRepairTokens));
            }
            finally
            {
                if (scopeSession is null && !retainSession)
                    _ = CodexCliAppServerPool.Shared.CloseSessionAsync(batchSession.SessionKey);
            }
        }

        FullReadAiResult FinishLocal(string answer, string reason)
        {
            EnsureCurrent(plan, cancellationToken);
            processedMessages = totalUnits;
            progress?.Report(new FullReadProgress(processedMessages, totalUnits, 0,
                plan.Batches.Count, "complete"));
            EnsureCurrent(plan, cancellationToken);
            return new FullReadAiResult(new AiCompletion(answer, AiCompletionStatus.Completed, reason),
                plan.Notice + "本次仅在本机检查范围，没有调用模型或发送原文。", string.Empty,
                totalUnits, processedMessages, 0)
            {
                BudgetStatus = budget?.Snapshot,
                PlannedBatchCount = plan.Batches.Count,
                StreamingPreparation = streamingPreparation,
                StreamingPlanningDuration = planningElapsed
            };
        }

        HashSet<string> ReadMediaSourceIds()
        {
            var readMedia = new HashSet<string>(StringComparer.Ordinal);
            if (_client is IHarnessQuestionSession visualQuestion)
            {
                readMedia.UnionWith(visualQuestion.ReadVisualSourceIds.Where(plan.Sources.ContainsKey));
                readMedia.UnionWith(visualQuestion.ReadFileSourceIds.Where(plan.Sources.ContainsKey));
            }
            else if (_client is CodexCliAiClient directCodex)
            {
                readMedia.UnionWith(directCodex.ReadVisualSourceIds.Where(plan.Sources.ContainsKey));
                readMedia.UnionWith(directCodex.ReadFileSourceIds.Where(plan.Sources.ContainsKey));
            }
            lock (stateGate) readMedia.UnionWith(reusedVisualSourceIds);
            return readMedia;
        }

        FullReadAiResult Finish(IReadOnlyList<FullReadFinding> completeFindings,
            ArrangementResult arrangement, FullReadStageTimings stageTimings)
        {
            EnsureCurrent(plan, cancellationToken);
            if (processedMessages != totalUnits) throw Error("invalid_plan");
            var normalizedSections = FullReadFindings.NormalizeSections(completeFindings, arrangement.Sections);
            var presentedIds = normalizedSections.SelectMany(section => section.FindingIds).ToArray();
            var findingIds = completeFindings.Select(finding => finding.Id).ToHashSet(StringComparer.Ordinal);
            if (findingIds.Count != completeFindings.Count || presentedIds.Length != completeFindings.Count ||
                !findingIds.SetEquals(presentedIds)) throw Error("invalid_plan");
            var allowedIds = completeFindings.SelectMany(finding => finding.Sources).Select(source => source.MessageId)
                .ToHashSet(StringComparer.Ordinal);
            if (allowedIds.Any(id => !plan.Sources.ContainsKey(id))) throw Error("citation_unknown");
            var answerDraft = CreateAnswerDraft(completeFindings, normalizedSections, arrangement);
            var answer = completeFindings.Count == 0
                ? isStandaloneSummary ? "模型返回了空结果，未能生成所选消息的摘要。"
                    : noFindingsAnswer ?? "我在本次选定并已处理的材料里，没找到能回答这个问题的依据。"
                : answerDraft is null ? FullReadFindings.Render(completeFindings, normalizedSections)
                    : FullReadFindings.Render(answerDraft);
            var hasUnverifiedDate = completeFindings.Count > 0 &&
                examDates?.HasUnverifiedDate(answer, plan.Sources, allowedIds, ReadMediaSourceIds()) == true;
            var (safeAnswer, sourceIds, dropped) = ReadCitations(answer, allowedIds, plan);
            answer = safeAnswer;
            droppedCitations += dropped;
            var citations = string.Join("\n", sourceIds.Select(id =>
                plan.Sources[id].SourceLabel ?? $"[message_id:{id}]"));
            var notice = CoverageNotice(plan, processedMessages, originalReadParts) +
                $"，本次共 {requestCount} 次模型请求。" +
                (reusedReadParts == 0 ? "" : $"已复用上次通过校验的 {reusedReadParts} 段结果。") +
                (locallyCheckedBatches == 0 ? "" : $"其中 {locallyCheckedBatches} 段只有占位消息，由本机检查。") +
                $"已提取 {completeFindings.Count} 项并列入回答。模型仍可能遗漏或误解信息。" +
                noFindingsAnswerNotice +
                (hasUnverifiedDate ? ExamScheduleEvidence.UnverifiedDateNotice : "") +
                (correctedQuotes == 0 ? "" : $"其中 {correctedQuotes} 处摘录经一次原文核对后通过逐字校验；这不等于整条结论已经过人工核实。") +
                DroppedCitationNotice(droppedCitations);
            progress?.Report(new FullReadProgress(processedMessages, totalUnits,
                plan.Batches.Count, plan.Batches.Count, "complete"));
            EnsureCurrent(plan, cancellationToken);
            return new FullReadAiResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop") { Usage = usage.Usage }, notice, citations,
                totalUnits, processedMessages, requestCount)
            {
                SourceEvidence = sourceIds.Select(id => plan.Sources[id]).ToArray(),
                TokenUsage = usage.Usage,
                UsageReportedRequests = usage.ReportedRequests,
                BudgetStatus = budget?.Snapshot,
                FindingCount = completeFindings.Count,
                PresentedFindingCount = completeFindings.Count,
                AnswerDraft = answerDraft,
                PlannedBatchCount = plan.Batches.Count,
                OriginalReadParts = originalReadParts,
                StageTimings = stageTimings,
                ReusedReadParts = reusedReadParts,
                ReusedVisualSourceIds = reusedVisualSourceIds
            };
        }

        async Task<AiCompletion> CompleteCheckedAsync(AiRequest request, int batchIndex, int batchCount, CancellationToken localToken)
        {
            EnsureCurrent(plan, localToken);
            request = ApplyBudget(request, budget);
            if (!Fits(request)) throw Error("input_too_large");
            int currentProcessed;
            lock (stateGate)
            {
                if (requestCount >= MaximumModelRequests) throw Error("resource_limit");
                currentProcessed = processedMessages;
            }
            if (_beforeModelRequest is not null)
            {
                progress?.Report(new(currentProcessed, totalUnits, batchIndex, batchCount, "connecting"));
                await _beforeModelRequest(localToken).ConfigureAwait(false);
                EnsureCurrent(plan, localToken);
            }
            var (waitingStage, streamingStage) = (request.IsQuoteRepair, request.FullReadResponse) switch
            {
                (true, _) => ("repairing_quote", "repairing_quote"),
                (_, FullReadResponseKind.Arrangement) => ("reducing", "reducing"),
                (_, FullReadResponseKind.NoFindingsAnswer) => ("no_findings_answer", "no_findings_answer"),
                _ => ("waiting_model", "streaming")
            };
            progress?.Report(new(currentProcessed, totalUnits, batchIndex, batchCount, waitingStage)
                { SealedBatchCount = Volatile.Read(ref sealedCount) });
            EnsureCurrent(plan, localToken);
            // This measures the full uncached request. Provider cache discounts
            // never reduce the per-question allowance or its input reservation.
            long? budgetHandle;
            lock (stateGate)
            {
                if (requestCount >= MaximumModelRequests) throw Error("resource_limit");
                budgetHandle = budget?.ReserveHandle(request);
                requestCount++;
            }
            AiCompletion completion;
            var dispatched = false;
            ReadBatchProgress? dispatchedRead = null;
            try
            {
                EnsureCurrent(plan, localToken);
                Action? reportDispatch = null;
                if (progress is not null)
                    reportDispatch = request.FullReadResponse switch
                    {
                        FullReadResponseKind.Findings when batchIndex > 0 && !request.IsQuoteRepair => ReportExtractionDispatch,
                        FullReadResponseKind.Arrangement or FullReadResponseKind.NoFindingsAnswer => ReportArrangementDispatch,
                        _ => null
                    };
                if (_client is IReportsFullReadBatchDispatch && (budget is not null || reportDispatch is not null))
                    request = request with { OnFullReadBatchDispatched = OnDispatch };
                else
                    OnDispatch();

                void OnDispatch()
                {
                    budget?.EnsureCanDispatch();
                    dispatched = true;
                    reportDispatch?.Invoke();
                }

                if (_client is IStreamingLocalAiClient streaming)
                {
                    var accepting = 1;
                    var lastReport = 0L;
                    var streamed = new ImmediateProgress<AiStreamingProgress>(update =>
                    {
                        if (Volatile.Read(ref accepting) == 0) return;
                        EnsureCurrent(plan, localToken);
                        var now = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (lastReport != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(lastReport, now).TotalMilliseconds < 120) return;
                        lastReport = now;
                        int snapshotProcessed;
                        lock (stateGate) snapshotProcessed = processedMessages;
                        progress?.Report(new(snapshotProcessed, totalUnits, batchIndex, batchCount, streamingStage)
                        {
                            ReceivedCharacters = update.ReceivedCharacters,
                            SealedBatchCount = Volatile.Read(ref sealedCount),
                            // The response is an unvalidated JSON contract, never a user-facing draft.
                            PreviewText = string.Empty
                        });
                        EnsureCurrent(plan, localToken);
                    });
                    try { completion = await streaming.CompleteStreamingAsync(request, streamed, localToken).ConfigureAwait(false); }
                    finally { Interlocked.Exchange(ref accepting, 0); }
                }
                else completion = await _client.CompleteAsync(request, localToken).ConfigureAwait(false);
            }
            catch (AiQuestionBudgetException)
            {
                if (!dispatched) ReleaseUndispatched();
                else if (budgetHandle is { } failedHandle) budget?.MarkInterrupted(failedHandle);
                throw;
            }
            catch (OperationCanceledException)
            {
                if (!dispatched)
                    ReleaseUndispatched();
                else if (budgetHandle is { } canceledHandle)
                    budget?.MarkInterrupted(canceledHandle);
                throw;
            }
            catch (LocalAiException exception)
            {
                if (exception.RejectedBeforeDispatch || !dispatched)
                    ReleaseUndispatched();
                else if (budgetHandle is { } failedHandle)
                    budget?.MarkInterrupted(failedHandle);
                EnsureCurrent(plan, localToken);
                if (exception.Code is "full_read_invalid_findings" or "full_read_invalid_arrangement") throw;
                throw Error(ClientFailure(exception.Code));
            }
            catch
            {
                if (!dispatched)
                    ReleaseUndispatched();
                else if (budgetHandle is { } failedHandle)
                    budget?.MarkInterrupted(failedHandle);
                EnsureCurrent(plan, localToken);
                throw Error("request_failed");
            }
            // Some providers/fixtures ignore cancellation. Never accept a late response.
            EnsureCurrent(plan, localToken);
            lock (stateGate)
            {
                usage.Add(completion?.Usage);
                if (dispatchedRead is { } read && completion?.Usage?.InputTokens is >= 0 and var inputTokens)
                {
                    read.ReportedAttempts++;
                    read.ReportedInputTokens += inputTokens;
                }
            }
            if (budgetHandle is { } completedHandle)
                budget!.CompleteResponse(completedHandle, completion, mayDeliverWithoutUsage: completion?.DroppedCitations == 0);
            return EnsureCompleted(completion);

            void ReportExtractionDispatch()
            {
                FullReadProgress update;
                lock (stateGate)
                {
                    // A provider may retry its own transport before returning one receipt to the service.
                    if (dispatchedRead is not null || localToken.IsCancellationRequested) return;
                    dispatchedRead = batchProgress[batchIndex];
                    dispatchedRead.SentAttempts++;
                    foreach (var evidence in request.Evidence)
                        if (!evidence.IsReadOnlyOverlapContext && plan.OriginalMessageIds.Contains(evidence.MessageId))
                            sentOriginalMessages.Add(evidence.MessageId);
                    highestDispatchedBatch = Math.Max(highestDispatchedBatch, batchIndex);
                    update = CaptureReadProgress(batchIndex, "dispatched", FullReadProgressKind.BatchSent);
                }
                progress!.Report(update);
            }

            void ReportArrangementDispatch()
            {
                if (!localToken.IsCancellationRequested && Interlocked.Exchange(ref arrangementDispatched, 1) == 0)
                    ReportReadProgress(0, "arranging", FullReadProgressKind.ArrangementStarted);
            }

            void ReleaseUndispatched()
            {
                lock (stateGate)
                {
                    if (budgetHandle is { } undispatched) budget?.ReleaseUndispatched(undispatched);
                    requestCount--;
                }
            }
        }
    }

    private readonly record struct BatchTiming(
        long CriticalExtractionMs, long CriticalQuoteRepairMs,
        long TotalExtractionMs, long TotalQuoteRepairMs,
        int ExtractionRequests, int QuoteRepairRequests,
        long ExtractionTokens, long QuoteRepairTokens)
    {
        internal static BatchTiming CombineParallel(BatchTiming left, BatchTiming right)
        {
            var slower = left.CriticalExtractionMs + left.CriticalQuoteRepairMs >=
                right.CriticalExtractionMs + right.CriticalQuoteRepairMs ? left : right;
            return CombineSequential(left, right) with
            {
                CriticalExtractionMs = slower.CriticalExtractionMs,
                CriticalQuoteRepairMs = slower.CriticalQuoteRepairMs
            };
        }

        internal static BatchTiming CombineSequential(BatchTiming first, BatchTiming second) => new(
            first.CriticalExtractionMs + second.CriticalExtractionMs,
            first.CriticalQuoteRepairMs + second.CriticalQuoteRepairMs,
            first.TotalExtractionMs + second.TotalExtractionMs,
            first.TotalQuoteRepairMs + second.TotalQuoteRepairMs,
            first.ExtractionRequests + second.ExtractionRequests,
            first.QuoteRepairRequests + second.QuoteRepairRequests,
            first.ExtractionTokens + second.ExtractionTokens,
            first.QuoteRepairTokens + second.QuoteRepairTokens);
    }

    private sealed record BatchReadResult(IReadOnlyList<ReviewBatch> Batches, int CorrectedQuotes, BatchTiming Timing,
        bool ReusedOnly = false);

    private sealed class ReadBatchProgress(long estimatedInputTokens)
    {
        internal long EstimatedInputTokens { get; } = estimatedInputTokens;
        internal int SentAttempts { get; set; }
        internal int ReportedAttempts { get; set; }
        internal long ReportedInputTokens { get; set; }
    }

    private static (IReadOnlyList<FullReadFinding> Findings, IReadOnlyList<FullReadFindingSection> Sections)
        RenumberFindings(IReadOnlyList<FullReadFinding> findings, IReadOnlyList<FullReadFindingSection> sections, ref int nextId)
    {
        if (findings.Count == 0 && sections.Count == 0) return ([], []);
        var map = new Dictionary<string, string>(findings.Count, StringComparer.Ordinal);
        var renamedFindings = new FullReadFinding[findings.Count];
        for (var index = 0; index < findings.Count; index++)
        {
            var newId = "f" + (++nextId).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            map[findings[index].Id] = newId;
            renamedFindings[index] = findings[index] with { Id = newId };
        }
        var renamedSections = sections.Select(section => new FullReadFindingSection(section.Title,
            section.FindingIds.Select(id => map.GetValueOrDefault(id, id)).ToArray())).ToArray();
        return (renamedFindings, renamedSections);
    }

    private sealed class ImmediateProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    private bool Fits(AiRequest request)
    {
        try
        {
            if (_client is ILocalAiTokenBudget tokenBudget)
            {
                if (tokenBudget.GetInputTokenUpperBound(request) > tokenBudget.GetInputTokenLimit(request))
                    return false;
                return tokenBudget.GetWireInputUtf8Bytes(request) <= tokenBudget.GetMaxWireUtf8Bytes(request);
            }
            // Explicit review can use space above the extraction planning target.
            var genericLimit = request.IsEvidenceReview ? LocalAiRequestSizer.MaximumInputUtf8Bytes
                : Math.Min(_planner.InputByteBudget, LocalAiRequestSizer.MaximumInputUtf8Bytes);
            if (LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request) > genericLimit)
                return false;
            // The client's own count of what it actually sends, against what one request may carry there.
            return _client is not ILocalAiRequestInputLimit limit || _client is not ILocalAiRequestInputSizer sizer ||
                sizer.GetInputUtf8ByteUpperBound(request) <= limit.GetInputUtf8ByteLimit(request);
        }
        catch (LocalAiException exception) when (exception.Code is "input_too_large" or "full_read_input_too_large")
        {
            return false;
        }
    }

    /// <summary>Shown with an answer whose out-of-range citation markers were removed; empty when none were.</summary>
    public static string DroppedCitationNotice(int count) => count <= 0 ? string.Empty :
        $"\n模型给出的 {count} 处引用编号不属于本次材料（可能抄自旧对话或写错），已删除这些引用标记；" +
        "相关句子保留，但没有可核对的原文出处，请谨慎看待。";

    // A marker naming no source of this step is removed and counted instead of discarding the
    // whole run (a week of all conversations is hundreds of thousands of tokens); nothing is guessed.
    private static (string Answer, IReadOnlyList<string> SourceIds, int Dropped) ReadCitations(string answer,
        HashSet<string> allowedIds, FullReadPlan plan)
    {
        var dropped = 0;
        var ids = new List<string>();
        var kept = CitationPattern.Replace(answer, match =>
        {
            var id = match.Groups[1].Value;
            if (!allowedIds.Contains(id) || !plan.Sources.ContainsKey(id)) { dropped++; return string.Empty; }
            if (!ids.Contains(id, StringComparer.Ordinal)) ids.Add(id);
            return match.Value;
        });
        return (kept, ids, dropped);
    }

    private static void EnsureCurrent(FullReadPlan plan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        plan.EnsureScopeStillActive();
    }

    private static string CoverageNotice(FullReadPlan plan, int processed, int originalReadParts) =>
        plan.Notice + (plan.AttachmentUnitCount == 0
            ? $"已处理 {processed}/{plan.MessageCount} 条已归档消息，"
            : $"已处理 {processed}/{plan.EvidenceUnitCount} 个材料单元（{plan.MessageCount}条已归档消息与{plan.AttachmentUnitCount}个附加材料单元），") +
        $"完成 {plan.Batches.Count} 个原文分段" +
        (originalReadParts > plan.Batches.Count ? $"（超容拆分为 {originalReadParts} 个子段）" : "");

    private static AiRequest ApplyBudget(AiRequest request, AiQuestionBudgetLedger? budget) =>
        budget is null ? request : request with
        {
            MaximumOutputTokens = Math.Min(request.MaximumOutputTokens ?? budget.Settings.MaximumOutputTokens,
                budget.Settings.MaximumOutputTokens)
        };

    private static AiCompletion EnsureCompleted(AiCompletion? completion)
    {
        if (completion is null) throw Error("invalid_response");
        if (completion.Status == AiCompletionStatus.Refused) throw Error("refused");
        if (completion.FinishReason == "length") throw Error("output_limit");
        if (completion.Status != AiCompletionStatus.Completed || completion.FinishReason != "stop")
            throw Error("incomplete");
        if (string.IsNullOrWhiteSpace(completion.Answer) && completion.DroppedCitations == 0) throw Error("invalid_response");
        // Structured source fields are restored by the transport's JSON-aware codec and
        // validated by the findings parser. Regex replacement here would corrupt that contract.
        if (completion.DroppedCitations != 0) throw Error("citation_unknown");
        return completion;
    }

    /// <summary>
    /// The full-read code for a client failure. Codex CLI reports its own provider codes; collapsing them to
    /// <c>request_failed</c> hid a spent quota, and kept size errors from splitting the batch.
    /// </summary>
    internal static string ClientFailure(string code) => code switch
    {
        "rate_limited" or "provider_rate_limited" => "rate_limited",
        "empty_response" or "unsupported_response" => "invalid_response",
        // Both can be cured by reading the batch as two halves, exactly like the host's own checks.
        "response_too_large" or "output_limit" => "output_limit",
        "authentication_failed" or "model_not_listed" or "credential_unavailable" or "timeout" or "connection_failed"
            or "cli_signature_probe_timeout" or "cli_login_probe_timeout"
            or "incomplete_stream" or "citation_unknown" or "citation_format_invalid" or "citation_input_invalid"
            or "input_too_large" or "provider_unavailable" or "provider_transport_failed" or "cli_unavailable" => code,
        _ => "request_failed"
    };

    private static LocalAiException Error(string code) => new("full_read_" + code, code switch
    {
        "provider_unavailable" => "全量阅读未完成：当前模型服务暂时不可用（容量不足或服务端错误）；已停止，没有自动重试、切换服务或把部分结果当作完整总结，请稍后重试。",
        "provider_transport_failed" => "全量阅读未完成：与模型服务的网络连接中断或超时；没有自动重发，也没有把部分结果当作完整总结，请检查网络后重试。",
        "cli_unavailable" => "全量阅读未完成：未找到可验证为 OpenAI 发布的 Codex CLI；请确认 Codex 已安装并可用，没有切换服务。",
        "rate_limited" => "全量阅读未完成：当前 AI 额度、余额或请求频率受到限制；已停止，没有自动重试、切换付费或将部分结果当作完整总结。",
        "authentication_failed" => "全量阅读未完成：当前模型服务未接受授权凭据；请检查 Codex 是否已登录或千问 Key 是否有效，没有把部分结果当作完整总结。",
        "credential_unavailable" => "全量阅读未完成：当前入口的凭据尚未配置或无法解锁；请在「模型」设置里登录 Codex 或设置千问 Key，没有切换服务。",
        "model_not_listed" => "全量阅读未完成：所选模型不在当前服务允许的列表中；请刷新模型列表后重试。",
        "timeout" => "全量阅读未完成：其中一次模型请求超时；没有把已读部分当作完整总结，请稍后重试。",
        "cli_signature_probe_timeout" => "全量阅读未完成：提交原文前，验证 Codex 程序签名超时，请稍后重试。",
        "cli_login_probe_timeout" => "全量阅读未完成：提交原文前，检查 Codex 登录状态超时，请稍后重试。",
        "incomplete_stream" => "全量阅读未完成：生成连接中断或缺少完成标记；已收起生成中草稿，没有把部分回答当作完整总结，也没有自动重发。",
        "connection_failed" => "全量阅读未完成：无法连接当前模型服务；请检查所选入口的连接状态，没有自动切换或把部分结果当作完整总结。",
        "refused" => "全量阅读未完成：模型拒绝了其中一次请求；没有把部分结果当作完整总结。",
        "incomplete" => "全量阅读未完成：模型输出被截断或未正常结束；没有把部分结果当作完整总结。",
        "output_limit" => "全量阅读未完成：本次输出空间不足（含思考），模型的正文未完整生成；未采纳为完整结果。这不等同于上下文超限。阅读原文时超出的分段会自动拆小重读。可缩小范围或降低思考强度后重新提问。",
        "unknown_citation" => "全量阅读未完成：模型引用了当前材料中不存在的原文编号；结果未被采纳。",
        "citation_unknown" => "全量阅读未完成：模型引用了本次允许来源以外的编号；单段重试后仍未通过校验，未采纳结果或猜测编号。",
        "citation_format_invalid" => "全量阅读未完成：模型引用编号格式无效；单段重试后仍未通过校验，未采纳结果或猜测编号。",
        "citation_input_invalid" => "全量阅读未完成：本次引用输入未通过来源白名单校验；未发送该次请求，没有扩大参考范围。",
        "input_too_large" => "全量阅读未完成：某次输入超过保守预算；未发送过大请求，也没有丢弃消息。",
        "resource_limit" => "全量阅读未完成：原文分段或整理请求超过本次资源上限；请主动缩小时间范围后重试。",
        "invalid_plan" => "全量阅读未完成：原文分段计数不一致；结果未被采纳。",
        "invalid_response" => "全量阅读未完成：模型没有返回可用正文；结果未被采纳。",
        _ => "全量阅读未完成：其中一次模型请求失败；没有把已读部分当作完整总结，请稍后重试。"
    });

}
