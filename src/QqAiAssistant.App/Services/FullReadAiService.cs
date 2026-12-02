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
    public FullReadReviewSnapshot? ReviewSnapshot { get; init; }
    public FullReadAnswerDraft? AnswerDraft { get; init; }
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
            .WithTokenBudget(client as ILocalAiTokenBudget)
            .WithParallelSharding(1);
    }

    public FullReadAiService WithClient(ILocalAiClient questionClient) =>
        new(questionClient, _planner, _beforeModelRequest) { BaseClient = ReviewClient };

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
        AiQuestionBudgetLedger? questionBudget = null, bool questionAfterMaterial = false,
        bool meteredByHarness = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        // Freeze the caller's material selection before the first asynchronous archive read.
        var capturedAttachments = FullReadPlanner.CaptureAttachmentEvidence(attachmentEvidence);
        var capturedConversation = LocalAiRequestSizer.CaptureConversationTurns(conversationTurns);
        var activePlanner = _client is ILocalAiTokenBudget tokenBudget
            ? _planner.WithTokenBudget(tokenBudget, model)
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
        return new PreparedFullReadAnswer(this, plan, model, new(plan.EvidenceUnitCount, plan.Batches.Count,
            hasRequests ? plan.Batches.Count : 0, inputs, outputs, hasRequests && plan.Batches.Count > 1,
            budget?.Settings.TokenLimit, budget?.Settings.MaximumOutputTokens)
            {
                MayComposeNoFindingsAnswer = hasRequests && !ChatQuestionRouting.IsStandaloneSummary(plan.Question)
            }, meteredByHarness ? null : budget, reasoningEffort,
            budgetSettings ?? (questionBudget?.Settings.TokenLimit > 0 ? questionBudget.Settings : null));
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
        if (plan.Batches.Count == 0 || plan.Batches.Count > MaximumModelRequests)
            throw Error("resource_limit");

        // A long original message may span several batches. Count it as processed only
        // after all of its fragments have completed, not once per fragment or at first sight.
        var remainingFragments = plan.Batches.SelectMany(batch => batch.Evidence)
            .Where(evidence => !evidence.IsReadOnlyOverlapContext)
            .GroupBy(evidence => evidence.MessageId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var findings = new List<FullReadFinding>();
        var sections = new List<FullReadFindingSection>();
        var originalBatches = new List<ReviewBatch>();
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
                    var read = await ReadOriginalAsync(index, batch.Evidence, 0, wholeRange: false, batchToken).ConfigureAwait(false);
                    lock (stateGate)
                    {
                        MarkProcessed(batch);
                        currentProcessed = processedMessages;
                    }
                    EnsureCurrent(plan, batchToken);
                    progress?.Report(new FullReadProgress(currentProcessed, totalUnits, index + 1,
                        plan.Batches.Count, "reading"));
                    EnsureCurrent(plan, batchToken);
                    batchResults[index] = read;
                }).ConfigureAwait(false);
            foreach (var read in batchResults)
                AddRead(read, parallel: true);
        }
        else
        {
            for (var index = 0; index < plan.Batches.Count; index++)
            {
                EnsureCurrent(plan, cancellationToken);
                var batch = plan.Batches[index];
                progress?.Report(new FullReadProgress(processedMessages, totalUnits, index + 1,
                    plan.Batches.Count, "reading"));
                var read = await ReadOriginalAsync(index, batch.Evidence, 0, wholeRange: plan.Batches.Count == 1,
                    cancellationToken).ConfigureAwait(false);
                MarkProcessed(batch);
                EnsureCurrent(plan, cancellationToken);
                progress?.Report(new FullReadProgress(processedMessages, totalUnits, index + 1,
                    plan.Batches.Count, "reading"));
                EnsureCurrent(plan, cancellationToken);

                AddRead(read, parallel: false);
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
        // This check catches an invalid planner contract without presenting a partial run
        // as a full read. Non-text placeholders are also included in the original plan.
        if (processedMessages != totalUnits || remainingFragments.Values.Any(value => value != 0))
            throw Error("invalid_plan");

        var arrangement = await ArrangeAsync(model, plan, findings, sections, originalReadParts,
            prepared.ReasoningEffort, maxConcurrency, CompleteCheckedAsync,
            (index, count) => progress?.Report(new FullReadProgress(processedMessages, totalUnits, index, count, "reducing")),
            cancellationToken).ConfigureAwait(false);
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
            ReviewSnapshot = CreateReviewSnapshot(prepared, result, originalBatches, ReadMediaSourceIds())
        };

        void MarkProcessed(FullReadBatch batch)
        {
            foreach (var evidence in batch.Evidence)
                if (!evidence.IsReadOnlyOverlapContext && --remainingFragments[evidence.MessageId] == 0)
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

        async Task<BatchReadResult> ReadOriginalAsync(int index, IReadOnlyList<AiEvidence> evidence,
            int depth, bool wholeRange, CancellationToken localToken)
        {
            var count = wholeRange ? plan.Batches.Count : Math.Max(2, plan.Batches.Count);
            var scopeSession = wholeRange && depth == 0 ? prepared.ScopeAppendSession : null;
            // The CLI pool bounds retained threads. Media-equipped clients and question-bound
            // harness clients are released after answering and review reopens their text-only base.
            var keepBatchSession = _client is CodexCliAiClient && ReferenceEquals(_client, ReviewClient);
            var batchSession = scopeSession ?? new AiAppendSession("batch:" + Guid.NewGuid().ToString("N"), keepBatchSession);
            var retainSession = false;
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
                    depth < MaximumOutputSplitDepth && evidence.Count(item => !item.IsReadOnlyOverlapContext) >= 2)
                {
                    var (leftEvidence, rightEvidence) = FullReadPlanner.SplitEvidence(evidence,
                        items => Fits(ApplyBudget(OriginalRequest(plan, model, index, items, Math.Max(2, plan.Batches.Count),
                            prepared.ReasoningEffort), budget)), plan.Sources);
                    BatchReadResult left;
                    BatchReadResult right;
                    if (maxConcurrency > 1)
                    {
                        var halves = await Task.WhenAll(
                            ReadOriginalAsync(index, leftEvidence, depth + 1, wholeRange: false, localToken),
                            ReadOriginalAsync(index, rightEvidence, depth + 1, wholeRange: false, localToken)).ConfigureAwait(false);
                        left = halves[0];
                        right = halves[1];
                    }
                    else
                    {
                        left = await ReadOriginalAsync(index, leftEvidence, depth + 1, wholeRange: false, localToken).ConfigureAwait(false);
                        right = await ReadOriginalAsync(index, rightEvidence, depth + 1, wholeRange: false, localToken).ConfigureAwait(false);
                    }
                    return new([.. left.Batches, .. right.Batches], left.CorrectedQuotes + right.CorrectedQuotes,
                        maxConcurrency > 1 ? BatchTiming.CombineParallel(left.Timing, right.Timing)
                            : BatchTiming.CombineSequential(left.Timing, right.Timing));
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
                    parsed = FullReadFindings.Parse(response.Answer, evidence, readMedia, ref localFindingNumber);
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
                $"，共 {requestCount} 次模型请求。" +
                $"已提取 {completeFindings.Count} 项并列入回答。模型仍可能遗漏或误解信息。" +
                noFindingsAnswerNotice +
                (hasUnverifiedDate ? ExamScheduleEvidence.UnverifiedDateNotice : "") +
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
                AnswerDraft = answerDraft,
                PlannedBatchCount = plan.Batches.Count,
                OriginalReadParts = originalReadParts,
                StageTimings = stageTimings
            };
        }

        async Task<AiCompletion> CompleteCheckedAsync(AiRequest request, int batchIndex, int batchCount, CancellationToken localToken)
        {
            EnsureCurrent(plan, localToken);
            request = ApplyBudget(request with { ReasoningEffort = prepared.ReasoningEffort }, budget);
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
            return EnsureCompleted(completion);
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

    private sealed record BatchReadResult(IReadOnlyList<ReviewBatch> Batches, int CorrectedQuotes, BatchTiming Timing);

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
                return _client is not ILocalAiRequestInputSizer tokenSizer ||
                    tokenSizer.GetInputUtf8ByteUpperBound(request) <= tokenBudget.GetMaxWireUtf8Bytes(request.ModelId);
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
