using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial record AcademicRevision
{
    /// <summary>The earlier archive source whose complete content was verified to match this message.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AcademicSource? ExactDuplicateOf { get; init; }

    [JsonIgnore]
    internal bool IsDuplicateMatchRestricted { get; init; }

    internal bool IsExactDuplicate => ExactDuplicateOf is not null || IsDuplicateMatchRestricted;
}

public sealed partial record AcademicItem
{
    internal IReadOnlyList<AcademicSource> ContentSources()
    {
        var duplicateIds = (PreviousValues ?? []).Where(revision => revision.IsExactDuplicate && revision.FollowUp is not null)
            .Select(revision => (revision.FollowUp!.Current.Source.GroupId, revision.FollowUp.Current.Source.MessageId,
                revision.FollowUp.Current.Source.SentAtUtc)).ToHashSet();
        return duplicateIds.Count == 0 ? Sources : Sources.Where(source =>
            !duplicateIds.Contains((source.GroupId, source.MessageId, source.SentAtUtc))).ToArray();
    }
}

internal sealed record AcademicExactDuplicateCatalog(AcademicItem[] CapturedItems, AcademicItem[] EligibleItems,
    IReadOnlySet<string> OfficialGroups, IReadOnlySet<string> CommunityGroups, DateTimeOffset AuthorizedFromUtc,
    long OfficialAuthorization, long CommunityAuthorization)
{
    internal bool Allows(AcademicSource source) => source.SentAtUtc >= AuthorizedFromUtc &&
        (source.IsCommunity ? CommunityGroups : OfficialGroups).Contains(source.GroupId);
}

internal sealed record AcademicExactDuplicateMatch(AcademicNotice Notice, string ItemId, AcademicSource EarlierSource,
    string SourceQuote);
