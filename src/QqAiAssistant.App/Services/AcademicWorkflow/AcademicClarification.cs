namespace QqAiAssistant.App.Services.AcademicWorkflow;

public enum AcademicClarificationStatus { Pending, Answered, Dismissed, Resolved = 3 }

internal sealed record AcademicClarificationResolution(string QuestionId, string Reason, AcademicSource Source, string Quote)
{
    internal bool ReopensDeferredQuestion { get; init; }
}

public sealed record AcademicClarificationReminder(AcademicSource Source, string Reason, string Quote);

public sealed record AcademicClarificationProposal(string Topic, string SubjectKey, string SubjectLabel,
    string Question, string Reason, AcademicSource Source, string Quote)
{
    public string[] Options { get; init; } = [];
}

public sealed record AcademicClarificationQuestion(string Id, string Topic, string SubjectKey, string SubjectLabel,
    string Question, string Reason, AcademicSource Source, string Quote, AcademicClarificationStatus Status,
    string? Answer, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc)
{
    public string[] Options { get; init; } = [];
    public string? ActivityItemId { get; init; }
    public AcademicClarificationReminder[] Reminders { get; init; } = [];
}

internal static class AcademicClarificationOptions
{
    internal const int MaximumOptionCharacters = 60;

    // A bad optional choice list falls back to a free-text question. It must not discard
    // a grounded question, an existing answer, or the surrounding schedule extraction.
    internal static string[] Normalize(IReadOnlyList<string>? options)
    {
        if (options is not { Count: >= 2 and <= 4 }) return [];
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var option in options)
        {
            if (string.IsNullOrWhiteSpace(option)) return [];
            var text = option.Trim();
            if (text.Length > MaximumOptionCharacters || text.Any(char.IsControl)) return [];
            try
            {
                if (!seen.Add(text.Normalize(System.Text.NormalizationForm.FormKC))) return [];
            }
            catch (ArgumentException) { return []; }
            result.Add(text);
        }
        return result.ToArray();
    }
}
