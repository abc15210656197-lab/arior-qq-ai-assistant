using System.Diagnostics;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

public sealed partial class FullReadAiService
{
    private const int MaximumArrangementFindings = 256;
    private delegate Task<AiCompletion> CompleteArrangement(AiRequest request, int index, int count, CancellationToken token);

    private sealed record ArrangementResult(IReadOnlyList<FullReadFindingSection> Sections,
        IReadOnlyList<FullReadOverviewItem> Overview, IReadOnlyList<FullReadDuplicateGroup> DuplicateGroups,
        long ElapsedMs = 0, int Requests = 0);

    private static FullReadAnswerDraft? CreateAnswerDraft(IReadOnlyList<FullReadFinding> findings,
        IReadOnlyList<FullReadFindingSection> sections, ArrangementResult arrangement) =>
        arrangement.Overview.Count == 0 ? null : new(findings.ToArray(), sections, arrangement.Overview, arrangement.DuplicateGroups);

    private async Task<ArrangementResult> ArrangeAsync(string model, FullReadPlan plan,
        IReadOnlyList<FullReadFinding> findings, IReadOnlyList<FullReadFindingSection> localSections,
        int originalReadParts, string? reasoningEffort, int maxConcurrency, CompleteArrangement complete,
        Action<int, int>? progress, CancellationToken cancellationToken, Func<bool>? shouldUseLocalArrangement = null)
    {
        if (originalReadParts <= 1 || findings.Count <= 1) return new(localSections, [], []);
        if (shouldUseLocalArrangement?.Invoke() == true) return new(localSections, [], []);

        var stopwatch = Stopwatch.StartNew();
        var arrangementEffort = AuxiliaryEffort(model, reasoningEffort, preferNone: false);
        var includeOverview = FullReadFindings.ShouldBuildOverview(originalReadParts, findings.Count);
        var groups = PackArrangement(model, plan, findings, localSections, arrangementEffort, cancellationToken);
        var arranged = new FullReadArrangement[groups.Count];
        var requests = 0;
        long tokens = 0;
        if (maxConcurrency > 1 && groups.Count > 1)
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, groups.Count),
                new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = cancellationToken },
                ArrangeGroupAsync).ConfigureAwait(false);
        }
        else
        {
            for (var groupIndex = 0; groupIndex < groups.Count; groupIndex++)
                await ArrangeGroupAsync(groupIndex, cancellationToken).ConfigureAwait(false);
        }

        stopwatch.Stop();
        if (requests > 0)
            DiagnosticEvents.Record(DiagnosticOperation.AskAiArrangement, DiagnosticOutcome.Succeeded,
                milliseconds: stopwatch.ElapsedMilliseconds, count: findings.Count, pages: requests, tokens: tokens);
        var useOverview = includeOverview && arranged.All(group => group.Overview.Count > 0);
        return new(arranged.SelectMany(group => group.Sections).ToArray(),
            useOverview ? arranged.SelectMany(group => group.Overview).ToArray() : [],
            useOverview ? arranged.SelectMany(group => group.DuplicateGroups).ToArray() : [],
            stopwatch.ElapsedMilliseconds, requests);

        async ValueTask ArrangeGroupAsync(int groupIndex, CancellationToken token)
        {
            EnsureCurrent(plan, token);
            var group = groups[groupIndex];
            if (shouldUseLocalArrangement?.Invoke() == true)
            {
                arranged[groupIndex] = Fallback();
                return;
            }
            progress?.Invoke(groupIndex + 1, groups.Count);
            var request = ArrangementRequest(model, plan, group, arrangementEffort, includeOverview);
            // Packing uses the section-only request. The optional overview never adds more turns.
            var fits = Fits(request);
            if (!fits && includeOverview)
            {
                request = ArrangementRequest(model, plan, group, arrangementEffort, includeOverview: false);
                fits = Fits(request);
            }
            if (!fits)
            {
                arranged[groupIndex] = Fallback();
                return;
            }

            try
            {
                var response = await complete(request, groupIndex + 1, groups.Count, token).ConfigureAwait(false);
                Interlocked.Increment(ref requests);
                Interlocked.Add(ref tokens, response.Usage?.TotalTokens ?? 0);
                arranged[groupIndex] = FullReadFindings.ParseArrangement(response.Answer, group, request.IncludeFullReadOverview);
            }
            catch (AiQuestionBudgetException exception) when (exception.Code == "full_read_token_usage_unknown" &&
                shouldUseLocalArrangement?.Invoke() == true)
            {
                EnsureCurrent(plan, token);
                arranged[groupIndex] = Fallback();
            }
            catch (LocalAiException exception) when (exception.Code == "full_read_invalid_arrangement" ||
                (includeOverview && exception.Code is "full_read_input_too_large" or "full_read_output_limit" or "full_read_invalid_response"))
            {
                EnsureCurrent(plan, token);
                if (exception.Code is "full_read_output_limit" or "full_read_invalid_response")
                    Interlocked.Increment(ref requests);
                arranged[groupIndex] = Fallback();
            }

            FullReadArrangement Fallback() => new(FullReadFindings.NormalizeSections(group, localSections), [], []);
        }
    }

    private List<IReadOnlyList<FullReadFinding>> PackArrangement(string model, FullReadPlan plan,
        IReadOnlyList<FullReadFinding> findings, IReadOnlyList<FullReadFindingSection> localSections,
        string? reasoningEffort, CancellationToken cancellationToken)
    {
        var ordered = findings.Count > MaximumArrangementFindings
            ? FullReadFindings.ClusterForArrangement(findings, localSections, plan.Sources)
            : findings;
        var result = new List<IReadOnlyList<FullReadFinding>>();
        foreach (var block in ordered.Chunk(MaximumArrangementFindings))
        {
            var pending = new Stack<IReadOnlyList<FullReadFinding>>();
            pending.Push(block);
            while (pending.TryPop(out var group))
            {
                EnsureCurrent(plan, cancellationToken);
                if (group.Count == 1 || Fits(ArrangementRequest(model, plan, group, reasoningEffort, includeOverview: false)))
                {
                    result.Add(group);
                    continue;
                }
                var half = group.Count / 2;
                pending.Push(group.Skip(half).ToArray());
                pending.Push(group.Take(half).ToArray());
            }
        }
        return result;
    }

    private AiRequest ArrangementRequest(string model, FullReadPlan plan,
        IReadOnlyList<FullReadFinding> findings, string? reasoningEffort, bool includeOverview) =>
        LocalAiRequestSizer.FitConversationTurns(new AiRequest(model,
            FullReadPrompt.ArrangementQuestion(plan.Background, plan.Question, includeOverview),
            FullReadFindings.BuildArrangementEvidence(findings, plan.Sources), AiEvidenceKind.DerivedSummary, [])
        {
            ConversationTurns = plan.ConversationTurns,
            ReasoningEffort = reasoningEffort,
            WorkspaceMemory = plan.WorkspaceMemory,
            GroupBackgroundScope = plan.GroupBackgroundScope,
            QuestionAfterMaterial = plan.QuestionAfterMaterial,
            FullReadResponse = FullReadResponseKind.Arrangement,
            IncludeFullReadOverview = includeOverview
        }, ConversationFitByteBudget(model));
}
