using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed record AcademicGroupBackgroundCitation(string MessageId, string Quote, DateTimeOffset SentAtUtc);

public sealed record AcademicGroupBackground(string GroupId, string GroupName, string Summary,
    string[] Questions, AcademicGroupBackgroundCitation[] Citations, long ArchivedMessageCount,
    long ReadMessageCount, DateTimeOffset? EarliestAtUtc, DateTimeOffset? LatestAtUtc,
    DateTimeOffset UpdatedAtUtc, bool IsComplete)
{
    public string? ModelId { get; init; }
    public string? ReasoningEffort { get; init; }
    public string? RunId { get; init; }
    public DateTimeOffset? CoverageStartUtc { get; init; }
    public DateTimeOffset? CoverageEndUtc { get; init; }
    public string? CompletedSnapshotId { get; init; }
    public long? LastUpdateNewMessages { get; init; }
    public int LastUpdateContextMessages { get; init; }
    public bool IsFullArchiveComplete => IsComplete && CoverageStartUtc is null;
}

public sealed record AcademicGroupBackgroundBatch(string Summary, string[] Questions,
    AcademicGroupBackgroundCitation[] Citations, long ReadMessageCount)
{
    public IReadOnlyList<AcademicClarificationProposal> Clarifications { get; init; } = [];
}

internal sealed record AcademicGroupBackgroundActivity(int TotalGroups, string ModelId, string ReasoningEffort, long Started)
{
    internal string? TriggerReason { get; init; }
    internal IReadOnlyList<AcademicGroupBackgroundWork> ActiveGroups { get; init; } = [];
    internal IReadOnlySet<string> TargetGroupIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    internal IReadOnlySet<string> CompletedGroupIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    internal IReadOnlySet<string> FailedGroupIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    internal IReadOnlySet<string> UnchangedGroupIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    internal int CompletedGroups { get; init; }
    internal long? Finished { get; init; }
    internal int Requests { get; init; }
    internal int UsageReportedRequests { get; init; }
    internal AiTokenUsage? Usage { get; init; }
}

internal sealed record AcademicGroupBackgroundWork(string GroupId, string Name, string Stage,
    string? RequestDescription = null, long? RequestStarted = null);

internal sealed record AcademicGroupBackgroundFailure(string RunId, string Reason);

internal sealed record AcademicGroupBackgroundOutcome(string GroupId, AcademicGroupBackgroundProgress? Progress,
    AcademicGroupBackgroundFailure? Failure);
