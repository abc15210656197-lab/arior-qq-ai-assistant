using System.IO;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    // A teacher may publish the assignment and its supporting material as separate messages.
    // Their OCR fragments are independent evidence, so neither the extracted titles nor the quotes
    // have to be identical. Only consider one unambiguous pair in a short publication burst.
    private bool MergeAdjacentAssignments(List<AcademicItem> items, IReadOnlySet<string> groups,
        IReadOnlyDictionary<string, DateTimeOffset>? received = null)
    {
        var candidates = items.Where(item => item.Sources is [var source] &&
                groups.Contains(source.GroupId) && IsAssignmentMessage(item))
            .OrderBy(item => item.Sources[0].SentAtUtc).ToArray();
        var matches = new Dictionary<string, AcademicItem?>(StringComparer.Ordinal);
        for (var i = 0; i < candidates.Length; i++)
        {
            var first = candidates[i];
            var source = first.Sources[0];
            for (var j = i + 1; j < candidates.Length; j++)
            {
                var second = candidates[j];
                var next = second.Sources[0];
                if (next.SentAtUtc - source.SentAtUtc > TimeSpan.FromSeconds(30)) break;
                if (next.GroupId != source.GroupId || next.PublisherKey != source.PublisherKey ||
                    next.MessageId == source.MessageId || next.SentAtUtc == source.SentAtUtc ||
                    (first.Status == AcademicItemStatus.Preview) != (second.Status == AcademicItemStatus.Preview) ||
                    !SameAssignment(first.Value, second.Value)) continue;
                if (!matches.TryAdd(first.Id, second)) matches[first.Id] = null;
                if (!matches.TryAdd(second.Id, first)) matches[second.Id] = null;
            }
        }
        if (matches.Count == 0) return false;
        IReadOnlySet<string> kept;
        try { kept = ReadProfileKeptItemIds(); }
        catch (InvalidDataException) { return false; }
        var protectedIds = kept.Concat((_state.Feedback ?? []).Select(entry => entry.ItemId))
            .Concat(items.Select(item => item.TargetItemId).OfType<string>()).ToHashSet(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var first in candidates)
        {
            if (matches.GetValueOrDefault(first.Id) is not { } second ||
                matches[second.Id]?.Id != first.Id || first.Sources[0].SentAtUtc >= second.Sources[0].SentAtUtc ||
                received is not null && !received.ContainsKey(first.Sources[0].MessageId) &&
                    !received.ContainsKey(second.Sources[0].MessageId) ||
                protectedIds.Contains(first.Id) || protectedIds.Contains(second.Id) ||
                first.PreviousValues is { Count: > 0 } || first.UserConfirmedScheduleSource is not null ||
                first.ReviewedScheduleProposalIds is { IsDefaultOrEmpty: false } ||
                second.PreviousValues is { Count: > 0 } && (second.UserConfirmedScheduleSource != second.Sources[0] ||
                    second.PreviousValues is not [{ FollowUp: null }])) continue;

            // Keep a previously confirmed identity (and every decision on it), otherwise prefer
            // the existing card over a new batch id. Both original quotations remain addressable.
            var keepLater = second.UserConfirmedScheduleSource is not null ||
                received is not null && !received.ContainsKey(second.Sources[0].MessageId);
            var owner = keepLater ? second : first;
            items[items.IndexOf(owner)] = CombineAssignment(first, second, owner.Id);
            removed.Add(keepLater ? first.Id : second.Id);
        }
        return items.RemoveAll(item => removed.Contains(item.Id)) != 0;
    }

    private static bool IsAssignmentMessage(AcademicItem item) => item is
    {
        Status: AcademicItemStatus.Active or AcademicItemStatus.Review or AcademicItemStatus.Preview,
        IsCompleted: false, IsManual: false, IsAdopted: false, Disposition: null, CalendarPlacement: null,
        TargetItemId: null, Timetable: null, Participation: null, StandaloneReview: null, UserSetPrimaryTime: not true,
        MarkedUnrelated: false, RemovedFromUnrelated: false, RelatedDeclinedRegistrationId: null,
        Sources: [{ IsCommunity: false, PublisherKey: not null }],
        Value: { Kind: AcademicItemKind.Task, Change: AcademicChange.Create, Registration: null, Details.Length: >= 24,
            LayeredText: { Headline: not null, KeyDates.IsDefaultOrEmpty: true },
            LayeredTextEvidence: not null, EvidenceUnverified: false,
            LearnedRelevance: null, ModelUnrelated: null, DateOptions: null, UnrepresentableRange: null,
            ScheduleWording: null, UndatedTime: null, HasUnresolvedScheduleChange: false }
    } && item.Value.LayeredTextEvidence.Source == item.Sources[0] &&
        CandidateScheduleEvidence(item.Value).All(evidence => evidence.Source.GroupId == item.Sources[0].GroupId);

    private static bool SameAssignment(AcademicCandidate first, AcademicCandidate second)
    {
        if (first.NeedsReview || first.ScheduleProposals is { IsDefaultOrEmpty: false } ||
            Normalize(first.Course) != Normalize(second.Course) || Normalize(first.Audience) != Normalize(second.Audience) ||
            Normalize(first.Location) != Normalize(second.Location) ||
            first.GroupCourse is not null && second.GroupCourse is not null &&
                Normalize(first.GroupCourse) != Normalize(second.GroupCourse)) return false;
        var left = Normalize(first.Details);
        var right = Normalize(second.Details);
        if (first.Date is not null)
        {
            // A pointer with no words of its own must repeat the same action, deadline and details.
            // A proposal alone never supplies the deadline; the initial notice must already carry it.
            if (Normalize(second.Evidence).Length != 0 || first.DateRole != AcademicDateRole.Deadline ||
                first.ScheduleEvidence is null || first.Time is null ||
                Normalize(first.DisplayTitle ?? first.Title) != Normalize(second.DisplayTitle ?? second.Title) ||
                Normalize(first.LayeredText!.Headline) != Normalize(second.LayeredText!.Headline)) return false;
            var sameDeadline = second.ScheduleProposals is [{ IsRegistrationSession: false,
                    DateRole: AcademicDateRole.Deadline, UnparsedModelTiming: null } proposal] && HasNoTiming(second)
                ? (proposal.Date, proposal.Time, proposal.EndTime, proposal.Location) ==
                  (first.Date, first.Time, first.EndTime, first.Location)
                : second.ScheduleProposals is not { IsDefaultOrEmpty: false } && second.DateRole == first.DateRole &&
                  (second.Date, second.Time, second.EndTime) == (first.Date, first.Time, first.EndTime);
            return sameDeadline && SharedPassages(left, right, 20);
        }
        // Without a deadline require matching numerical context (such as weeks and duration),
        // the same opening action, and several independently matching stretches of the body.
        if (!HasNoTiming(first) || !HasNoTiming(second) || second.ScheduleProposals is { IsDefaultOrEmpty: false } ||
            first.DateRole is not (null or AcademicDateRole.Unspecified) ||
            second.DateRole is not (null or AcademicDateRole.Unspecified) ||
            left.Length < 40 || right.Length < 40 || left[..8] != right[..8]) return false;
        var numbers = Numbers(left).ToArray();
        return numbers.Length >= 2 && numbers.SequenceEqual(Numbers(right)) &&
            numbers.Intersect(Numbers(first.Evidence)).Intersect(Numbers(second.Evidence)).Any() &&
            SharedPassages(left, right, Math.Max(40, Math.Min(left.Length, right.Length) / 3));

        static IEnumerable<string> Numbers(string text) => AssignmentNumbers().Matches(text).Select(match => match.Value);
    }

    [GeneratedRegex(@"\d+")]
    private static partial Regex AssignmentNumbers();

    private static bool SharedPassages(ReadOnlySpan<char> left, ReadOnlySpan<char> right, int requiredCharacters)
    {
        // Exact long descriptions and a verbatim description with a trailing addendum yield
        // only one matching run, even when every instruction in the shorter card is repeated.
        var shorter = Math.Min(left.Length, right.Length);
        if (shorter >= Math.Max(40, requiredCharacters) && left[..shorter].SequenceEqual(right[..shorter])) return true;
        const int minimum = 8;
        var passages = 0;
        while (left.Length >= minimum && right.Length >= minimum)
        {
            var offset = right.IndexOf(left[..minimum], StringComparison.Ordinal);
            if (offset < 0) { left = left[1..]; continue; }
            right = right[offset..];
            var length = left.CommonPrefixLength(right);
            requiredCharacters -= length;
            if (++passages >= 2 && requiredCharacters <= 0) return true;
            left = left[length..];
            right = right[length..];
        }
        return false;
    }

    private static AcademicItem CombineAssignment(AcademicItem first, AcademicItem second, string id)
    {
        var original = first.Sources[0];
        var next = second.Sources[0];
        var value = second.Value with { GroupCourse = second.Value.GroupCourse ?? first.Value.GroupCourse };
        if (value.Date is null && first.Value.Date is not null)
            value = value with { Date = first.Value.Date, Time = first.Value.Time, EndTime = first.Value.EndTime,
                DateRole = first.Value.DateRole, ScheduleEvidence = first.Value.ScheduleEvidence };
        var revision = new AcademicRevision(first.Value, original, next.SentAtUtc)
        {
            ResultValue = value,
            FollowUp = new(new(original, first.Value.Evidence), new(next, second.Value.Evidence),
                second.Value.OriginalDetails ?? second.Value.Details, second.Value.ModelReason ?? second.Value.ReviewReason)
        };
        return second with { Id = id, Value = value, Sources = [original, next],
            PreviousValues = [.. second.PreviousValues ?? [], revision] };
    }
}
