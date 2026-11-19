namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed record AcademicGroupRecentUpdate(string Text, AcademicSource Source, string Quote, bool NeedsReview);

public sealed record AcademicGroupRecentContext(string GroupId, string Overview,
    AcademicGroupRecentUpdate[] RecentUpdates, DateTimeOffset UpdatedAtUtc);
