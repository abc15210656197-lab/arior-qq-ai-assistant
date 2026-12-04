using System.Diagnostics;
using System.Globalization;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

/// <summary>The in-memory source scope and drafts behind one completed answer.</summary>
public sealed class FullReadReviewSnapshot
{
    private readonly Lock _gate = new();
    private readonly Func<bool> _scopeIsActive;
    private Func<bool, CancellationToken, Task<FullReadAiResult>>? _run;
    private Task<FullReadAiResult>? _pending;
    private FullReadAiResult? _completed;

    internal FullReadReviewSnapshot(Func<bool> scopeIsActive, Func<bool, CancellationToken, Task<FullReadAiResult>> run)
    {
        _scopeIsActive = scopeIsActive;
        _run = run;
    }

    public bool IsScopeActive => _scopeIsActive();
    public bool IsAvailable
    {
        get
        {
            lock (_gate) return _pending is null && IsScopeActive;
        }
    }

    public async Task<FullReadAiResult> ReviewAsync(CancellationToken cancellationToken = default,
        bool rejectDuplicateCitations = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureScopeIsActive();
        TaskCompletionSource<FullReadAiResult>? start = null;
        Task<FullReadAiResult> operation;
        lock (_gate)
        {
            if (_completed is not null) operation = Task.FromResult(_completed);
            else
            {
                if (_pending is null)
                {
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pending = start.Task;
                }
                operation = _pending;
            }
        }
        // Exact request sizing can serialize a large original range before the first network await.
        if (start is not null) _ = Task.Run(() => CompleteReviewAsync(start, rejectDuplicateCitations, cancellationToken));
        var result = start is not null
            ? await operation.ConfigureAwait(false)
            : await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureScopeIsActive();
        return result;
    }

    private async Task CompleteReviewAsync(TaskCompletionSource<FullReadAiResult> operation,
        bool rejectDuplicateCitations, CancellationToken token)
    {
        try
        {
            var result = await _run!(rejectDuplicateCitations, token).ConfigureAwait(false);
            lock (_gate)
            {
                _completed = result;
                _run = null;
                _pending = null;
                operation.SetResult(result);
            }
        }
        catch (Exception exception)
        {
            lock (_gate)
            {
                _pending = null;
                operation.SetException(exception);
            }
        }
    }

    private void EnsureScopeIsActive()
    {
        if (!IsScopeActive)
            throw new LocalAiException("full_read_review_scope_revoked", "原回答的阅读范围已变更，无法复核。");
    }
}

public sealed partial class FullReadAiService
{
    private sealed record ReviewBatch(AiRequest Original, FullReadFindingBatch Draft, bool WholeRange, bool CanReviewText,
        bool OwnsCachedSession);

    private sealed record ManualReviewBatchResult(FullReadFindingBatch Batch, int AllocatedAdditions,
        int Added, int Replaced, int Excluded, long ElapsedMs);

    private FullReadReviewSnapshot? CreateReviewSnapshot(FullReadPlan plan, AiQuestionBudgetSettings? settings, FullReadAiResult initial,
        IReadOnlyList<ReviewBatch> batches, IReadOnlySet<string> readMedia)
    {
        if (initial.FindingCount is not > 0 || plan.TextMessageCount + plan.AttachmentUnitCount == 0 ||
            !batches.Any(batch => batch.CanReviewText) || ReviewClient is IHarnessQuestionSession)
            return null;

        var service = new FullReadAiService(ReviewClient, _planner, _beforeModelRequest);
        var frozen = batches.Select(batch => batch with
        {
            Original = batch.Original with
            {
                Evidence = Array.AsReadOnly(batch.Original.Evidence.Select(item => item with
                {
                    ReplyToMessageIds = Array.AsReadOnly(item.ReplyToMessageIds.ToArray())
                }).ToArray())
            },
            Draft = new(batch.Draft.Findings.Select(finding => finding with
            {
                Sources = Array.AsReadOnly(finding.Sources.ToArray())
            }).ToArray(), batch.Draft.Sections.Select(section => section with
            {
                FindingIds = Array.AsReadOnly(section.FindingIds.ToArray())
            }).ToArray())
        }).ToArray();
        return new FullReadReviewSnapshot(CaptureReviewScope(plan),
            (rejectDuplicateCitations, token) =>
                service.ExecuteManualReviewAsync(plan, initial, frozen, settings, readMedia, rejectDuplicateCitations, token));
    }

    private static Func<bool> CaptureReviewScope(FullReadPlan plan) => () =>
    {
        try
        {
            plan.EnsureScopeStillActive();
            return true;
        }
        catch (Exception exception) when (exception is NoActiveScopeException or StaleScopeException)
        {
            return false;
        }
    };

    private async Task<FullReadAiResult> ExecuteManualReviewAsync(FullReadPlan plan, FullReadAiResult initial,
        IReadOnlyList<ReviewBatch> batches, AiQuestionBudgetSettings? settings, IReadOnlySet<string> readMedia,
        bool rejectDuplicateCitations, CancellationToken token)
    {
        EnsureCurrent(plan, token);
        var elapsed = Stopwatch.StartNew();
        var original = batches[0].Original;
        // A harness question is disposed after the original answer. Start a text-only question on
        // the original provider and scope, with no media or web grants and no chat checkpoint.
        if (_client is IHarnessQuestionLifecycle && _beforeModelRequest is not null)
            await _beforeModelRequest(token).ConfigureAwait(false);
        EnsureCurrent(plan, token);
        await using var session = _client is IHarnessQuestionLifecycle questionLifecycle
            ? await questionLifecycle.BeginQuestionAsync(new(plan.ScopeGeneration, original.ModelId,
                original.ReasoningEffort, settings?.TokenLimit ?? 0,
                MaximumOutputTokens: settings?.MaximumOutputTokens ?? AiQuestionBudgetSettings.DefaultMaximumOutputTokens), token)
                .ConfigureAwait(false)
            : null;
        var service = session is null ? this : new FullReadAiService(session, _planner);
        var budget = settings is not null && session is null
            ? new AiQuestionBudgetLedger(settings, service.InputByteUpperBound)
            : null;
        try { return await ReviewCoreAsync().ConfigureAwait(false); }
        catch (OperationCanceledException exception) when (budget is not null)
        {
            budget.MarkInterrupted();
            throw new AiQuestionBudgetCanceledException(budget.Snapshot, exception, token);
        }
        catch (AiQuestionBudgetException exception) when (budget is not null)
        {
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
            var message = exception is LocalAiException safe ? safe.Message : Error("request_failed").Message;
            throw new AiQuestionBudgetException(code, message + " " + budget.Snapshot.Summary, budget.Snapshot, exception);
        }

        async Task<FullReadAiResult> ReviewCoreAsync()
        {
            var usage = new AiTokenUsageAccumulator();
            var requests = 0;
            var reviewRequests = 0;
            var stateGate = new Lock();
            TaskCompletionSource? reservationSettled = null;
            var reviewStart = Stopwatch.StartNew();
            var originalFindingCount = batches.Sum(batch => batch.Draft.Findings.Count);
            var maxConcurrency = session is null && _beforeModelRequest is null &&
                service._client is IConcurrentLocalAiClient concurrent
                ? Math.Clamp(concurrent.MaxConcurrentTurns, 1, 4) : 1;
            var results = new ManualReviewBatchResult[batches.Count];
            try
            {
                if (maxConcurrency > 1 && batches.Count > 1)
                {
                    await Parallel.ForEachAsync(Enumerable.Range(0, batches.Count),
                        new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = token },
                        ReviewBatchAsync).ConfigureAwait(false);
                }
                else
                {
                    for (var index = 0; index < batches.Count; index++)
                        await ReviewBatchAsync(index, token).ConfigureAwait(false);
                }
            }
            finally
            {
                foreach (var batch in batches)
                    if (batch.OwnsCachedSession)
                        await CodexCliAppServerPool.Shared.CloseSessionAsync(batch.Original.AppendSession?.SessionKey).ConfigureAwait(false);
            }

            var findings = new List<FullReadFinding>();
            var sections = new List<FullReadFindingSection>();
            var added = 0;
            var replaced = 0;
            var excluded = 0;
            var allocatedAdditions = 0;
            long totalReviewMs = 0;
            foreach (var result in results)
            {
                var reviewed = result.Batch;
                if (allocatedAdditions != 0 && result.Added != 0)
                {
                    // Each worker allocates from the same start. Shift only its additions into
                    // original batch order, including gaps left by deduplication.
                    var ids = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var finding in reviewed.Findings)
                    {
                        var number = int.Parse(finding.Id.AsSpan(1), CultureInfo.InvariantCulture);
                        if (number > originalFindingCount)
                            ids.Add(finding.Id, "f" + checked(number + allocatedAdditions).ToString("D6", CultureInfo.InvariantCulture));
                    }
                    reviewed = new(reviewed.Findings.Select(finding => ids.TryGetValue(finding.Id, out var id)
                            ? finding with { Id = id } : finding).ToArray(),
                        reviewed.Sections.Select(section => section with
                        {
                            FindingIds = section.FindingIds.Select(id => ids.GetValueOrDefault(id, id)).ToArray()
                        }).ToArray());
                }
                findings.AddRange(reviewed.Findings);
                sections.AddRange(reviewed.Sections);
                allocatedAdditions += result.AllocatedAdditions;
                added += result.Added;
                replaced += result.Replaced;
                excluded += result.Excluded;
                totalReviewMs += result.ElapsedMs;
            }

            reviewStart.Stop();
            if (reviewRequests > 0)
                DiagnosticEvents.Record(DiagnosticOperation.AskAiReview, DiagnosticOutcome.Succeeded,
                    milliseconds: reviewStart.ElapsedMilliseconds, count: reviewRequests,
                    pages: reviewRequests, tokens: usage.Usage?.TotalTokens ?? 0);

            var changed = added + replaced + excluded > 0;
            var arrangement = new ArrangementResult(sections, [], []);
            var answer = initial.Completion.Answer;
            var answerDraft = initial.AnswerDraft;
            var sourceEvidence = initial.SourceEvidence;
            var citations = initial.Citations;
            var dateNotice = string.Empty;
            if (changed)
            {
                if (FullReadFindings.ShouldBuildOverview(initial.OriginalReadParts, findings.Count))
                    arrangement = await service.ArrangeAsync(original.ModelId, plan, findings, sections, initial.OriginalReadParts,
                        original.ReasoningEffort, maxConcurrency, CompleteAsync, null, token,
                        () => budget?.HasVerifiedCompletionWithUnknownUsage == true ||
                            session?.BudgetStatus.HasCompletedReplyWithUnknownUsage == true).ConfigureAwait(false);
                var normalized = FullReadFindings.NormalizeSections(findings, arrangement.Sections);
                answerDraft = CreateAnswerDraft(findings, normalized, arrangement);
                answer = findings.Count == 0 ? "复核后，初稿没有可以保留的发现。"
                    : answerDraft is null ? FullReadFindings.Render(findings, normalized) : FullReadFindings.Render(answerDraft);
                var allowedIds = findings.SelectMany(finding => finding.Sources).Select(source => source.MessageId)
                    .ToHashSet(StringComparer.Ordinal);
                if (allowedIds.Any(id => !plan.Sources.ContainsKey(id))) throw Error("citation_unknown");
                if (ExamScheduleEvidence.ForQuestion(plan.Question)?.HasUnverifiedDate(answer, plan.Sources, allowedIds, readMedia) == true)
                    dateNotice = ExamScheduleEvidence.UnverifiedDateNotice;
                var (safeAnswer, sourceIds, dropped) = ReadCitations(answer, allowedIds, plan);
                answer = safeAnswer;
                sourceEvidence = sourceIds.Select(id => plan.Sources[id]).ToArray();
                citations = string.Join("\n", sourceIds.Select(id => plan.Sources[id].SourceLabel ?? $"[message_id:{id}]"));
                dateNotice += DroppedCitationNotice(dropped);
            }

            var notice = changed
                ? CoverageNotice(plan, initial.ProcessedMessages, initial.OriginalReadParts) +
                  $"，初次回答使用 {initial.RequestCount} 次模型请求。复核后列出 {findings.Count} 项发现。模型仍可能遗漏或误解信息。" + dateNotice
                : initial.Notice;
            notice += $"本次文字复核和整理共使用 {requests} 次模型请求。未重新提供的媒体内容不属于文字复核范围。";
            EnsureCurrent(plan, token);
            return initial with
            {
                Completion = initial.Completion with { Answer = answer, Usage = usage.Usage },
                Notice = notice,
                Citations = citations,
                RequestCount = requests,
                SourceEvidence = sourceEvidence,
                TokenUsage = usage.Usage,
                UsageReportedRequests = usage.ReportedRequests,
                BudgetStatus = budget?.Snapshot,
                FindingCount = findings.Count,
                PresentedFindingCount = findings.Count,
                ReviewRequestCount = reviewRequests,
                ReviewAddedFindings = added,
                ReviewReplacedFindings = replaced,
                ReviewExcludedFindings = excluded,
                ReviewSnapshot = null,
                AnswerDraft = answerDraft,
                StageTimings = new()
                {
                    ReadPhaseMs = elapsed.ElapsedMilliseconds,
                    ReviewRequests = reviewRequests,
                    CriticalReviewMs = reviewStart.ElapsedMilliseconds,
                    TotalReviewMs = totalReviewMs,
                    ArrangementRequests = arrangement.Requests,
                    ArrangementMs = arrangement.ElapsedMs
                }
            };

            async ValueTask ReviewBatchAsync(int index, CancellationToken localToken)
            {
                EnsureCurrent(plan, localToken);
                var batch = batches[index];
                if (!batch.CanReviewText)
                {
                    results[index] = new(batch.Draft, 0, 0, 0, 0, 0);
                    return;
                }

                var started = Stopwatch.GetTimestamp();
                var findingNumber = originalFindingCount;
                var originalIds = batch.Draft.Findings.Select(finding => finding.Id).ToHashSet(StringComparer.Ordinal);
                var batchFindings = new List<FullReadFinding>();
                var batchSections = new List<FullReadFindingSection>();
                var replacedInBatch = 0;
                var excludedInBatch = 0;
                var pending = new Stack<FullReadFindingBatch>();
                pending.Push(batch.Draft);
                var useCachedPrefix = true;
                while (pending.TryPop(out var draft))
                {
                    EnsureCurrent(plan, localToken);
                    if (draft.Findings.Count > LocalAiClient.MaximumEvidenceCount)
                    {
                        SplitDraft(draft, pending);
                        continue;
                    }

                    var review = FullReadFindings.PrepareEvidenceReview(draft, batch.Original.Evidence);
                    var question = FullReadPrompt.EvidenceReviewQuestion(plan.Background, plan.Question, batch.WholeRange);
                    if (draft.Findings.Count < batch.Draft.Findings.Count)
                        question += "\n本次待复核初稿只是本段初稿的一部分。只修订或排除本次列出的条目，不能把未列出的初稿视为已排除。";
                    var request = ApplyBudget(batch.Original with
                    {
                        Question = question,
                        FullReadResponse = FullReadResponseKind.EvidenceReview,
                        ReviewFindings = review.Items,
                        QuoteRepairTargets = [],
                        AppendSession = useCachedPrefix ? batch.Original.AppendSession : null
                    }, budget);
                    // The cached prefix can include earlier turns. Try a fresh request before
                    // deciding that the originals and this draft do not fit together.
                    var fits = service.Fits(request);
                    if (request.AppendSession is not null && !fits)
                    {
                        request = request with { AppendSession = null };
                        fits = service.Fits(request);
                    }
                    if (!fits)
                    {
                        SplitDraft(draft, pending);
                        continue;
                    }

                    AiCompletion response;
                    try
                    {
                        response = await CompleteAsync(request, 0, 0, localToken).ConfigureAwait(false);
                    }
                    catch (LocalAiException exception) when (
                        exception.Code is "full_read_input_too_large" or "full_read_output_limit" &&
                        budget?.Snapshot.HasUncertainUsage != true)
                    {
                        if (exception.Code == "full_read_input_too_large" && request.AppendSession is { HasPriorTurns: true })
                        {
                            // A live CLI session can fill up across several review turns.
                            // Retry its current group with the originals in a fresh context.
                            useCachedPrefix = false;
                            pending.Push(draft);
                        }
                        else SplitDraft(draft, pending);
                        continue;
                    }

                    var reviewed = FullReadFindings.ApplyEvidenceReview(review, response.Answer,
                        batch.Original.Evidence, ref findingNumber, rejectDuplicateCitations);
                    batchFindings.AddRange(reviewed.Batch.Findings);
                    batchSections.AddRange(reviewed.Batch.Sections);
                    replacedInBatch += reviewed.Replaced;
                    excludedInBatch += reviewed.Excluded;
                }

                var kept = KeepDistinctAdditions(batchFindings, originalIds);
                results[index] = new(new(kept, FullReadFindings.NormalizeSections(kept, batchSections)),
                    findingNumber - originalFindingCount, kept.Count(finding => !originalIds.Contains(finding.Id)),
                    replacedInBatch, excludedInBatch, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }

            async Task<AiCompletion> CompleteAsync(AiRequest request, int _, int __, CancellationToken cancellationToken)
            {
                EnsureCurrent(plan, cancellationToken);
                request = ApplyBudget(request, budget);
                if (!service.Fits(request)) throw Error("input_too_large");
                if (session is null && _beforeModelRequest is not null)
                    await _beforeModelRequest(cancellationToken).ConfigureAwait(false);

                var reservation = await ReserveAsync(request, cancellationToken).ConfigureAwait(false);
                var dispatched = false;
                AiCompletion? completion;
                try
                {
                    if (service._client is IReportsFullReadBatchDispatch)
                        request = request with { OnFullReadBatchDispatched = OnDispatch };
                    else
                        OnDispatch();
                    completion = await service._client.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
                }
                catch (LocalAiException exception)
                {
                    SettleFailure(exception.RejectedBeforeDispatch);
                    EnsureCurrent(plan, cancellationToken);
                    if (exception.Code.StartsWith("full_read_", StringComparison.Ordinal)) throw;
                    throw Error(ClientFailure(exception.Code));
                }
                catch
                {
                    SettleFailure();
                    throw;
                }

                lock (stateGate)
                {
                    // A response can arrive after a sibling fails or the question is cancelled.
                    // Record any returned usage before checking whether its answer can be used.
                    usage.Add(completion?.Usage);
                    if (reservation is { } completed)
                    {
                        try
                        {
                            budget!.CompleteResponse(completed, completion, mayDeliverWithoutUsage: completion?.DroppedCitations == 0);
                        }
                        finally { NotifyReservationSettled(); }
                    }
                }
                EnsureCurrent(plan, cancellationToken);
                return EnsureCompleted(completion);

                void OnDispatch()
                {
                    lock (stateGate)
                    {
                        EnsureCurrent(plan, cancellationToken);
                        budget?.EnsureCanDispatch();
                        dispatched = true;
                    }
                }

                void SettleFailure(bool rejectedBeforeDispatch = false)
                {
                    lock (stateGate)
                    {
                        if (!dispatched || rejectedBeforeDispatch)
                        {
                            if (reservation is { } undispatched) budget!.ReleaseUndispatched(undispatched);
                            requests--;
                            if (request.IsEvidenceReview) reviewRequests--;
                        }
                        else if (reservation is { } interrupted) budget!.MarkInterrupted(interrupted);
                        if (reservation is not null) NotifyReservationSettled();
                    }
                }
            }

            async ValueTask<long?> ReserveAsync(AiRequest request, CancellationToken cancellationToken)
            {
                while (true)
                {
                    Task changed;
                    lock (stateGate)
                    {
                        EnsureCurrent(plan, cancellationToken);
                        if (requests >= MaximumModelRequests) throw Error("resource_limit");
                        try
                        {
                            var reservation = budget?.ReserveHandle(request);
                            requests++;
                            if (request.IsEvidenceReview) reviewRequests++;
                            return reservation;
                        }
                        catch (AiQuestionBudgetException exception) when (
                            exception.Code == "full_read_token_budget_exceeded" &&
                            exception.BudgetStatus is { PendingReservationTokens: > 0 } status &&
                            status.LastRequestedReservationTokens <= status.TokenLimit - status.ActualTotalTokens)
                        {
                            // An in-flight reservation can temporarily fill the allowance.
                            // Wait for its actual usage before deciding the next batch cannot fit.
                            reservationSettled ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                            changed = reservationSettled.Task;
                        }
                    }
                    await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            void NotifyReservationSettled()
            {
                reservationSettled?.TrySetResult();
                reservationSettled = null;
            }
        }
    }

    private static void SplitDraft(FullReadFindingBatch draft, Stack<FullReadFindingBatch> pending)
    {
        if (draft.Findings.Count < 2)
            throw new LocalAiException("full_read_review_window_limit",
                "原文与单条初稿仍超出模型单次容量，已保留原回答。");
        var half = draft.Findings.Count / 2;
        var right = draft.Findings.Skip(half).ToArray();
        var left = draft.Findings.Take(half).ToArray();
        pending.Push(new(right, FullReadFindings.NormalizeSections(right, draft.Sections)));
        pending.Push(new(left, FullReadFindings.NormalizeSections(left, draft.Sections)));
    }

    private static IReadOnlyList<FullReadFinding> KeepDistinctAdditions(IReadOnlyList<FullReadFinding> findings,
        IReadOnlySet<string> originalIds)
    {
        var byText = findings.Where(item => originalIds.Contains(item.Id)).ToLookup(item => item.Text, StringComparer.Ordinal);
        var additions = new Dictionary<string, List<FullReadFinding>>(StringComparer.Ordinal);
        var result = new List<FullReadFinding>(findings.Count);
        foreach (var finding in findings)
        {
            if (!originalIds.Contains(finding.Id))
            {
                if (!additions.TryGetValue(finding.Text, out var previous))
                    additions.Add(finding.Text, previous = []);
                if (byText[finding.Text].Concat(previous).Any(item => item.Sources.Count == finding.Sources.Count &&
                    item.Sources.ToHashSet().SetEquals(finding.Sources))) continue;
                previous.Add(finding);
            }
            result.Add(finding);
        }
        return result;
    }
}
