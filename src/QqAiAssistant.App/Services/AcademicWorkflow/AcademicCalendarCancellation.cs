using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed record AcademicCalendarCancellation(
    string Key, string? SessionId, string ScheduleLabel, AcademicScheduleEvidence Citation,
    ImmutableArray<string> ScheduleGroupIds, ImmutableArray<string> AffectedSessionIds, bool IncludesPrimary,
    bool ReminderPending = true, bool Removed = false)
{
    public string? PrimaryScheduleKey { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPostponement { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReplacementAdopted { get; init; }
}

public sealed partial record AcademicItem
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<AcademicCalendarCancellation>? CalendarCancellations { get; init; }

    [JsonIgnore]
    internal bool ScopedPrimaryCalendarRemoved { get; init; }

    internal bool PrimaryCalendarCancellationRemoved() =>
        ScopedPrimaryCalendarRemoved || CalendarCancellations is { IsDefaultOrEmpty: false } notices &&
        notices.Any(notice => notice.Removed && !notice.ReplacementAdopted && notice.IncludesPrimary &&
            (notice.PrimaryScheduleKey ?? notice.Key) == WholeCalendarCancellationKey());

    internal string WholeCalendarCancellationKey()
    {
        var date = CalendarPlacement?.Date ?? Value.Date;
        var time = CalendarPlacement is { } placement ? placement.Time : Value.Time;
        var schedule = FormattableString.Invariant(
            $"{Id}\n{Value.Date?.DayNumber}\n{Value.Time?.Ticks}\n{Value.EndTime?.Ticks}\n{date?.DayNumber}\n{time?.Ticks}");
        return "whole-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(schedule)));
    }
}
