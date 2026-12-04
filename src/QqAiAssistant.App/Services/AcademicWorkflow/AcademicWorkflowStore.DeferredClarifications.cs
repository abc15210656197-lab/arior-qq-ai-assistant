using System.IO;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private string SourceClarificationId(AcademicClarificationProposal proposal) =>
        ClarificationId(proposal.Source.GroupId, proposal.Topic,
            JsonSerializer.Serialize(new[] { proposal.Source.MessageId, proposal.SubjectKey }));

    private static bool SameClarificationText(string first, string second) =>
        string.Equals(first.Normalize(NormalizationForm.FormKC), second.Normalize(NormalizationForm.FormKC),
            StringComparison.OrdinalIgnoreCase);

    private static bool SameClarificationSubject(AcademicClarificationQuestion question, AcademicClarificationProposal proposal) =>
        SameClarificationText(question.Topic, proposal.Topic) &&
        (SameClarificationText(question.SubjectKey, proposal.SubjectKey) || SameClarificationText(question.Question, proposal.Question));

    private bool MatchesClarification(AcademicClarificationQuestion question, AcademicClarificationProposal proposal,
        string? activityItemId, IReadOnlySet<string> allowedGroups, AcademicItem[] items)
    {
        if (!allowedGroups.Contains(question.Source.GroupId) || !SameClarificationSubject(question, proposal)) return false;
        if (SameClarificationSource(question.Source, proposal.Source))
            return SameClarificationText(question.SubjectKey, proposal.SubjectKey);
        var previousActivity = ClarificationActivityItemId(question, allowedGroups, items);
        if (activityItemId is not null || previousActivity is not null) return activityItemId == previousActivity;
        // Without a saved activity, preserve an existing same-group draft. A processed answer or deferral
        // belongs to its source, so an unrelated later occurrence can still have its own question.
        return question.Source.GroupId == proposal.Source.GroupId && question.Status == AcademicClarificationStatus.Pending &&
            question.Reminders.Length == 0;
    }

    internal static AcademicClarificationQuestion VisibleClarification(AcademicClarificationQuestion question,
        IReadOnlySet<string> visibleGroups)
    {
        var visible = question.Reminders.Where(reminder => visibleGroups.Contains(reminder.Source.GroupId)).ToArray();
        var hiddenPending = question.Status == AcademicClarificationStatus.Pending && question.Reminders.Length > 0 &&
            !visibleGroups.Contains(question.Reminders[^1].Source.GroupId);
        return question with { Reminders = visible, Status = hiddenPending ? AcademicClarificationStatus.Dismissed : question.Status };
    }

    private bool ReopenDeferredClarification(AcademicClarificationQuestion[] questions,
        AcademicClarificationResolution decision, IReadOnlySet<string> allowedGroups, DateTimeOffset now, AcademicItem[] items)
    {
        var index = Array.FindIndex(questions, question => question.Id == decision.QuestionId);
        if (index < 0) return false;
        var original = questions[index];
        if (original.Status != AcademicClarificationStatus.Dismissed || !allowedGroups.Contains(original.Source.GroupId) ||
            now < original.UpdatedAtUtc || decision.Source.SentAtUtc <= original.UpdatedAtUtc ||
            original.Reminders.Any(reminder => SameClarificationSource(reminder.Source, decision.Source))) return false;
        try
        {
            var quote = ClarificationField(decision.Quote, 1200, multiline: true);
            var reason = ClarificationField(decision.Reason, 160);
            if (SameClarificationText(quote, original.Quote) || original.Reminders.Any(reminder => SameClarificationText(quote, reminder.Quote)) ||
                !HasClarificationQuote(new(original.Topic, original.SubjectKey, original.SubjectLabel, original.Question,
                    reason, decision.Source, quote))) return false;
            var currentActivity = ClarificationActivityItemId(decision.Source, allowedGroups, quote, items);
            var originalActivity = ClarificationActivityItemId(original, allowedGroups, items);
            if (currentActivity != originalActivity || currentActivity is null && original.Source.GroupId != decision.Source.GroupId) return false;
            questions[index] = original with
            {
                Status = AcademicClarificationStatus.Pending,
                UpdatedAtUtc = now.ToUniversalTime(),
                Reminders = [.. original.Reminders, new(decision.Source, reason, quote)]
            };
            if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(questions, JsonOptions)) <=
                EncryptedMessageArchive.MaximumAcademicClarificationBytes) return true;
            questions[index] = original;
        }
        catch (ArgumentException) { }
        catch (InvalidDataException) { }
        return false;
    }

    private static void ValidateClarificationReminders(AcademicClarificationQuestion question)
    {
        if (question.Reminders is null) throw new InvalidDataException("问题的新提醒记录无效。");
        foreach (var reminder in question.Reminders)
        {
            if (reminder?.Source is null) throw new InvalidDataException("问题的新提醒缺少来源。");
            ValidateSource(reminder.Source);
            _ = ClarificationField(reminder.Reason, 160);
            _ = ClarificationField(reminder.Quote, 1200, multiline: true);
        }
    }
}
