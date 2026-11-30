using System.Collections.Immutable;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private sealed record AssignmentPartMerge(string MessageId, int PartIndex, int ParentIndex);

    private static HashSet<int> AssignmentPartsToReview(IReadOnlyList<AcademicCandidate> candidates) =>
        candidates.Select((candidate, index) => (candidate, index))
            .Where(row => IsAssignmentPart(row.candidate))
            .GroupBy(row => row.candidate.LayeredText!.Headline!, StringComparer.Ordinal)
            .Where(group => group.Skip(1).Any())
            .SelectMany(group => group.Select(row => row.index))
            .ToHashSet();

    private static bool IsAssignmentPart(AcademicCandidate candidate) => candidate is
    {
        Kind: AcademicItemKind.Task, Change: AcademicChange.Create, NeedsReview: false, AwaitsScheduleReview: false,
        Date: null, Time: null, EndTime: null, UndatedTime: null, DateOptions: null, UnrepresentableRange: null,
        ScheduleEvidence: null, ScheduleWording: null, Registration: null, ScheduleProposals: null,
        TargetItemId: null, SameSavedItemId: null, ModelUnrelated: null, LearnedRelevance: null,
        SourceOnly: false, EvidenceUnverified: false, LayeredText.Headline: not null
    };

    private static IReadOnlyList<AcademicCandidate> ApplyAssignmentPartReviews(IReadOnlyList<AcademicCandidate> candidates,
        AcademicNotice notice, IEnumerable<AssignmentPartMerge> merges)
    {
        var updated = candidates.ToArray();
        var removed = new HashSet<int>();
        foreach (var group in merges.GroupBy(merge => merge.ParentIndex))
        {
            var indices = group.Select(merge => merge.PartIndex).Append(group.Key).Distinct().Order().ToArray();
            var parts = indices.Select(index => candidates[index]).ToArray();
            if (TryMergeAssignmentParts(parts, notice) is not { } combined) continue;
            updated[group.Key] = combined;
            removed.UnionWith(indices.Where(index => index != group.Key));
        }

        var visible = updated.Where((_, index) => !removed.Contains(index)).ToArray();
        foreach (var index in AssignmentPartsToReview(visible))
        {
            var candidate = visible[index];
            // When the review keeps the actions separate, use each action's title in place of the common heading.
            visible[index] = candidate with
            {
                DisplayTitle = candidate.DisplayTitle == candidate.LayeredText!.Headline ? null : candidate.DisplayTitle,
                LayeredText = candidate.LayeredText with { Headline = null }
            };
        }
        return visible;
    }

    private static AcademicCandidate? TryMergeAssignmentParts(AcademicCandidate[] parts, AcademicNotice notice)
    {
        var first = parts[0];
        var shape = AssignmentPartFields(first);
        if (parts.Any(part => !IsAssignmentPart(part) || part.LayeredText!.Headline != first.LayeredText!.Headline ||
            AssignmentPartFields(part) != shape || part.LayeredTextEvidence is { } citation && citation.Source != notice.Source))
            return null;

        var courses = parts.Select(part => part.GroupCourse).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (courses.Length > 1) return null;
        var start = notice.Text.Length;
        var end = 0;
        foreach (var part in parts)
        {
            var offset = notice.Text.IndexOf(part.Evidence, StringComparison.Ordinal);
            if (offset < 0) return null;
            start = Math.Min(start, offset);
            end = Math.Max(end, offset + part.Evidence.Length);
        }

        var evidence = notice.Text[start..end];
        var details = JoinAssignmentText(parts.Select(part => part.Details ?? part.Evidence));
        var original = JoinAssignmentText(parts.Select(part => part.OriginalDetails));
        var dates = parts.SelectMany(part => part.LayeredText!.KeyDates).Distinct().ToImmutableArray();
        if (!IsText(evidence, 2400, multiline: true) || details.Length > 1600 || original.Length > 2400 ||
            dates.Length > MaximumDateOptions) return null;

        var points = parts.SelectMany(part => part.LayeredText!.KeyPoints.IsEmpty
                ? [part.DisplayTitle ?? part.Title] : part.LayeredText.KeyPoints)
            .Distinct(StringComparer.Ordinal).ToImmutableArray();
        return first with
        {
            Evidence = evidence,
            DisplayTitle = first.LayeredText!.Headline,
            Details = details,
            OriginalDetails = original.Length == 0 ? null : original,
            LayeredText = new(first.LayeredText.Headline, points, dates),
            LayeredTextEvidence = new(notice.Source, evidence),
            GroupCourse = courses.SingleOrDefault()
        };
    }

    private static string JoinAssignmentText(IEnumerable<string?> parts) =>
        string.Join(Environment.NewLine, parts.Where(part => !string.IsNullOrWhiteSpace(part)).Distinct(StringComparer.Ordinal));

    private static AcademicCandidate AssignmentPartFields(AcademicCandidate candidate) =>
        candidate with
        {
            Title = "", Evidence = "", DisplayTitle = null, Details = null, OriginalDetails = null, GroupCourse = null,
            DateRole = candidate.DateRole == AcademicDateRole.Unspecified ? null : candidate.DateRole,
            LayeredText = null, LayeredTextEvidence = null, ExtractionClaim = null
        };
}
