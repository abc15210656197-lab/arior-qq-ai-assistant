using System.Diagnostics;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

public sealed record FullReadProgress(int ProcessedMessages, int TotalMessages, int BatchIndex,
    int BatchCount, string Stage)
{
    public int ReceivedCharacters { get; init; }
    public string PreviewText { get; init; } = string.Empty;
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
}

/// <summary>
/// Reads every planned source segment before producing a range-wide answer. Validated findings
/// remain immutable derived material; the model can organise their IDs but cannot rewrite them.
/// This service never widens scope, samples messages, or treats a partial run as complete.
/// </summary>
public sealed class FullReadAiService(ILocalAiClient client, FullReadPlanner planner,
    Func<CancellationToken, Task>? beforeModelRequest = null)
{
    public const int MaximumModelRequests = 512;
    // An original batch whose findings plus reasoning overflow the output allowance is re-read as
    // halves (at most twice, so up to four parts) instead of failing the whole question.
    // Splitting continues until a single message, which cannot be split; the request cap still bounds the total.
    public const int MaximumOutputSplitDepth = int.MaxValue;
    // Only the organisation request is bounded here. Every finding remains in the local ledger
    // and is rendered, including findings not assigned to a section by the model.
    private const int MaximumArrangementFindings = 256;
    private static readonly Regex CitationPattern = new(@"\[message_id:([^\[\]\r\n]+)\]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    private readonly ILocalAiClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly FullReadPlanner _planner = FitPlanner(client, planner ?? throw new ArgumentNullException(nameof(planner)),
        allowConcurrency: beforeModelRequest is null);
    private readonly Func<CancellationToken, Task>? _beforeModelRequest = beforeModelRequest;

    // A client whose request carries more than the generic sizer counts (a harness question: text
    // escaped again, engine prompt, tool rounds) gets smaller batches from the start; Fits still checks
    // its exact count before every request.
    private static FullReadPlanner FitPlanner(ILocalAiClient? client, FullReadPlanner planner, bool allowConcurrency)
    {
        var fitted = client is ILocalAiRequestInputLimit limit
            ? planner.WithInputByteBudget(limit.GetPlanningInputByteBudget(planner.InputByteBudget)) : planner;
        // Leave room for the bounded first response when it accompanies the same originals in
        // review. Exact sizing still runs before transmission; nothing is truncated to make it fit.
        const int maximumReviewPlanningBytes = 640 * 1024;
        // Single-batch-first: keep all authorized text in one request whenever it fits safely inside
        // the context window (avoids repeating fixed prompt/base/memory overhead and triggering an extra
        // Arrangement pass). Multi-batch scopes (exceeding capacity or decoupled visuals) still run in parallel.
        _ = allowConcurrency;
        return fitted.WithInputByteBudget(Math.Min(fitted.InputByteBudget, maximumReviewPlanningBytes))
            .WithVisualBudget(client as ILocalAiVisualBudget)
            .WithTokenBudget(client as ILocalAiTokenBudget)
            .WithParallelSharding(1);
    }

    public FullReadAiService WithClient(ILocalAiClient questionClient) => new(questionClient, _planner, _beforeModelRequest);

    /// <summary>Originals one request of this client may carry; a targeted selection larger than this is read in batches instead.</summary>
    internal int InputByteBudget => _planner.InputByteBudget;

    public async Task<FullReadAiResult> AnswerAsync(Guid generation, string model, string question,
        IProgress<FullReadProgress>? progress = null, CancellationToken cancellationToken = default,
        IReadOnlyList<AiConversationTurn>? conversationTurns = null, AiQuestionBudgetSettings? budgetSettings = null,
        string? reasoningEffort = null, IReadOnlyList<AiEvidence>? attachmentEvidence = null, string? workspaceMemory = null,
        string? dynamicContextMemory = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new FullReadProgress(0, 0, 0, 0, "loading"));
        var prepared = await PrepareAsync(generation, model, question, cancellationToken,
            conversationTurns, budgetSettings, reasoningEffort, attachmentEvidence, workspaceMemory, dynamicContextMemory).ConfigureAwait(false);
        return await ExecutePreparedAsync(prepared, progress, cancellationToken).ConfigureAwait(false);
    }

    public Task<PreparedFullReadAnswer> PrepareAsync(Guid generation, string model, string question,
        CancellationToken cancellationToken = default, IReadOnlyList<AiConversationTurn>? conversationTurns = null,
        AiQuestionBudgetSettings? budgetSettings = null, string? reasoningEffort = null,
        IReadOnlyList<AiEvidence>? attachmentEvidence = null, string? workspaceMemory = null, string? dynamicContextMemory = null) =>
        PrepareWithBudgetAsync(generation, model, question, cancellationToken, conversationTurns, budgetSettings,
            reasoningEffort, attachmentEvidence, workspaceMemory, dynamicContextMemory);

    internal async Task<PreparedFullReadAnswer> PrepareWithBudgetAsync(Guid generation, string model, string question,
        CancellationToken cancellationToken = default, IReadOnlyList<AiConversationTurn>? conversationTurns = null,
        AiQuestionBudgetSettings? budgetSettings = null, string? reasoningEffort = null,
        IReadOnlyList<AiEvidence>? attachmentEvidence = null, string? workspaceMemory = null, string? dynamicContextMemory = null,
        AiQuestionBudgetLedger? questionBudget = null, bool evidenceReview = true, bool questionAfterMaterial = false,
        bool meteredByHarness = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        // Freeze the caller's material selection before the first asynchronous archive read.
        var capturedAttachments = FullReadPlanner.CaptureAttachmentEvidence(attachmentEvidence);
        var capturedConversation = LocalAiRequestSizer.CaptureConversationTurns(conversationTurns);
        var activePlanner = _client is ILocalAiTokenBudget tokenBudget
            ? _planner.WithTokenBudget(tokenBudget, model, evidenceReview)
            : _planner;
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
        var knownReviews = hasRequests && evidenceReview ? plan.Batches.Count(batch => !IsPureVisualEvidence(batch.Evidence)) : 0;
        return new PreparedFullReadAnswer(this, plan, model, new(plan.EvidenceUnitCount, plan.Batches.Count,
            hasRequests ? plan.Batches.Count : 0, inputs, outputs, hasRequests && plan.Batches.Count > 1,
            budget?.Settings.TokenLimit, budget?.Settings.MaximumOutputTokens)
            {
                KnownReviewRequests = knownReviews,
                MayComposeNoFindingsAnswer = hasRequests && !ChatQuestionRouting.IsStandaloneSummary(plan.Question)
            }, meteredByHarness ? null : budget, reasoningEffort) { EvidenceReview = evidenceReview };
    }

    private bool IsPureVisualEvidence(IReadOnlyList<AiEvidence> batchEvidence) =>
        _client is ILocalAiVisualBudget visual &&
        batchEvidence.Count > 0 &&
        batchEvidence.All(item => visual.TryGetVisualWeight(item.MessageId, out _, out _));

    public async Task<FullReadAiResult> ExecutePreparedAsync(PreparedFullReadAnswer prepared,
        IProgress<FullReadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        prepared.BeginExecution(this);
        try { return await ExecutePreparedCoreAsync(prepared, progress, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException exception) when (prepared.Budget is { } budget)
        {
            budget.MarkInterrupted();
            throw new AiQuestionBudgetCanceledException(budget.Snapshot, exception, cancellationToken);
        }
        catch (AiQuestionBudgetException) { throw; }
        catch (Exception exception) when (prepared.Budget is { } budget)
        {
            budget.MarkInterrupted();
            var code = exception is LocalAiException local ? local.Code : "full_read_request_failed";
            var message = exception is LocalAiException safe ? safe.Message : Error("request_failed").Message;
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
        return LocalAiRequestSizer.FitConversationTurns(new AiRequest(model,
            FullReadPrompt.ExtractionQuestion(plan.Background, plan.Question, index + 1, count, Media,
                directMaterial: _client is CodexCliAiClient && !Media.Any), evidence)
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

    private async Task<FullReadAiResult> ExecutePreparedCoreAsync(PreparedFullReadAnswer prepared,
        IProgress<FullReadProgress>? progress, CancellationToken cancellationToken)
    {
        var plan = prepared.Plan;
        var model = prepared.ModelId;
        var budget = prepared.Budget;
        var totalUnits = plan.EvidenceUnitCount;
        EnsureCurrent(plan, cancellationToken);
        var stateGate = new Lock();
        var requestCount = 0;
        var processedMessages = 0;
        var findingNumber = 0;
        var originalReadParts = 0;
        var correctedQuotes = 0;
        var reviewRequests = 0;
        var reviewAdded = 0;
        var reviewReplaced = 0;
        var reviewExcluded = 0;
        var unreviewedSegments = 0;
        var usage = new AiTokenUsageAccumulator();
        var droppedCitations = 0;
        var examDates = ExamScheduleEvidence.ForQuestion(plan.Question);
        var isStandaloneSummary = ChatQuestionRouting.IsStandaloneSummary(plan.Question);
        string? previousUserQuestion = null;
        string? noFindingsAnswer = null;
        var noFindingsAnswerNotice = string.Empty;
        var maxConcurrency = _client is IConcurrentLocalAiClient concurrent && _beforeModelRequest is null
            ? Math.Clamp(concurrent.MaxConcurrentTurns, 1, 4) : 1;

        if (totalUnits == 0)
            return FinishLocal("当前所选会话和时间内没有已归档消息；不是模型故障。请改变参考时间，或先同步该区段。不会自动扩大范围。",
                "local_empty_scope");
        if (plan.TextMessageCount == 0 && plan.AttachmentUnitCount == 0 && !Media.Any)
            return FinishLocal($"所选范围已归档 {plan.MessageCount} 条消息，但只有图片、附件或其他非文字占位，没有可供总结的文字正文。" +
                "本题没有可读取的QQ图片或文件（可能是提问时未勾选关联、范围内没有，或当前模型不支持看图），不能据此推测其内容。",
                "local_no_text");
        if (plan.Batches.Count == 0 || MinimumModelRequests(plan.Batches.Count, prepared.EvidenceReview) > MaximumModelRequests)
            throw Error("resource_limit");

        // A long original message may span several batches. Count it as processed only
        // after all of its fragments have completed, not once per fragment or at first sight.
        var remainingFragments = plan.Batches.SelectMany(batch => batch.Evidence)
            .GroupBy(evidence => evidence.MessageId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var findings = new List<FullReadFinding>();
        var sections = new List<FullReadFindingSection>();
        var readTiming = default(BatchTiming);
        var usedParallelBatches = maxConcurrency > 1 && plan.Batches.Count > 1;
        var readPhaseSw = Stopwatch.StartNew();
        if (usedParallelBatches)
        {
            var batchResults = new BatchReadResult[plan.Batches.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, plan.Batches.Count),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(plan.Batches.Count, maxConcurrency),
                    CancellationToken = cancellationToken
                },
                async (index, batchToken) =>
                {
                    EnsureCurrent(plan, batchToken);
                    var batch = plan.Batches[index];
                    int currentProcessed;
                    lock (stateGate) currentProcessed = processedMessages;
                    progress?.Report(new FullReadProgress(currentProcessed, totalUnits, index + 1,
                        plan.Batches.Count, "reading"));
                    var read = await ReadOriginalIsolatedAsync(index, batch.Evidence, 0, wholeRange: false, batchToken).ConfigureAwait(false);
                    lock (stateGate)
                    {
                        foreach (var evidence in batch.Evidence)
                            if (--remainingFragments[evidence.MessageId] == 0) processedMessages++;
                        currentProcessed = processedMessages;
                    }
                    EnsureCurrent(plan, batchToken);
                    progress?.Report(new FullReadProgress(currentProcessed, totalUnits, index + 1,
                        plan.Batches.Count, "reading"));
                    EnsureCurrent(plan, batchToken);
                    batchResults[index] = read;
                }).ConfigureAwait(false);
            foreach (var read in batchResults)
            {
                var (renumberedFindings, renumberedSections) = RenumberFindings(read.Findings, read.Sections, ref findingNumber);
                findings.AddRange(renumberedFindings);
                sections.AddRange(renumberedSections);
                originalReadParts += read.Parts;
                correctedQuotes += read.CorrectedQuotes;
                reviewRequests += read.ReviewRequests;
                reviewAdded += read.ReviewAdded;
                reviewReplaced += read.ReviewReplaced;
                reviewExcluded += read.ReviewExcluded;
                unreviewedSegments += read.UnreviewedSegments;
                readTiming = BatchTiming.CombineParallel(readTiming, read.Timing);
            }
        }
        else
        {
            for (var index = 0; index < plan.Batches.Count; index++)
            {
                EnsureCurrent(plan, cancellationToken);
                var batch = plan.Batches[index];
                progress?.Report(new FullReadProgress(processedMessages, totalUnits, index + 1,
                    plan.Batches.Count, "reading"));
                var read = await ReadOriginalAsync(index, batch.Evidence, 0, wholeRange: plan.Batches.Count == 1).ConfigureAwait(false);
                foreach (var evidence in batch.Evidence)
                    if (--remainingFragments[evidence.MessageId] == 0) processedMessages++;
                EnsureCurrent(plan, cancellationToken);
                progress?.Report(new FullReadProgress(processedMessages, totalUnits, index + 1,
                    plan.Batches.Count, "reading"));
                EnsureCurrent(plan, cancellationToken);

                findings.AddRange(read.Findings);
                sections.AddRange(read.Sections);
                originalReadParts += read.Parts;
                readTiming = BatchTiming.CombineSequential(readTiming, read.Timing);
            }
        }
        readPhaseSw.Stop();

        if (readTiming.ExtractionRequests > 0)
            DiagnosticEvents.Record(DiagnosticOperation.AskAiExtraction, DiagnosticOutcome.Succeeded,
                milliseconds: readTiming.CriticalExtractionMs, count: originalReadParts,
                pages: readTiming.ExtractionRequests, tokens: readTiming.ExtractionTokens);
        if (readTiming.QuoteRepairRequests > 0)
            DiagnosticEvents.Record(DiagnosticOperation.AskAiQuoteRepair, DiagnosticOutcome.Succeeded,
                milliseconds: readTiming.CriticalQuoteRepairMs, count: correctedQuotes,
                pages: readTiming.QuoteRepairRequests, tokens: readTiming.QuoteRepairTokens);
        if (reviewRequests > 0)
            DiagnosticEvents.Record(DiagnosticOperation.AskAiReview, DiagnosticOutcome.Succeeded,
                milliseconds: readTiming.CriticalReviewMs, count: reviewRequests,
                pages: reviewRequests, tokens: readTiming.ReviewTokens);

        // This check catches an invalid planner contract without presenting a partial run
        // as a full read. Non-text placeholders are also included in the original plan.
        if (processedMessages != totalUnits || remainingFragments.Values.Any(value => value != 0))
            throw Error("invalid_plan");

        // A complete single response already contains both immutable findings and their section
        // assignments. Larger reads only ask the model to order IDs; it cannot rewrite or remove
        // a finding. No generated summary replaces the locally retained original findings.
        long arrangementMs = 0;
        var arrangementRequests = 0;
        long arrangementTokens = 0;
        if (originalReadParts > 1 && findings.Count > 1)
        {
            var arrangementSw = Stopwatch.StartNew();
            var groups = PackArrangement(model, plan, findings, prepared.ReasoningEffort, cancellationToken);
            sections.Clear();
            if (maxConcurrency > 1 && groups.Count > 1)
            {
                var arranged = new IReadOnlyList<FullReadFindingSection>[groups.Count];
                await Parallel.ForEachAsync(Enumerable.Range(0, groups.Count),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Min(groups.Count, maxConcurrency),
                        CancellationToken = cancellationToken
                    },
                    async (groupIndex, groupToken) =>
                    {
                        var group = groups[groupIndex];
                        EnsureCurrent(plan, groupToken);
                        progress?.Report(new FullReadProgress(processedMessages, totalUnits,
                            groupIndex + 1, groups.Count, "reducing"));
                        var request = ArrangementRequest(model, plan, group, prepared.ReasoningEffort);
                        if (!Fits(request))
                        {
                            arranged[groupIndex] = FullReadFindings.NormalizeSections(group, []);
                            return;
                        }
                        var response = await CompleteCheckedAsync(request, groupIndex + 1, groups.Count, groupToken).ConfigureAwait(false);
                        lock (stateGate)
                        {
                            arrangementRequests++;
                            arrangementTokens += response.Usage?.TotalTokens ?? 0;
                        }
                        try { arranged[groupIndex] = FullReadFindings.ParseArrangement(response.Answer, group); }
                        catch (LocalAiException exception) when (exception.Code == "full_read_invalid_arrangement")
                        {
                            EnsureCurrent(plan, groupToken);
                            arranged[groupIndex] = FullReadFindings.NormalizeSections(group, []);
                        }
                    }).ConfigureAwait(false);
                foreach (var groupSections in arranged) sections.AddRange(groupSections);
            }
            else
            {
                for (var groupIndex = 0; groupIndex < groups.Count; groupIndex++)
                {
                    var group = groups[groupIndex];
                    EnsureCurrent(plan, cancellationToken);
                    progress?.Report(new FullReadProgress(processedMessages, totalUnits,
                        groupIndex + 1, groups.Count, "reducing"));
                    var request = ArrangementRequest(model, plan, group, prepared.ReasoningEffort);
                    // A single finding too large for an optional organisation call still has a
                    // complete local representation. Preserve it without sending an oversized request.
                    if (!Fits(request))
                    {
                        sections.AddRange(FullReadFindings.NormalizeSections(group, []));
                        continue;
                    }
                    var response = await CompleteCheckedAsync(request, groupIndex + 1, groups.Count, cancellationToken).ConfigureAwait(false);
                    arrangementRequests++;
                    arrangementTokens += response.Usage?.TotalTokens ?? 0;
                    try
                    {
                        sections.AddRange(FullReadFindings.ParseArrangement(response.Answer, group));
                    }
                    catch (LocalAiException exception) when (exception.Code == "full_read_invalid_arrangement")
                    {
                        // Only a completed-but-malformed section assignment may fall back locally.
                        // Cancellation, uncertain usage, scope, network and provider errors still fail.
                        EnsureCurrent(plan, cancellationToken);
                        sections.AddRange(FullReadFindings.NormalizeSections(group, []));
                    }
                }
            }
            arrangementSw.Stop();
            arrangementMs = arrangementSw.ElapsedMilliseconds;
            if (arrangementRequests > 0)
                DiagnosticEvents.Record(DiagnosticOperation.AskAiArrangement, DiagnosticOutcome.Succeeded,
                    milliseconds: arrangementMs, count: findings.Count,
                    pages: arrangementRequests, tokens: arrangementTokens);
        }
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
            CriticalReviewMs = readTiming.CriticalReviewMs,
            TotalExtractionMs = readTiming.TotalExtractionMs,
            TotalQuoteRepairMs = readTiming.TotalQuoteRepairMs,
            TotalReviewMs = readTiming.TotalReviewMs,
            ArrangementMs = arrangementMs,
            NoFindingsAnswerMs = noFindingsAnswerMs,
            ExtractionRequests = readTiming.ExtractionRequests,
            QuoteRepairRequests = readTiming.QuoteRepairRequests,
            ReviewRequests = reviewRequests,
            ArrangementRequests = arrangementRequests,
            NoFindingsAnswerRequests = noFindingsAnswerRequests,
            UsedParallelBatches = usedParallelBatches
        };
        return Finish(findings, sections, stageTimings);

        async Task<string?> ComposeNoFindingsAnswerAsync()
        {
            EnsureCurrent(plan, cancellationToken);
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
                originalReadParts, reviewRequests), [])
            {
                FullReadResponse = FullReadResponseKind.NoFindingsAnswer,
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
                    // Only an extraction request that completed may contribute a prior user question.
                    if (!isStandaloneSummary && request.ConversationTurns.LastOrDefault()?.Question is { Length: <= 512 } priorQuestion &&
                        !priorQuestion.Any(char.IsControl))
                        Interlocked.CompareExchange(ref previousUserQuestion, priorQuestion, null);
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

        async Task<BatchReadResult> ReadOriginalIsolatedAsync(int index, IReadOnlyList<AiEvidence> evidence,
            int depth, bool wholeRange, CancellationToken localToken)
        {
            var count = wholeRange ? plan.Batches.Count : Math.Max(2, plan.Batches.Count);
            var batchSession = new AiAppendSession("batch:" + Guid.NewGuid().ToString("N"), keepAliveForFollowUps: false);
            try
            {
                var request = OriginalRequest(plan, model, index, evidence, count, prepared.ReasoningEffort, batchSession);
                AiCompletion response;
                long extractionMs;
                int extractionAttempts;
                try
                {
                    (response, extractionMs, extractionAttempts) = await CompleteExtractionTimedAsync(request, index + 1, plan.Batches.Count, localToken).ConfigureAwait(false);
                }
                catch (LocalAiException exception) when (exception.Code is "full_read_output_limit" or "full_read_input_too_large" &&
                    depth < MaximumOutputSplitDepth && evidence.Count >= 2)
                {
                    var half = evidence.Count / 2;
                    var leftTask = ReadOriginalIsolatedAsync(index, evidence.Take(half).ToArray(), depth + 1, wholeRange: false, localToken);
                    var rightTask = ReadOriginalIsolatedAsync(index, evidence.Skip(half).ToArray(), depth + 1, wholeRange: false, localToken);
                    var halves = await Task.WhenAll(leftTask, rightTask).ConfigureAwait(false);
                    return CombineIsolated(halves[0], halves[1]);
                }

                var extractionTokens = response.Usage?.TotalTokens ?? 0;
                long quoteRepairMs = 0;
                var quoteRepairRequests = 0;
                long quoteRepairTokens = 0;
                var localFindingNumber = 0;
                var localCorrectedQuotes = 0;
                var readMedia = ReadMediaSourceIds().ToHashSet(StringComparer.Ordinal);
                FullReadFindingBatch parsed;
                try
                {
                    parsed = FullReadFindings.Parse(response.Answer, evidence, readMedia, ref localFindingNumber, allowEmptySources: true);
                }
                catch (LocalAiException exception) when (exception.Code == "full_read_invalid_findings")
                {
                    var repair = FullReadFindings.PrepareQuoteRepair(response.Answer, evidence, readMedia);
                    if (repair is null) throw;
                    EnsureCurrent(plan, localToken);
                    var repairRequest = repair.CreateRequest(request);
                    var (correction, repairElapsedMs) = await CompleteTimedAsync(repairRequest, index + 1, plan.Batches.Count, localToken).ConfigureAwait(false);
                    quoteRepairMs += repairElapsedMs;
                    quoteRepairRequests++;
                    quoteRepairTokens += correction.Usage?.TotalTokens ?? 0;
                    EnsureCurrent(plan, localToken);
                    parsed = FullReadFindings.ApplyAvailableQuoteRepairs(repair, correction.Answer, evidence, readMedia,
                        ref localFindingNumber, out localCorrectedQuotes);
                }
                EnsureCurrent(plan, localToken);
                BatchTiming MakeTiming(long reviewMs = 0, long reviewTokens = 0) => new(
                    extractionMs, quoteRepairMs, reviewMs,
                    extractionMs, quoteRepairMs, reviewMs,
                    extractionAttempts, quoteRepairRequests,
                    extractionTokens, quoteRepairTokens, reviewTokens);
                if (!prepared.EvidenceReview)
                    return new(parsed.Findings, parsed.Sections, 1, localCorrectedQuotes, 0, 0, 0, 0, 0, MakeTiming());
                var review = FullReadFindings.PrepareEvidenceReview(parsed, evidence);
                // A pure-visual segment has only image/PDF-page placeholders; text-only review cannot see visuals
                // and locks every visual finding as non-editable, so skip the no-op text-only review pass.
                if (IsPureVisualEvidence(evidence) && review.Items.All(item => !item.Editable))
                    return new(parsed.Findings, parsed.Sections, 1, localCorrectedQuotes, 0, 0, 0, 0, 0, MakeTiming());
                var reviewRequest = request with
                {
                    Question = FullReadPrompt.EvidenceReviewQuestion(plan.Background, plan.Question, wholeRange),
                    FullReadResponse = FullReadResponseKind.EvidenceReview,
                    ReviewFindings = review.Items,
                    QuoteRepairTargets = [],
                    AppendSession = batchSession
                };
                if (!Fits(reviewRequest with { ReasoningEffort = prepared.ReasoningEffort,
                        MaximumOutputTokens = budget?.Settings.MaximumOutputTokens ?? reviewRequest.MaximumOutputTokens }))
                {
                    if (evidence.Count >= 2 && depth < MaximumOutputSplitDepth)
                    {
                        var half = evidence.Count / 2;
                        var leftTask = ReadOriginalIsolatedAsync(index, evidence.Take(half).ToArray(), depth + 1, wholeRange: false, localToken);
                        var rightTask = ReadOriginalIsolatedAsync(index, evidence.Skip(half).ToArray(), depth + 1, wholeRange: false, localToken);
                        var halves = await Task.WhenAll(leftTask, rightTask).ConfigureAwait(false);
                        return CombineIsolated(halves[0], halves[1]);
                    }
                    return new(parsed.Findings, parsed.Sections, 1, localCorrectedQuotes, 0, 0, 0, 0, 1, MakeTiming());
                }
                var (reviewedResponse, reviewElapsedMs) = await CompleteTimedAsync(reviewRequest, index + 1, plan.Batches.Count, localToken).ConfigureAwait(false);
                EnsureCurrent(plan, localToken);
                var reviewed = FullReadFindings.ApplyEvidenceReview(review, reviewedResponse.Answer, evidence, ref localFindingNumber,
                    allowEmptySources: true);
                return new(reviewed.Batch.Findings, reviewed.Batch.Sections, 1, localCorrectedQuotes, 1,
                    reviewed.Added, reviewed.Replaced, reviewed.Excluded, 0,
                    MakeTiming(reviewElapsedMs, reviewedResponse.Usage?.TotalTokens ?? 0));
            }
            finally
            {
                _ = CodexCliAppServerPool.Shared.CloseSessionAsync(batchSession.SessionKey);
            }
        }

        async Task<(IReadOnlyList<FullReadFinding> Findings, IReadOnlyList<FullReadFindingSection> Sections, int Parts, BatchTiming Timing)>
            ReadOriginalAsync(int index, IReadOnlyList<AiEvidence> evidence, int depth, bool wholeRange)
        {
            // Once a whole-range batch is split, each child must use partial-range wording.
            var count = wholeRange ? plan.Batches.Count : Math.Max(2, plan.Batches.Count);
            var usesSharedScopeSession = wholeRange && depth == 0 && plan.Batches.Count == 1 && prepared.ScopeAppendSession is not null;
            var batchSession = usesSharedScopeSession
                ? prepared.ScopeAppendSession!
                : new AiAppendSession("batch:" + Guid.NewGuid().ToString("N"), keepAliveForFollowUps: false);
            try
            {
                var request = OriginalRequest(plan, model, index, evidence, count, prepared.ReasoningEffort, batchSession);
                AiCompletion response;
                long extractionMs;
                int extractionAttempts;
                try
                {
                    (response, extractionMs, extractionAttempts) = await CompleteExtractionTimedAsync(request, index + 1, plan.Batches.Count, cancellationToken).ConfigureAwait(false);
                }
                catch (LocalAiException exception) when (exception.Code is "full_read_output_limit" or "full_read_input_too_large" &&
                    depth < MaximumOutputSplitDepth && evidence.Count >= 2)
                {
                    // The findings of this batch did not fit the output allowance (reasoning included), or the
                    // client's exact count of the request exceeded what it may send (checked before sending).
                    // Re-read it as two halves; nothing is dropped, and each half yields its own findings.
                    var half = evidence.Count / 2;
                    if (maxConcurrency > 1)
                    {
                        var leftTask = ReadOriginalIsolatedAsync(index, evidence.Take(half).ToArray(), depth + 1, wholeRange: false, cancellationToken);
                        var rightTask = ReadOriginalIsolatedAsync(index, evidence.Skip(half).ToArray(), depth + 1, wholeRange: false, cancellationToken);
                        var combined = CombineIsolated(await leftTask.ConfigureAwait(false), await rightTask.ConfigureAwait(false));
                        var (renumberedFindings, renumberedSections) = RenumberFindings(combined.Findings, combined.Sections, ref findingNumber);
                        correctedQuotes += combined.CorrectedQuotes;
                        reviewRequests += combined.ReviewRequests;
                        reviewAdded += combined.ReviewAdded;
                        reviewReplaced += combined.ReviewReplaced;
                        reviewExcluded += combined.ReviewExcluded;
                        unreviewedSegments += combined.UnreviewedSegments;
                        return (renumberedFindings, renumberedSections, combined.Parts, combined.Timing);
                    }
                    var left = await ReadOriginalAsync(index, evidence.Take(half).ToArray(), depth + 1, wholeRange: false).ConfigureAwait(false);
                    var right = await ReadOriginalAsync(index, evidence.Skip(half).ToArray(), depth + 1, wholeRange: false).ConfigureAwait(false);
                    return ([.. left.Findings, .. right.Findings], [.. left.Sections, .. right.Sections], left.Parts + right.Parts,
                        BatchTiming.CombineSequential(left.Timing, right.Timing));
                }

                var extractionTokens = response.Usage?.TotalTokens ?? 0;
                long quoteRepairMs = 0;
                var quoteRepairRequests = 0;
                long quoteRepairTokens = 0;
                // Freeze media availability so the correction cannot cite material the extraction did not read.
                var readMedia = ReadMediaSourceIds().ToHashSet(StringComparer.Ordinal);
                FullReadFindingBatch parsed;
                try
                {
                    parsed = FullReadFindings.Parse(response.Answer, evidence, readMedia, ref findingNumber, allowEmptySources: true);
                }
                catch (LocalAiException exception) when (exception.Code == "full_read_invalid_findings")
                {
                    // The preparation scans the whole batch. Only mismatched textual quotations
                    // qualify; any other structural, scope or media failure still rejects it.
                    var repair = FullReadFindings.PrepareQuoteRepair(response.Answer, evidence, readMedia);
                    if (repair is null) throw;
                    EnsureCurrent(plan, cancellationToken);
                    var repairRequest = repair.CreateRequest(request);
                    // Exactly one correction attempt, charged to this question. This is deliberately
                    // outside the output-splitting catch: a failed repair cannot trigger new findings.
                    var (correction, repairElapsedMs) = await CompleteTimedAsync(repairRequest, index + 1, plan.Batches.Count, cancellationToken).ConfigureAwait(false);
                    quoteRepairMs += repairElapsedMs;
                    quoteRepairRequests++;
                    quoteRepairTokens += correction.Usage?.TotalTokens ?? 0;
                    EnsureCurrent(plan, cancellationToken);
                    parsed = FullReadFindings.ApplyAvailableQuoteRepairs(repair, correction.Answer, evidence, readMedia,
                        ref findingNumber, out var appliedQuotes);
                    correctedQuotes += appliedQuotes;
                }
                EnsureCurrent(plan, cancellationToken);
                BatchTiming MakeTiming(long reviewMs = 0, long reviewTokens = 0) => new(
                    extractionMs, quoteRepairMs, reviewMs,
                    extractionMs, quoteRepairMs, reviewMs,
                    extractionAttempts, quoteRepairRequests,
                    extractionTokens, quoteRepairTokens, reviewTokens);
                // The review pass costs one more request per segment; the user can turn it off per question.
                if (!prepared.EvidenceReview) return (parsed.Findings, parsed.Sections, 1, MakeTiming());
                var review = FullReadFindings.PrepareEvidenceReview(parsed, evidence);
                if (IsPureVisualEvidence(evidence) && review.Items.All(item => !item.Editable))
                    return (parsed.Findings, parsed.Sections, 1, MakeTiming());
                var reviewRequest = request with
                {
                    Question = FullReadPrompt.EvidenceReviewQuestion(plan.Background, plan.Question, wholeRange),
                    FullReadResponse = FullReadResponseKind.EvidenceReview,
                    ReviewFindings = review.Items,
                    QuoteRepairTargets = [],
                    AppendSession = batchSession
                };
                // Review cannot read new media. The review request carries the batch plus its draft, so it
                // can exceed what the client may send even when the extraction fit: re-read the batch as two halves
                // (each reviewed on its own) instead of failing the whole question. A single message that still does
                // not fit keeps its checked first draft and is reported as not reviewed.
                if (!Fits(reviewRequest with { ReasoningEffort = prepared.ReasoningEffort,
                        MaximumOutputTokens = budget?.Settings.MaximumOutputTokens ?? reviewRequest.MaximumOutputTokens }))
                {
                    if (evidence.Count >= 2 && depth < MaximumOutputSplitDepth)
                    {
                        var half = evidence.Count / 2;
                        if (maxConcurrency > 1)
                        {
                            var leftTask = ReadOriginalIsolatedAsync(index, evidence.Take(half).ToArray(), depth + 1, wholeRange: false, cancellationToken);
                            var rightTask = ReadOriginalIsolatedAsync(index, evidence.Skip(half).ToArray(), depth + 1, wholeRange: false, cancellationToken);
                            var combined = CombineIsolated(await leftTask.ConfigureAwait(false), await rightTask.ConfigureAwait(false));
                            var (renumberedFindings, renumberedSections) = RenumberFindings(combined.Findings, combined.Sections, ref findingNumber);
                            correctedQuotes += combined.CorrectedQuotes;
                            reviewRequests += combined.ReviewRequests;
                            reviewAdded += combined.ReviewAdded;
                            reviewReplaced += combined.ReviewReplaced;
                            reviewExcluded += combined.ReviewExcluded;
                            unreviewedSegments += combined.UnreviewedSegments;
                            return (renumberedFindings, renumberedSections, combined.Parts, combined.Timing);
                        }
                        var left = await ReadOriginalAsync(index, evidence.Take(half).ToArray(), depth + 1, wholeRange: false).ConfigureAwait(false);
                        var right = await ReadOriginalAsync(index, evidence.Skip(half).ToArray(), depth + 1, wholeRange: false).ConfigureAwait(false);
                        return ([.. left.Findings, .. right.Findings], [.. left.Sections, .. right.Sections], left.Parts + right.Parts,
                            BatchTiming.CombineSequential(left.Timing, right.Timing));
                    }
                    unreviewedSegments++;
                    return (parsed.Findings, parsed.Sections, 1, MakeTiming());
                }
                var (reviewedResponse, reviewElapsedMs) = await CompleteTimedAsync(reviewRequest, index + 1, plan.Batches.Count, cancellationToken).ConfigureAwait(false);
                EnsureCurrent(plan, cancellationToken);
                var reviewed = FullReadFindings.ApplyEvidenceReview(review, reviewedResponse.Answer, evidence, ref findingNumber,
                    allowEmptySources: true);
                reviewRequests++;
                reviewAdded += reviewed.Added;
                reviewReplaced += reviewed.Replaced;
                reviewExcluded += reviewed.Excluded;
                return (reviewed.Batch.Findings, reviewed.Batch.Sections, 1,
                    MakeTiming(reviewElapsedMs, reviewedResponse.Usage?.TotalTokens ?? 0));
            }
            finally
            {
                if (!usesSharedScopeSession)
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
                totalUnits, processedMessages, 0) { BudgetStatus = budget?.Snapshot };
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
            return readMedia;
        }

        FullReadAiResult Finish(IReadOnlyList<FullReadFinding> completeFindings,
            IReadOnlyList<FullReadFindingSection> proposedSections, FullReadStageTimings stageTimings)
        {
            EnsureCurrent(plan, cancellationToken);
            if (processedMessages != totalUnits) throw Error("invalid_plan");
            var normalizedSections = FullReadFindings.NormalizeSections(completeFindings, proposedSections);
            var presentedIds = normalizedSections.SelectMany(section => section.FindingIds).ToArray();
            var findingIds = completeFindings.Select(finding => finding.Id).ToHashSet(StringComparer.Ordinal);
            if (findingIds.Count != completeFindings.Count || presentedIds.Length != completeFindings.Count ||
                !findingIds.SetEquals(presentedIds)) throw Error("invalid_plan");
            var allowedIds = completeFindings.SelectMany(finding => finding.Sources).Select(source => source.MessageId)
                .ToHashSet(StringComparer.Ordinal);
            if (allowedIds.Any(id => !plan.Sources.ContainsKey(id))) throw Error("citation_unknown");
            var answer = completeFindings.Count == 0
                ? isStandaloneSummary ? "模型返回了空结果，未能生成所选消息的摘要。"
                    : noFindingsAnswer ?? "我在本次选定并已处理的材料里，没找到能回答这个问题的依据。"
                : FullReadFindings.Render(completeFindings, normalizedSections);
            var hasUnverifiedDate = completeFindings.Count > 0 &&
                examDates?.HasUnverifiedDate(answer, plan.Sources, allowedIds, ReadMediaSourceIds()) == true;
            var (safeAnswer, sourceIds, dropped) = ReadCitations(answer, allowedIds, plan);
            answer = safeAnswer;
            droppedCitations += dropped;
            var citations = string.Join("\n", sourceIds.Select(id =>
                plan.Sources[id].SourceLabel ?? $"[message_id:{id}]"));
            var notice = plan.Notice + (plan.AttachmentUnitCount == 0
                    ? $"已处理 {processedMessages}/{plan.MessageCount} 条已归档消息，"
                    : $"已处理 {processedMessages}/{totalUnits} 个材料单元（{plan.MessageCount}条已归档消息与{plan.AttachmentUnitCount}个附加材料单元），") +
                $"完成 {plan.Batches.Count} 个原文分段" +
                (originalReadParts > plan.Batches.Count ? $"（超容拆分为 {originalReadParts} 个子段）" : "") +
                $"，共 {requestCount} 次模型请求。" +
                $"已提取 {completeFindings.Count} 项并列入回答。模型仍可能遗漏或误解信息。" +
                noFindingsAnswerNotice +
                (hasUnverifiedDate ? ExamScheduleEvidence.UnverifiedDateNotice : "") +
                (reviewRequests == 0 ? "" : $"包含 {reviewRequests} 次同范围文字复核；未重新提供的媒体内容不属于文字复核范围。") +
                (unreviewedSegments == 0 ? "" : $"另有 {unreviewedSegments} 段单条原文连同初稿超过单次请求容量，未做文字复核，保留已通过核对的初稿。") +
                (correctedQuotes == 0 ? "" : $"其中 {correctedQuotes} 处摘录经一次原文核对后通过逐字校验；这不等于整条结论已经过人工核实。") +
                "使用保守输入字节预算分段，不表示已验证服务的百万 token 上限。" + DroppedCitationNotice(droppedCitations);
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
                ReviewRequestCount = reviewRequests,
                ReviewAddedFindings = reviewAdded,
                ReviewReplacedFindings = reviewReplaced,
                ReviewExcludedFindings = reviewExcluded,
                PlannedBatchCount = plan.Batches.Count,
                OriginalReadParts = originalReadParts,
                StageTimings = stageTimings
            };
        }

        async Task<AiCompletion> CompleteCheckedAsync(AiRequest request, int batchIndex, int batchCount, CancellationToken localToken)
        {
            EnsureCurrent(plan, localToken);
            request = request with { ReasoningEffort = prepared.ReasoningEffort };
            if (budget is not null) request = request with
            {
                MaximumOutputTokens = Math.Min(request.MaximumOutputTokens ?? budget.Settings.MaximumOutputTokens,
                    budget.Settings.MaximumOutputTokens)
            };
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
                (_, FullReadResponseKind.EvidenceReview) => ("waiting_review", "review_streaming"),
                (_, FullReadResponseKind.Arrangement) => ("reducing", "reducing"),
                (_, FullReadResponseKind.NoFindingsAnswer) => ("no_findings_answer", "no_findings_answer"),
                _ => ("waiting_model", "streaming")
            };
            progress?.Report(new(currentProcessed, totalUnits, batchIndex, batchCount, waitingStage));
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
            try
            {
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
            catch (OperationCanceledException)
            {
                if (budgetHandle is { } canceledHandle) budget?.MarkInterrupted(canceledHandle);
                throw;
            }
            catch (LocalAiException exception)
            {
                if (budgetHandle is { } failedHandle) budget?.MarkInterrupted(failedHandle);
                EnsureCurrent(plan, localToken);
                if (exception.Code is "full_read_invalid_findings" or "full_read_invalid_arrangement") throw;
                throw Error(ClientFailure(exception.Code));
            }
            catch
            {
                if (budgetHandle is { } failedHandle) budget?.MarkInterrupted(failedHandle);
                EnsureCurrent(plan, localToken);
                throw Error("request_failed");
            }
            // Some providers/fixtures ignore cancellation. Never accept a late response.
            EnsureCurrent(plan, localToken);
            lock (stateGate) usage.Add(completion?.Usage);
            if (budgetHandle is { } completedHandle) budget?.Complete(completedHandle, completion?.Usage);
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
    }

    private readonly record struct BatchTiming(
        long CriticalExtractionMs, long CriticalQuoteRepairMs, long CriticalReviewMs,
        long TotalExtractionMs, long TotalQuoteRepairMs, long TotalReviewMs,
        int ExtractionRequests, int QuoteRepairRequests,
        long ExtractionTokens, long QuoteRepairTokens, long ReviewTokens)
    {
        internal long CriticalTotalMs => CriticalExtractionMs + CriticalQuoteRepairMs + CriticalReviewMs;

        internal static BatchTiming CombineParallel(BatchTiming left, BatchTiming right)
        {
            var slower = left.CriticalTotalMs >= right.CriticalTotalMs ? left : right;
            return new(
                slower.CriticalExtractionMs, slower.CriticalQuoteRepairMs, slower.CriticalReviewMs,
                left.TotalExtractionMs + right.TotalExtractionMs,
                left.TotalQuoteRepairMs + right.TotalQuoteRepairMs,
                left.TotalReviewMs + right.TotalReviewMs,
                left.ExtractionRequests + right.ExtractionRequests,
                left.QuoteRepairRequests + right.QuoteRepairRequests,
                left.ExtractionTokens + right.ExtractionTokens,
                left.QuoteRepairTokens + right.QuoteRepairTokens,
                left.ReviewTokens + right.ReviewTokens);
        }

        internal static BatchTiming CombineSequential(BatchTiming first, BatchTiming second) => new(
            first.CriticalExtractionMs + second.CriticalExtractionMs,
            first.CriticalQuoteRepairMs + second.CriticalQuoteRepairMs,
            first.CriticalReviewMs + second.CriticalReviewMs,
            first.TotalExtractionMs + second.TotalExtractionMs,
            first.TotalQuoteRepairMs + second.TotalQuoteRepairMs,
            first.TotalReviewMs + second.TotalReviewMs,
            first.ExtractionRequests + second.ExtractionRequests,
            first.QuoteRepairRequests + second.QuoteRepairRequests,
            first.ExtractionTokens + second.ExtractionTokens,
            first.QuoteRepairTokens + second.QuoteRepairTokens,
            first.ReviewTokens + second.ReviewTokens);
    }

    private sealed record BatchReadResult(IReadOnlyList<FullReadFinding> Findings,
        IReadOnlyList<FullReadFindingSection> Sections, int Parts, int CorrectedQuotes,
        int ReviewRequests, int ReviewAdded, int ReviewReplaced, int ReviewExcluded, int UnreviewedSegments,
        BatchTiming Timing);

    private static BatchReadResult CombineIsolated(BatchReadResult left, BatchReadResult right)
    {
        var nextId = 0;
        var (leftFindings, leftSections) = RenumberFindings(left.Findings, left.Sections, ref nextId);
        var (rightFindings, rightSections) = RenumberFindings(right.Findings, right.Sections, ref nextId);
        return new([.. leftFindings, .. rightFindings], [.. leftSections, .. rightSections],
            left.Parts + right.Parts, left.CorrectedQuotes + right.CorrectedQuotes,
            left.ReviewRequests + right.ReviewRequests, left.ReviewAdded + right.ReviewAdded,
            left.ReviewReplaced + right.ReviewReplaced, left.ReviewExcluded + right.ReviewExcluded,
            left.UnreviewedSegments + right.UnreviewedSegments,
            BatchTiming.CombineParallel(left.Timing, right.Timing));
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
        if (_client is ILocalAiTokenBudget tokenBudget)
        {
            if (tokenBudget.GetInputTokenUpperBound(request) > tokenBudget.GetInputTokenLimit(request))
                return false;
            return _client is not ILocalAiRequestInputSizer tokenSizer ||
                tokenSizer.GetInputUtf8ByteUpperBound(request) <= tokenBudget.GetMaxWireUtf8Bytes(request.ModelId);
        }
        // The planner's smaller target reserves space for this stage's draft. It is not
        // the transport limit: otherwise the reserved room could never be used by review.
        var genericLimit = request.IsEvidenceReview ? LocalAiRequestSizer.MaximumInputUtf8Bytes
            : Math.Min(_planner.InputByteBudget, LocalAiRequestSizer.MaximumInputUtf8Bytes);
        if (LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request) > genericLimit)
            return false;
        // The client's own count of what it actually sends, against what one request may carry there.
        return _client is not ILocalAiRequestInputLimit limit || _client is not ILocalAiRequestInputSizer sizer ||
            sizer.GetInputUtf8ByteUpperBound(request) <= limit.GetInputUtf8ByteLimit(request);
    }

    private List<IReadOnlyList<FullReadFinding>> PackArrangement(string model, FullReadPlan plan,
        IReadOnlyList<FullReadFinding> findings, string? reasoningEffort, CancellationToken cancellationToken)
    {
        var result = new List<IReadOnlyList<FullReadFinding>>();
        for (var offset = 0; offset < findings.Count; offset += MaximumArrangementFindings)
        {
            EnsureCurrent(plan, cancellationToken);
            var count = Math.Min(MaximumArrangementFindings, findings.Count - offset);
            var block = new FullReadFinding[count];
            for (var index = 0; index < count; index++) block[index] = findings[offset + index];
            var pending = new Stack<IReadOnlyList<FullReadFinding>>();
            pending.Push(block);
            while (pending.Count > 0)
            {
                EnsureCurrent(plan, cancellationToken);
                var group = pending.Pop();
                if (group.Count == 1 || Fits(ArrangementRequest(model, plan, group, reasoningEffort)))
                {
                    result.Add(group);
                    continue;
                }
                var half = group.Count / 2;
                // Stack order preserves the immutable ledger's original order.
                pending.Push(group.Skip(half).ToArray());
                pending.Push(group.Take(half).ToArray());
            }
        }
        return result;
    }

    private AiRequest ArrangementRequest(string model, FullReadPlan plan,
        IReadOnlyList<FullReadFinding> findings, string? reasoningEffort) =>
        LocalAiRequestSizer.FitConversationTurns(new AiRequest(model,
            FullReadPrompt.ArrangementQuestion(plan.Background, plan.Question),
            FullReadFindings.BuildArrangementEvidence(findings, plan.Sources), AiEvidenceKind.DerivedSummary, [])
        {
            ConversationTurns = plan.ConversationTurns,
            ReasoningEffort = reasoningEffort,
            WorkspaceMemory = plan.WorkspaceMemory,
            DynamicContextMemory = plan.DynamicContextMemory,
            GroupBackgroundScope = plan.GroupBackgroundScope,
            QuestionAfterMaterial = plan.QuestionAfterMaterial,
            FullReadResponse = FullReadResponseKind.Arrangement
        }, ConversationFitByteBudget(model));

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

    /// <summary>
    /// Requests a run needs at the least: each batch is read once, and reviewed once more when review is on.
    /// Checked before the first request; the per-request cap alone stopped such a run only after spending it.
    /// </summary>
    internal static long MinimumModelRequests(int batches, bool evidenceReview) => (long)batches * (evidenceReview ? 2 : 1);

    /// <summary>
    /// The full-read code for a client failure. Codex CLI reports its own provider codes; collapsing them to
    /// <c>request_failed</c> hid a spent quota, and kept size errors from splitting the batch.
    /// </summary>
    internal static string ClientFailure(string code) => code switch
    {
        "rate_limited" or "provider_rate_limited" => "rate_limited",
        "empty_response" or "unsupported_response" => "invalid_response",
        // Both can be cured by reading the batch as two halves, exactly like the host's own checks.
        "response_too_large" => "output_limit",
        "authentication_failed" or "model_not_listed" or "credential_unavailable" or "timeout" or "connection_failed"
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
        "incomplete_stream" => "全量阅读未完成：生成连接中断或缺少完成标记；已收起生成中草稿，没有把部分回答当作完整总结，也没有自动重发。",
        "connection_failed" => "全量阅读未完成：无法连接当前模型服务；请检查所选入口的连接状态，没有自动切换或把部分结果当作完整总结。",
        "refused" => "全量阅读未完成：模型拒绝了其中一次请求；没有把部分结果当作完整总结。",
        "incomplete" => "全量阅读未完成：模型输出被截断或未正常结束；没有把部分结果当作完整总结。",
        "output_limit" => "全量阅读未完成：本次输出空间不足（含思考），模型的正文未完整生成；未采纳为完整结果。这不等同于上下文超限。阅读原文时超出的分段会自动拆小重读；复核、引用校正和整理这几步不会拆分，任何一步输出过长都会使本次提问失败。可缩小范围或降低思考强度后重新提问。",
        "unknown_citation" => "全量阅读未完成：模型引用了当前材料中不存在的原文编号；结果未被采纳。",
        "citation_unknown" => "全量阅读未完成：模型引用了本次允许来源以外的编号；单段重试后仍未通过校验，未采纳结果或猜测编号。",
        "citation_format_invalid" => "全量阅读未完成：模型引用编号格式无效；单段重试后仍未通过校验，未采纳结果或猜测编号。",
        "citation_input_invalid" => "全量阅读未完成：本次引用输入未通过来源白名单校验；未发送该次请求，没有扩大参考范围。",
        "input_too_large" => "全量阅读未完成：某次输入超过保守预算；未发送过大请求，也没有丢弃消息。",
        "resource_limit" => "全量阅读未完成：原文分段或整理请求超过本次资源上限（开启文字复核时每段多一次请求）；请主动缩小时间范围或关闭复核后重试。",
        "invalid_plan" => "全量阅读未完成：原文分段计数不一致；结果未被采纳。",
        "invalid_response" => "全量阅读未完成：模型没有返回可用正文；结果未被采纳。",
        _ => "全量阅读未完成：其中一次模型请求失败；没有把已读部分当作完整总结，请稍后重试。"
    });

}
