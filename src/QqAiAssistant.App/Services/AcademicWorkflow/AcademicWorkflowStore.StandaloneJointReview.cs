namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private const int MaximumJointReviewRecords = 512;
    private const int CurrentStandaloneJointPromptVersion = 3;
    private const int StandaloneJointPromptVersionBeforeConsolidation = 2;
    internal const int MaximumJointReviewProposals = 128;

    internal AcademicStandaloneRelearnResult? QueueStandaloneJointLearning(IReadOnlySet<string> visibleGroups,
        string expectedContext)
    {
        lock (_sync)
        {
            var authorized = LearningGroups(_state);
            authorized.IntersectWith(visibleGroups);
            if (StandaloneReviewContext(authorized) != expectedContext) return null;
            if (!CanSendToCurrentRecipient)
                throw new AcademicStandaloneRelearnException("workflow_unavailable", "请先恢复当前账号的学业后台读取和授权。");
            var state = _state.Learning ?? new();
            // A paused sequential learning pass does not wake before the joint request is committed.
            var settings = state.Settings with { Enabled = true };
            if (!AcademicStandaloneReview.IsRelearnPreset(settings))
                throw new AcademicStandaloneRelearnException("learning_model_mismatch", "请先将学习模型保存为 Astra，思考强度设为 xhigh。");

            var latest = LatestIndependentFeedback(state.Records).ToDictionary(record => record.Id, StringComparer.Ordinal);
            var corpus = CaptureStandaloneJointCorpus(authorized, latest.Values);
            if (corpus.Exclusions.Length + corpus.Comparisons.Length > MaximumJointReviewRecords)
                throw new AcademicStandaloneRelearnException("joint_review_too_large", "审阅记录超出单次整批学习的上限，已保留原记录。");
            var records = corpus.Exclusions.Select(record => record.Id).ToArray();
            var comparisons = corpus.Comparisons.Select(record => record.Id).ToArray();
            if (records.Length == 0)
                return new(0, 0, 0, false, null) { ComparisonCount = comparisons.Length };

            var previous = state.StandaloneJointReplay;
            var matchesCohort = previous is not null && previous.Context == expectedContext &&
                previous.RecordIds.SequenceEqual(records, StringComparer.Ordinal) &&
                previous.ComparisonIds.SequenceEqual(comparisons, StringComparer.Ordinal);
            var sameCorpus = matchesCohort && previous!.JointPromptVersion == CurrentStandaloneJointPromptVersion;
            if (sameCorpus && previous!.CompletedAtUtc is { } completed)
                return new(records.Length, 0, 0, true, previous.RequestedAtUtc)
                    { ComparisonCount = comparisons.Length, CompletedAtUtc = completed };
            if (sameCorpus && state.Settings.Enabled)
                return new(records.Length, 0, records.Length, true, previous!.RequestedAtUtc)
                    { ComparisonCount = comparisons.Length };

            var requested = sameCorpus ? previous!.RequestedAtUtc : DateTimeOffset.UtcNow;
            var replay = new AcademicStandaloneReplay(expectedContext, records, requested)
            {
                ComparisonIds = comparisons, JointPromptVersion = CurrentStandaloneJointPromptVersion,
                DraftIdsToReplace = sameCorpus ? previous!.DraftIdsToReplace :
                    matchesCohort ? DraftIdsFromPreviousJointPass(state, previous!) : []
            };
            Persist(_state with { Learning = state with
            {
                Settings = settings, Version = state.Version + 1, StandaloneJointReplay = replay, Status = "已排队整批学习独立审阅反馈。"
            } });
            return new(records.Length, 0, records.Length, false, requested) { ComparisonCount = comparisons.Length };
        }
    }

    private string StandaloneReviewContext(IReadOnlySet<string> authorized) =>
        AcademicStandaloneReview.Context(_accountId, _state.AuthorizationVersion, _state.CommunityAuthorizationVersion, authorized);

    private static string[] DraftIdsFromPreviousJointPass(AcademicLearningState state, AcademicStandaloneReplay previous)
    {
        if (previous is not { JointPromptVersion: StandaloneJointPromptVersionBeforeConsolidation, CompletedAtUtc: { } completed })
            return [];
        var reviewed = previous.RecordIds.ToHashSet(StringComparer.Ordinal);
        return state.PendingProposals.Where(proposal => proposal.IsJointReviewRule && proposal.UpdatedAtUtc == completed &&
                proposal.Citations.All(citation => reviewed.Contains(citation.RecordId)))
            .Select(proposal => proposal.Id).Order(StringComparer.Ordinal).ToArray();
    }

    private bool HasCurrentStandaloneJointReplay(AcademicLearningState state, IReadOnlySet<string> authorized) =>
        state.StandaloneJointReplay is { CompletedAtUtc: null, JointPromptVersion: CurrentStandaloneJointPromptVersion } replay &&
        AcademicStandaloneReview.IsRelearnPreset(state.Settings) && replay.Context == StandaloneReviewContext(authorized);

    private AcademicLearningBatch CaptureStandaloneJointBatch(AcademicLearningState state, IReadOnlySet<string> authorized,
        IReadOnlyDictionary<string, AcademicLearningRecord> latest)
    {
        var replay = state.StandaloneJointReplay!;
        var corpus = CaptureStandaloneJointCorpus(authorized, latest.Values);
        if (!replay.RecordIds.SequenceEqual(corpus.Exclusions.Select(record => record.Id), StringComparer.Ordinal) ||
            !replay.ComparisonIds.SequenceEqual(corpus.Comparisons.Select(record => record.Id), StringComparer.Ordinal))
            throw new AcademicStandaloneRelearnException("joint_review_changed", "独立审阅标签已变化，请重新发起整批学习。");
        var groups = corpus.Exclusions.Select(record => record.Sources[0].GroupId).ToHashSet(StringComparer.Ordinal);
        var draftsToReplace = replay.DraftIdsToReplace.ToHashSet(StringComparer.Ordinal);
        return new(state.Version, _state.AuthorizationVersion, _state.CommunityAuthorizationVersion, state.Settings,
            corpus.Exclusions.Select(CopyLearningRecord).ToArray(),
            state.Memories.Where(rule => rule.GroupIds.All(groups.Contains) && IsCurrentRelevanceRule(rule, latest))
                .Select(CopyMemory).ToArray())
        {
            AccountKey = _accountId, IsStandaloneReviewCorpus = true,
            ExistingPendingProposals = state.PendingProposals.Where(rule => !draftsToReplace.Contains(rule.Id) && rule.GroupIds.All(groups.Contains) &&
                IsCurrentLearningProposal(rule, state.Memories, latest)).Select(CopyMemory).ToArray(),
            PriorFeedback = corpus.Comparisons.Select(CopyLearningRecord).ToArray()
        };
    }

    private (AcademicLearningRecord[] Exclusions, AcademicLearningRecord[] Comparisons) CaptureStandaloneJointCorpus(
        IReadOnlySet<string> authorized, IEnumerable<AcademicLearningRecord> latest)
    {
        var recorded = latest.Where(record => record.StandaloneReviewDecision is not null && record.FeedbackItemId is not null)
            .ToDictionary(record => record.FeedbackItemId!, StringComparer.Ordinal);
        var exclusions = new List<AcademicLearningRecord>();
        var comparisons = new List<AcademicLearningRecord>();
        foreach (var item in _state.Items)
        {
            if (item.StandaloneReview is not { } label || !AcademicStandaloneReview.IsReviewable(item, authorized) ||
                label.Revision != AcademicStandaloneReview.Revision(item)) continue;
            var prior = recorded.GetValueOrDefault(item.Id);
            if (prior is not null && (prior.RecordedAtUtc != label.RecordedAtUtc || prior.StandaloneReviewDecision != label.Decision ||
                    !prior.Sources.All(source => authorized.Contains(source.GroupId)))) prior = null;
            if (label.Decision == AcademicStandaloneReviewDecision.Ignore)
            {
                if (label.LearningEvidence && prior is not null && IsRelevanceFeedback(prior) && IsSingleGroupFeedback(prior))
                    exclusions.Add(prior);
            }
            else
            {
                comparisons.Add(prior is { IsStandaloneComparison: true } ? prior : StandaloneJointComparison(item, label));
            }
        }
        return (Order(exclusions), Order(comparisons));

        static AcademicLearningRecord[] Order(List<AcademicLearningRecord> records) =>
            records.OrderBy(record => record.RecordedAtUtc).ThenBy(record => record.Id, StringComparer.Ordinal).ToArray();
    }

    private static AcademicLearningRecord StandaloneJointComparison(AcademicItem item, AcademicStandaloneReviewLabel label)
    {
        var sources = item.Value.ScheduleEvidence is { } schedule ? item.Sources.Append(schedule.Source) : item.Sources;
        var action = label.Decision == AcademicStandaloneReviewDecision.Read ? "已读" : "挂起";
        var evidence = $"用户审阅标签：{action}\n原文依据：{item.Value.Evidence}" +
            (label.Reason is null ? "" : $"\n用户说明：{label.Reason}");
        return new(AcademicStandaloneReview.ComparisonId(item, label), "feedback", label.RecordedAtUtc,
            sources.Distinct().ToArray(), evidence)
        {
            EvidenceText = evidence, FeedbackItemId = item.Id, StandaloneReviewDecision = label.Decision
        };
    }
}
