using System.Globalization;
using System.IO;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private const int MinimumOfficialClaimLength = 14;
    private static readonly char[] OfficialClaimBreaks = ['。', '！', '!', '？', '?', '；', ';', '，', ',', '\r', '\n'];

    private sealed record OfficialOccurrence(AcademicItemKind Kind, DateOnly Date, TimeOnly? Time, TimeOnly? EndTime,
        AcademicDateRole? Role, string ScheduleWording, string Course, string Audience);

    private static OfficialOccurrence? OfficialOccurrenceOf(AcademicItem item)
    {
        var value = item.Value;
        if (item.IsManual || item.Timetable is not null || value.Registration is not null ||
            string.IsNullOrWhiteSpace(value.Evidence) || !item.Sources.Any(source => !source.IsCommunity) ||
            value is not { Change: AcademicChange.Create, HasSingleDayCalendarSchedule: true, Date: { } date }) return null;
        var role = value.Kind == AcademicItemKind.Event && value.DateRole is null or AcademicDateRole.Unspecified
            ? AcademicDateRole.Start : value.Kind == AcademicItemKind.Task && value.DateRole is null
                ? AcademicDateRole.Deadline : value.DateRole;
        var wording = value.ScheduleWording is "全天" or "整天" or "全日" ? "全天" : Normalize(value.ScheduleWording);
        return new(value.Kind, date, value.Time, value.EndTime, role, wording, Normalize(value.Course), Normalize(value.Audience));
    }

    private static bool FromDifferentOfficialGroups(AcademicItem left, AcademicItem right, IReadOnlySet<string>? groups = null) =>
        left.Sources.Any(first => !first.IsCommunity && (groups is null || groups.Contains(first.GroupId)) &&
            right.Sources.Any(second => !second.IsCommunity && second.GroupId != first.GroupId &&
                (groups is null || groups.Contains(second.GroupId))));

    private static string NormalizeOfficialDate(string text, DateOnly date)
    {
        var shortDate = date.ToString("M月d日", CultureInfo.InvariantCulture);
        var fullDate = date.ToString("yyyy年M月d日", CultureInfo.InvariantCulture);
        var weekday = BeijingTime.Weekday(date.DayOfWeek);
        return Normalize(text).Replace(fullDate, shortDate, StringComparison.Ordinal)
            .Replace(shortDate + weekday, shortDate, StringComparison.Ordinal)
            .Replace(shortDate + "星期" + weekday[1..], shortDate, StringComparison.Ordinal);
    }

    private static IEnumerable<string> OfficialClaims(string evidence, DateOnly date) =>
        evidence.Split(OfficialClaimBreaks, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Prepend(evidence).Select(quote => NormalizeOfficialDate(quote, date))
            .Where(quote => quote.Length >= MinimumOfficialClaimLength).Distinct(StringComparer.Ordinal);

    private static IEnumerable<string> OfficialActionTitles(AcademicCandidate value, DateOnly date)
    {
        var audience = Normalize(value.Audience);
        var dateText = date.ToString("M月d日", CultureInfo.InvariantCulture);
        foreach (var title in new[] { value.Title, value.DisplayTitle })
        {
            if (string.IsNullOrWhiteSpace(title)) continue;
            var action = NormalizeOfficialDate(title, date).Replace(dateText, "", StringComparison.Ordinal);
            if (audience.Length != 0) action = action.Replace(audience, "", StringComparison.Ordinal);
            if (action.Length >= 2 && action.Any(char.IsLetter)) yield return action;
        }
    }

    private static bool SameOfficialAction(AcademicCandidate left, AcademicCandidate right, string claim, DateOnly date) =>
        CompatibleOfficialLocation(left.Location, right.Location, claim) &&
        OfficialActionTitles(left, date).Any(first => OfficialActionTitles(right, date).Any(second =>
            first.Contains(second, StringComparison.Ordinal) && claim.Contains(second, StringComparison.Ordinal) ||
            second.Contains(first, StringComparison.Ordinal) && claim.Contains(first, StringComparison.Ordinal)));

    private static bool CompatibleOfficialLocation(string? left, string? right, string claim)
    {
        var first = Normalize(left);
        var second = Normalize(right);
        if (first == second) return true;
        var named = first.Length == 0 ? second : second.Length == 0 ? first : "";
        return named.Length >= 2 && claim.Contains(named, StringComparison.Ordinal);
    }

    private static bool SameOfficialRepeat(AcademicItem left, AcademicItem right, OfficialOccurrence occurrence) =>
        left.Value.Date == occurrence.Date && left.Value.Kind == occurrence.Kind &&
        FromDifferentOfficialGroups(left, right) && OfficialOccurrenceOf(left) == occurrence &&
        OfficialClaims(left.Value.Evidence, occurrence.Date).Intersect(OfficialClaims(right.Value.Evidence, occurrence.Date),
                StringComparer.Ordinal).Any(claim => SameOfficialAction(left.Value, right.Value, claim, occurrence.Date));

    private static AcademicItem MergeOfficialSources(AcademicItem stored, AcademicItem repeat) => stored with
    {
        // Leave the retained quotation tied to its original source and keep the repost citations alongside it.
        Sources = stored.Sources.Concat(repeat.Sources).DistinctBy(source => (source.GroupId, source.MessageId))
            .Take(MaximumSourcesPerItem).ToArray(),
        Value = MergeProposalReview(stored,
            string.IsNullOrWhiteSpace(stored.Value.Location) && !string.IsNullOrWhiteSpace(repeat.Value.Location)
                ? stored.Value with { Location = repeat.Value.Location, LocationEvidence = repeat.Value.LocationEvidence }
                : stored.Value, repeat.Value)
    };

    private static bool TryMergeOfficialRepeat(List<AcademicItem> items, AcademicItem incoming, bool preview = false)
    {
        if (OfficialOccurrenceOf(incoming) is not { } occurrence) return false;
        var matches = items.Where(item => !item.RemovedFromUnrelated && (item.Status == AcademicItemStatus.Preview) == preview &&
            SameOfficialRepeat(item, incoming, occurrence)).Take(2).ToArray();
        if (matches is not [var match]) return false;
        items[items.IndexOf(match)] = MergeOfficialSources(match, incoming);
        return true;
    }

    private bool RepairSavedOfficialRepeats(List<AcademicItem> items, IReadOnlySet<string> groups)
    {
        // A saved action or reference takes precedence over joining untouched inbox entries.
        IReadOnlySet<string> keptIds;
        try { keptIds = ReadProfileKeptItemIds(); }
        catch (InvalidDataException) { return false; }
        var protectedIds = (_state.Feedback ?? []).Select(entry => entry.ItemId)
            .Concat(keptIds).Concat(items.Select(item => item.TargetItemId).OfType<string>())
            .ToHashSet(StringComparer.Ordinal);
        var index = new Dictionary<(OfficialOccurrence Occurrence, string Claim), List<int>>();
        var removed = new HashSet<string>(StringComparer.Ordinal);
        for (var position = 0; position < items.Count; position++)
        {
            var item = items[position];
            if (item is not { Status: AcademicItemStatus.Active or AcademicItemStatus.Review, Disposition: null,
                    IsCompleted: false, IsAdopted: false, MarkedUnrelated: false, RemovedFromUnrelated: false,
                    CalendarPlacement: null, TargetItemId: null, Participation: null, StandaloneReview: null } ||
                item.PreviousValues is { Count: > 0 } || item.ReviewedScheduleProposalIds is { IsDefaultOrEmpty: false } ||
                protectedIds.Contains(item.Id) ||
                OfficialOccurrenceOf(item) is not { } occurrence ||
                !item.Sources.Any(source => !source.IsCommunity && groups.Contains(source.GroupId))) continue;

            var claims = OfficialClaims(item.Value.Evidence, occurrence.Date).ToArray();
            var matches = claims.SelectMany(claim => (index.TryGetValue((occurrence, claim), out var positions) ? positions : Enumerable.Empty<int>())
                .Where(prior => FromDifferentOfficialGroups(items[prior], item, groups) &&
                    SameOfficialAction(items[prior].Value, item.Value, claim, occurrence.Date)))
                .Distinct().Take(2).ToArray();
            if (matches is [var canonical])
            {
                // Keep the earliest identity. A remaining review reason still describes the merged occurrence.
                var kept = items[canonical];
                var merged = MergeOfficialSources(kept, item);
                if (kept.Status == AcademicItemStatus.Active && item.Status == AcademicItemStatus.Review)
                    merged = merged with { Status = item.Status, Value = merged.Value with
                    {
                        NeedsReview = item.Value.NeedsReview,
                        ReviewReason = item.Value.ReviewReason,
                        ReviewReasonOrigin = item.Value.ReviewReasonOrigin,
                        PendingModelReason = item.Value.PendingModelReason
                    } };
                items[canonical] = merged;
                removed.Add(item.Id);
                continue;
            }
            foreach (var claim in claims)
            {
                if (!index.TryGetValue((occurrence, claim), out var positions)) index[(occurrence, claim)] = positions = [];
                positions.Add(position);
            }
        }
        return items.RemoveAll(item => removed.Contains(item.Id)) != 0;
    }
}
