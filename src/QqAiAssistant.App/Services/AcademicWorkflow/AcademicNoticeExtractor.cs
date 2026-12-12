using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>Reads a bounded batch of already-authorized notices and their explicitly linked material.</summary>
public sealed partial class AcademicNoticeExtractor
{
    private readonly ILocalAiClient _client;
    private readonly AcademicNoticeMaterialReader? _materials;

    public AcademicNoticeExtractor(ILocalAiClient client) : this(client, null) { }

    // The live workflow turns on the independent date review; a bare extractor (tests, tools) reads without it.
    internal AcademicNoticeExtractor(ILocalAiClient client, AcademicNoticeMaterialReader? materials, bool reviewSchedules = false)
    {
        _client = client;
        _materials = materials;
        _reviewSchedules = reviewSchedules;
    }

    private readonly bool _reviewSchedules;

    /// <summary>
    /// The advanced options in use: those of the batch the current flow is extracting (its rule group's checks), or else
    /// the account-wide ones the workflow set for the current cycle.
    /// </summary>
    internal AcademicAdvancedOptions Options
    {
        get => BatchOptions.Value ?? Volatile.Read(ref _options);
        set => Volatile.Write(ref _options, value ?? AcademicAdvancedOptions.Default);
    }

    private AcademicAdvancedOptions _options = AcademicAdvancedOptions.Default;
    private static readonly AsyncLocal<AcademicAdvancedOptions?> BatchOptions = new();

    /// <summary>
    /// Extractions started from the current flow use <paramref name="options"/> until the result is disposed. The value
    /// follows that flow only, so the official, community and recheck workers running at the same time keep their own.
    /// </summary>
    internal static IDisposable UseBatchOptions(AcademicAdvancedOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var previous = BatchOptions.Value;
        BatchOptions.Value = options;
        return new BatchOptionsScope(previous);
    }

    private sealed class BatchOptionsScope(AcademicAdvancedOptions? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            BatchOptions.Value = previous;
        }
    }

    public const int MaximumBatchSize = 20;
    public const int MaximumBatchCharacters = 128_000;
    public const int MaximumContextNotices = 24;

    private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);

    private const string Question = AcademicExtractionPrompt.OfficialQuestion;

    public Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractAsync(
        IReadOnlyList<AcademicNotice> notices, CancellationToken cancellationToken = default, string? workspaceMemory = null,
        string? workspaceFeedback = null, string? dynamicContextMemory = null,
        string? modelId = null, string? reasoningEffort = null, bool recheckExisting = false,
        bool acceptPartialResults = false, bool verifyWithProgram = true, bool? verifyWithAi = null, bool useQueueForRepair = false, bool allowMultipleOfficialGroups = false) =>
        RecordOutcomeAsync(DiagnosticOperation.AcademicExtraction, notices, () =>
            ExtractBatchAsync(notices, cancellationToken, workspaceMemory,
                workspaceFeedback, dynamicContextMemory, modelId, reasoningEffort, recheckExisting,
                acceptPartial: acceptPartialResults, verifyWithProgram: verifyWithProgram, useQueueForRepair: useQueueForRepair,
                verifyWithAi: verifyWithAi ?? _reviewSchedules, allowMultipleOfficialGroups: allowMultipleOfficialGroups));

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractBatchAsync(
        IReadOnlyList<AcademicNotice> notices, CancellationToken cancellationToken, string? workspaceMemory,
        string? workspaceFeedback, string? dynamicContextMemory, string? modelId, string? reasoningEffort, bool recheckExisting,
        bool repairRound = false, bool acceptPartial = false, bool verifyWithProgram = true, bool verifyWithAi = false, bool useQueueForRepair = false,
        bool allowMultipleOfficialGroups = false)
    {
        ArgumentNullException.ThrowIfNull(notices);
        cancellationToken.ThrowIfCancellationRequested();
        if (notices.Count > MaximumBatchSize)
            throw new ArgumentException("Academic notice batches must be bounded and from one group.", nameof(notices));
        var anchorCharacters = notices.Sum(item => (long)item.Text.Length);
        var multipleGroups = notices.Select(item => item.Source.GroupId).Distinct(StringComparer.Ordinal).Skip(1).Any();
        if (anchorCharacters > MaximumBatchCharacters ||
            multipleGroups && (!allowMultipleOfficialGroups || !useQueueForRepair || !verifyWithProgram ||
                notices.Any(notice => notice.Source.IsCommunity)) ||
            notices.Any(notice => notice.Context?.Any(context => context.Source.GroupId != notice.Source.GroupId) == true))
            throw new ArgumentException("Academic notice batches must be bounded and from one group.", nameof(notices));
        var result = new AcademicExtractionResult();
        var byId = new Dictionary<string, AcademicNotice>(StringComparer.Ordinal);
        var contextByAnchor = new Dictionary<string, Dictionary<string, AcademicNotice>>(StringComparer.Ordinal);
        var targetsByAnchor = new Dictionary<string, Dictionary<string, ExistingTarget>>(StringComparer.Ordinal);
        var existingItems = new List<AiAcademicExistingItem>();
        var evidence = new List<AiEvidence>(notices.Count);
        foreach (var notice in notices)
        {
            if (!result.TryAdd(notice.Source.MessageId, []))
                throw new ArgumentException("Duplicate notice identity in the batch.", nameof(notices));
            if (string.IsNullOrWhiteSpace(notice.Text)) continue;
            var alias = AcademicExtractionWire.MessageId(evidence.Count + 1);
            byId.Add(alias, notice);
            evidence.Add(BuildEvidence(alias, notice, AnchorRole(notice, "待提取原文")));
        }
        if (evidence.Count == 0) return result;
        multipleGroups = byId.Values.Select(notice => notice.Source.GroupId).Distinct(StringComparer.Ordinal).Skip(1).Any();
        var remainingCharacters = MaximumBatchCharacters - anchorCharacters;
        var materials = WithAttachedMaterials(await ReadLinkedMaterialsAsync(byId.Values, cancellationToken).ConfigureAwait(false),
            byId.Values);
        var remainingMaterials = (int)Math.Min(MaximumLinkedMaterialCharacters, remainingCharacters);
        foreach (var (noticeId, notice) in byId)
        {
            var nearby = notice.Context ?? [];
            var context = new Dictionary<string, AcademicNotice>(StringComparer.Ordinal);
            remainingCharacters -= AppendLinkedMaterialEvidence(notice, noticeId, context, evidence,
                materials, ref remainingMaterials);
            foreach (var item in nearby.Where(item => item.Source.MessageId != notice.Source.MessageId &&
                !string.IsNullOrWhiteSpace(item.Text)).DistinctBy(item => item.Source.MessageId).Take(notice.LookupStatus is null ? MaximumContextNotices : AcademicReadingOptions.UnlimitedContextCap))
            {
                if (item.Text.Length > remainingCharacters) continue;
                var alias = AcademicExtractionWire.MessageId(evidence.Count + 1);
                context.Add(alias, item);
                var role = ContextRole(item);
                if (notice.Source.PublisherKey is { Length: > 0 } publisher &&
                    publisher == item.Source.PublisherKey) role += " · 同一发布者";
                evidence.Add(BuildEvidence(alias, item, role)
                    with { AcademicContextFor = noticeId, AcademicBackgroundOnly = item.IsBackgroundOnlyContext,
                        AcademicExplicitReplyContext = item.IsExplicitReplyContext });
                remainingCharacters -= item.Text.Length;
            }
            AppendRelatedContext(notice, noticeId, evidence, ref remainingCharacters);
            ReportLookupCoverage(notice, noticeId, evidence);
            if (context.Count > 0) contextByAnchor.Add(noticeId, context);
            var targets = AddExistingTargets(noticeId, notice, context, existingItems);
            if (targets.Count > 0) targetsByAnchor.Add(noticeId, targets);
        }

        var memory = WorkspaceMemoryPrompt.Capture(workspaceMemory, _ => InvalidMemory());
        var relevanceRules = ReadLearnedRelevanceRules(dynamicContextMemory);
        var rejectRules = ReadManualRejectRuleIds(dynamicContextMemory);
        var academicImages = CollectAcademicImages(byId, contextByAnchor.Values.SelectMany(items => items));
        var fragments = OpenFragmentAliases(byId.Values);
        var firstSource = byId.Values.First().Source;
        var extraRules = BuildBatchExtraRules(byId.Values, evidence, academicImages, relevanceRules,
            dynamicContextMemory, hasOpenFragments: fragments.Count > 0, recheckExisting: recheckExisting);
        if (multipleGroups)
            extraRules = "本次有多个群。按 source 逐条处理，group_by_notice 标明每条原文所属群。" +
                "只使用属于该条 source 的上下文、附件、事项和同群碎片。群背景按 background_group_id 匹配。" +
                "其他群原文不能用于补全本群事项或作为其引文，已标记的跨群背景仅按原有规则参考。\n" + extraRules;
        var request = new AiRequest(modelId ?? LocalAiDefaults.PreferredModelId, Question, evidence)
        {
            IsAcademicExtraction = true,
            IsAcademicMultiGroupExtraction = multipleGroups,
            AcademicGroupName = multipleGroups ? null : AcademicExtractionWire.CleanName(firstSource.GroupName, 256),
            AcademicGroupCode = multipleGroups ? null : AcademicExtractionWire.ShortGroupCode(firstSource.GroupId),
            AcademicBatchExtraRules = extraRules,
            AcademicExistingItems = existingItems,
            AcademicSavedItemComparisons = AcademicExtractionWire.SelectSavedItemComparisons(byId.Values),
            AcademicExpandedSavedItems = AcademicExtractionWire.SelectExpandedSavedItems(byId),
            AcademicOpenFragments = fragments.Select(pair => new AiAcademicOpenFragment(pair.Key, SentAtLabel(pair.Value.Source),
                pair.Value.Quote, pair.Value.Missing,
                multipleGroups ? AcademicExtractionWire.BackgroundGroupId(pair.Value.Source.GroupId) : null)).ToArray(),
            AcademicImages = academicImages,
            WorkspaceMemory = memory,
            WorkspaceFeedback = WorkspaceMemoryPrompt.CaptureFeedback(workspaceFeedback, _ => InvalidMemory()),
            DynamicContextMemory = dynamicContextMemory,
            ReasoningEffort = reasoningEffort ?? LocalAiDefaults.ReasoningEffort,
            MaximumOutputTokens = AiQuestionBudgetSettings.DefaultMaximumOutputTokens
        };
        var completion = await CompleteWithRuleRequestsAsync(request, byId, result, cancellationToken).ConfigureAwait(false);
        VerifyingReplyUsage.Value = result.TokenUsage;
        if (completion.Status != AiCompletionStatus.Completed) throw Rejected(DiagnosticFailure.ModelIncomplete, completion.Answer);
        if (completion.DroppedCitations != 0) throw Rejected(DiagnosticFailure.ModelCitationRejected, completion.Answer);

        result.RawModelOutput = AcademicProcessingLedgerBuilder.TruncateRawOutput(completion.Answer);
        Reply[]? reply;
        try { reply = JsonSerializer.Deserialize<Reply[]>(AcademicJsonReply.Payload(completion.Answer), JsonOptions); }
        catch (JsonException) { throw Rejected(DiagnosticFailure.ExtractionInvalidJson, completion.Answer); }
        if (reply is null) throw Rejected(DiagnosticFailure.ExtractionRowCount, completion.Answer);
        var mediaProofs = new MediaReplyProofs(academicImages, verifyWithProgram);
        // Each notice's answer is verified on its own. A rule that rejects one answer drops only that notice; it is
        // sent back once with the reason, and the verified answers of the other notices stand.
        var unanswered = new Dictionary<string, AcademicNotice>(byId, StringComparer.Ordinal);
        var rejectedRows = new List<(AcademicNotice Notice, DiagnosticFailure Rule)>();
        var unknownRows = 0;
        foreach (var row in reply)
        {
            if (row?.Source is null || !byId.TryGetValue(row.Source, out var notice))
            {
                // An answer under an identifier that was never sent cannot be bound to any notice.
                unknownRows++;
                continue;
            }
            if (!unanswered.Remove(row.Source))
            {
                // A second answer for the same notice: neither can be trusted.
                result.Forget(notice.Source.MessageId);
                rejectedRows.RemoveAll(rejected => rejected.Notice.Source == notice.Source);
                rejectedRows.Add((notice, DiagnosticFailure.ExtractionUnknownSource));
                continue;
            }
            try
            {
                if (row.Items is null || row.Items.Length > AcademicWorkflowStore.MaximumResultsPerMessage)
                    throw Rejected(DiagnosticFailure.ExtractionItemCount, completion.Answer);
                if (verifyWithProgram)
                {
                    if (row.DecisionReason is { } reason && !IsText(reason, 160) || !ValidDisposition(row))
                        throw Rejected(DiagnosticFailure.ExtractionDisposition, completion.Answer);
                    if (!string.IsNullOrWhiteSpace(row.DecisionReason))
                        result.DecisionReasons[notice.Source.MessageId] = row.DecisionReason.Trim();
                }
                else if (AcademicProcessingLedgerBuilder.CleanSingleLine(row.DecisionReason, 160) is { Length: > 0 } cleanedReason)
                {
                    result.DecisionReasons[notice.Source.MessageId] = cleanedReason;
                }
                var manuallyRejected = false;
                string? rejectedRuleId = null;
                if (IsText(row.RejectedRuleId, 160))
                {
                    rejectedRuleId = row.RejectedRuleId.Trim();
                    result.RejectedRuleIds[notice.Source.MessageId] = rejectedRuleId;
                    manuallyRejected = row.Disposition == "background";
                }
                notice = await mediaProofs.ResolveAsync(notice, row.Source, row.Source, row.Items, cancellationToken).ConfigureAwait(false);
                if (multipleGroups && row.Items.Any(item => item?.Evidence is { Length: > 0 } quote &&
                    FindMainQuote(notice, quote) is null && byId.Values.Any(other =>
                        other.Source.GroupId != notice.Source.GroupId && FindMainQuote(other, quote) is not null)))
                    throw Rejected(DiagnosticFailure.ExtractionQuoteNotFound, completion.Answer);
                var context = await mediaProofs.ResolveContextAsync(contextByAnchor.GetValueOrDefault(row.Source), row.Source,
                    row.Items, cancellationToken).ConfigureAwait(false);
                var targets = targetsByAnchor.GetValueOrDefault(row.Source);
                var candidates = RemoveRedundantRegistrationItems(row.Items.Select(item => verifyWithProgram
                        ? ValidateCandidate(item, notice, context, targets, row.Source, relevanceRules, Options)
                        : ParseUnverifiedCandidate(item, notice, context, targets, relevanceRules, communityOnly: false, Options, row.Source))
                    .OfType<AcademicCandidate>()
                    .Distinct());
                candidates = ApplyRejectRule(candidates, rejectedRuleId, rejectRules,
                    repairable: verifyWithProgram && notice.RepairFeedback is null);
                // D-107: a card kept in 与我无关 for a manual reject rule is still a rule hit.
                manuallyRejected |= candidates.Any(candidate => candidate.ModelUnrelated?.RejectRuleId is not null);
                CaptureSingleMatchReason(candidates, row, result.DecisionReasons.GetValueOrDefault(notice.Source.MessageId));
                result[notice.Source.MessageId] = candidates;
                if (recheckExisting) ReadBackgroundEvidence(result, row, notice);
                ReadLookup(result, row, notice);
                ReadFragments(result, row, notice, candidates, fragments);
                // D-107: hits on user manual reject rules must never spawn follow-up questions/clarifications.
                if (!manuallyRejected)
                {
                    result.Clarifications.AddRange(ReadClarifications(row.Questions, notice, candidates));
                    result.Knowledge.AddRange(ReadKnowledge(row.Knowledge, notice));
                }
                result.ClarificationResolutions.AddRange(ReadClarificationResolutions(row.Questions, notice, dynamicContextMemory));
            }
            catch (InvalidDataException error) when (RejectionReason(error) is { } rule)
            {
                result.Forget(notice.Source.MessageId);
                rejectedRows.Add((notice, rule));
            }
        }
        foreach (var notice in unanswered.Values)
            rejectedRows.Add((notice, unknownRows > 0 ? DiagnosticFailure.ExtractionUnknownSource : DiagnosticFailure.ExtractionRowCount));
        if (rejectedRows.Count > 0)
        {
            foreach (var (notice, rule) in rejectedRows) result.Failures[notice.Source.MessageId] = rule;
            if (!repairRound && verifyWithProgram && !useQueueForRepair)
            {
                result.RepairRequested = rejectedRows.Count;
                await RepairAsync(result, rejectedRows.Select(rejected => rejected.Notice).ToArray(), cancellationToken,
                    workspaceMemory, workspaceFeedback, dynamicContextMemory, modelId, reasoningEffort, recheckExisting).ConfigureAwait(false);
            }
            if (result.Failures.Count > 0 && !acceptPartial)
            {
                // The caller cannot hold back single notices, so the batch fails as a whole as before.
                var failure = Rejected(rejectedRows.Select(rejected => result.Failures.GetValueOrDefault(rejected.Notice.Source.MessageId))
                    .First(rule => rule != DiagnosticFailure.None), completion.Answer);
                if (result.TokenUsage is { } total) ReplyUsages.AddOrUpdate(failure, total);
                throw failure;
            }
        }
        // A repaired row is finalized with its original batch after the verified repair is adopted.
        if (!repairRound)
            await FinalizeExtractionAsync(result, notices.Select(mediaProofs.Get), notices.Select(mediaProofs.Get),
                mediaProofs.GetMaterials(materials), modelId, reasoningEffort, acceptPartial,
                verifyWithProgram, verifyWithAi, verifyWithAi || _reviewSchedules, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task FinalizeExtractionAsync(AcademicExtractionResult result, IEnumerable<AcademicNotice> notices,
        IEnumerable<AcademicNotice> reviewNotices, IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>> materials,
        string? modelId, string? reasoningEffort, bool acceptPartial, bool verifyWithProgram, bool verifyWithAi,
        bool runScheduleReview, CancellationToken token)
    {
        var deferred = notices.Where(notice => !result.Failures.ContainsKey(notice.Source.MessageId) &&
            result.Lookups.TryGetValue(notice.Source.MessageId, out var lookup) &&
            AcademicContextExpansion.CanDeferFinalization(notice, lookup)).Select(notice => notice.Source.MessageId)
            .ToHashSet(StringComparer.Ordinal);
        if (deferred.Count == 0)
        {
            await FinishAsync(result, notices, reviewNotices, token).ConfigureAwait(false);
            return;
        }

        // Keep this read's rule-group options, background dispatch permission and original evidence
        // until the lookup has selected the version of each notice it will return.
        var context = ExecutionContext.Capture();
        var deferredNotices = notices.Where(notice => deferred.Contains(notice.Source.MessageId)).ToArray();
        var deferredReviews = reviewNotices.Where(notice => deferred.Contains(notice.Source.MessageId)).ToArray();
        foreach (var id in deferred) result.PendingFinalizations[id] = FinishDeferredSelectionAsync;
        var ready = result.Keys.Where(id => !deferred.Contains(id) && !result.Failures.ContainsKey(id))
            .ToHashSet(StringComparer.Ordinal);
        if (ready.Count > 0)
            await result.FinalizeSelectionAsync(ready, (selected, ids, ct) => FinishAsync(selected,
                notices.Where(notice => ids.Contains(notice.Source.MessageId)),
                reviewNotices.Where(notice => ids.Contains(notice.Source.MessageId)), ct), token).ConfigureAwait(false);

        Task FinishDeferredSelectionAsync(AcademicExtractionResult selected, IReadOnlySet<string> ids, CancellationToken ct)
        {
            var selection = deferredNotices.Where(notice => ids.Contains(notice.Source.MessageId));
            var reviews = deferredReviews.Where(notice => ids.Contains(notice.Source.MessageId));
            if (context is null) return FinishAsync(selected, selection, reviews, ct);
            Task? task = null;
            ExecutionContext.Run(context, _ => task = FinishAsync(selected, selection, reviews, ct), null);
            return task!;
        }

        async Task FinishAsync(AcademicExtractionResult selected, IEnumerable<AcademicNotice> original,
            IEnumerable<AcademicNotice> reviews, CancellationToken ct)
        {
            await RewriteLayeredTextAsync(selected, modelId, reasoningEffort, ct).ConfigureAwait(false);
            if (runScheduleReview)
                await ReviewSchedulesAsync(selected, reviews, modelId, reasoningEffort, acceptPartial, ct,
                    verifyWithProgram, materials, reviewRoutineItems: verifyWithAi).ConfigureAwait(false);
            SettleUnreviewedReadings(selected, reviews);
            await SettleKnowledgeAsync(selected, original, modelId, reasoningEffort, verifyWithAi, ct, acceptPartial).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends the notices whose answers failed local verification back once, each with the rule its answer broke.
    /// Answers the re-read gets verified replace the failures; a re-read that fails as a whole leaves them failed.
    /// </summary>
    private async Task RepairAsync(AcademicExtractionResult result, IReadOnlyList<AcademicNotice> failed,
        CancellationToken cancellationToken, string? workspaceMemory, string? workspaceFeedback, string? dynamicContextMemory,
        string? modelId, string? reasoningEffort, bool recheckExisting)
    {
        var retry = failed.Select(notice => notice with { RepairFeedback = RepairFeedbackFor(result.Failures[notice.Source.MessageId]) })
            .ToArray();
        try
        {
            var repaired = (AcademicExtractionResult)await ExtractBatchAsync(retry, cancellationToken, workspaceMemory, workspaceFeedback,
                dynamicContextMemory, modelId, reasoningEffort, recheckExisting, repairRound: true, acceptPartial: true).ConfigureAwait(false);
            result.ApplyRepair(repaired);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is InvalidDataException or LocalAiException)
        {
            // An unreadable repair reply or a model outage says nothing new about these notices: they stay failed
            // and are retried later, while the verified answers of the batch are kept.
            result.TokenUsage = AcademicRunTokenUsage.Sum(result.TokenUsage, ReplyUsage(error));
        }
    }
}
