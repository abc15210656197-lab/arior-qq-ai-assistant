using System.Globalization;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal enum AcademicStatusTone { Normal, Highlight, Passed, Ended }

internal sealed record AcademicStatusChip(string Text, AcademicStatusTone Tone)
{
    internal AcademicRegistrationSession? Session { get; init; }
    internal AcademicCardKeyDate? KeyDate { get; init; }
    public AcademicEvidenceBadgeEntry? EvidenceBadge { get; init; }
    public bool IsHighlight => Tone == AcademicStatusTone.Highlight;
    public bool IsPassed => Tone == AcademicStatusTone.Passed;
    public bool IsEnded => Tone == AcademicStatusTone.Ended;
}

/// <summary>
/// Where an item stands at one instant, read only from its saved dates and the Beijing clock; no model
/// supplies any of it. A deadline or session that has passed is shown as past, the nearest upcoming one
/// stands out, and once registration has closed the date column follows the activity instead.
/// </summary>
internal sealed record AcademicCardStatus(IReadOnlyList<AcademicStatusChip> Chips, bool RegistrationClosed,
    bool ActivityOver, string? LeadDate, string? LeadTime)
{
    internal static readonly AcademicCardStatus None = new([], false, false, null, null);
    internal AcademicRegistrationSession? LeadSession { get; init; }

    internal static AcademicCardStatus For(AcademicCandidate value, DateTimeOffset instant, bool includeKeyDates = true)
    {
        var (today, now) = AcademicScheduleClock.BeijingNow(instant);
        var registration = value.Registration;
        var role = value.DateRole ?? (value.Kind == AcademicItemKind.Task ? AcademicDateRole.Deadline : AcademicDateRole.Start);
        var singleDay = value.Date is { } day && day != default && value.DateOptions is null && value.UnrepresentableRange is null;

        AcademicStatusChip? deadline = null;
        var closed = false;
        if (value.Kind == AcademicItemKind.Task && role == AcademicDateRole.Deadline && singleDay)
        {
            var date = value.Date!.Value;
            var clock = AcademicClockTime.Format(value.Time);
            closed = date < today || date == today && (value.Time ?? AcademicClockTime.EndOfDay) < now;
            var label = registration is null ? "截止" : "报名截止";
            var days = date.DayNumber - today.DayNumber;
            deadline = closed
                ? new($"{label} {AcademicDrawer.FormatCompactCardDay(date)}{Spaced(clock)}", AcademicStatusTone.Passed)
                : new(days switch
                {
                    0 => $"今天{Spaced(clock)} {label}",
                    1 => $"明天{Spaced(clock)} {label}",
                    _ => $"{label} {AcademicDrawer.FormatCompactCardDay(date)}{Spaced(clock)}" + (days <= 6 ? $" · 还剩 {days} 天" : "")
                }, days <= 2 ? AcademicStatusTone.Highlight : AcademicStatusTone.Normal);
        }

        var occurrences = registration?.GetSessions() is { Count: > 0 } sessions
            ? sessions.Select(session => new Occurrence(session.Date, session.Time, session.EndTime, session)).ToList()
            : value.Kind == AcademicItemKind.Event && role == AcademicDateRole.Start && singleDay
                ? [new Occurrence(value.Date!.Value, value.Time, value.EndTime)]
                : new List<Occurrence>();
        occurrences.Sort((left, right) => left.Date != right.Date ? left.Date.CompareTo(right.Date)
            : (left.Time ?? TimeOnly.MinValue).CompareTo(right.Time ?? TimeOnly.MinValue));
        // Without an end time an activity is treated as running until its day ends, never as already over.
        Occurrence? next = null;
        foreach (var occurrence in occurrences)
        {
            if (occurrence.Date < today || occurrence.Date == today && (occurrence.EndTime ?? AcademicClockTime.EndOfDay) < now) continue;
            next = occurrence;
            break;
        }

        AcademicStatusChip? activity = null;
        var over = false;
        string? leadDate = null, leadTime = null;
        if (next is { } upcoming)
        {
            var days = upcoming.Date.DayNumber - today.DayNumber;
            var start = AcademicClockTime.Format(upcoming.Time);
            var started = days == 0 && upcoming.Time is { } begins && begins <= now;
            var text = days switch
            {
                0 when started => "进行中" + Spaced(Range(upcoming.Time, upcoming.EndTime)),
                0 => start is null ? "今天有活动" : $"今天 {start} 开始",
                1 => start is null ? "明天有活动" : $"明天 {start} 开始",
                _ => (registration is null ? "" : "活动 ") + AcademicDrawer.FormatCompactCardDay(upcoming.Date) + Spaced(start)
            };
            // A plain event further ahead is already shown in the date column.
            if (days <= 1 || registration is not null)
                activity = new(text, days == 0 || days == 1 && closed ? AcademicStatusTone.Highlight : AcademicStatusTone.Normal)
                    { Session = upcoming.Session };
            if (closed && registration is not null)
            {
                var monthDay = upcoming.Date.ToString("MM-dd", CultureInfo.InvariantCulture);
                leadDate = days switch { 0 => "今天 " + monthDay, 1 => "明天 " + monthDay, _ => AcademicDrawer.FormatCompactCardDay(upcoming.Date) };
                leadTime = start is null ? "活动日" : start + " 开始";
            }
        }
        else if (occurrences.Count > 0)
        {
            over = true;
            activity = new((registration is null ? "已于 " : "活动已于 ") + AcademicDrawer.FormatCompactCardDay(occurrences[^1].Date) + " 结束",
                AcademicStatusTone.Ended) { Session = occurrences[^1].Session };
        }

        var chips = new List<AcademicStatusChip>(2);
        if (over) chips.Add(activity!);
        else if (closed)
        {
            if (activity is not null) chips.Add(activity);
            if (deadline is not null) chips.Add(deadline);
        }
        else
        {
            if (deadline is not null) chips.Add(deadline);
            if (activity is not null) chips.Add(activity);
        }
        if (includeKeyDates && value.LayeredText is { KeyDates.IsDefaultOrEmpty: false } layered)
        {
            var keyDates = layered.KeyDates.Where(keyDate => deadline is null || keyDate.Date != value.Date ||
                    keyDate.Label != "截止" && (registration is null || keyDate.Label != "报名截止"))
                .DistinctBy(keyDate => (keyDate.Label, keyDate.Date)).OrderBy(keyDate => keyDate.Date).ToArray();
            var nextKeyDate = chips.Any(chip => chip.IsHighlight) ? null : keyDates.FirstOrDefault(row => row.Date >= today);
            foreach (var keyDate in keyDates)
            {
                var days = keyDate.Date.DayNumber - today.DayNumber;
                var tone = days < 0 ? AcademicStatusTone.Passed
                    : keyDate == nextKeyDate && days <= 2 ? AcademicStatusTone.Highlight : AcademicStatusTone.Normal;
                var dateLabel = keyDate.Date.ToString("MM-dd", CultureInfo.InvariantCulture);
                chips.Add(new($"{keyDate.Label} {dateLabel}", tone) { KeyDate = keyDate });
            }
        }
        return new(chips, closed && registration is not null, over, leadDate, leadTime)
            { LeadSession = leadDate is null ? null : next?.Session };
    }

    internal static string Range(TimeOnly? start, TimeOnly? end) =>
        AcademicClockTime.Format(start) is { } from
            ? AcademicClockTime.Format(end) is { } to ? $"{from}–{to}" : from
            : "";

    private static string Spaced(string? text) => string.IsNullOrEmpty(text) ? "" : " " + text;

    private readonly record struct Occurrence(DateOnly Date, TimeOnly? Time, TimeOnly? EndTime, AcademicRegistrationSession? Session = null);
}

internal sealed record AcademicSessionLine(string? Room, string Title)
{
    public AcademicEvidenceBadgeEntry? EvidenceBadge { get; init; }
    public bool HasRoom => !string.IsNullOrWhiteSpace(Room);
}

internal sealed record AcademicSessionSlot(string Heading, IReadOnlyList<AcademicSessionLine> Lines);

/// <summary>
/// Registration sessions grouped by when they happen, so a date or time shared by several sessions is
/// written once. More than <see cref="ListedWithoutSummary"/> sessions start folded behind a one-line summary.
/// </summary>
internal sealed record AcademicSessionOverview(string? Summary, IReadOnlyList<AcademicSessionSlot> Slots)
{
    internal const int ListedWithoutSummary = 2;
    private const int SummarizedSlots = 3;

    public bool StartsCollapsed => Summary is not null;

    internal static AcademicSessionOverview? For(AcademicRegistration? registration,
        Func<AcademicRegistrationSession, AcademicEvidenceBadgeEntry?>? evidenceFor = null)
    {
        if (registration?.GetSessions() is not { Count: > 0 } sessions) return null;
        var ordered = sessions.OrderBy(session => session.Date).ThenBy(session => session.Time ?? TimeOnly.MinValue)
            .ThenBy(session => session.Location ?? "", StringComparer.Ordinal).ToArray();
        var manyDays = ordered.Select(session => session.Date).Distinct().Count() > 1;
        var groups = ordered.GroupBy(session => (session.Date, session.Time, session.EndTime, session.ScheduleWording)).ToArray();
        var slots = groups.Select(group => new AcademicSessionSlot(
                When(group.Key.Date, group.Key.Time, group.Key.EndTime, group.Key.ScheduleWording, manyDays) + $" · {group.Count()} 场",
                group.Select(session => new AcademicSessionLine(
                    string.IsNullOrWhiteSpace(session.Location) ? null : session.Location.Trim(),
                    string.IsNullOrWhiteSpace(session.Title) ? registration.ActivityTitle : session.Title.Trim())
                    { EvidenceBadge = evidenceFor?.Invoke(session) }).ToArray()))
            .ToArray();
        if (ordered.Length <= ListedWithoutSummary) return new(null, slots);

        var span = manyDays
            ? $"{AcademicDrawer.FormatCompactCardDay(ordered[0].Date)} 至 {AcademicDrawer.FormatCompactCardDay(ordered[^1].Date)}"
            : AcademicDrawer.FormatCompactCardDay(ordered[0].Date);
        var parts = groups.Take(SummarizedSlots).Select(group =>
            When(group.Key.Date, group.Key.Time, group.Key.EndTime, group.Key.ScheduleWording, manyDays) + $" {group.Count()} 场");
        var rest = groups.Length > SummarizedSlots ? $"，另 {groups.Length - SummarizedSlots} 个时段" : "";
        return new($"共 {ordered.Length} 场 · {span} · {string.Join("，", parts)}{rest}", slots);
    }

    private static string When(DateOnly date, TimeOnly? time, TimeOnly? end, string? wording, bool withDate)
    {
        var range = time is null
            ? string.IsNullOrWhiteSpace(wording) ? "时间未注明" : wording.Trim()
            : Period(time.Value) + AcademicCardStatus.Range(time, end);
        return withDate ? AcademicDrawer.FormatCompactCardDay(date) + " " + range : range;
    }

    private static string Period(TimeOnly time) => time.Hour < 12 ? "上午 " : time.Hour < 18 ? "下午 " : "晚上 ";
}
