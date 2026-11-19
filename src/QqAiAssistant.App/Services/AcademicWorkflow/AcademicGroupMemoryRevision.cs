using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>User-confirmed replacement text, kept independently of generated summaries and their original citations.</summary>
public sealed record AcademicGroupMemoryRevision(string GroupId, string Text, string Version, DateTimeOffset UpdatedAtUtc)
{
    // An incorporated answer's id and saved version stay attached to this revision so
    // editing or removing its sentence does not bring the old wording back on reload.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, DateTimeOffset>? IncludedAnswers { get; init; }
}

/// <summary>A stable projection of a saved answer; the clarification remains its sole persisted source.</summary>
public sealed record AcademicGroupMemoryEntry(string Id, string GroupId, string QuestionId, string Question,
    string Answer, DateTimeOffset UpdatedAtUtc)
{
    public string? SubjectLabel { get; init; }
    public string Text => Question + "\n" + Answer;
}
