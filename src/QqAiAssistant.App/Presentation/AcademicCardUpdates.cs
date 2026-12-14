using System.Globalization;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal static class AcademicCardUpdates
{
    internal static IReadOnlyList<AcademicCardUpdate> ForItem(AcademicItem item) => VersionsFor(item)
        .Where(version => version.IsSupplement).Select(version => new AcademicCardUpdate(version)).ToArray();

    internal static IEnumerable<AcademicSource> ContentSources(AcademicItem item)
    {
        if (item.PreviousValues is not { Count: > 0 }) return item.Sources;
        var duplicates = ExactDuplicates(item).Select(revision => revision.FollowUp!.Current.Source).ToArray();
        if (duplicates.Length == 0) return item.Sources;
        return item.Sources.Where(source => !duplicates.Any(duplicate => SameSource(source, duplicate)));
    }

    internal static IReadOnlyList<AcademicCardVersion> VersionsFor(AcademicItem item)
    {
        // A forwarded notice does not establish a new value or a historical value boundary.
        var history = (item.PreviousValues ?? []).Where(revision => !revision.IsExactDuplicate).ToArray();
        var storedFollowUps = history.Where(revision => revision.FollowUp is not null).ToArray();
        // Community imports historically used the source timestamp as ChangedAtUtc.
        // Their stored order represents application order even when delivery was late.
        var timedFollowUps = new Queue<AcademicRevision>(storedFollowUps.Where(revision => !UsesPublicationClock(revision))
            .OrderByDescending(revision => revision.ChangedAtUtc));
        var followUps = storedFollowUps.Select(revision => UsesPublicationClock(revision) ? revision : timedFollowUps.Dequeue()).ToArray();
        var contentSources = ContentSources(item).ToArray();
        var source = contentSources.FirstOrDefault();
        var duplicates = ExactDuplicates(item).ToArray();
        var versions = new List<AcademicCardVersion>();
        if (followUps.Length == 0 && (source is not null || duplicates.Length == 0))
            versions.Add(new(Key(item, source), item.Value, source, null, true,
                history.Length == 0 && contentSources.Length <= 1 && !item.IsUpdateHistoryRestricted,
                source is null ? null : OriginalEvidence(item.Value, source)));

        var otherChanges = history.Where(revision => revision.FollowUp is null).ToArray();
        for (var index = 0; index < followUps.Length; index++)
        {
            var revision = followUps[index];
            var followUp = revision.FollowUp!;
            var result = item.IsUpdateHistoryRestricted ? null : revision.ResultValue ?? HistoricResult(item.Value,
                revision, index, followUps, otherChanges);
            var current = followUp.Current.Source;
            var summary = item.IsUpdateHistoryRestricted ? null : followUp.Summary;
            versions.Add(new(Key(item, current), result, current, summary, index == 0 && !item.IsUpdateHistoryRestricted,
                false, followUp.Current, IsSupplement: true, ReviewReason: item.IsUpdateHistoryRestricted ? null : followUp.ReviewReason)
                { AppliedAtUtc = revision.ChangedAtUtc });
        }

        if (followUps.Length > 0 && !item.IsUpdateHistoryRestricted && source is not null &&
            history.Length < AcademicWorkflowStore.MaximumRevisionsPerItem &&
            followUps.All(revision => !SameSource(revision.FollowUp!.Current.Source, source)) &&
            HistoricOriginal(followUps, otherChanges) is { } originalValue)
            versions.Add(new(Key(item, source), originalValue, source, null, false, true, OriginalEvidence(originalValue, source)));

        foreach (var duplicate in duplicates)
        {
            var evidence = duplicate.FollowUp!.Current;
            versions.Add(new(Key(item, evidence.Source), null, evidence.Source, null, false, false, evidence, IsSupplement: true)
            {
                AppliedAtUtc = duplicate.ChangedAtUtc,
                IsExactDuplicate = true,
                ExactDuplicateOf = duplicate.ExactDuplicateOf,
                RepostProof = duplicate.RepostProof
            });
        }

        // Publication time controls position. The version and newest marker stay attached
        // to their persisted changes, including messages processed out of publication order.
        return versions.OrderByDescending(version => version.PublishedAt).ToArray();
    }

    private static IEnumerable<AcademicRevision> ExactDuplicates(AcademicItem item) => (item.PreviousValues ?? [])
        .Where(revision => revision.IsExactDuplicate && revision.FollowUp is not null);

    private static AcademicCandidate? HistoricResult(AcademicCandidate current, AcademicRevision revision, int index,
        IReadOnlyList<AcademicRevision> followUps, IReadOnlyList<AcademicRevision> otherChanges)
    {
        var nextFollowUp = index > 0 ? followUps[index - 1] : null;
        // Only consider a contiguous transaction together. Community timestamps may
        // coincide with another transaction despite having different application times.
        var atSameTime = followUps.Take(index).Reverse().TakeWhile(entry => SameChangeTime(entry, revision))
            .Concat(followUps.Skip(index + 1).TakeWhile(entry => SameChangeTime(entry, revision))).ToArray();
        if (atSameTime.Length != 0)
            nextFollowUp = followUps.Take(index).Reverse().SkipWhile(entry => SameChangeTime(entry, revision)).FirstOrDefault();

        // The old value of the nearest subsequent change is the result of this update.
        var changed = revision.ChangedAtUtc;
        var next = nextFollowUp?.ChangedAtUtc ?? DateTimeOffset.MaxValue;
        var boundary = nextFollowUp?.Value ?? current;
        if (next < changed || UsesPublicationClock(revision) || nextFollowUp is not null && UsesPublicationClock(nextFollowUp))
            return otherChanges.Count == 0 ? SameValue(atSameTime.Select(entry => entry.Value).Append(boundary)) : null;

        // A plain revision at the same instant might be just before or after the
        // follow-up. Only claim a version if every eligible boundary yields that value.
        var changes = otherChanges.Where(entry => entry.ChangedAtUtc >= changed && entry.ChangedAtUtc <= next)
            .OrderBy(entry => entry.ChangedAtUtc).ToArray();
        var firstAfter = changes.FirstOrDefault(entry => entry.ChangedAtUtc > changed && entry.ChangedAtUtc < next);
        var possibleTimes = firstAfter?.ChangedAtUtc ?? next;
        var possible = changes.Where(entry => entry.ChangedAtUtc == changed || entry.ChangedAtUtc == possibleTimes)
            .Concat(atSameTime).Select(entry => entry.Value).ToList();
        if (firstAfter is null)
        {
            possible.Add(boundary);
            if (nextFollowUp is not null)
                possible.AddRange(followUps.Where(entry => SameChangeTime(entry, nextFollowUp)).Select(entry => entry.Value));
        }
        return SameValue(possible);
    }

    private static AcademicCandidate? HistoricOriginal(IReadOnlyList<AcademicRevision> followUps, IReadOnlyList<AcademicRevision> otherChanges)
    {
        var firstFollowUp = followUps[^1];
        if (UsesPublicationClock(firstFollowUp))
            return otherChanges.Count == 0 ? firstFollowUp.Value : null;
        var oldestChange = otherChanges.MinBy(entry => entry.ChangedAtUtc)?.ChangedAtUtc;
        if (oldestChange is { } first && first < firstFollowUp.ChangedAtUtc)
            return SameValue(otherChanges.Where(entry => entry.ChangedAtUtc == first).Select(entry => entry.Value));

        var atFirstFollowUp = otherChanges.Where(entry => entry.ChangedAtUtc == firstFollowUp.ChangedAtUtc)
            .Concat(followUps.Where(entry => SameChangeTime(entry, firstFollowUp)));
        return SameValue(atFirstFollowUp.Select(entry => entry.Value).Append(firstFollowUp.Value));
    }

    private static AcademicCandidate? SameValue(IEnumerable<AcademicCandidate> candidates)
    {
        using var values = candidates.GetEnumerator();
        if (!values.MoveNext()) return null;
        var first = values.Current;
        while (values.MoveNext())
            if (values.Current != first && !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(values.Current),
                    JsonSerializer.SerializeToElement(first))) return null;
        return first;
    }

    private static AcademicScheduleEvidence OriginalEvidence(AcademicCandidate value, AcademicSource source) =>
        value.SubjectEvidence is { } subject && SameSource(subject.Source, source) ? subject : new(source, value.Evidence);

    private static bool SameSource(AcademicSource first, AcademicSource second) =>
        first.GroupId == second.GroupId && first.MessageId == second.MessageId && first.SentAtUtc == second.SentAtUtc;

    private static bool UsesPublicationClock(AcademicRevision revision) => revision.FollowUp!.Current.Source is { IsCommunity: true } source &&
        source.SentAtUtc == revision.ChangedAtUtc;

    private static bool SameChangeTime(AcademicRevision first, AcademicRevision second) =>
        first.ChangedAtUtc == second.ChangedAtUtc && !UsesPublicationClock(first) && !UsesPublicationClock(second);

    private static string Key(AcademicItem item, AcademicSource? source) => source is null ? item.Id :
        FormattableString.Invariant($"{item.Id}/{source.GroupId}/{source.MessageId}/{source.SentAtUtc.UtcTicks}");
}

internal sealed record AcademicCardVersion(string Key, AcademicCandidate? Value, AcademicSource? Source,
    string? Summary, bool IsLatest, bool IsOriginal, AcademicScheduleEvidence? Evidence, bool IsSupplement = false,
    string? ReviewReason = null)
{
    public DateTimeOffset? PublishedAt => Source?.SentAtUtc;
    /// <summary>When the program applied this update; compared with when the user last looked at the item.</summary>
    public DateTimeOffset? AppliedAtUtc { get; init; }
    public bool IsExactDuplicate { get; init; }
    public AcademicSource? ExactDuplicateOf { get; init; }
    internal AcademicRepostProof RepostProof { get; init; }
    public AcademicCardUpdateSnapshot? Snapshot => Value is null ? null : AcademicCardUpdateSnapshot.From(Value);
}

internal sealed record AcademicCardUpdate(AcademicCardVersion Version)
{
    public string VersionKey => Version.Key;
    public string Summary => string.IsNullOrWhiteSpace(Version.Summary) ? "本次补充未留存可显示的整理摘要" : Version.Summary;
    public string? ReviewReason => Version.ReviewReason;
    public string TimeLabel => BeijingTime.DateTimeWithWeekday(CurrentEvidence.Source.SentAtUtc);
    public string SourceLabel => CurrentEvidence.Source.GroupName;
    public AcademicScheduleEvidence CurrentEvidence => Version.Evidence!;
    public AcademicCardUpdateSnapshot? Snapshot => Version.Snapshot;
    public bool HasSnapshot => Version.Value is not null;
    public string? SnapshotUnavailableMessage => HasSnapshot ? null : "当时的卡片版本当前无法核对。";
}

internal sealed record AcademicCardUpdateSnapshot(string Title, string KindLabel, string? Course, string? Audience,
    string? Location, string ScheduleLabel, string? Details, IReadOnlyList<AcademicCardUpdateSession> Sessions)
{
    internal static AcademicCardUpdateSnapshot From(AcademicCandidate value)
    {
        var kind = value.Kind switch
        {
            AcademicItemKind.Task => "待办",
            AcademicItemKind.Event => "日程",
            _ => "通知"
        };
        var registration = value.Registration;
        var sessions = registration?.GetSessions().Select(session => new AcademicCardUpdateSession(
            session.Title ?? registration.ActivityTitle, SessionSchedule(session), session.Location)).ToArray() ?? [];
        return new(value.DisplayTitle ?? value.Title, kind, value.Course, value.Audience, value.Location,
            WithDay(value.Date, AcademicDrawer.ScheduleTimeLabel(value)), value.Details, sessions);
    }

    private static string SessionSchedule(AcademicRegistrationSession session)
    {
        var time = AcademicClockTime.Format(session.Time);
        if (AcademicClockTime.Format(session.EndTime) is { } end && time is not null) time += "–" + end;
        return WithDay(session.Date, session.ScheduleWording ?? time ?? "当天几点未注明");
    }

    private static string WithDay(DateOnly? date, string label) => date is { } day
        ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " · " + label
        : label;
}

internal sealed record AcademicCardUpdateSession(string Title, string ScheduleLabel, string? Location);
