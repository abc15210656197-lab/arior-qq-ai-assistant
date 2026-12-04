using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>Retains optional personal-context questions without changing the existing extraction API.</summary>
internal sealed class AcademicExtractionResult : Dictionary<string, IReadOnlyList<AcademicCandidate>>
{
    internal AcademicExtractionResult() : base(StringComparer.Ordinal) { }

    internal List<AcademicClarificationProposal> Clarifications { get; } = [];
    internal List<AcademicClarificationResolution> ClarificationResolutions { get; } = [];
    /// <summary>Knowledge cards proposed on the messages of this read, each settled by the program or the AI review.</summary>
    internal List<AcademicKnowledgeProposal> Knowledge { get; } = [];
    /// <summary>The model's per-notice lookup request (the lookup object, or the older lookup_terms as a search).</summary>
    internal Dictionary<string, AcademicLookupRequest> Lookups { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, IReadOnlyList<AcademicNotice>> BoundEvidence { get; } = new(StringComparer.Ordinal);
    internal delegate Task FinalizeNotices(AcademicExtractionResult result, IReadOnlySet<string> messageIds, CancellationToken token);
    internal Dictionary<string, FinalizeNotices> PendingFinalizations { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> BackgroundQuotes { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> DecisionReasons { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, string> RejectedRuleIds { get; } = new(StringComparer.Ordinal);
    /// <summary>How the card text of a message's items was settled when its first version failed the check.</summary>
    internal Dictionary<string, string> CardTextNotes { get; } = new(StringComparer.Ordinal);
    internal string? RawModelOutput { get; set; }
    internal int LookupRounds { get; set; }
    internal int ReviewRequestCount { get; set; }
    /// <summary>Provider-reported tokens of every reply merged into this result, including rejected ones.</summary>
    internal AcademicRunTokenUsage? TokenUsage { get; set; }
    /// <summary>What every organizing request merged into this result sent, measured locally.</summary>
    internal AcademicRequestComposition? Composition { get; set; }

    internal static AcademicRequestComposition? InputComposition(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.Composition : null;

    internal static AcademicRunTokenUsage? Usage(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.TokenUsage : null;

    /// <summary>
    /// Notices whose answer failed local verification even after the repair re-read, with the rule that rejected it.
    /// Their candidate list is empty only as a placeholder: they were not read and must be retried, never applied.
    /// </summary>
    internal Dictionary<string, DiagnosticFailure> Failures { get; } = new(StringComparer.Ordinal);
    /// <summary>How many notices were sent back for one repair re-read, and how many of them it fixed.</summary>
    internal int RepairRequested { get; set; }
    internal int RepairFixed { get; set; }
    /// <summary>Fragments the model left on background messages: verbatim quote and what is still missing.</summary>
    internal Dictionary<string, (string Quote, string Missing)> NewFragments { get; } = new(StringComparer.Ordinal);
    /// <summary>Stored fragment ids each message completed, by message id.</summary>
    internal Dictionary<string, string[]> ResolvedFragments { get; } = new(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, (string Quote, string Missing)> NoNewFragments =
        new Dictionary<string, (string Quote, string Missing)>();
    private static readonly IReadOnlyDictionary<string, string[]> NoResolvedFragments = new Dictionary<string, string[]>();

    internal static IReadOnlyDictionary<string, (string Quote, string Missing)> LeftFragments(
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.NewFragments : NoNewFragments;

    internal static IReadOnlyDictionary<string, string[]> CompletedFragments(
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.ResolvedFragments : NoResolvedFragments;

    private static readonly IReadOnlyDictionary<string, DiagnosticFailure> NoFailures = new Dictionary<string, DiagnosticFailure>();

    internal static IReadOnlyDictionary<string, DiagnosticFailure> FailedNotices(
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.Failures : NoFailures;

    internal static (int Requested, int Fixed) Repairs(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? (extraction.RepairRequested, extraction.RepairFixed) : (0, 0);

    /// <summary>Drops everything a rejected answer recorded for one notice, leaving it unanswered.</summary>
    internal void Forget(string messageId)
    {
        this[messageId] = [];
        BackgroundQuotes.Remove(messageId);
        Lookups.Remove(messageId);
        BoundEvidence.Remove(messageId);
        PendingFinalizations.Remove(messageId);
        DecisionReasons.Remove(messageId);
        RejectedRuleIds.Remove(messageId);
        CardTextNotes.Remove(messageId);
        NewFragments.Remove(messageId);
        ResolvedFragments.Remove(messageId);
        Clarifications.RemoveAll(question => question.Source.MessageId == messageId);
        ClarificationResolutions.RemoveAll(resolution => resolution.Source.MessageId == messageId);
        Knowledge.RemoveAll(proposal => proposal.Source.MessageId == messageId);
    }

    /// <summary>Removes a notice from this result entirely, as if it had not been sent in this read.</summary>
    internal void Withdraw(string messageId)
    {
        Forget(messageId);
        Remove(messageId);
        Failures.Remove(messageId);
    }

    /// <summary>
    /// Takes the repair re-read's answer for each failed notice it answered and verified. A notice it failed again
    /// keeps its failure; the repair's tokens are added either way.
    /// </summary>
    internal void ApplyRepair(AcademicExtractionResult repaired)
    {
        TokenUsage = AcademicRunTokenUsage.Sum(TokenUsage, repaired.TokenUsage);
        Composition = AcademicRequestComposition.Sum(Composition, repaired.Composition);
        ReviewRequestCount += repaired.ReviewRequestCount;
        foreach (var messageId in Failures.Keys.ToArray())
        {
            if (!repaired.ContainsKey(messageId)) continue;
            if (repaired.Failures.TryGetValue(messageId, out var rule))
            {
                Failures[messageId] = rule;
                continue;
            }
            Failures.Remove(messageId);
            RepairFixed++;
            this[messageId] = repaired[messageId];
            CopyEntry(BackgroundQuotes, repaired.BackgroundQuotes, messageId);
            CopyEntry(Lookups, repaired.Lookups, messageId);
            CopyEntry(BoundEvidence, repaired.BoundEvidence, messageId);
            CopyEntry(DecisionReasons, repaired.DecisionReasons, messageId);
            CopyEntry(RejectedRuleIds, repaired.RejectedRuleIds, messageId);
            CopyEntry(NewFragments, repaired.NewFragments, messageId);
            CopyEntry(ResolvedFragments, repaired.ResolvedFragments, messageId);
            Clarifications.AddRange(repaired.Clarifications.Where(question => question.Source.MessageId == messageId));
            ClarificationResolutions.AddRange(repaired.ClarificationResolutions.Where(resolution => resolution.Source.MessageId == messageId));
            Knowledge.AddRange(repaired.Knowledge.Where(proposal => proposal.Source.MessageId == messageId));
        }

        static void CopyEntry<T>(Dictionary<string, T> target, Dictionary<string, T> source, string key)
        {
            if (source.TryGetValue(key, out var value)) target[key] = value;
            else target.Remove(key);
        }
    }

    internal static AcademicLookupRequest? RequestedLookup(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result, string id) =>
        result is AcademicExtractionResult extraction ? extraction.Lookups.GetValueOrDefault(id) : null;

    internal static IReadOnlyList<AcademicNotice>? BoundContext(
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result, string id) =>
        result is AcademicExtractionResult extraction ? extraction.BoundEvidence.GetValueOrDefault(id) : null;

    internal static string? BackgroundEvidence(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result, string id) =>
        result is AcademicExtractionResult extraction && result.GetValueOrDefault(id) is { Count: 0 }
            ? extraction.BackgroundQuotes.GetValueOrDefault(id) : null;

    internal static string? DecisionReason(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result, string id) =>
        result is AcademicExtractionResult extraction ? extraction.DecisionReasons.GetValueOrDefault(id) : null;

    internal static string? RejectedRuleId(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result, string id) =>
        result is AcademicExtractionResult extraction ? extraction.RejectedRuleIds.GetValueOrDefault(id) : null;

    internal static string? CardTextNote(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result, string id) =>
        result is AcademicExtractionResult extraction ? extraction.CardTextNotes.GetValueOrDefault(id) : null;

    internal static string? RawOutput(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.RawModelOutput : null;

    internal static int TotalLookupRounds(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.LookupRounds : 0;

    internal static int TotalReviewRequests(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.ReviewRequestCount : 0;

    internal static IReadOnlyList<AcademicClarificationProposal> Questions(
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.Clarifications : [];

    internal static IReadOnlyList<AcademicClarificationResolution> Resolutions(
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.ClarificationResolutions : [];

    /// <summary>The settled knowledge cards of a read; a card the review has not approved is never among them.</summary>
    internal static IReadOnlyList<AcademicKnowledgeProposal> ProposedKnowledge(
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result) =>
        result is AcademicExtractionResult extraction ? extraction.Knowledge.Where(proposal => proposal.Accepted).ToArray() : [];

    internal AcademicExtractionResult CaptureNotice(string messageId)
    {
        var copy = new AcademicExtractionResult { RawModelOutput = RawModelOutput };
        copy.RestoreNotice(messageId, this);
        return copy;
    }

    // Restore the notice's evidence and decisions without rolling back the processing run's usage or counters.
    internal void RestoreNotice(string messageId, AcademicExtractionResult source)
    {
        Forget(messageId);
        CopyNoticeFields(source, messageId, source[messageId]);
        Clarifications.AddRange(source.Clarifications.Where(item => item.Source.MessageId == messageId));
        ClarificationResolutions.AddRange(source.ClarificationResolutions.Where(item => item.Source.MessageId == messageId));
        Knowledge.AddRange(source.Knowledge.Where(item => item.Source.MessageId == messageId));
        if (Count == 1) RawModelOutput = source.RawModelOutput;
    }

    internal async Task FinishDeferredAsync(CancellationToken token, AcademicExtractionResult? work = null)
    {
        token.ThrowIfCancellationRequested();
        foreach (var pending in PendingFinalizations.GroupBy(pair => pair.Value, pair => pair.Key).ToArray())
        {
            token.ThrowIfCancellationRequested();
            var ids = pending.ToHashSet(StringComparer.Ordinal);
            var completed = await FinalizeSelectionAsync(ids, pending.Key, token, includeEarlierUsage: work is null)
                .ConfigureAwait(false);
            work?.AddFinalizationUsage(completed);
            foreach (var id in ids) PendingFinalizations.Remove(id);
        }
    }

    internal async Task<AcademicExtractionResult> FinalizeSelectionAsync(IReadOnlySet<string> ids, FinalizeNotices finalize,
        CancellationToken token, bool includeEarlierUsage = true)
    {
        var selected = new AcademicExtractionResult();
        foreach (var id in ids) selected[id] = this[id];
        selected.Knowledge.AddRange(Knowledge.Where(proposal => ids.Contains(proposal.Source.MessageId)));
        try { await finalize(selected, ids, token).ConfigureAwait(false); }
        catch (Exception error)
        {
            if (includeEarlierUsage) AcademicNoticeExtractor.IncludeEarlierReplyUsage(error, TokenUsage);
            throw;
        }
        token.ThrowIfCancellationRequested();
        foreach (var id in ids)
        {
            if (selected.Failures.TryGetValue(id, out var failure))
            {
                Forget(id);
                Failures[id] = failure;
            }
            else this[id] = selected[id];
            if (selected.CardTextNotes.TryGetValue(id, out var note)) CardTextNotes[id] = note;
        }
        Knowledge.RemoveAll(proposal => ids.Contains(proposal.Source.MessageId));
        Knowledge.AddRange(selected.Knowledge);
        AddFinalizationUsage(selected);
        return selected;
    }

    private void AddFinalizationUsage(AcademicExtractionResult completed)
    {
        TokenUsage = AcademicRunTokenUsage.Sum(TokenUsage, completed.TokenUsage);
        Composition = AcademicRequestComposition.Sum(Composition, completed.Composition);
        ReviewRequestCount += completed.ReviewRequestCount;
    }

    internal static AcademicExtractionResult CombineNoticeSegments(string messageId,
        IReadOnlyList<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> segments)
    {
        var result = Combine();
        if (!result.Failures.ContainsKey(messageId) && segments.OfType<AcademicExtractionResult>()
            .Any(segment => segment.PendingFinalizations.ContainsKey(messageId)))
        {
            result.PendingFinalizations[messageId] = async (target, _, token) =>
            {
                try
                {
                    foreach (var segment in segments.OfType<AcademicExtractionResult>())
                        await segment.FinishDeferredAsync(token, target).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    // The combined result already accounts for every original segment request.
                    AcademicNoticeExtractor.IncludeEarlierReplyUsage(error, target.TokenUsage);
                    throw;
                }
                var finalized = Combine();
                target[messageId] = finalized[messageId];
                target.Knowledge.Clear();
                target.Knowledge.AddRange(finalized.Knowledge);
                if (finalized.Failures.TryGetValue(messageId, out var failure)) target.Failures[messageId] = failure;
            };
        }
        return result;

        AcademicExtractionResult Combine()
        {
            var combined = new AcademicExtractionResult { [messageId] = [] };
            foreach (var segment in segments) combined.AddNoticeSegment(messageId, segment);
            return combined;
        }
    }

    internal void AddNoticeSegment(string messageId, IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> segment)
    {
        var candidates = (segment.GetValueOrDefault(messageId) ?? []).Select(candidate => candidate.ReviewReason is not null
            ? candidate : candidate.RequireReview("原通知过长，已分段整理，请核对其他段落是否有补充条件。"));
        this[messageId] = this[messageId].Concat(candidates).Distinct().ToArray();
        Clarifications.AddRange(Questions(segment));
        ClarificationResolutions.AddRange(Resolutions(segment));
        Knowledge.AddRange(ProposedKnowledge(segment));
        Composition = AcademicRequestComposition.Sum(Composition, InputComposition(segment));
        TokenUsage = AcademicRunTokenUsage.Sum(TokenUsage, Usage(segment));
        LookupRounds += TotalLookupRounds(segment);
        ReviewRequestCount += TotalReviewRequests(segment);
        var repairs = Repairs(segment);
        RepairRequested += repairs.Requested;
        RepairFixed += repairs.Fixed;
        RawModelOutput = RawOutput(segment) ?? RawModelOutput;
        if (RequestedLookup(segment, messageId) is { } lookup)
            Lookups[messageId] = CombineSegmentLookups(Lookups.GetValueOrDefault(messageId), lookup);
        if (LeftFragments(segment).TryGetValue(messageId, out var left)) NewFragments.TryAdd(messageId, left);
        if (CompletedFragments(segment).TryGetValue(messageId, out var completed))
            ResolvedFragments[messageId] = (ResolvedFragments.GetValueOrDefault(messageId) ?? [])
                .Concat(completed).Distinct(StringComparer.Ordinal).ToArray();
        if (FailedNotices(segment).TryGetValue(messageId, out var failure))
            Failures[messageId] = failure;
        if (Failures.ContainsKey(messageId)) Forget(messageId);
    }

    private static AcademicLookupRequest CombineSegmentLookups(AcademicLookupRequest? previous, AcademicLookupRequest next)
    {
        if (previous is null || previous.Complete) return next;
        if (next.Complete) return previous;

        // One lookup round can search in one direction. Prefer the first actionable request and carry
        // forward compatible terms and item references from other sections of the same notice.
        var first = previous.Direction is null && previous.Terms.Count == 0 ? next : previous;
        var second = ReferenceEquals(first, previous) ? next : previous;
        return first with
        {
            Missing = first.Missing | second.Missing,
            Terms = first.Direction == second.Direction
                ? first.Terms.Concat(second.Terms).Distinct(StringComparer.Ordinal).Take(AcademicLookupReply.MaximumTerms).ToArray()
                : first.Terms,
            ExpandItems = first.RequestedExpandItems.Concat(second.RequestedExpandItems)
                .Distinct(StringComparer.Ordinal).Take(AcademicLookupReply.MaximumExpandItems).ToArray()
        };
    }

    /// <summary>A re-read replaces the candidates, questions and lookup request for each returned message.</summary>
    internal static AcademicExtractionResult Merge(
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> first,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> second)
    {
        var merged = new AcademicExtractionResult
        {
            RawModelOutput = RawOutput(second) ?? RawOutput(first),
            LookupRounds = TotalLookupRounds(first) + (second.Count == 0 ? TotalLookupRounds(second) : Math.Max(1, TotalLookupRounds(second))),
            ReviewRequestCount = TotalReviewRequests(first) + TotalReviewRequests(second),
            TokenUsage = AcademicRunTokenUsage.Sum(Usage(first), Usage(second)),
            Composition = AcademicRequestComposition.Sum(InputComposition(first), InputComposition(second)),
            RepairRequested = Repairs(first).Requested + Repairs(second).Requested,
            RepairFixed = Repairs(first).Fixed + Repairs(second).Fixed
        };
        Copy(first);
        Copy(second);
        merged.Clarifications.AddRange(Questions(first).Where(question =>
            first.ContainsKey(question.Source.MessageId) && !second.ContainsKey(question.Source.MessageId)));
        merged.Clarifications.AddRange(Questions(second).Where(question => second.ContainsKey(question.Source.MessageId)));
        merged.ClarificationResolutions.AddRange(Resolutions(first).Where(resolution =>
            first.ContainsKey(resolution.Source.MessageId) && !second.ContainsKey(resolution.Source.MessageId)));
        merged.ClarificationResolutions.AddRange(Resolutions(second).Where(resolution => second.ContainsKey(resolution.Source.MessageId)));
        merged.Knowledge.AddRange(SelectedKnowledge(first).Where(proposal =>
            first.ContainsKey(proposal.Source.MessageId) && !second.ContainsKey(proposal.Source.MessageId)));
        merged.Knowledge.AddRange(SelectedKnowledge(second).Where(proposal => second.ContainsKey(proposal.Source.MessageId)));
        return merged;

        static IEnumerable<AcademicKnowledgeProposal> SelectedKnowledge(
            IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> source) =>
            source is AcademicExtractionResult extraction
                ? extraction.Knowledge.Where(proposal => proposal.Accepted ||
                    extraction.PendingFinalizations.ContainsKey(proposal.Source.MessageId))
                : [];

        void Copy(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> source)
        {
            foreach (var (messageId, candidates) in source)
                merged.CopyNoticeFields(source, messageId, candidates);
        }
    }

    private void CopyNoticeFields(IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> source, string messageId,
        IReadOnlyList<AcademicCandidate> candidates)
    {
        this[messageId] = candidates;
        if (BackgroundEvidence(source, messageId) is { } quote) BackgroundQuotes[messageId] = quote;
        else BackgroundQuotes.Remove(messageId);
        if (RequestedLookup(source, messageId) is { } lookup) Lookups[messageId] = lookup;
        else Lookups.Remove(messageId);
        if (BoundContext(source, messageId) is { } bound) BoundEvidence[messageId] = bound;
        else BoundEvidence.Remove(messageId);
        if (source is AcademicExtractionResult extraction && extraction.PendingFinalizations.TryGetValue(messageId, out var finalize))
            PendingFinalizations[messageId] = finalize;
        else PendingFinalizations.Remove(messageId);
        if (DecisionReason(source, messageId) is { } reason) DecisionReasons[messageId] = reason;
        else DecisionReasons.Remove(messageId);
        if (RejectedRuleId(source, messageId) is { } ruleId) RejectedRuleIds[messageId] = ruleId;
        else RejectedRuleIds.Remove(messageId);
        if (CardTextNote(source, messageId) is { } note) CardTextNotes[messageId] = note;
        else CardTextNotes.Remove(messageId);
        if (FailedNotices(source).TryGetValue(messageId, out var failure)) Failures[messageId] = failure;
        else Failures.Remove(messageId);
        if (LeftFragments(source).TryGetValue(messageId, out var fragment)) NewFragments[messageId] = fragment;
        else NewFragments.Remove(messageId);
        if (CompletedFragments(source).TryGetValue(messageId, out var completed)) ResolvedFragments[messageId] = completed;
        else ResolvedFragments.Remove(messageId);
    }
}
