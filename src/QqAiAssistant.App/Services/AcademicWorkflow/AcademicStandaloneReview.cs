using System.Security.Cryptography;
using System.Text.Json;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal enum AcademicStandaloneReviewDecision { Read, Hold, Ignore }

internal sealed record AcademicStandaloneReviewLabel(string Revision, AcademicStandaloneReviewDecision Decision,
    string? Reason, DateTimeOffset RecordedAtUtc, bool LearningEvidence);

internal sealed record AcademicStandaloneReviewSnapshot(string Context, IReadOnlyList<AcademicItem> Items, bool LearningEnabled);

internal sealed record AcademicStandaloneReplay(string Context, string[] RecordIds, DateTimeOffset RequestedAtUtc)
{
    public string[] ComparisonIds { get; init; } = [];
    public DateTimeOffset? CompletedAtUtc { get; init; }
    public int JointPromptVersion { get; init; }
    public string[] DraftIdsToReplace { get; init; } = [];
    public int AddedProposalCount { get; init; }
    public int RetiredProposalCount { get; init; }
}

internal sealed record AcademicStandaloneRelearnResult(int EligibleCount, int RequeuedCount, int PendingCount,
    bool AlreadyRequested, DateTimeOffset? RequestedAtUtc)
{
    public int ComparisonCount { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }
}

internal sealed class AcademicStandaloneRelearnException(string code, string message) : InvalidOperationException(message)
{
    internal string Code { get; } = code;
}

internal static class AcademicStandaloneReview
{
    internal const string RelearnModel = "gpt-6-astra";
    internal const string RelearnEffort = "xhigh";

    internal static bool IsRelearnPreset(AcademicLearningSettings settings) =>
        settings.Enabled && settings.ModelId == RelearnModel && settings.ReasoningEffort == RelearnEffort;

    internal static string Context(string accountKey, long officialVersion, long communityVersion,
        IReadOnlySet<string> authorizedGroups) => Hash(new
        {
            purpose = "arior-standalone-review-v1",
            accountKey,
            officialVersion,
            communityVersion,
            groups = authorizedGroups.Order(StringComparer.Ordinal).ToArray()
        });

    internal static string Revision(AcademicItem item) => Hash(new
    {
        item.Id,
        item.Value,
        item.Status,
        item.Disposition,
        item.MarkedUnrelated,
        item.Sources
    });

    internal static bool IsReviewable(AcademicItem item, IReadOnlySet<string> authorizedGroups) =>
        item.GetDisposition() == AcademicItemDisposition.Read && !item.RemovedFromUnrelated && !item.IsManual &&
        item.Status is not (AcademicItemStatus.Preview or AcademicItemStatus.Cancelled) && item.Timetable is null &&
        item.Sources.Count > 0 && item.Sources.All(source => authorizedGroups.Contains(source.GroupId)) &&
        (item.Value.ScheduleEvidence is null || authorizedGroups.Contains(item.Value.ScheduleEvidence.Source.GroupId));

    internal static AcademicStandaloneReviewLabel? CurrentLabel(AcademicItem item, string revision) =>
        item.StandaloneReview is { } label && label.Revision == revision ? label : null;

    internal static string ComparisonId(AcademicItem item, AcademicStandaloneReviewLabel label) =>
        "j-" + Hash(new { item.Id, label.Revision, label.RecordedAtUtc, label.Decision });

    private static string Hash<T>(T data) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));
}
