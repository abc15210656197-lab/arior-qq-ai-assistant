using System.Text;
using System.Text.Json;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    internal static bool SameClarificationSource(AcademicSource first, AcademicSource second) =>
        first.GroupId == second.GroupId && first.MessageId == second.MessageId && first.SentAtUtc == second.SentAtUtc;

    // A single post can describe several independent activities. An old question with only a source
    // is transferable to another post only if that source identifies exactly one saved item.
    private string? ClarificationActivityItemId(AcademicSource source, IReadOnlySet<string> authorizedGroups, string? quote = null, AcademicItem[]? items = null)
    {
        if (!authorizedGroups.Contains(source.GroupId)) return null;
        var matching = (items ?? _state.Items).Where(item => item.Sources.Any(origin => SameClarificationSource(origin, source)))
            .ToArray();
        if (matching.Length > 1 && !string.IsNullOrWhiteSpace(quote))
            matching = matching.Where(item => CandidateScheduleEvidence(item.Value)
                .Any(evidence => SameClarificationSource(evidence.Source, source) && Overlaps(evidence.Quote, quote)) ||
                item.Sources.FirstOrDefault() is { } primary && SameClarificationSource(primary, source) &&
                !item.Value.EvidenceUnverified && Overlaps(item.Value.Evidence, quote)).Take(2).ToArray();
        return matching is [var only] && IsSavedComparisonItem(only, authorizedGroups) ? only.Id : null;

        static bool Overlaps(string evidence, string words) => !string.IsNullOrWhiteSpace(evidence) &&
            (evidence.Contains(words, StringComparison.Ordinal) || words.Contains(evidence, StringComparison.Ordinal));
    }

    private string? ClarificationActivityItemId(AcademicClarificationQuestion question, IReadOnlySet<string> authorizedGroups,
        AcademicItem[]? items = null)
    {
        if (!authorizedGroups.Contains(question.Source.GroupId)) return null;
        if (question.ActivityItemId is not { } id) return ClarificationActivityItemId(question.Source, authorizedGroups, question.Quote, items);
        return (items ?? _state.Items).Any(item => item.Id == id && IsSavedComparisonItem(item, authorizedGroups)) ? id : null;
    }

    internal string? BuildActivityClarificationContext(AcademicNotice notice, IReadOnlySet<string> authorizedGroups,
        IReadOnlyList<AcademicCandidate>? confirmedCandidates = null, int maximumBytes = 16 * 1024,
        IReadOnlyList<AcademicClarificationQuestion>? savedQuestions = null)
    {
        ArgumentNullException.ThrowIfNull(notice);
        ArgumentNullException.ThrowIfNull(authorizedGroups);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient || maximumBytes == 0) return null;
            var allowed = LearningGroups(_state);
            allowed.IntersectWith(authorizedGroups);
            if (!allowed.Contains(notice.Source.GroupId)) return null;
            var questions = (savedQuestions ?? ReadClarifications(allowed)).Where(question =>
                allowed.Contains(question.Source.GroupId) &&
                question.Status is AcademicClarificationStatus.Answered or AcademicClarificationStatus.Dismissed).ToArray();
            if (questions.Length == 0) return null;

            var activityId = ClarificationActivityItemId(notice.Source, allowed);
            if (confirmedCandidates is not null)
            {
                var matchedId = AcademicActivityClarificationRead.MatchedActivity(confirmedCandidates);
                if (matchedId is null || !(notice.SavedItemsForComparison.Any(item => item.ItemId == matchedId) ||
                    notice.ExistingItems?.Any(item => item.Id == matchedId) == true) ||
                    !_state.Items.Any(item => item.Id == matchedId && IsSavedComparisonItem(item, allowed))) return null;
                activityId = matchedId;
            }

            const string heading = "本条消息关联的个人澄清只适用于下列问题所指的这一次活动和对象。不确定的答复保留为不确定；换期、换对象要重新判断。\n";
            var bytes = Encoding.UTF8.GetByteCount(heading);
            var result = new StringBuilder(heading);
            var includedDeferInstructions = false;
            foreach (var question in questions.OrderByDescending(question => question.UpdatedAtUtc))
            {
                var onOriginal = confirmedCandidates is null && SameClarificationSource(question.Source, notice.Source);
                if (!onOriginal &&
                    (activityId is null || ClarificationActivityItemId(question, allowed) != activityId)) continue;
                var deferred = question.Status == AcademicClarificationStatus.Dismissed;
                var line = deferred
                    ? (includedDeferInstructions ? "" : DeferredClarificationInstructions + "\n") + ClarificationRegistryLine(question, allowed)
                    : JsonSerializer.Serialize(new
                    {
                        subject = MemoryDisplayText.Clean(question.SubjectLabel),
                        question = MemoryDisplayText.Clean(question.Question),
                        source_sent_at = question.Source.SentAtUtc, source_quote = question.Quote,
                        user_confirmed_answer = MemoryDisplayText.Clean(question.Answer!), confirmed_at = question.UpdatedAtUtc
                    }, JsonOptions) + "\n";
                var cost = Encoding.UTF8.GetByteCount(line);
                if (bytes + cost > maximumBytes) continue;
                result.Append(line);
                bytes += cost;
                includedDeferInstructions |= deferred;
            }
            return result.Length == heading.Length ? null : result.ToString();
        }
    }
}
