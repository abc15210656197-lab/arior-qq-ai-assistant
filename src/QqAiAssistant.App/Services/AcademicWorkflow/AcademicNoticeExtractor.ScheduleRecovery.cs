using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private const int MaximumDateOptions = 12;
    internal const string UnrepresentableRangeReviewReason = "原文中的时段跨日，或起止时刻无法完整录入，请核对原文。";

    internal static bool HasUnrepresentableScheduleRange(AcademicCandidate candidate, DateTimeOffset sourceSentAtUtc)
    {
        if (!IsText(candidate.Evidence, 2400, multiline: true)) return false;
        var day = DateOnly.FromDateTime(sourceSentAtUtc.ToOffset(BeijingOffset).DateTime);
        return ReadSchedule(candidate.Evidence, candidate.Evidence, candidate.Kind, candidate.Change, day, candidate.Title)
            .UnrepresentableRange is not null;
    }

    // A supplement may restate the saved start while adding a venue. Read only a passage
    // naming that occurrence. Another activity in the same notice cannot supply its clock.
    private static ScheduleEvidence ReadRestatedOccurrence(string quote, string message, DateOnly localDate, AcademicCandidate? previous)
    {
        if (previous is not { Kind: AcademicItemKind.Event, Date: { } date, Time: { } time } ||
            previous.DateOptions is not null || previous.UnrepresentableRange is not null) return default;
        var clause = FindQuoteContext(quote, message, 0).Clause;
        if (PriorSchedule.IsMatch(clause) || Reschedule.IsMatch(VenueChange.Replace(clause, "")) || Cancellation.IsMatch(clause) ||
            ProposedChange.IsMatch(clause) || HasDoubtfulSchedule(clause) || SeparateItem.IsMatch(clause)) return default;
        var schedule = ReadSchedule(quote, message, AcademicItemKind.Event, AcademicChange.Create, localDate, previous.Title);
        if (schedule.Date != date || schedule.Time != time || schedule.UnrepresentableRange is not null ||
            schedule.DateSource is null || schedule.TimeSource is null ||
            schedule.EndTime is { } end && previous.EndTime is { } oldEnd && end != oldEnd) return default;
        foreach (var segment in quote.Split(SegmentBreaks, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if ((ContainsTopic(segment, previous.Title) || previous.DisplayTitle is { Length: > 0 } display && ContainsTopic(segment, display)) &&
                segment.Contains(schedule.DateSource, StringComparison.Ordinal) && segment.Contains(schedule.TimeSource, StringComparison.Ordinal))
                return schedule with { Evidence = quote };
        return default;
    }

    /// <summary>Recovers scheduling data from the original notice. The caller protects user decisions.</summary>
    public static AcademicCandidate RecoverGroundedSchedule(AcademicCandidate candidate, AcademicNotice notice) =>
        RecoverGroundedSchedule(candidate, notice, null);

    internal static AcademicCandidate RecoverGroundedSchedule(AcademicCandidate candidate, AcademicNotice notice,
        AcademicCandidate? previous)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(notice);
        if (!IsText(candidate.Evidence, 2400, multiline: true) || candidate.Change == AcademicChange.Cancel ||
            candidate is { Kind: AcademicItemKind.Task, Registration: not null, Date: null } ||
            !notice.Text.Contains(candidate.Evidence, StringComparison.Ordinal)) return candidate;
        var localDate = DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        if (candidate is { Kind: AcademicItemKind.Event, Change: AcademicChange.Update, Time: null,
            ReviewReasonOrigin: AcademicReviewReasonOrigin.Rule, ReviewReason: UngroundedUpdateReviewReason } &&
            ReadRestatedOccurrence(candidate.Evidence, notice.Text, localDate, previous) is { Date: { } day, Time: { } start } restated &&
            (candidate.Date is null || candidate.Date == day) && candidate.DateOptions is null && candidate.UnrepresentableRange is null)
            return candidate with { Date = day, Time = start, EndTime = restated.EndTime, DateRole = AcademicDateRole.Start,
                ScheduleWording = null, ScheduleEvidence = new(notice.Source, candidate.Evidence),
                ReviewReason = "本条通知重申了原事项的开始时间，请核对补充内容。" };
        var schedule = ReadSchedule(candidate.Evidence, notice.Text, candidate.Kind, candidate.Change, localDate, candidate.Title);
        if (schedule.UnrepresentableRange is { } range)
        {
            return (candidate with
            {
                Date = null, Time = null, EndTime = null, DateOptions = null, ScheduleWording = null,
                DateRole = AcademicDateRole.Unspecified, Evidence = schedule.Evidence ?? candidate.Evidence,
                UnrepresentableRange = range
            }).RequireReview(UnrepresentableRangeReviewReason);
        }
        if (candidate.UnrepresentableRange is not null) return candidate;
        if (candidate.Kind == AcademicItemKind.Event && candidate.Change == AcademicChange.Create &&
            candidate.Date is null && candidate.DateOptions is null && ReadDateOptions(candidate.Evidence, notice.Text, localDate) is { } options)
            return candidate with { DateOptions = options.Dates, DateRole = AcademicDateRole.Unspecified,
                Evidence = options.Evidence, ScheduleWording = null };
        if (candidate.DateOptions is not null || schedule.Date is null && schedule.Wording is null ||
            candidate.Date is not null && schedule.Date is not null && candidate.Date != schedule.Date)
            return candidate;
        var time = candidate.Time ?? schedule.Time;
        var recoveredTime = candidate.Time is null && schedule.Time is not null ||
            candidate.EndTime is null && schedule.EndTime is not null && time == schedule.Time;
        var recovered = candidate with
        {
            Title = candidate.Title == "待核对的学业事项" && IsText(candidate.Evidence.TrimEnd('。', '！', '!'), 200)
                ? candidate.Evidence.TrimEnd('。', '！', '!')
                : candidate.Title,
            Date = candidate.Date ?? schedule.Date,
            Time = time,
            EndTime = candidate.EndTime ?? (time == schedule.Time ? schedule.EndTime : null),
            DateRole = time == AcademicClockTime.EndOfDay ? AcademicDateRole.Deadline :
                candidate.DateRole is null or AcademicDateRole.Unspecified
                ? ReadDateRole(candidate.Kind, candidate.Change, candidate.Date ?? schedule.Date, schedule.Evidence ?? candidate.Evidence, null)
                : candidate.DateRole,
            ScheduleWording = time is null ? candidate.ScheduleWording ?? schedule.Wording : null,
            Evidence = schedule.Evidence ?? candidate.Evidence,
            ReviewReason = recoveredTime && candidate.ReviewReasonOrigin == AcademicReviewReasonOrigin.Rule &&
                candidate.ReviewReason == AcademicCandidate.UngroundedTimeReviewReason
                ? "已依据原文补齐时刻，仍请核对事项后采用。" : candidate.ReviewReason
        };
        return schedule.AmbiguousMidnight && recovered.Time is null && !recovered.NeedsReview
            ? recovered.RequireReview(AcademicCandidate.UngroundedTimeReviewReason) : recovered;
    }

    internal static bool IsGroundedScheduleWording(string wording, string evidence) =>
        IsText(wording, 24, multiline: true) && ScheduleWordingPattern.IsMatch(wording) && evidence.Contains(wording, StringComparison.Ordinal);

    internal static string? ReadCitedDayPeriod(DateOnly date, AcademicScheduleEvidence evidence)
    {
        var sentDay = DateOnly.FromDateTime(evidence.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        var schedule = ReadSchedule(evidence.Quote, evidence.Quote, AcademicItemKind.Event, AcademicChange.Create, sentDay);
        return schedule.Date == date && !schedule.HasTimeClue && schedule.Wording is { } wording &&
            DayPeriod.Match(wording).Value == wording ? wording : null;
    }

    internal static (TimeOnly Start, TimeOnly End)[] ReadDisplayTimeRanges(AcademicCandidate candidate, AcademicSource? source)
    {
        if (candidate is not
            {
                Kind: AcademicItemKind.Event, Date: { } day, Time: null, EndTime: null, ScheduleWording: null,
                DateOptions: null, UnrepresentableRange: null, NeedsReview: false, EvidenceUnverified: false,
                Details: { Length: > 0 } details
            } || candidate.DateRole is not (AcademicDateRole.Start or null))
            return [];

        if (candidate.ScheduleEvidence is { } scheduleEvidence)
        {
            var cited = ReadSameDayRanges(scheduleEvidence.Quote, scheduleEvidence.Source.SentAtUtc);
            if (cited.Length >= 2) return cited;
        }
        return source is null ? [] : ReadSameDayRanges(candidate.Evidence, source.SentAtUtc);

        (TimeOnly Start, TimeOnly End)[] ReadSameDayRanges(string quote, DateTimeOffset sentAt)
        {
            var localDay = DateOnly.FromDateTime(sentAt.ToOffset(BeijingOffset).DateTime);
            var dates = ScheduleDateTokens(quote);
            if (dates.Length == 0 || dates.Any(match => ParseDate(match.Value, localDay) != day)) return [];
            var citedRanges = ReadClockRanges(quote).ToHashSet();
            // Only surface ranges the saved summary kept and the same-day source confirms.
            // They remain display text because the summary may limit a range to some attendees.
            return ReadClockRanges(details).Distinct().Where(citedRanges.Contains).ToArray();
        }
    }

    private static IEnumerable<(TimeOnly Start, TimeOnly End)> ReadClockRanges(string text)
    {
        var clocks = TimeToken.Matches(text);
        var previousEnd = -1;
        string? implicitPeriod = null;
        for (var index = 1; index < clocks.Count; index++)
        {
            var start = clocks[index - 1];
            var end = clocks[index];
            var afterStart = start.Index + start.Length;
            if (!TimeRange.IsMatch(text.AsSpan(afterStart, end.Index - afterStart))) continue;
            if (previousEnd < 0 || !IntervalListSeparator.IsMatch(text.AsSpan(previousEnd, start.Index - previousEnd)))
                implicitPeriod = ImplicitPeriodPreceding(text, start.Index);
            if (ParseTimeWithImplicitPeriod(start.Value, implicitPeriod) is not { } startTime ||
                ParseRangeEnd(start.Value, end.Value, implicitPeriod) is not { } endTime ||
                endTime <= startTime) continue;
            yield return (startTime, endTime);
            previousEnd = end.Index + end.Length;
            index++;
        }
    }

    internal static TimeOnly? ReadSingleQuotedClock(string quote, bool allowEndOfDay)
    {
        var matches = TimeToken.Matches(quote);
        return matches.Count == 1
            ? ParseTimeWithImplicitPeriod(matches[0].Value, ImplicitPeriodPreceding(quote, matches[0].Index), allowEndOfDay)
            : null;
    }

    internal static string? ReadStoredAllDayWording(AcademicCandidate candidate, string quote, DateTimeOffset sentAt)
    {
        if (candidate.Date is not { } date || candidate.Time is not null || candidate.ScheduleWording is not null ||
            candidate.DateOptions is not null || candidate.UnrepresentableRange is not null || !AllDayWording.IsMatch(quote)) return null;
        var sentDay = DateOnly.FromDateTime(sentAt.ToOffset(BeijingOffset).DateTime);
        var schedule = ReadSchedule(quote, quote, candidate.Kind, candidate.Change, sentDay, candidate.Title);
        return schedule.Date == date && schedule.Time is null && schedule.Wording is "全天" or "整天" or "全日"
            ? schedule.Wording : null;
    }

    internal static bool IsBeforeDateBoundary(string wording) => BareDateBoundary.IsMatch(wording) &&
        !wording.StartsWith("今早", StringComparison.Ordinal) && !wording.StartsWith("今晚", StringComparison.Ordinal) &&
        !wording.StartsWith("明早", StringComparison.Ordinal) && !wording.StartsWith("明晚", StringComparison.Ordinal) &&
        !wording.StartsWith("后晚", StringComparison.Ordinal);
}
