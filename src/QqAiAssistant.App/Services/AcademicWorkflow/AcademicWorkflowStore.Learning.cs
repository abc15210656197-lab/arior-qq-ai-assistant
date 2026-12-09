using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    internal const int MaximumDynamicMemoryPromptBytes = 48 * 1024;
    private const int MaximumLearningRecordCharacters = 6_000;
    // What ReadState accepts for one saved learning record's text; writing more would make the store fail to load.
    private const int MaximumLearningRecordText = 128_000;
    private const int MaximumLearningJournalBytes = 4 * 1024 * 1024;
    private const int MaximumLearningRecords = 4096;
    private const int MaximumLearnedEntries = 512;
    internal const string LearnedMemoryFullMessage = "待确认规则已满，请先处理现有提议。";
    internal const string ConfirmedLearnedMemoryFullMessage = "已生效的规则已满，请先移除不需要的规则。";
    private const int MaximumLearningHistory = 128;
    internal const int MaximumPriorFeedbackRecords = 12;
    internal const int MaximumPriorFeedbackUtf8Bytes = 32 * 1024;
    private const int MaximumComparisonRecords = 512;
    private const int MaximumComparisonUtf8Bytes = 1024 * 1024;

    // A community run can span many model calls. Record each successful call immediately so the next
    // call can use its original context, while the final community commit alone advances the cursor.
    internal bool TryRecordCommunityLearning(long expectedAuthorizationVersion, DateTimeOffset expectedThroughUtc,
        DateTimeOffset throughUtc, IReadOnlyList<(AcademicSource Source, IReadOnlyList<AcademicCandidate> Candidates)> results,
        IReadOnlyList<AcademicNotice> learningNotices, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(learningNotices);
        if (expectedThroughUtc == default || throughUtc <= expectedThroughUtc || now == default)
            throw new ArgumentOutOfRangeException(nameof(throughUtc));
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient || _state.CommunityAuthorizationVersion != expectedAuthorizationVersion ||
                _state.CommunityThroughUtc != expectedThroughUtc) return false;
            var allowed = _state.CommunityGroupIds.ToHashSet(StringComparer.Ordinal);
            var completed = new Dictionary<string, IReadOnlyList<AcademicCandidate>>(StringComparer.Ordinal);
            foreach (var (source, candidates) in results)
            {
                ValidateSource(source);
                if (!allowed.Contains(source.GroupId) || IsAuthorized(source.GroupId) ||
                    source.SentAtUtc < expectedThroughUtc || source.SentAtUtc >= throughUtc ||
                    candidates.Count > MaximumResultsPerMessage || !completed.TryAdd(source.MessageId, candidates))
                    throw new ArgumentException("A community source is outside the authorized learning batch.", nameof(results));
                foreach (var candidate in candidates) ValidateCandidate(candidate, requireEvidence: true);
            }
            foreach (var notice in learningNotices)
            {
                if (!completed.ContainsKey(notice.Source.MessageId) || !results.Any(result =>
                        result.Source.MessageId == notice.Source.MessageId && result.Source.GroupId == notice.Source.GroupId &&
                        result.Source.SentAtUtc == notice.Source.SentAtUtc))
                    throw new ArgumentException("Learning originals must belong to a successful result.", nameof(learningNotices));
            }
            var next = WithLearningSummaries(_state, learningNotices, completed, now);
            if (next != _state) Persist(next);
            return true;
        }
    }

    internal AcademicLearningSnapshot ReadLearningSnapshot(IReadOnlySet<string>? availableGroupIds = null)
    {
        lock (_sync)
        {
            var learning = _state.Learning ?? new();
            var authorized = LearningGroups(_state);
            if (availableGroupIds is not null) authorized.IntersectWith(availableGroupIds);
            var done = learning.ProcessedIds.ToHashSet(StringComparer.Ordinal);
            var latest = LatestIndependentFeedback(learning.Records).ToDictionary(record => record.Id, StringComparer.Ordinal);
            var pending = learning.PendingProposals.Where(entry => entry.GroupIds.All(authorized.Contains) &&
                IsCurrentLearningProposal(entry, learning.Memories, latest)).ToArray();
            var evidence = pending.SelectMany(entry => entry.Citations).Select(citation => citation.RecordId)
                .ToHashSet(StringComparer.Ordinal);
            var feedback = latest.Values.Where(record => IsRelevanceFeedback(record) &&
                    record.Sources.All(source => authorized.Contains(source.GroupId)))
                .OrderByDescending(record => record.RecordedAtUtc).ToArray();
            var status = learning.Status switch
            {
                "本次没有形成新的分流规则。" => "本次没有形成新的与我无关规则。",
                "分流规则已更新。" => null,
                "新规则待确认。" when pending.Length == 0 => null,
                _ => learning.Status
            };
            return new(learning.Settings, learning.Memories.Where(entry =>
                    IsCurrentRelevanceRule(entry, latest) && entry.GroupIds.All(authorized.Contains))
                    .Select(CopyMemory).ToArray(),
                feedback.Take(30).Concat(feedback.Skip(30).Where(record => evidence.Contains(record.Id)))
                    .Select(CopyLearningRecord).ToArray(),
                feedback.Count(record => !done.Contains(record.Id)), status, learning.LastLearnedAtUtc)
                {
                    AccountKey = _accountId,
                    PendingProposals = pending.Select(CopyMemory).ToArray(),
                    ManualRejectRules = (learning.ManualRejectRules ?? []).ToArray(),
                    HasPendingStandaloneReplay = HasCurrentStandaloneJointReplay(learning, authorized) ||
                        AcademicStandaloneReview.IsRelearnPreset(learning.Settings) &&
                        learning.StandaloneReplay is { } replay && replay.RecordIds.Any(id => !done.Contains(id) &&
                            latest.TryGetValue(id, out var record) && IsRelevanceFeedback(record) &&
                            record.Sources.All(source => authorized.Contains(source.GroupId)))
                };
        }
    }

    internal AcademicLearningBatch? GetLearningBatch(IReadOnlySet<string>? availableGroupIds = null)
    {
        lock (_sync)
        {
            var state = _state.Learning ?? new();
            if (!CanSendToCurrentRecipient || !state.Settings.Enabled) return null;
            var authorized = LearningGroups(_state);
            if (availableGroupIds is not null) authorized.IntersectWith(availableGroupIds);
            var done = state.ProcessedIds.ToHashSet(StringComparer.Ordinal);
            var latest = LatestIndependentFeedback(state.Records).ToDictionary(record => record.Id, StringComparer.Ordinal);
            if (HasCurrentStandaloneJointReplay(state, authorized))
                return CaptureStandaloneJointBatch(state, authorized, latest);
            var selected = new List<AcademicLearningRecord>();
            var characters = 0;
            foreach (var record in latest.Values.Where(record => !done.Contains(record.Id) && IsRelevanceFeedback(record) &&
                record.Sources.All(source => authorized.Contains(source.GroupId))).OrderBy(record => record.RecordedAtUtc))
            {
                if (selected.Count == 12 || selected.Count > 0 && characters + record.Text.Length > 96_000) break;
                selected.Add(CopyLearningRecord(record)); characters += record.Text.Length;
            }
            var records = selected.ToArray();
            if (records.Length == 0) return null;
            var currentGroups = records.SelectMany(record => record.Sources).Select(source => source.GroupId)
                .ToHashSet(StringComparer.Ordinal);
            var priorFeedback = new List<AcademicLearningRecord>();
            var priorBytes = 0;
            var sameGroupHistory = latest.Values.Where(record => done.Contains(record.Id) &&
                IsSingleGroupFeedback(record) && currentGroups.Contains(record.Sources[0].GroupId))
                .OrderByDescending(record => record.RecordedAtUtc).ToArray();
            foreach (var record in sameGroupHistory.Where(IsRelevanceFeedback))
            {
                if (priorFeedback.Count == MaximumPriorFeedbackRecords) break;
                var bytes = LearningRecordBytes(record);
                if (priorBytes + bytes > MaximumPriorFeedbackUtf8Bytes) continue;
                priorFeedback.Add(CopyLearningRecord(record)); priorBytes += bytes;
            }
            var comparisonCount = 0;
            var comparisonBytes = 0;
            foreach (var record in sameGroupHistory.Where(record => record.IsComparison))
            {
                if (comparisonCount == MaximumComparisonRecords) break;
                var bytes = LearningRecordBytes(record);
                if (comparisonBytes + bytes > MaximumComparisonUtf8Bytes) continue;
                priorFeedback.Add(CopyLearningRecord(record));
                comparisonBytes += bytes;
                comparisonCount++;
            }
            return new(state.Version, _state.AuthorizationVersion, _state.CommunityAuthorizationVersion,
                state.Settings, records,
                state.Memories.Where(entry => IsCurrentRelevanceRule(entry, latest) &&
                    entry.GroupIds.All(authorized.Contains)).Select(CopyMemory).ToArray())
                { AccountKey = _accountId, PriorFeedback = priorFeedback.ToArray() };
        }
    }

    internal bool TryApplyLearning(AcademicLearningBatch batch, IReadOnlyList<AcademicLearnedMemory> proposals,
        DateTimeOffset now, IReadOnlySet<string>? availableGroupIds = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(proposals);
        lock (_sync)
        {
            var state = _state.Learning ?? new();
            if (batch.AccountKey != _accountId || !CanSendToCurrentRecipient || !state.Settings.Enabled || state.Version != batch.Version ||
                (state.Settings with { OfficialSummaryDelayMinutes = batch.Settings.OfficialSummaryDelayMinutes,
                    OfficialGroupQuietWindowMinutes = batch.Settings.OfficialGroupQuietWindowMinutes,
                    OfficialQuietSettleSeconds = batch.Settings.OfficialQuietSettleSeconds,
                    OfficialGroupMaxAgeMinutes = batch.Settings.OfficialGroupMaxAgeMinutes,
                    CommunitySummaryIntervalMinutes = batch.Settings.CommunitySummaryIntervalMinutes,
                    LearningIntervalMinutes = batch.Settings.LearningIntervalMinutes }) != batch.Settings ||
                batch.AuthorizationVersion != _state.AuthorizationVersion ||
                batch.CommunityAuthorizationVersion != _state.CommunityAuthorizationVersion || batch.Records.Count == 0)
                return false;
            var authorized = LearningGroups(_state);
            if (availableGroupIds is not null) authorized.IntersectWith(availableGroupIds);
            var done = state.ProcessedIds.ToHashSet(StringComparer.Ordinal);
            var latest = LatestIndependentFeedback(state.Records).ToDictionary(record => record.Id, StringComparer.Ordinal);
            if (batch.IsStandaloneReviewCorpus)
            {
                if (!HasCurrentStandaloneJointReplay(state, authorized)) return false;
                var planned = CaptureStandaloneJointBatch(state, authorized, latest);
                if (!SameLearningSequence(batch.Records, planned.Records) ||
                    !SameLearningSequence(batch.PriorFeedback, planned.PriorFeedback)) return false;
            }
            else if (!ValidIncrementalLearningBatch(batch, authorized, done, latest)) return false;
            var maximumProposals = batch.IsStandaloneReviewCorpus ? MaximumJointReviewProposals : 48;
            if (proposals.Count > maximumProposals || now == default)
                throw new ArgumentException("Invalid learning result.", nameof(proposals));

            var input = batch.Records.Concat(batch.PriorFeedback).ToDictionary(record => record.Id, StringComparer.Ordinal);
            var currentIds = batch.Records.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
            var pending = state.PendingProposals.Where(proposal =>
                IsCurrentLearningProposal(proposal, state.Memories, latest)).ToList();
            var newRules = new List<AcademicLearnedMemory>();
            // Drafts a joint review replaces are retired below; a rule it re-derives from them must not be
            // dropped as their duplicate, or the rule would vanish together with the draft.
            var replacedDrafts = batch.IsStandaloneReviewCorpus && state.StandaloneJointReplay is { } replay
                ? replay.DraftIdsToReplace.ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
            var existingKeys = state.Memories.Where(memory => IsCurrentRelevanceRule(memory, latest))
                .Concat(pending.Where(proposal => !replacedDrafts.Contains(proposal.Id)))
                .Select(ProposalKey).ToHashSet(StringComparer.Ordinal);
            existingKeys.UnionWith(state.RejectedProposalKeys);
            var replacements = new HashSet<string>(StringComparer.Ordinal);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var candidate in proposals)
            {
                var proposal = candidate with { IsJointReviewRule = batch.IsStandaloneReviewCorpus };
                if (!IsCurrentRelevanceRule(proposal, latest) || !ids.Add(proposal.Id) ||
                    !proposal.Citations.Any(citation => currentIds.Contains(citation.RecordId)) ||
                    proposal.Citations.Any(citation => !input.TryGetValue(citation.RecordId, out var record) ||
                        !record.EvidenceText.Contains(citation.Quote, StringComparison.Ordinal)))
                    throw new ArgumentException("Learned memory must cite exact source or user feedback text.", nameof(proposals));
                var records = proposal.Citations.Select(citation => input[citation.RecordId]).DistinctBy(record => record.Id).ToArray();
                var groups = records.SelectMany(record => record.Sources).Select(source => source.GroupId)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                if (!proposal.GroupIds.Order(StringComparer.Ordinal).SequenceEqual(groups, StringComparer.Ordinal))
                    throw new ArgumentException("Learned memory cannot claim an uncited group.", nameof(proposals));
                var entry = proposal with { UpdatedAtUtc = now.ToUniversalTime(),
                    Citations = proposal.Citations.Distinct().ToArray(), GroupIds = groups };
                if (entry.ReplacesId is { } replace)
                {
                    if (!batch.ExistingMemory.Any(memory => memory.Id == replace) || !replacements.Add(replace) ||
                        !HasCurrentReplacementTarget(entry, state.Memories, latest))
                        throw new ArgumentException("Invalid learned memory replacement.", nameof(proposals));
                }
                if (state.Memories.Concat(state.History).Any(memory => memory.Id == entry.Id) ||
                    pending.Any(memory => memory.Id == entry.Id))
                    throw new ArgumentException("Duplicate learned memory identity.", nameof(proposals));
                if (existingKeys.Add(ProposalKey(entry))) newRules.Add(entry);
            }
            var added = newRules.Count;
            var autoApply = state.Settings.AutoApplyLearnedRules;
            if (!autoApply) pending.AddRange(newRules);
            var jointReplay = state.StandaloneJointReplay;
            if (batch.IsStandaloneReviewCorpus && jointReplay is not null)
            {
                var drafts = jointReplay.DraftIdsToReplace.ToHashSet(StringComparer.Ordinal);
                var retired = added > 0 ? pending.RemoveAll(proposal => drafts.Contains(proposal.Id)) : 0;
                jointReplay = jointReplay with
                {
                    CompletedAtUtc = now.ToUniversalTime(), AddedProposalCount = added, RetiredProposalCount = retired
                };
            }
            if (pending.Count > MaximumLearnedEntries)
                throw new InvalidOperationException(LearnedMemoryFullMessage);
            done.UnionWith(batch.Records.Select(record => record.Id));
            var next = state with { Version = state.Version + 1, PendingProposals = pending.ToArray(),
                ProcessedIds = done.ToArray(), LastLearnedAtUtc = now.ToUniversalTime(),
                StandaloneJointReplay = jointReplay,
                Status = added == 0 ? "本次没有形成新的与我无关规则。" :
                    autoApply ? "已自动保存新学到的规则。" : "新规则待确认。" };
            if (autoApply && added > 0)
                next = ActivateLearningRules(next, newRules);
            Persist(_state with { Learning = CompactLearning(next) });
            return true;
        }
    }

    private static AcademicLearningState ActivateLearningRules(AcademicLearningState state,
        IReadOnlyList<AcademicLearnedMemory> additions)
    {
        var replaced = additions.Select(rule => rule.ReplacesId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var confirmed = state.Memories.Where(rule => !replaced.Contains(rule.Id)).Concat(additions).ToArray();
        if (confirmed.Count(rule => rule.Kind == "relevance_rule") > MaximumLearnedEntries)
            throw new InvalidOperationException(ConfirmedLearnedMemoryFullMessage);
        return state with
        {
            Memories = confirmed,
            History = state.History.Concat(state.Memories.Where(rule => replaced.Contains(rule.Id)))
                .TakeLast(MaximumLearningHistory).ToArray()
        };
    }

    private static bool SameLearningSequence(IReadOnlyList<AcademicLearningRecord>? actual, IReadOnlyList<AcademicLearningRecord> expected) =>
        actual is not null && actual.Count == expected.Count && actual.Zip(expected, SameLearningRecord).All(matches => matches);

    private static bool ValidIncrementalLearningBatch(AcademicLearningBatch batch, IReadOnlySet<string> authorized,
        IReadOnlySet<string> done, IReadOnlyDictionary<string, AcademicLearningRecord> latest)
    {
        if (batch.Records.Any(record => done.Contains(record.Id) || !latest.TryGetValue(record.Id, out var stored) ||
                !SameLearningRecord(record, stored) || !IsRelevanceFeedback(record) ||
                record.Sources.Any(source => !authorized.Contains(source.GroupId)))) return false;
        var currentGroups = batch.Records.SelectMany(record => record.Sources).Select(source => source.GroupId)
            .ToHashSet(StringComparer.Ordinal);
        if (batch.PriorFeedback is null || batch.PriorFeedback.Count > MaximumPriorFeedbackRecords + MaximumComparisonRecords ||
            batch.PriorFeedback.Select(record => record.Id).Distinct(StringComparer.Ordinal).Count() != batch.PriorFeedback.Count ||
            batch.PriorFeedback.Any(record => !done.Contains(record.Id) || !latest.TryGetValue(record.Id, out var stored) ||
                !SameLearningRecord(record, stored) ||
                !(IsRelevanceFeedback(record) || record.IsComparison) || !IsSingleGroupFeedback(record) ||
                !currentGroups.Contains(record.Sources[0].GroupId))) return false;
        var priorExclusions = batch.PriorFeedback.Where(IsRelevanceFeedback).ToArray();
        var comparisons = batch.PriorFeedback.Where(record => record.IsComparison).ToArray();
        return priorExclusions.Length <= MaximumPriorFeedbackRecords &&
            priorExclusions.Sum(record => (long)LearningRecordBytes(record)) <= MaximumPriorFeedbackUtf8Bytes &&
            comparisons.Length <= MaximumComparisonRecords &&
            comparisons.Sum(record => (long)LearningRecordBytes(record)) <= MaximumComparisonUtf8Bytes;
    }

    internal bool ResolveLearningProposal(string id, bool approve, IReadOnlySet<string> availableGroups)
    {
        ArgumentNullException.ThrowIfNull(availableGroups);
        lock (_sync)
        {
            var state = _state.Learning ?? new();
            var authorized = LearningGroups(_state);
            if (state.PendingProposals.FirstOrDefault(entry => entry.Id == id) is not { } proposal ||
                !proposal.GroupIds.All(group => authorized.Contains(group) && availableGroups.Contains(group)))
                return false;

            var next = state with { Version = state.Version + 1,
                PendingProposals = state.PendingProposals.Where(entry => entry.Id != id).ToArray() };
            if (approve)
            {
                var latest = LatestIndependentFeedback(state.Records).ToDictionary(record => record.Id, StringComparer.Ordinal);
                if (!IsCurrentLearningProposal(proposal, state.Memories, latest)) return false;
                next = ActivateLearningRules(next, [proposal with { UpdatedAtUtc = DateTimeOffset.UtcNow }]) with
                    { Status = "已确认这条与我无关规则。" };
            }
            else
            {
                next = next with
                {
                    RejectedProposalKeys = state.RejectedProposalKeys.Append(ProposalKey(proposal))
                        .TakeLast(MaximumLearnedEntries).ToArray(),
                    Status = "已拒绝这条提议。"
                };
            }
            Persist(_state with { Learning = CompactLearning(next) });
            return true;
        }
    }

    internal void SaveLearningSettings(AcademicLearningSettings settings)
    {
        if (!ValidLearningSettings(settings)) throw new ArgumentException("Invalid learning settings.", nameof(settings));
        lock (_sync)
        {
            var state = _state.Learning ?? new();
            if (state.Settings == settings) return;
            Persist(_state with { Learning = state with { Settings = settings, SettingsRevision = CurrentSettingsRevision, Version = state.Version + 1, Status = null } });
        }
    }

    internal AcademicLearningSettings SaveLearningAutoApply(bool autoApply)
    {
        lock (_sync)
        {
            var settings = (_state.Learning?.Settings ?? new()) with { AutoApplyLearnedRules = autoApply };
            SaveLearningSettings(settings);
            return settings;
        }
    }

    internal AcademicLearningSettings SaveAdvancedOptions(AcademicAdvancedOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.IsValid) throw new ArgumentException("Invalid advanced options.", nameof(options));
        lock (_sync)
        {
            var state = _state.Learning ?? new();
            var settings = state.Settings with { Advanced = options };
            // Like the intervals, these choices take effect from the next decision; learning is not restarted.
            if (settings != state.Settings) Persist(_state with { Learning = state with { Settings = settings, SettingsRevision = CurrentSettingsRevision } });
            return settings;
        }
    }

    /// <summary>
    /// The saved advanced options, read without the store lock: the window and the chat read them while long store work
    /// may hold that lock. Replaced with every saved state.
    /// </summary>
    internal AcademicAdvancedOptions AdvancedOptions => Volatile.Read(ref _advancedOptions);

    private AcademicAdvancedOptions _advancedOptions = AcademicAdvancedOptions.Default;

    private AcademicAdvancedOptions CurrentAdvancedOptions => _state.Learning?.Settings.Advanced ?? AcademicAdvancedOptions.Default;

    internal AcademicLearningSettings SaveLearningInterval(AcademicLearningInterval interval, int minutes)
    {
        lock (_sync)
        {
            var state = _state.Learning ?? new();
            var settings = state.Settings.WithInterval(interval, minutes);
            if (!ValidLearningSettings(settings)) throw new ArgumentOutOfRangeException(nameof(minutes));
            // Only the next scheduling decision changes. The current learning batch still has the same instructions.
            if (settings != state.Settings) Persist(_state with { Learning = state with { Settings = settings, SettingsRevision = CurrentSettingsRevision } });
            return settings;
        }
    }

    internal void ClearLearnedMemory()
    {
        lock (_sync)
        {
            var state = _state.Learning ?? new();
            // Explicit reset removes all old feedback and derived rules in the same transaction.
            // Successful notice summaries remain available as factual group activity, never queue work.
            var summaries = state.Records.Where(record => record.Kind == "summary").ToArray();
            var items = _state.Items.Select(item => item.StandaloneReview is null ? item : item with { StandaloneReview = null }).ToArray();
            Persist(_state with { Items = items, Feedback = null, Learning = new() { Settings = state.Settings, Version = state.Version + 1,
                Records = summaries, ProcessedIds = summaries.Select(record => record.Id).ToArray(),
                ManualRejectRules = state.ManualRejectRules,
                Status = "已清空旧规则和处理记录，之后从新的处理操作开始学习。" } });
        }
    }

    internal const int MaximumManualRejectRules = 64;
    internal const int MaximumManualRejectRuleLength = 200;

    internal AcademicManualRejectRule AddManualRejectRule(string text, DateTimeOffset now)
    {
        var cleaned = (text ?? string.Empty).Trim();
        if (cleaned.Length == 0 || cleaned.Length > MaximumManualRejectRuleLength || cleaned.Contains('\0'))
            throw new ArgumentException($"手动拒收规则不能为空，且不超过 {MaximumManualRejectRuleLength} 字。", nameof(text));
        if (now == default) throw new ArgumentOutOfRangeException(nameof(now));
        lock (_sync)
        {
            var state = _state.Learning ?? new();
            var existing = state.ManualRejectRules ?? [];
            if (existing.Any(rule => string.Equals(rule.Text.Trim(), cleaned, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("已经存在相同的手动拒收规则。");
            if (existing.Length >= MaximumManualRejectRules)
                throw new InvalidOperationException($"手动拒收规则最多保留 {MaximumManualRejectRules} 条，请先删除旧规则。");
            var added = new AcademicManualRejectRule("mr-" + NewId()[..12], cleaned, now.ToUniversalTime());
            Persist(_state with { Learning = state with { ManualRejectRules = [added, .. existing] } });
            return added;
        }
    }

    internal bool RemoveManualRejectRule(string id)
    {
        if (!ValidIdentifier(id)) return false;
        lock (_sync)
        {
            var state = _state.Learning ?? new();
            var existing = state.ManualRejectRules ?? [];
            var next = existing.Where(rule => rule.Id != id).ToArray();
            if (next.Length == existing.Length) return false;
            Persist(_state with { Learning = state with { ManualRejectRules = next } });
            return true;
        }
    }

    internal IReadOnlyList<AcademicManualRejectRule> ReadManualRejectRules()
    {
        lock (_sync) return (_state.Learning?.ManualRejectRules ?? []).ToArray();
    }

    private void ClearGeneratedLearningForGroupReset()
    {
        var state = _state.Learning ?? new();
        var feedback = state.Records.Where(record => record.Kind == "feedback").ToArray();
        var retained = feedback.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
        Persist(_state with { Learning = state with { Version = state.Version + 1,
            Records = feedback, ProcessedIds = state.ProcessedIds.Where(retained.Contains).ToArray(),
            Memories = state.Memories.Where(memory => IsLearnedRuleKind(memory.Kind)).ToArray(),
            History = state.History.Where(memory => IsLearnedRuleKind(memory.Kind)).ToArray(), Status = null } });
    }

    internal void ForgetLearnedMemory(string id)
    {
        lock (_sync)
        {
            var state = _state.Learning ?? new();
            if (!state.Memories.Any(memory => memory.Id == id)) return;
            Persist(_state with { Learning = RemoveLearningLineage(state, [id], [], removeOrphanEvidence: true) with
                { Status = "已忘记这条内容。" } });
        }
    }

    private static AcademicWorkflowState WithoutLearningFeedback(AcademicWorkflowState state)
    {
        if (state.Learning is not { } learning) return state;
        var deleted = learning.Records.Where(record => record.Kind == "feedback").Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
        var affected = learning.Memories.Concat(learning.History).Concat(learning.PendingProposals)
            .Where(memory => memory.Citations.Any(citation => deleted.Contains(citation.RecordId))).Select(memory => memory.Id);
        return state with { Learning = RemoveLearningLineage(learning, affected, deleted, removeOrphanEvidence: false) with
            { RejectedProposalKeys = [], StandaloneReplay = null, StandaloneJointReplay = null } };
    }

    private static AcademicLearningState RemoveLearningLineage(AcademicLearningState state, IEnumerable<string> seedIds,
        IEnumerable<string> deletedRecordIds, bool removeOrphanEvidence)
    {
        var all = state.Memories.Concat(state.History).Concat(state.PendingProposals).ToArray();
        var removed = seedIds.ToHashSet(StringComparer.Ordinal);
        // A revision may no longer cite its ancestor's feedback directly. Forget the entire revision lineage.
        bool changed;
        do
        {
            changed = false;
            foreach (var memory in all)
            {
                if (memory.ReplacesId is not { } previous) continue;
                if (removed.Contains(memory.Id)) changed |= removed.Add(previous);
                if (removed.Contains(previous)) changed |= removed.Add(memory.Id);
            }
        } while (changed);
        var memories = state.Memories.Where(memory => !removed.Contains(memory.Id)).ToArray();
        var history = state.History.Where(memory => !removed.Contains(memory.Id)).ToArray();
        var pending = state.PendingProposals.Where(memory => !removed.Contains(memory.Id)).ToArray();
        var deleted = deletedRecordIds.ToHashSet(StringComparer.Ordinal);
        if (removeOrphanEvidence)
        {
            var retainedEvidence = memories.Concat(history).Concat(pending).SelectMany(memory => memory.Citations)
                .Select(citation => citation.RecordId).ToHashSet(StringComparer.Ordinal);
            deleted.UnionWith(all.Where(memory => removed.Contains(memory.Id)).SelectMany(memory => memory.Citations)
                .Select(citation => citation.RecordId).Where(id => !retainedEvidence.Contains(id)));
        }
        return CompactLearning(state with { Version = state.Version + 1, Memories = memories, History = history, PendingProposals = pending,
            Records = state.Records.Where(record => !deleted.Contains(record.Id)).ToArray(),
            ProcessedIds = state.ProcessedIds.Where(id => !deleted.Contains(id)).ToArray() });
    }

    internal string? BuildDynamicMemoryPrompt(IReadOnlySet<string> authorizedGroups, IReadOnlyList<AcademicNotice> notices,
        string? userReadingRules = null)
    {
        var present = notices.Select(notice => notice.Source.GroupId).ToHashSet(StringComparer.Ordinal);
        var names = notices.GroupBy(notice => notice.Source.GroupId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Source.GroupName, StringComparer.Ordinal);
        var manualReject = BuildManualRejectRulesPrompt();
        var background = BuildGroupBackgroundPrompt(authorizedGroups, present, currentGroupNames: names,
            matchText: string.Join("\n", notices.Select(notice => notice.Text)));
        var clarifications = BuildClarificationPrompt(authorizedGroups, present);
        var remaining = Math.Min(MaximumDynamicMemoryPromptBytes,
            LocalAi.WorkspaceMemoryPrompt.MaximumDynamicUtf8Bytes - Encoding.UTF8.GetByteCount(manualReject ?? "") -
            Encoding.UTF8.GetByteCount(background ?? "") -
            Encoding.UTF8.GetByteCount(clarifications ?? "") - Encoding.UTF8.GetByteCount(userReadingRules ?? "") - 128);
        var learned = BuildRelevanceRulesPrompt(authorizedGroups, present, remaining);
        var parts = new[] { manualReject, userReadingRules, clarifications, background, learned }.Where(part => !string.IsNullOrWhiteSpace(part)).ToArray();
        return parts.Length == 0 ? null : string.Join("\n", parts);
    }

    private string? BuildManualRejectRulesPrompt()
    {
        AcademicManualRejectRule[] rules;
        lock (_sync) rules = _state.Learning?.ManualRejectRules ?? [];
        if (rules.Length == 0) return null;
        var result = new StringBuilder(
            "【用户手动拒收规则——最高优先，来自用户本人设置】\n" +
            "以下 manual_reject_rule 是用户亲手写下的「不要」，按第 3 节最高优先硬闸处理（rejected_rule_id 填规则 id）；只拒点名类型，绝不外推。\n");
        foreach (var rule in rules)
        {
            result.AppendLine(JsonSerializer.Serialize(new { kind = "manual_reject_rule", id = rule.Id, text = rule.Text }, JsonOptions));
        }
        return result.ToString().TrimEnd();
    }

    internal string? BuildDynamicMemoryPrompt(QueryScope scope, string question, IReadOnlySet<string>? autoUnrelatedIds = null,
        IReadOnlySet<string>? presentGroupIds = null)
    {
        var activeGroups = presentGroupIds is { Count: > 0 }
            ? scope.GroupIds.Intersect(presentGroupIds, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal)
            : scope.GroupIds;
        // One shared allowance (a quarter of a request) instead of fixed 12/32/24 KiB slices, filled in priority order:
        // the user's own answers, then the schedule, then model-generated backgrounds.
        var remaining = LocalAi.WorkspaceMemoryPrompt.MaximumDynamicUtf8Bytes - 512;
        var clarifications = BuildClarificationPrompt(scope.GroupIds, activeGroups, remaining);
        remaining -= Encoding.UTF8.GetByteCount(clarifications ?? "") + 1;
        // "Which classes do I have tomorrow" needs the imported timetable and the organized items.
        var schedule = BuildQuestionSchedulePrompt(scope, DateTimeOffset.UtcNow, remaining, autoUnrelatedIds);
        remaining -= Encoding.UTF8.GetByteCount(schedule ?? "") + 1;
        // The selected groups' generated backgrounds too (the user chose this on 11-15): they explain what a group's
        // "老地方" or "那张表" refers to. They summarize the group's whole history, not only the selected time, and are
        // labeled as model summaries. Learned relevance rules do not become personal advice.
        var background = BuildGroupBackgroundPrompt(scope.GroupIds, activeGroups, Math.Max(0, remaining),
            matchText: question, restrictKnowledgeSources: true);
        var parts = new[] { clarifications, background, schedule }.Where(part => !string.IsNullOrWhiteSpace(part)).ToArray();
        return parts.Length == 0 ? null : string.Join("\n", parts);
    }

    internal IReadOnlyDictionary<string, AcademicLearnedMemory> ReadActiveRelevanceRules(IReadOnlySet<string> availableGroups)
    {
        lock (_sync)
        {
            var state = _state.Learning;
            if (state is null || !state.Settings.UseLearnedMemory)
                return new Dictionary<string, AcademicLearnedMemory>(StringComparer.Ordinal);
            var authorized = LearningGroups(_state);
            authorized.IntersectWith(availableGroups);
            var latest = LatestIndependentFeedback(state.Records).ToDictionary(record => record.Id, StringComparer.Ordinal);
            return state.Memories.Where(entry => IsCurrentRelevanceRule(entry, latest) && entry.GroupIds.All(authorized.Contains))
                .ToDictionary(entry => entry.Id, CopyMemory, StringComparer.Ordinal);
        }
    }

    private string? BuildRelevanceRulesPrompt(IReadOnlySet<string> authorizedGroups, IReadOnlySet<string> present, int maximumBytes)
    {
        maximumBytes = Math.Min(maximumBytes, 24 * 1024);
        lock (_sync)
        {
            var state = _state.Learning ?? new();
            if (!state.Settings.UseLearnedMemory) return null;
            var authorized = LearningGroups(_state);
            authorized.IntersectWith(authorizedGroups);
            authorized.IntersectWith(present);
            var latest = LatestIndependentFeedback(state.Records).ToDictionary(record => record.Id, StringComparer.Ordinal);
            var memory = state.Memories.Where(entry => IsCurrentRelevanceRule(entry, latest) && entry.GroupIds.All(authorized.Contains))
                .OrderByDescending(entry => entry.UpdatedAtUtc);
            var result = new StringBuilder("relevance_rule 是根据用户明确处理过的反馈形成的已启用规则，适用边界见专项细则；规则不改变日期、地点、事实或读取范围。\n");
            var bytes = Encoding.UTF8.GetByteCount(result.ToString());
            var added = false;
            foreach (var entry in memory)
            {
                var groups = entry.GroupIds.Select(AcademicExtractionWire.BackgroundGroupId);
                var line = JsonSerializer.Serialize(new { kind = entry.Kind, id = entry.Id, topic = entry.Topic,
                    summary = entry.Summary, group_ids = groups, updated_at_utc = entry.UpdatedAtUtc }, JsonOptions);
                if (bytes + Encoding.UTF8.GetByteCount(line) + 1 > maximumBytes) continue;
                result.Append(line).Append('\n'); bytes += Encoding.UTF8.GetByteCount(line) + 1; added = true;
            }
            return added ? result.ToString() : null;
        }
    }

    private static AcademicWorkflowState WithLearningSummaries(AcademicWorkflowState state,
        IReadOnlyList<AcademicNotice>? notices, IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> results,
        DateTimeOffset now, bool checkArchiveBudget = true)
    {
        var previousLearning = state.Learning;
        if (notices is null) return state;
        var authorized = LearningGroups(state);
        var records = new List<AcademicLearningRecord>();
        foreach (var notice in notices.Where(notice => results.ContainsKey(notice.Source.MessageId)))
        {
            var originals = new[] { notice }.Concat(notice.Context ?? [])
                .Where(item => authorized.Contains(item.Source.GroupId)).DistinctBy(item => (item.Source.GroupId, item.Source.MessageId)).ToArray();
            if (!authorized.Contains(notice.Source.GroupId) || originals.Length == 0) continue;
            var summaries = JsonSerializer.Serialize(results[notice.Source.MessageId].Select(item => new
            { title = item.DisplayTitle ?? item.Title, item.Change, item.NeedsReview, quote = item.Evidence }), JsonOptions);
            foreach (var original in originals)
                foreach (var (part, partIndex) in SplitLearningText(original.Text).Select((part, index) => (part, index)))
                {
                    if (string.IsNullOrWhiteSpace(part)) continue;
                    var origin = original.Source with { IsCommunity = original.Source.IsCommunity ||
                        !state.GroupIds.Contains(original.Source.GroupId, StringComparer.Ordinal) };
                    var anchor = notice.Source with { IsCommunity = notice.Source.IsCommunity ||
                        !state.GroupIds.Contains(notice.Source.GroupId, StringComparer.Ordinal) };
                    var role = original.Source.MessageId == notice.Source.MessageId && original.Source.GroupId == notice.Source.GroupId
                        ? "通知原文" : "对应上下文";
                    var head = $"本次通知 {notice.Source.MessageId}；{role}；原文分段 {partIndex + 1}\n" +
                        $"原消息 {origin.MessageId} · {origin.GroupName} · {origin.SentAtUtc:O}\n" +
                        part + "\n本次模型总结（派生内容，不可当作事实证据）：\n";
                    // A saved record longer than the reader accepts would stop the whole store from loading. The
                    // original text part stays whole; only the derived summary is shortened when it would not fit.
                    const string shortened = "…（派生总结过长，已截短）";
                    var room = MaximumLearningRecordText - head.Length;
                    var text = head + (summaries.Length <= room ? summaries
                        : summaries[..Math.Max(0, room - shortened.Length)] + shortened);
                    records.Add(new(LearningRecordId("summary", notice.Source, original.Source, part, partIndex),
                        "summary", now.ToUniversalTime(), new[] { origin, anchor }
                            .DistinctBy(source => (source.GroupId, source.MessageId)).ToArray(), text) { EvidenceText = part });
                }
        }
        if (!checkArchiveBudget && records.Count == 0) return state;
        var withRecords = AppendLearningRecords(state, records);
        return checkArchiveBudget ? KeepLearningWithinArchiveBudget(withRecords, previousLearning) : withRecords;
    }

    private static AcademicWorkflowState WithLearningFeedback(AcademicWorkflowState state, AcademicItem item,
        AcademicFeedbackEntry feedback, bool retractedUnrelated, AcademicStandaloneReviewDecision? standaloneDecision = null,
        string? recordId = null)
    {
        var settings = state.Learning?.Settings ?? new();
        if (!retractedUnrelated && (!feedback.MarkedUnrelated || !settings.Enabled && standaloneDecision is null)) return state;
        var originals = item.ContentSources();
        var sources = item.Value.ScheduleEvidence is { } schedule ? originals.Append(schedule.Source) : originals;
        var origins = sources.Distinct().ToArray();
        var action = feedback.MarkedUnrelated ? "移到与我无关" : FeedbackActionLabel(feedback.Action);
        var before = JsonSerializer.Serialize(feedback.Before, JsonOptions);
        var corrected = feedback.After is null ? null : JsonSerializer.Serialize(feedback.After, JsonOptions);
        var text = $"用户操作：{action}\n原事项（已有派生记录，不是新的事实证据）：{before}\n" +
            $"原文依据：{item.Value.Evidence}\n" +
            (corrected is not null ? $"用户修改后的字段：{corrected}\n" : "") +
            (feedback.Reason is { } reason ? $"用户说明：{reason}\n" : "") +
            "此操作仅针对这一事项，不代表用户身份或永久偏好。";
        var evidence = $"用户操作：{action}\n原文依据：{item.Value.Evidence}\n" +
            (corrected is not null ? $"用户修改后的字段：{corrected}\n" : "") +
            (feedback.Reason is { } explanation ? $"用户说明：{explanation}\n" : "");
        return KeepLearningWithinArchiveBudget(
            AppendLearningRecords(state, [new(recordId ?? "f-" + NewId(), "feedback", feedback.AtUtc, origins, text)
                { EvidenceText = evidence, FeedbackItemId = feedback.ItemId, ReviewAction = feedback.Action,
                    MarkedUnrelated = feedback.MarkedUnrelated, StandaloneReviewDecision = standaloneDecision }]), state.Learning);
    }

    private static AcademicWorkflowState WithInAppLearningComparison(AcademicWorkflowState state,
        AcademicItem item, AcademicItemDisposition disposition)
    {
        var originals = item.ContentSources();
        if (state.Learning?.Settings.Enabled == false || item.IsManual || originals.Count == 0 ||
            item.Status is not (AcademicItemStatus.Active or AcademicItemStatus.Review) ||
            string.IsNullOrWhiteSpace(item.Value.Evidence)) return state;
        var sources = item.Value.ScheduleEvidence is { } schedule ? originals.Append(schedule.Source) : originals;
        var origins = sources.Distinct().ToArray();
        var group = origins[0].GroupId;
        if (origins.Any(source => source.GroupId != group) || !LearningGroups(state).Contains(group)) return state;

        var read = disposition == AcademicItemDisposition.Read;
        var evidence = $"用户处理：{(read ? "已读" : "挂起")}\n原文依据：{item.Value.Evidence}";
        var record = new AcademicLearningRecord("f-" + NewId(), "feedback", DateTimeOffset.UtcNow, origins, evidence)
        {
            FeedbackItemId = item.Id,
            InAppComparisonDecision = read ? AcademicStandaloneReviewDecision.Read : AcademicStandaloneReviewDecision.Hold
        };
        var next = AppendLearningRecords(state, [record]);
        if (next.Learning is { } learning && learning.Records.Any(entry => entry.Id == record.Id))
            next = next with { Learning = learning with { Version = learning.Version + 1 } };
        return KeepLearningWithinArchiveBudget(next, state.Learning);
    }

    private static AcademicWorkflowState KeepLearningWithinArchiveBudget(AcademicWorkflowState next, AcademicLearningState? previous)
    {
        // Adding background must never turn a successfully extracted item or user action into a failed save.
        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(next, JsonOptions)) <=
            QqAiAssistant.Platform.Windows.Storage.EncryptedMessageArchive.MaximumAcademicWorkflowBytes - 4096) return next;
        return WithLearningCapacityNotice(next, previous);
    }

    private static AcademicWorkflowState WithLearningCapacityNotice(AcademicWorkflowState state, AcademicLearningState? previous) =>
        state with { Learning = (previous ?? new()) with
            { Status = "记忆空间暂不足，部分新背景未加入学习队列；已生成事项不受影响。" } };

    private static AcademicWorkflowState AppendLearningRecords(AcademicWorkflowState state, IEnumerable<AcademicLearningRecord> additions)
    {
        var learning = CompactLearning(state.Learning ?? new());
        var records = learning.Records.ToList();
        var indexes = records.Select((record, index) => (record.Id, index))
            .ToDictionary(entry => entry.Id, entry => entry.index, StringComparer.Ordinal);
        var processed = learning.ProcessedIds.ToHashSet(StringComparer.Ordinal);
        var bytes = LearningJournalBytes(records);
        var full = false;
        foreach (var record in additions)
        {
            var size = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(record, JsonOptions));
            if (indexes.TryGetValue(record.Id, out var index))
            {
                var previous = records[index];
                if (record.Kind != "summary" || previous.Kind != "summary") continue;
                var updated = record with { RecordedAtUtc = record.RecordedAtUtc > previous.RecordedAtUtc
                    ? record.RecordedAtUtc : previous.RecordedAtUtc };
                var nextBytes = bytes - LearningRecordBytes(previous) + LearningRecordBytes(updated);
                if (nextBytes > MaximumLearningJournalBytes) { full = true; continue; }
                // Summary refreshes update group activity directly and never enter rule learning.
                processed.Add(record.Id);
                records[index] = updated;
                bytes = nextBytes;
                continue;
            }
            if (records.Count == MaximumLearningRecords || bytes + size > MaximumLearningJournalBytes)
            { full = true; continue; }
            indexes.Add(record.Id, records.Count);
            records.Add(record); bytes += size;
            if (record.Kind == "summary" || record.IsComparison) processed.Add(record.Id);
        }
        return state with { Learning = learning with { Records = records.ToArray(), ProcessedIds = processed.ToArray(), Status = full
            ? "待学习记录较多，部分新背景暂未记录；已生成事项不受影响。" : learning.Status } };
    }

    private static AcademicLearningState CompactLearning(AcademicLearningState state)
    {
        var done = state.ProcessedIds.ToHashSet(StringComparer.Ordinal);
        var latest = LatestIndependentFeedback(state.Records).ToDictionary(record => record.Id, StringComparer.Ordinal);
        var pending = state.PendingProposals.Where(proposal => IsCurrentLearningProposal(proposal, state.Memories, latest)).ToArray();
        // Old background queues and superseded clicks are retained only for provenance/recent activity.
        done.UnionWith(state.Records.Where(record => !latest.ContainsKey(record.Id)).Select(record => record.Id));
        var referenced = state.Memories.Concat(state.History).Concat(pending).SelectMany(memory => memory.Citations)
            .Select(citation => citation.RecordId).ToHashSet(StringComparer.Ordinal);
        if (state.StandaloneJointReplay is { CompletedAtUtc: null } replay)
        {
            referenced.UnionWith(replay.RecordIds);
            referenced.UnionWith(replay.ComparisonIds);
        }
        var recent = state.Records.TakeLast(100).Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
        // Frequent summaries must not evict the only original user actions before another feedback
        // arrives. Preserve a bounded latest action per independent item for cross-round comparison.
        var latestByRecency = latest.Values.OrderByDescending(record => record.RecordedAtUtc).ToArray();
        recent.UnionWith(latestByRecency.Where(record => !record.IsComparison)
            .Take(MaximumLearningHistory).Select(record => record.Id));
        recent.UnionWith(latestByRecency.Where(record => record.IsComparison)
            .Take(MaximumComparisonRecords).Select(record => record.Id));
        var records = state.Records.Where(record => !done.Contains(record.Id) || referenced.Contains(record.Id) || recent.Contains(record.Id)).ToArray();
        var retained = records.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
        return state with { Records = records, ProcessedIds = done.Where(retained.Contains).ToArray(), PendingProposals = pending };
    }

    private static string FeedbackSourceSet(AcademicLearningRecord record) => string.Join('|',
        record.Sources.Select(source => source.GroupId + ":" + source.MessageId).Order(StringComparer.Ordinal));

    private static string FeedbackItemKey(AcademicLearningRecord record) => record.FeedbackItemId is { } itemId
        ? "item:" + itemId : "sources:" + FeedbackSourceSet(record);

    private static IEnumerable<AcademicLearningRecord> LatestIndependentFeedback(IEnumerable<AcademicLearningRecord> records) =>
        records.Where(record => IsReviewFeedback(record) || record.IsComparison)
            .GroupBy(record => (Item: FeedbackItemKey(record), Standalone: record.StandaloneReviewDecision is not null))
            .Select(group => group.OrderBy(record => record.RecordedAtUtc).Last());

    private static bool IsReviewFeedback(AcademicLearningRecord record) => record.Kind == "feedback" &&
        record.ReviewAction is AcademicFeedbackAction.Accepted or AcademicFeedbackAction.Ignored or AcademicFeedbackAction.Edited &&
        record.FeedbackItemId is { } itemId && ValidIdentifier(itemId);

    private static bool IsLearnedRuleKind(string? kind) => kind is "review_rule" or "relevance_rule";

    private static bool IsCurrentLearningProposal(AcademicLearnedMemory proposal, IReadOnlyList<AcademicLearnedMemory> confirmed,
        IReadOnlyDictionary<string, AcademicLearningRecord> latest) =>
        IsCurrentRelevanceRule(proposal, latest) && HasCurrentReplacementTarget(proposal, confirmed, latest);

    private static bool HasCurrentReplacementTarget(AcademicLearnedMemory proposal, IReadOnlyList<AcademicLearnedMemory> confirmed,
        IReadOnlyDictionary<string, AcademicLearningRecord> latest) => proposal.ReplacesId is not { } replace ||
        confirmed.Any(memory => memory.Id == replace && memory.Kind == proposal.Kind &&
            memory.GroupIds.SequenceEqual(proposal.GroupIds, StringComparer.Ordinal) && IsCurrentRelevanceRule(memory, latest));

    private static string ProposalKey(AcademicLearnedMemory proposal) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        proposal.GroupIds[0] + "\n" + Normalize(proposal.Topic) + "\n" + Normalize(proposal.Summary))));

    private static bool IsCurrentRelevanceRule(AcademicLearnedMemory? memory,
        IReadOnlyDictionary<string, AcademicLearningRecord> latest)
    {
        if (memory is not { Kind: "relevance_rule", GroupIds.Length: 1 } || !ValidLearnedMemory(memory) ||
            memory.Citations.Any(citation => !latest.TryGetValue(citation.RecordId, out var record) ||
                !record.EvidenceText.Contains(citation.Quote, StringComparison.Ordinal))) return false;
        var records = memory.Citations.Select(citation => latest[citation.RecordId]).DistinctBy(record => record.Id).ToArray();
        if (!records.All(IsRelevanceFeedback) || !records.All(record =>
                record.Sources.All(source => source.GroupId == memory.GroupIds[0]))) return false;
        if (memory.IsJointReviewRule)
            return records.All(record => record.StandaloneReviewDecision == AcademicStandaloneReviewDecision.Ignore);
        return records.Select(record => record.Sources[0].MessageId).Distinct(StringComparer.Ordinal).Count() >= 2 &&
            records.Select(FeedbackItemKey).Distinct(StringComparer.Ordinal).Count() >= 2 &&
            records.Select(FeedbackSourceSet).Distinct(StringComparer.Ordinal).Count() >= 2;
    }

    private static int LearningRecordBytes(AcademicLearningRecord record) =>
        Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(record, JsonOptions));

    private static bool SameLearningRecord(AcademicLearningRecord actual, AcademicLearningRecord expected) =>
        actual.Id == expected.Id && actual.Kind == expected.Kind && actual.RecordedAtUtc == expected.RecordedAtUtc &&
        actual.Text == expected.Text && actual.EvidenceText == expected.EvidenceText && actual.FeedbackItemId == expected.FeedbackItemId &&
        actual.ReviewAction == expected.ReviewAction && actual.MarkedUnrelated == expected.MarkedUnrelated &&
        actual.StandaloneReviewDecision == expected.StandaloneReviewDecision &&
        actual.InAppComparisonDecision == expected.InAppComparisonDecision &&
        actual.Sources.SequenceEqual(expected.Sources);

    private static IEnumerable<string> SplitLearningText(string text)
    {
        for (var start = 0; start < text.Length;)
        {
            var length = Math.Min(MaximumLearningRecordCharacters, text.Length - start);
            if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1])) length--;
            yield return text.Substring(start, length);
            start += length;
        }
    }

    private static string LearningRecordId(string kind, AcademicSource anchor, AcademicSource source, string text, int partIndex) =>
        "r-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            kind + "\n" + anchor.GroupId + "\n" + anchor.MessageId + "\n" + source.GroupId + "\n" + source.MessageId + "\n" +
            partIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n" + text)));

    private static HashSet<string> LearningGroups(AcademicWorkflowState state) =>
        state.GroupIds.Concat(state.CommunityGroupIds).ToHashSet(StringComparer.Ordinal);
    private static bool IsRelevanceFeedback(AcademicLearningRecord record) =>
        IsReviewFeedback(record) && record.MarkedUnrelated && record.ReviewAction == AcademicFeedbackAction.Ignored;

    private static bool IsSingleGroupFeedback(AcademicLearningRecord record) =>
        record.Sources.Length > 0 && record.Sources.All(source => source.GroupId == record.Sources[0].GroupId);
    private static int LearningJournalBytes(IEnumerable<AcademicLearningRecord> records) =>
        records.Sum(record => Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(record, JsonOptions)));
    private static AcademicLearningRecord CopyLearningRecord(AcademicLearningRecord record) => record with { Sources = record.Sources.ToArray() };
    private static AcademicLearnedMemory CopyMemory(AcademicLearnedMemory memory) => memory with
    { Citations = memory.Citations.ToArray(), GroupIds = memory.GroupIds.ToArray() };
    private static bool ValidLearningSettings(AcademicLearningSettings? settings) => settings is not null &&
        AiRequestPolicy.IsModelId(settings.ModelId) && ValidLearningEffort(settings.ReasoningEffort) &&
        AiRequestPolicy.IsModelId(settings.SummaryModelId) && ValidLearningEffort(settings.SummaryReasoningEffort) &&
        settings.OfficialSummaryDelayMinutes is >= 0 and <= 1440 &&
        Array.IndexOf(AcademicLearningSettings.OfficialCooldownMinuteChoices, settings.OfficialGroupQuietWindowMinutes) >= 0 &&
        Array.IndexOf(AcademicLearningSettings.OfficialQuietSettleSecondChoices, settings.OfficialQuietSettleSeconds) >= 0 &&
        Array.IndexOf(AcademicLearningSettings.OfficialMaxSpanMinuteChoices, settings.OfficialGroupMaxAgeMinutes) >= 0 &&
        settings.OfficialGroupMaxAgeMinutes >= settings.OfficialGroupQuietWindowMinutes &&
        settings.CommunitySummaryIntervalMinutes is >= 15 and <= 1440 && settings.LearningIntervalMinutes is >= 0 and <= 1440 &&
        settings.Advanced is { IsValid: true };
    private static bool ValidLearningEffort(string? effort) => effort is "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" or "ultra";
    private static bool LearningText(string? value, int limit) => !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Contains('\0');
    private static bool ValidLearnedMemory(AcademicLearnedMemory? memory) => memory is not null &&
        ValidIdentifier(memory.Id) && LearningText(memory.Topic, IsLearnedRuleKind(memory.Kind) ? 40 : 160) &&
        LearningText(memory.Summary, IsLearnedRuleKind(memory.Kind) ? 100 : 2400) &&
        (!memory.IsJointReviewRule || memory.Kind == "relevance_rule") &&
        (IsLearnedRuleKind(memory.Kind) || memory.Kind is "context" or "tentative" or "preference") && memory.UpdatedAtUtc != default &&
        memory.GroupIds is { Length: > 0 and <= MaximumAuthorizedGroups } && memory.GroupIds.All(ValidGroupId) &&
        memory.Citations is { Length: > 0 and <= 12 } && memory.Citations.All(citation => citation is not null &&
            ValidIdentifier(citation.RecordId) && LearningText(citation.Quote, 1200)) &&
        (memory.ReplacesId is null || ValidIdentifier(memory.ReplacesId));
    private static bool ValidLearning(AcademicLearningState? state) => state is null ||
        state.Version >= 0 && ValidLearningSettings(state.Settings) &&
        state.Records is { Length: <= MaximumLearningRecords } && state.Records.All(record => record is not null &&
            ValidIdentifier(record.Id) && record.Kind is "summary" or "feedback" && record.RecordedAtUtc != default &&
            (record.FeedbackItemId is null || record.Kind == "feedback" && ValidIdentifier(record.FeedbackItemId)) &&
            (record.ReviewAction is null || IsReviewFeedback(record)) &&
            (!record.MarkedUnrelated || IsReviewFeedback(record) && record.ReviewAction == AcademicFeedbackAction.Ignored) &&
            LearningText(record.Text, MaximumLearningRecordText) && LearningText(record.EvidenceText, MaximumLearningRecordText) &&
            record.Sources is { Length: > 0 and <= MaximumSourcesPerItem + 1 } && record.Sources.All(source =>
                source is not null && ValidIdentifier(source.MessageId) && ValidGroupId(source.GroupId) && source.SentAtUtc != default) &&
            (record.StandaloneReviewDecision is null || record.StandaloneReviewDecision == AcademicStandaloneReviewDecision.Ignore &&
                IsRelevanceFeedback(record) || record.IsStandaloneComparison && record.FeedbackItemId is not null && IsSingleGroupFeedback(record)) &&
            (record.InAppComparisonDecision is null || record.StandaloneReviewDecision is null && record.IsComparison &&
                record.FeedbackItemId is not null && IsSingleGroupFeedback(record))) &&
        LearningJournalBytes(state.Records) <= MaximumLearningJournalBytes &&
        state.Records.Select(record => record.Id).Distinct(StringComparer.Ordinal).Count() == state.Records.Length &&
        state.ProcessedIds is not null && state.ProcessedIds.All(id => state.Records.Any(record => record.Id == id)) &&
        state.Memories is { Length: <= MaximumLearnedEntries * 3 } && state.Memories.All(ValidLearnedMemory) &&
        state.Memories.Count(memory => memory.Kind == "relevance_rule") <= MaximumLearnedEntries &&
        state.Memories.Count(memory => memory.Kind == "review_rule") <= MaximumLearnedEntries &&
        state.Memories.Count(memory => !IsLearnedRuleKind(memory.Kind)) <= MaximumLearnedEntries &&
        state.History is { Length: <= MaximumLearningHistory } && state.History.All(ValidLearnedMemory) &&
        state.PendingProposals is { Length: <= MaximumLearnedEntries } &&
        state.PendingProposals.All(entry => entry is { Kind: "relevance_rule", GroupIds.Length: 1 } && ValidLearnedMemory(entry)) &&
        state.PendingProposals.Select(entry => entry.Id).Distinct(StringComparer.Ordinal).Count() == state.PendingProposals.Length &&
        state.RejectedProposalKeys is { Length: <= MaximumLearnedEntries } && state.RejectedProposalKeys.All(key =>
            key is { Length: 64 } && key.All(character => char.IsAsciiHexDigitUpper(character))) &&
        ValidStandaloneReplay(state.StandaloneReplay, joint: false) && ValidStandaloneReplay(state.StandaloneJointReplay, joint: true) &&
        ValidManualRejectRules(state.ManualRejectRules);

    private static bool ValidManualRejectRules(AcademicManualRejectRule[]? rules) => rules is null ||
        rules.Length <= MaximumManualRejectRules &&
        rules.All(rule => rule is not null && ValidIdentifier(rule.Id) && LearningText(rule.Text, MaximumManualRejectRuleLength) &&
            rule.CreatedAtUtc != default) &&
        rules.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() == rules.Length;

    private static bool ValidStandaloneReplay(AcademicStandaloneReplay? replay, bool joint) => replay is null ||
        replay.Context is { Length: 64 } && !replay.Context.AsSpan().ContainsAnyExcept("0123456789abcdef") &&
        replay.RequestedAtUtc != default && (replay.CompletedAtUtc is null || joint && replay.CompletedAtUtc != default(DateTimeOffset)) &&
        (joint ? replay.JointPromptVersion is >= 0 and <= CurrentStandaloneJointPromptVersion : replay.JointPromptVersion == 0) &&
        replay.RecordIds is { Length: > 0 and <= MaximumLearningRecords } && replay.RecordIds.All(ValidIdentifier) &&
        replay.ComparisonIds is { Length: <= MaximumJointReviewRecords } && replay.ComparisonIds.All(ValidIdentifier) &&
        (joint ? replay.RecordIds.Length + replay.ComparisonIds.Length <= MaximumJointReviewRecords : replay.ComparisonIds.Length == 0) &&
        replay.DraftIdsToReplace is { Length: <= MaximumLearnedEntries } && replay.DraftIdsToReplace.All(ValidIdentifier) &&
        replay.DraftIdsToReplace.Distinct(StringComparer.Ordinal).Count() == replay.DraftIdsToReplace.Length &&
        (joint && replay.JointPromptVersion >= 3 || replay.DraftIdsToReplace.Length == 0) &&
        replay.AddedProposalCount is >= 0 and <= MaximumJointReviewProposals &&
        replay.RetiredProposalCount >= 0 && replay.RetiredProposalCount <= replay.DraftIdsToReplace.Length &&
        (replay.CompletedAtUtc is not null || replay.AddedProposalCount == 0 && replay.RetiredProposalCount == 0) &&
        replay.RecordIds.Concat(replay.ComparisonIds).Distinct(StringComparer.Ordinal).Count() == replay.RecordIds.Length + replay.ComparisonIds.Length;

    /// <summary>
    /// 1: the default waits of the quiet window became 10 and 20 minutes.
    /// 2: shared official buffer cadence with cooldown, quiet-settle seconds, and max span >= cooldown.
    /// </summary>
    private const int CurrentSettingsRevision = 2;

    /// <summary>Settings saved before the current cadence model are migrated and unknown values fall back to defaults.</summary>
    private static AcademicLearningState? WithCurrentSettingsDefaults(AcademicLearningState? learning)
    {
        if (learning is null) return null;
        var settings = learning.Settings ?? new AcademicLearningSettings();
        if (learning.SettingsRevision < 1)
            settings = settings.WithCurrentDefaultWaits();
        settings = settings.NormalizeOfficialCadence();
        if (learning.SettingsRevision >= CurrentSettingsRevision && ReferenceEquals(settings, learning.Settings))
            return learning;
        return learning with
        {
            Settings = settings,
            SettingsRevision = Math.Max(learning.SettingsRevision, CurrentSettingsRevision)
        };
    }

    private sealed record AcademicLearningState
    {
        public long Version { get; init; }
        public AcademicLearningSettings Settings { get; init; } = new();
        /// <summary>Which defaults the settings were last brought up to; 0 for a state saved before revisions.</summary>
        public int SettingsRevision { get; init; }
        public AcademicLearningRecord[] Records { get; init; } = [];
        public string[] ProcessedIds { get; init; } = [];
        public AcademicLearnedMemory[] Memories { get; init; } = [];
        public AcademicLearnedMemory[] History { get; init; } = [];
        public AcademicLearnedMemory[] PendingProposals { get; init; } = [];
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public AcademicManualRejectRule[]? ManualRejectRules { get; init; }
        public string[] RejectedProposalKeys { get; init; } = [];
        public AcademicStandaloneReplay? StandaloneReplay { get; init; }
        public AcademicStandaloneReplay? StandaloneJointReplay { get; init; }
        public string? Status { get; init; }
        public DateTimeOffset? LastLearnedAtUtc { get; init; }
    }
}
