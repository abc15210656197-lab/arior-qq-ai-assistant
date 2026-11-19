namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed record AcademicProfileCourse(string Name, string? Section = null, string? Teacher = null);

public sealed record AcademicProfile(string? DisplayName, string? University, string? College, string? Cohort,
    string? ClassName, IReadOnlyList<AcademicProfileCourse> Courses, string? MajorOrTrack = null, string? Gender = null,
    IReadOnlyList<string>? AudienceMemberships = null, bool IsCourseListComplete = false,
    IReadOnlyList<string>? ExcludedAudiences = null);

public sealed record AcademicProfileSuggestion(string Field, string Value, string Source, AcademicSource? Message = null,
    AcademicProfileCourse? Course = null);

public sealed record AcademicProfileDiscovery(AcademicProfile Profile, IReadOnlyList<AcademicProfileSuggestion> Suggestions);
