using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial record AcademicRevision
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupplementReviewed { get; init; }
}

internal sealed record AcademicSupplementBatch(DateTimeOffset AppliedAtUtc, AcademicRevision[] Revisions)
{
    internal bool IsPending => AppliedAtUtc > AcademicItem.UpdateTrackingStartUtc &&
        Revisions.Any(revision => !revision.SupplementReviewed);

    internal static IEnumerable<AcademicSupplementBatch> ForItem(AcademicItem item)
    {
        if (item.IsUpdateHistoryRestricted || item.PreviousValues is not { Count: >= 2 } history) yield break;
        foreach (var batch in history.Where(revision => !revision.IsExactDuplicate).GroupBy(revision => revision.ChangedAtUtc))
        {
            var revisions = batch.ToArray();
            if (revisions.Length < 2 || !revisions.All(IsSupplement)) continue;

            var sources = revisions.Select(revision => revision.FollowUp!.Current.Source).ToArray();
            if (sources.Select(source => (source.GroupId, source.MessageId)).Distinct().Count() != revisions.Length ||
                sources.Select(source => source.GroupId).Distinct(StringComparer.Ordinal).Count() != 1) continue;
            yield return new(batch.Key, revisions.OrderBy(revision => revision.FollowUp!.Current.Source.SentAtUtc).ToArray());
        }
    }

    internal static AcademicItem Acknowledge(AcademicItem item, IEnumerable<AcademicSupplementBatch> batches)
    {
        var reviewed = batches.SelectMany(batch => batch.Revisions).Where(revision => !revision.SupplementReviewed).ToHashSet();
        return reviewed.Count == 0 ? item : item with
        {
            PreviousValues = item.PreviousValues!.Select(revision =>
                reviewed.Contains(revision) ? revision with { SupplementReviewed = true } : revision).ToArray()
        };
    }

    internal static string? Describe(AcademicRevision revision)
    {
        var text = string.IsNullOrWhiteSpace(revision.ChangeDescription) ? revision.FollowUp?.Summary : revision.ChangeDescription;
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static bool IsSupplement(AcademicRevision revision)
    {
        if (revision.FollowUp is not { RegistrationSessionId: null } followUp || revision.ResultValue is not { } result ||
            // Some older community records used publication time here, without recording the actual commit.
            followUp.Current.Source.IsCommunity && followUp.Current.Source.SentAtUtc == revision.ChangedAtUtc ||
            Describe(revision) is null) return false;

        var previous = revision.Value;
        return previous.Kind == result.Kind && previous.Kind is AcademicItemKind.Task or AcademicItemKind.Notice &&
            previous.Change == AcademicChange.Create && result.Change == previous.Change &&
            previous.Registration is null && result.Registration is null && previous.NeedsReview == result.NeedsReview &&
            previous.Title == result.Title && previous.DisplayTitle == result.DisplayTitle &&
            previous.Date == result.Date && previous.Time == result.Time && previous.EndTime == result.EndTime &&
            previous.UndatedTime == result.UndatedTime && previous.ScheduleWording == result.ScheduleWording &&
            previous.DateRole == result.DateRole && previous.Location == result.Location &&
            previous.UnrepresentableRange == result.UnrepresentableRange &&
            (previous.DateOptions ?? []).SequenceEqual(result.DateOptions ?? []) &&
            (previous.ScheduleProposals ?? []).SequenceEqual(result.ScheduleProposals ?? []);
    }
}

public sealed partial class AcademicWorkflowStore
{
    internal void AcknowledgeSupplementBatch(string itemId, DateTimeOffset batchTime, IReadOnlySet<string> visibleGroups)
    {
        lock (_sync)
        {
            var (items, index) = FindDispositionItem(itemId);
            var item = items[index];
            if (item.GetDisposition() != AcademicItemDisposition.Read ||
                AcademicSupplementBatch.ForItem(item).FirstOrDefault(batch => batch.AppliedAtUtc == batchTime && batch.IsPending) is not { } batch)
                return;
            if (ProjectAuthorizedItem(item, visibleGroups) is not { IsUpdateHistoryRestricted: false } visible ||
                !AcademicSupplementBatch.ForItem(visible).Any(candidate => candidate.AppliedAtUtc == batchTime &&
                    candidate.Revisions.Length == batch.Revisions.Length))
                throw new InvalidOperationException("这批补充的来源已变化，请刷新后再操作。");

            items[index] = AcademicSupplementBatch.Acknowledge(item, [batch]);
            Persist(_state with { Items = items });
        }
    }
}
