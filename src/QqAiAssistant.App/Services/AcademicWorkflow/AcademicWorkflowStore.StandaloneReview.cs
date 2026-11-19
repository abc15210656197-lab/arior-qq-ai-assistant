namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    internal AcademicStandaloneReviewSnapshot ReadStandaloneReview(IReadOnlySet<string> visibleGroups)
    {
        lock (_sync)
        {
            var authorized = LearningGroups(_state);
            authorized.IntersectWith(visibleGroups);
            var context = AcademicStandaloneReview.Context(_accountId, _state.AuthorizationVersion, _state.CommunityAuthorizationVersion, authorized);
            var items = _state.Items.Where(item => AcademicStandaloneReview.IsReviewable(item, authorized))
                .OrderByDescending(item => item.Sources.Max(source => source.SentAtUtc)).ThenBy(item => item.Id, StringComparer.Ordinal)
                .Select(CopyItem).ToArray();
            return new(context, items, _state.Learning?.Settings.Enabled ?? true);
        }
    }

    internal AcademicStandaloneReviewLabel? RecordStandaloneReviewChoice(IReadOnlySet<string> visibleGroups,
        string expectedContext, string itemId, string revision, AcademicStandaloneReviewDecision decision, string? reason)
    {
        if (!ValidIdentifier(itemId) || !Enum.IsDefined(decision))
            throw new ArgumentException("无效的审阅事项或选择。");
        var explanation = CleanFeedbackText(reason, MaximumFeedbackReasonLength);
        lock (_sync)
        {
            var authorized = LearningGroups(_state);
            authorized.IntersectWith(visibleGroups);
            if (expectedContext != AcademicStandaloneReview.Context(_accountId, _state.AuthorizationVersion,
                    _state.CommunityAuthorizationVersion, authorized)) return null;
            var index = Array.FindIndex(_state.Items, item => item.Id == itemId && AcademicStandaloneReview.IsReviewable(item, authorized));
            if (index < 0) return null;
            var item = _state.Items[index];
            if (revision != AcademicStandaloneReview.Revision(item)) return null;
            var previous = item.StandaloneReview;
            if (previous is not null && previous.Revision == revision && previous.Decision == decision && previous.Reason == explanation)
                return previous;

            var now = DateTimeOffset.UtcNow;
            var sources = item.Value.ScheduleEvidence is { } schedule ? item.Sources.Append(schedule.Source) : item.Sources;
            var origins = sources.Distinct().ToArray();
            var recordId = "f-" + NewId();
            var next = _state;
            var singleGroup = origins.All(source => source.GroupId == origins[0].GroupId);
            if (singleGroup && decision == AcademicStandaloneReviewDecision.Ignore)
            {
                var feedback = new AcademicFeedbackEntry(item.Id, AcademicFeedbackAction.Ignored, now,
                    origins.Select(source => new AcademicFeedbackOrigin(source.GroupId, source.SentAtUtc)).Distinct().ToArray(),
                    AcademicFeedbackValue.Capture(item.Value), null, explanation) { MarkedUnrelated = true };
                next = WithLearningFeedback(next, item, feedback, retractedUnrelated: false,
                    standaloneDecision: decision, recordId: recordId);
            }
            else if (singleGroup)
            {
                var action = decision == AcademicStandaloneReviewDecision.Read ? "已读" : "挂起";
                var evidence = $"用户审阅标签：{action}\n原文依据：{item.Value.Evidence}" +
                    (explanation is null ? "" : $"\n用户说明：{explanation}");
                var record = new AcademicLearningRecord(recordId, "feedback", now, origins, evidence)
                {
                    EvidenceText = evidence, FeedbackItemId = item.Id, StandaloneReviewDecision = decision
                };
                next = KeepLearningWithinArchiveBudget(AppendLearningRecords(next, [record]), _state.Learning);
            }

            var captured = next.Learning?.Records.Any(record => record.Id == recordId) == true;
            if (captured && next.Learning is { } learning)
                next = next with { Learning = learning with { Version = learning.Version + 1 } };
            var label = new AcademicStandaloneReviewLabel(revision, decision, explanation, now, captured);
            var items = _state.Items.ToArray();
            items[index] = item with { StandaloneReview = label };
            Persist(next with { Items = items });
            return label;
        }
    }

    internal AcademicStandaloneRelearnResult? RequeueStandaloneReviewLearning(IReadOnlySet<string> visibleGroups,
        string expectedContext)
    {
        lock (_sync)
        {
            var authorized = LearningGroups(_state);
            authorized.IntersectWith(visibleGroups);
            var context = AcademicStandaloneReview.Context(_accountId, _state.AuthorizationVersion, _state.CommunityAuthorizationVersion, authorized);
            if (context != expectedContext) return null;
            if (!CanSendToCurrentRecipient)
                throw new AcademicStandaloneRelearnException("workflow_unavailable", "请先恢复当前账号的学业后台读取和授权。");
            var learning = _state.Learning ?? new();
            if (!learning.Settings.Enabled)
                throw new AcademicStandaloneRelearnException("learning_disabled", "请先打开事项规则的自动学习。");
            if (!AcademicStandaloneReview.IsRelearnPreset(learning.Settings))
                throw new AcademicStandaloneRelearnException("learning_model_mismatch", "请先将学习模型保存为 Astra，思考强度设为 xhigh。");

            var labels = _state.Items.Where(item => item.StandaloneReview is
                    { Decision: AcademicStandaloneReviewDecision.Ignore, LearningEvidence: true } label &&
                AcademicStandaloneReview.IsReviewable(item, authorized) && label.Revision == AcademicStandaloneReview.Revision(item))
                .ToDictionary(item => item.Id, item => item.StandaloneReview!.RecordedAtUtc, StringComparer.Ordinal);
            var latest = LatestIndependentFeedback(learning.Records).Where(record =>
                record.StandaloneReviewDecision == AcademicStandaloneReviewDecision.Ignore && IsRelevanceFeedback(record) &&
                IsSingleGroupFeedback(record) && authorized.Contains(record.Sources[0].GroupId)).ToArray();
            var ids = latest.Where(record => record.FeedbackItemId is { } id && labels.TryGetValue(id, out var reviewedAt) &&
                    reviewedAt == record.RecordedAtUtc).Select(record => record.Id).Order(StringComparer.Ordinal).ToArray();
            if (ids.Length == 0) return new(0, 0, 0, false, null);

            var done = learning.ProcessedIds.ToHashSet(StringComparer.Ordinal);
            if (learning.StandaloneReplay is { } previous)
            {
                var inFlight = latest.Where(record => !done.Contains(record.Id)).Select(record => record.Id)
                    .ToHashSet(StringComparer.Ordinal);
                if (previous.Context == context && previous.RecordIds.SequenceEqual(ids, StringComparer.Ordinal))
                    return new(ids.Length, 0, ids.Count(inFlight.Contains), true, previous.RequestedAtUtc);
                if (previous.RecordIds.Any(inFlight.Contains))
                    throw new AcademicStandaloneRelearnException("learning_replay_in_progress", "上一轮独立审阅学习仍在进行。");
            }

            var since = DateTimeOffset.UtcNow;
            var requeued = ids.Count(done.Contains);
            done.ExceptWith(ids);
            Persist(_state with { Learning = learning with
            {
                Version = learning.Version + 1, ProcessedIds = done.ToArray(), StandaloneReplay = new(context, ids, since)
            } });
            return new(ids.Length, requeued, ids.Length, false, since);
        }
    }

    private static bool ValidStandaloneReview(AcademicStandaloneReviewLabel? label) => label is null ||
        Enum.IsDefined(label.Decision) && label.Revision is { Length: 64 } &&
        !label.Revision.AsSpan().ContainsAnyExcept("0123456789abcdef") && label.RecordedAtUtc != default &&
        (label.Reason is null || label.Reason.Length <= MaximumFeedbackReasonLength && !label.Reason.Any(char.IsControl));
}
