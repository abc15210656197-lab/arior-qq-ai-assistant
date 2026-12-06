using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    // Applies to the separate recheck and resummary requests with per-notice context.
    public const int MaximumCommunityBatchSize = 240;
    public const int MaximumCommunityBatchCharacters = 128_000;

    private const string CommunityQuestion = AcademicExtractionPrompt.CommunityQuestion;

    internal Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractCommunityChronologicalAsync(
        IReadOnlyList<AcademicNotice> notices, IReadOnlyList<AcademicNotice> transcript, CancellationToken token,
        string? workspaceMemory, string? dynamicContextMemory, string modelId, string reasoningEffort,
        Action<string, IReadOnlyList<AcademicNotice>>? attachEvidence = null,
        bool verifyWithProgram = true, bool? verifyWithAi = null) =>
        RecordOutcomeAsync(DiagnosticOperation.AcademicCommunityExtraction, notices, async () =>
        {
            token.ThrowIfCancellationRequested();
            if (notices.Count == 0) return new AcademicExtractionResult();
            var result = new AcademicExtractionResult();
            foreach (var notice in notices) result.Add(notice.Source.MessageId, []);
            if (notices.All(item => string.IsNullOrWhiteSpace(item.Text))) return result;
            var groupId = notices[0].Source.GroupId;
            var rows = notices.Concat(transcript).Where(item => !string.IsNullOrWhiteSpace(item.Text))
                .DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal)
                .OrderBy(item => item.Source.SentAtUtc).ThenBy(item => item.Source.MessageId, StringComparer.Ordinal).ToArray();
            if (rows.Any(item => !item.Source.IsCommunity ||
                    item.Source.GroupId != groupId || item.Source.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) ||
                    item.Source.GroupName != notices[0].Source.GroupName))
                throw new ArgumentException("Chronological reading requires a single authorized community group.", nameof(notices));
            var group = new AiAcademicCommunityGroup("g1", notices[0].Source.GroupName);
            var aliases = rows.Select((item, index) => (item.Source.MessageId, Alias: AcademicExtractionWire.MessageId(index + 1)))
                .ToDictionary(row => row.MessageId, row => row.Alias, StringComparer.Ordinal);
            var byAlias = rows.ToDictionary(item => aliases[item.Source.MessageId], StringComparer.Ordinal);
            var evidence = rows.Select(item => BuildEvidence(aliases[item.Source.MessageId], item, AnchorRole(item, "同群原文")) with
            {
                AcademicCommunityGroup = group,
                AcademicTranscriptOnly = !result.ContainsKey(item.Source.MessageId),
                ReplyToMessageIds = item.ArchiveReplyIds.Where(aliases.ContainsKey).Select(id => aliases[id]).ToArray()
            }).ToList();
            foreach (var notice in notices.Where(item => item.LookupStatus is not null))
                if (aliases.TryGetValue(notice.Source.MessageId, out var alias)) ReportLookupCoverage(notice, alias, evidence, sharedTranscript: true);
            var pending = rows.Where(item => result.ContainsKey(item.Source.MessageId)).ToArray();
            var materials = WithAttachedMaterials(await ReadLinkedMaterialsAsync(pending, token, rows).ConfigureAwait(false), pending);
            var materialBudget = MaximumLinkedMaterialCharacters;
            var materialContext = new Dictionary<string, Dictionary<string, AcademicNotice>>(StringComparer.Ordinal);
            foreach (var (id, notice) in byAlias)
            {
                var context = new Dictionary<string, AcademicNotice>(StringComparer.Ordinal);
                AppendLinkedMaterialEvidence(notice, id, context, evidence, materials, ref materialBudget, group);
                if (context.Count > 0) materialContext.Add(id, context);
            }
            var memory = WorkspaceMemoryPrompt.Capture(workspaceMemory, _ => InvalidMemory());
            var relevanceRules = ReadLearnedRelevanceRules(dynamicContextMemory);
            var rejectRules = ReadManualRejectRuleIds(dynamicContextMemory);
            var academicImages = CollectAcademicImages(byAlias, materialContext.Values.SelectMany(items => items));
            var noticeByAlias = byAlias.Where(pair => result.ContainsKey(pair.Value.Source.MessageId))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            var extraRules = BuildBatchExtraRules(pending, evidence, academicImages, relevanceRules,
                dynamicContextMemory, hasOpenFragments: false, recheckExisting: false);
            var request = new AiRequest(modelId, AcademicExtractionPrompt.CommunityChronologicalQuestion, evidence)
            {
                IsAcademicExtraction = true,
                IsAcademicCommunityExtraction = true,
                IsAcademicChronologicalRead = true,
                AcademicGroupCode = AcademicExtractionWire.ShortGroupCode(groupId),
                AcademicBatchExtraRules = extraRules,
                AcademicSavedItemComparisons = AcademicExtractionWire.SelectSavedItemComparisons(notices),
                AcademicExpandedSavedItems = AcademicExtractionWire.SelectExpandedSavedItems(noticeByAlias),
                AcademicImages = academicImages,
                WorkspaceMemory = memory,
                DynamicContextMemory = dynamicContextMemory,
                ReasoningEffort = reasoningEffort,
                MaximumOutputTokens = AiQuestionBudgetSettings.DefaultMaximumOutputTokens
            };
            var completion = await CompleteWithRuleRequestsAsync(request, noticeByAlias, result, token).ConfigureAwait(false);
            VerifyingReplyUsage.Value = result.TokenUsage;
            if (completion.FinishReason == "length")
                throw WithReplyUsage(new LocalAiException("output_limit", "模型输出超过限制，未保存本批结果。"));
            if (completion.Status != AiCompletionStatus.Completed) throw Rejected(DiagnosticFailure.ModelIncomplete, completion.Answer);
            if (completion.DroppedCitations != 0) throw Rejected(DiagnosticFailure.ModelCitationRejected, completion.Answer);
            result.RawModelOutput = AcademicProcessingLedgerBuilder.TruncateRawOutput(completion.Answer);
            var reply = ReadCommunityReply(completion.Answer, notices.Count);
            var mediaProofs = new MediaReplyProofs(academicImages, verifyWithProgram);
            var reviewNotices = notices.ToDictionary(n => n.Source.MessageId, StringComparer.Ordinal);
            foreach (var row in reply)
            {
                if (row?.Source is null || !byAlias.TryGetValue(row.Source, out var notice) ||
                    !result.ContainsKey(notice.Source.MessageId)) throw Rejected(DiagnosticFailure.ExtractionUnknownSource, completion.Answer);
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
                ReadLookup(result, row, notice);

                notice = await mediaProofs.ResolveAsync(notice, row.Source, row.Source, row.Items, token).ConfigureAwait(false);
                var linkedMaterials = await mediaProofs.ResolveContextAsync(materialContext.GetValueOrDefault(row.Source), row.Source,
                    row.Items, token).ConfigureAwait(false);
                reviewNotices[notice.Source.MessageId] = notice;

                var bindings = new Dictionary<string, AcademicNotice>(StringComparer.Ordinal);
                var candidates = new List<AcademicCandidate>(row.Items.Length);
                foreach (var item in row.Items)
                {
                    if (verifyWithProgram && item is null)
                        throw Rejected(DiagnosticFailure.ExtractionCommunityShape, completion.Answer);
                    if (item is null) continue;
                    var context = BindTranscriptEvidence(item, notice, byAlias);
                    if (linkedMaterials is not null)
                        foreach (var (alias, material) in linkedMaterials) context.Add(alias, material);
                    var verifiedContext = await mediaProofs.ResolveContextAsync(context, row.Source, [item], token).ConfigureAwait(false);
                    var candidate = verifyWithProgram
                        ? ValidateCommunityCandidate(item, notice, verifiedContext, row.Source, relevanceRules, Options,
                            completion.Answer)
                        : ParseUnverifiedCandidate(item, notice, verifiedContext, targets: null, relevanceRules, communityOnly: true, Options, row.Source);
                    if (candidate is not null)
                    {
                        candidates.Add(candidate);
                        foreach (var (alias, source) in verifiedContext ?? context) bindings.TryAdd(alias, source);
                    }
                }
                var distinct = ApplyRejectRule(RemoveRedundantRegistrationItems(candidates.Distinct()), rejectedRuleId, rejectRules,
                    repairable: false);
                manuallyRejected |= distinct.Any(candidate => candidate.ModelUnrelated?.RejectRuleId is not null);
                CaptureSingleMatchReason(distinct, row, result.DecisionReasons.GetValueOrDefault(notice.Source.MessageId));
                result[notice.Source.MessageId] = distinct;
                if (bindings.Count > 0)
                {
                    var bound = bindings.Values.ToArray();
                    result.BoundEvidence[notice.Source.MessageId] = bound;
                    attachEvidence?.Invoke(notice.Source.MessageId, bound);
                    reviewNotices[notice.Source.MessageId] = notice with { Context = (notice.Context ?? []).Concat(bound)
                        .DistinctBy(n => n.Source.MessageId).ToArray() };
                }
                if (!manuallyRejected)
                {
                    result.Clarifications.AddRange(ReadClarifications(row.Questions, notice, distinct));
                    result.Knowledge.AddRange(ReadKnowledge(row.Knowledge, notice));
                }
                result.ClarificationResolutions.AddRange(ReadClarificationResolutions(row.Questions, notice, dynamicContextMemory));
            }
            await FinalizeExtractionAsync(result, notices.Select(mediaProofs.Get), reviewNotices.Values, mediaProofs.GetMaterials(materials), modelId, reasoningEffort,
                acceptPartial: false, verifyWithProgram, verifyWithAi ?? _reviewSchedules,
                verifyWithAi == true || _reviewSchedules, token).ConfigureAwait(false);
            return result;
        });

    private static Dictionary<string, AcademicNotice> BindTranscriptEvidence(ReplyItem? item, AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice> allRows)
    {
        var context = new Dictionary<string, AcademicNotice>(StringComparer.Ordinal);
        if (item is null) return context;
        var history = AcademicHistoricalReference.CanReuseSchedule(notice.Text);
        var titleCitations = (item.DisplayTitleSources ?? []).Take(4).Select(source => source?.Source);
        var keyDateCitations = (DeserializeLayeredReply(item.CardText)?.KeyDates ?? []).Take(MaximumDateOptions)
            .Select(date => date?.SourceMessageId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var alias in titleCitations.Append(item.ScheduleSource).Concat(keyDateCitations).Distinct(StringComparer.Ordinal))
        {
            if (alias is null || !allRows.TryGetValue(alias, out var linked) ||
                linked.Source.MessageId == notice.Source.MessageId || linked.Source.GroupId != notice.Source.GroupId)
                continue;
            var schedule = alias == item.ScheduleSource;
            var earlier = linked.Source.SentAtUtc < notice.Source.SentAtUtc;
            var explicitReply = notice.ArchiveReplyIds.Contains(linked.Source.MessageId, StringComparer.Ordinal);
            context[alias] = linked with
            {
                IsExplicitReplyContext = explicitReply,
                IsBackgroundOnlyContext = !earlier || !schedule && !keyDateCitations.Contains(alias),
                IsHistoricalReferenceContext = schedule && earlier && history,
                IsExpandedContext = schedule && earlier && !explicitReply &&
                    notice.Source.SentAtUtc - linked.Source.SentAtUtc > AcademicNoticeContextSelector.NearbyWindow
            };
        }
        return context;
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractCommunityAsync(
        IReadOnlyList<AcademicNotice> notices, CancellationToken token = default, string? workspaceMemory = null,
        string? workspaceFeedback = null, string? dynamicContextMemory = null,
        string? modelId = null, string? reasoningEffort = null, bool recheckExisting = false,
        bool verifyWithProgram = true, bool? verifyWithAi = null) =>
        RecordOutcomeAsync(DiagnosticOperation.AcademicCommunityExtraction, notices, () => ExtractCommunityBatchAsync(notices, token,
            workspaceMemory, workspaceFeedback, dynamicContextMemory, modelId, reasoningEffort, recheckExisting,
            verifyWithProgram, verifyWithAi ?? _reviewSchedules));

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractCommunityBatchAsync(
        IReadOnlyList<AcademicNotice> notices, CancellationToken token, string? workspaceMemory,
        string? workspaceFeedback, string? dynamicContextMemory, string? modelId, string? reasoningEffort, bool recheckExisting,
        bool verifyWithProgram, bool verifyWithAi)
    {
        ArgumentNullException.ThrowIfNull(notices);
        token.ThrowIfCancellationRequested();
        if (notices.Count > MaximumCommunityBatchSize || notices.Sum(notice => (long)notice.Text.Length) > MaximumCommunityBatchCharacters ||
            notices.Any(notice => !notice.Source.IsCommunity || string.IsNullOrWhiteSpace(notice.Source.GroupId) ||
                notice.Source.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) || !IsText(notice.Source.GroupName, 256) ||
                notice.Context?.Any(context => context.Source.GroupId != notice.Source.GroupId) == true))
            throw new ArgumentException("Community extraction requires a bounded batch of community group notices.", nameof(notices));

        var result = new AcademicExtractionResult();
        var byAlias = new Dictionary<string, AcademicNotice>(StringComparer.Ordinal);
        var groups = new Dictionary<string, AiAcademicCommunityGroup>(StringComparer.Ordinal);
        var evidence = new List<AiEvidence>(notices.Count);
        var contextByAnchor = new Dictionary<string, IReadOnlyDictionary<string, AcademicNotice>>(StringComparer.Ordinal);
        foreach (var notice in notices)
        {
            if (!result.TryAdd(notice.Source.MessageId, []))
                throw new ArgumentException("Duplicate notice identity in the batch.", nameof(notices));
            if (string.IsNullOrWhiteSpace(notice.Text)) continue;
            if (!groups.TryGetValue(notice.Source.GroupId, out var group))
            {
                group = new(AcademicExtractionWire.GroupId(groups.Count + 1), notice.Source.GroupName);
                groups.Add(notice.Source.GroupId, group);
            }
            var alias = AcademicExtractionWire.MessageId(evidence.Count + 1);
            byAlias.Add(alias, notice);
            evidence.Add(BuildEvidence(alias, notice, AnchorRole(notice, "普通群消息")) with { AcademicCommunityGroup = group });
        }
        if (evidence.Count == 0) return result;
        var remainingCharacters = MaximumCommunityBatchCharacters - notices.Sum(notice => (long)notice.Text.Length);
        var materials = WithAttachedMaterials(await ReadLinkedMaterialsAsync(byAlias.Values, token).ConfigureAwait(false), byAlias.Values);
        var remainingMaterials = (int)Math.Min(MaximumLinkedMaterialCharacters, remainingCharacters);
        foreach (var (noticeId, notice) in byAlias)
        {
            var nearby = notice.Context ?? [];
            var context = new Dictionary<string, AcademicNotice>(StringComparer.Ordinal);
            remainingCharacters -= AppendLinkedMaterialEvidence(notice, noticeId, context, evidence, materials,
                ref remainingMaterials, groups[notice.Source.GroupId]);
            foreach (var original in nearby.Where(item => item.Source.MessageId != notice.Source.MessageId &&
                !string.IsNullOrWhiteSpace(item.Text)).DistinctBy(item => item.Source.MessageId).Take(notice.LookupStatus is null ? MaximumContextNotices : AcademicReadingOptions.UnlimitedContextCap))
            {
                if (original.Text.Length > remainingCharacters) continue;
                var item = original with { Source = original.Source with { IsCommunity = true } };
                var alias = AcademicExtractionWire.MessageId(evidence.Count + 1);
                context.Add(alias, item);
                evidence.Add(BuildEvidence(alias, item, ContextRole(item)) with
                {
                    AcademicCommunityGroup = groups[notice.Source.GroupId], AcademicContextFor = noticeId,
                    AcademicBackgroundOnly = item.IsBackgroundOnlyContext,
                    AcademicExplicitReplyContext = item.IsExplicitReplyContext
                });
                remainingCharacters -= item.Text.Length;
            }
            AppendRelatedContext(notice, noticeId, evidence, ref remainingCharacters, groups);
            ReportLookupCoverage(notice, noticeId, evidence);
            if (context.Count > 0) contextByAnchor.Add(noticeId, context);
        }

        var memory = WorkspaceMemoryPrompt.Capture(workspaceMemory, _ => InvalidMemory());
        var relevanceRules = ReadLearnedRelevanceRules(dynamicContextMemory);
        var rejectRules = ReadManualRejectRuleIds(dynamicContextMemory);
        var academicImages = CollectAcademicImages(byAlias, contextByAnchor.Values.SelectMany(items => items));
        var extraRules = BuildBatchExtraRules(byAlias.Values, evidence, academicImages, relevanceRules,
            dynamicContextMemory, hasOpenFragments: false, recheckExisting: recheckExisting);
        var request = new AiRequest(modelId ?? LocalAiDefaults.PreferredModelId, CommunityQuestion, evidence)
        {
            IsAcademicExtraction = true,
            IsAcademicCommunityExtraction = true,
            AcademicBatchExtraRules = extraRules,
            AcademicSavedItemComparisons = AcademicExtractionWire.SelectSavedItemComparisons(byAlias.Values),
            AcademicExpandedSavedItems = AcademicExtractionWire.SelectExpandedSavedItems(byAlias),
            AcademicImages = academicImages,
            WorkspaceMemory = memory,
            WorkspaceFeedback = WorkspaceMemoryPrompt.CaptureFeedback(workspaceFeedback, _ => InvalidMemory()),
            DynamicContextMemory = dynamicContextMemory,
            ReasoningEffort = reasoningEffort ?? LocalAiDefaults.ReasoningEffort,
            MaximumOutputTokens = AiQuestionBudgetSettings.DefaultMaximumOutputTokens
        };
        var completion = await CompleteWithRuleRequestsAsync(request, byAlias, result, token).ConfigureAwait(false);
        VerifyingReplyUsage.Value = result.TokenUsage;
        if (completion.Status != AiCompletionStatus.Completed) throw Rejected(DiagnosticFailure.ModelIncomplete, completion.Answer);
        if (completion.DroppedCitations != 0) throw Rejected(DiagnosticFailure.ModelCitationRejected, completion.Answer);

        result.RawModelOutput = AcademicProcessingLedgerBuilder.TruncateRawOutput(completion.Answer);
        var reply = ReadCommunityReply(completion.Answer, byAlias.Count);
        var mediaProofs = new MediaReplyProofs(academicImages, verifyWithProgram);
        foreach (var row in reply)
        {
            if (row?.Source is null || !byAlias.Remove(row.Source, out var notice))
                throw Rejected(DiagnosticFailure.ExtractionUnknownSource, completion.Answer);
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
            notice = await mediaProofs.ResolveAsync(notice, row.Source, row.Source, row.Items, token).ConfigureAwait(false);
            var context = await mediaProofs.ResolveContextAsync(contextByAnchor.GetValueOrDefault(row.Source), row.Source,
                row.Items, token).ConfigureAwait(false);
            var candidates = RemoveRedundantRegistrationItems(row.Items.Select(item => verifyWithProgram
                    ? ValidateCommunityCandidate(item, notice, context,
                        row.Source, relevanceRules, Options)
                    : ParseUnverifiedCandidate(item, notice, context, targets: null,
                        relevanceRules, communityOnly: true, Options, row.Source))
                .OfType<AcademicCandidate>()
                .Distinct());
            candidates = ApplyRejectRule(candidates, rejectedRuleId, rejectRules, repairable: false);
            manuallyRejected |= candidates.Any(candidate => candidate.ModelUnrelated?.RejectRuleId is not null);
            CaptureSingleMatchReason(candidates, row, result.DecisionReasons.GetValueOrDefault(notice.Source.MessageId));
            result[notice.Source.MessageId] = candidates;
            if (recheckExisting) ReadBackgroundEvidence(result, row, notice);
            ReadLookup(result, row, notice);
            if (!manuallyRejected)
            {
                result.Clarifications.AddRange(ReadClarifications(row.Questions, notice, candidates));
                result.Knowledge.AddRange(ReadKnowledge(row.Knowledge, notice));
            }
            result.ClarificationResolutions.AddRange(ReadClarificationResolutions(row.Questions, notice, dynamicContextMemory));
        }
        await FinalizeExtractionAsync(result, notices.Select(mediaProofs.Get), notices.Select(mediaProofs.Get),
            mediaProofs.GetMaterials(materials), modelId, reasoningEffort, acceptPartial: false,
            verifyWithProgram, verifyWithAi, verifyWithAi || _reviewSchedules, token).ConfigureAwait(false);
        return result;
    }

    private static Reply[] ReadCommunityReply(string answer, int maximumRows)
    {
        var payload = AcademicJsonReply.Payload(answer);
        try
        {
            // Keep typed validation first, including required fields and duplicate JSON property checks.
            var rows = JsonSerializer.Deserialize<Reply[]>(payload, JsonOptions);
            if (rows is null) throw Rejected(DiagnosticFailure.ExtractionRowCount, answer);
            if (rows.DistinctBy(row => row?.Source, StringComparer.Ordinal).Count() == rows.Length)
            {
                if (rows.Length > maximumRows) throw Rejected(DiagnosticFailure.ExtractionRowCount, answer);
                return rows;
            }

            var rawRows = JsonSerializer.Deserialize<JsonElement>(payload, JsonOptions);
            var indexes = new List<int>(Math.Min(rows.Length, maximumRows));
            var failure = IndexDistinctCommunityRows(rawRows, maximumRows, indexes);
            if (failure != DiagnosticFailure.None) throw Rejected(failure, answer);
            return indexes.Select(index => rows[index]).ToArray();
        }
        catch (JsonException) { throw Rejected(DiagnosticFailure.ExtractionInvalidJson, answer); }
    }

    private static DiagnosticFailure IndexDistinctCommunityRows(JsonElement rows, int maximumRows, List<int> indexes)
    {
        var bySource = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var index = 0;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("source", out var id) ||
                id.ValueKind != JsonValueKind.String || id.GetString() is not { } source)
                return DiagnosticFailure.ExtractionUnknownSource;
            if (bySource.TryAdd(source, row))
            {
                if (bySource.Count > maximumRows) return DiagnosticFailure.ExtractionRowCount;
                indexes.Add(index);
            }
            else if (!JsonElement.DeepEquals(bySource[source], row)) return DiagnosticFailure.ExtractionUnknownSource;
            index++;
        }
        return DiagnosticFailure.None;
    }

    private static AcademicCandidate? ValidateCommunityCandidate(ReplyItem? item, AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice>? context, string sourceAlias,
        IReadOnlyDictionary<string, string> relevanceRules, AcademicAdvancedOptions advanced, string? rawOutput = null)
    {
        if (ReadCalendarCancellation(item, notice, targets: null, community: true) is { } cancellation)
            return ReadLayeredModel(item!, cancellation, notice, context, sourceAlias);
        if (item is null || item.TargetItem is not null)
            throw Rejected(DiagnosticFailure.ExtractionCommunityShape, rawOutput);
        if (item.Change == "cancel" && item.SameSavedItem is not null)
        {
            // A community rumor claiming to cancel an off-calendar official card cannot cancel that card;
            // keep it as an isolated review-only lead instead of crashing the whole community batch.
            var lead = item with
            {
                Change = "create",
                SameSavedItem = null,
                NeedsReview = true,
                ReviewReason = string.IsNullOrWhiteSpace(item.ReviewReason) ? UnverifiedCancellationPublisherReason : item.ReviewReason
            };
            var downgraded = ValidateCandidate(lead, notice, context, targets: null, sourceAlias, relevanceRules, advanced);
            return downgraded is null || downgraded.NeedsReview ? downgraded : downgraded.RequireReview(UnverifiedCancellationPublisherReason);
        }
        if (item.Change != "create" && (item.Change != "update" || item.SameSavedItem is null))
            throw Rejected(DiagnosticFailure.ExtractionCommunityShape, rawOutput);
        // Not every lead is sent to review: its other-group origin is shown on the item itself.
        if (item.Change == "update") item = item with { Change = "create", ScheduleCorrection = true };
        return ValidateCandidate(item, notice, context, targets: null, sourceAlias, relevanceRules, advanced);
    }
}
