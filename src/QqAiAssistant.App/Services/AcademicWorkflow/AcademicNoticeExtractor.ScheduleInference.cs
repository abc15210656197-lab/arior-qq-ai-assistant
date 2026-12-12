using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static readonly Regex DateListSeparator = Pattern(@"^\s*(?:[、，,／/]|或(?:者)?|和|及|以及|与)\s*$");

    private static readonly Regex SeparateItem = Pattern("另[：:]|另有|另外|此外|还有|至于|分别|第[一二三四五六七八九十][、：:]");

    private static readonly Regex TimeRange = Pattern(@"^\s*(?:至|到|[-~—–～]{1,2})\s*$");
    private static readonly Regex OvernightTimeRange = Pattern(@"^\s*(?:至|到|[-~—–～]{1,2})\s*(?:次日|翌日)\s*$");

    private static DateChoiceEvidence? ReadDateOptions(string quote, string message, DateOnly localDate)
    {
        var context = FindQuoteContext(quote, message, 0);
        var repeated = message.IndexOf(quote, context.AbsoluteStart + quote.Length, StringComparison.Ordinal) >= 0;
        var evidence = repeated ? quote : IncludeLabeledScheduleLines(context, message).Clause;
        if (!IsText(evidence, 2400, multiline: true) || SeparateItem.IsMatch(evidence)) return null;

        var options = new Dictionary<DateOnly, string>();
        var seenSchedule = false;
        foreach (var line in evidence.Split(ClauseBreaks, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!ScheduleLine.IsMatch(line) || PriorSchedule.IsMatch(line) || Reschedule.IsMatch(line) || Cancellation.IsMatch(line))
                continue;
            var withoutWeekdays = DateAnnotation.Replace(line, "");
            var dates = ScheduleDateTokens(withoutWeekdays, OptionDateToken);
            if (dates.Length == 0 || IsTaskDeadline(withoutWeekdays, dates[0])) continue;
            // A list in one schedule field can represent a multi-day arrangement. Dates spread over
            // unrelated clauses, independent deadlines or a range have different semantics.
            if (seenSchedule || dates.Length > MaximumDateOptions) return null;
            seenSchedule = true;
            if (dates.Length < 2) continue;
            DateOnly? previous = null;
            var previousEnd = 0;
            foreach (Match match in dates)
            {
                if (IsTaskDeadline(withoutWeekdays, match) || previous is not null &&
                    !DateListSeparator.IsMatch(withoutWeekdays.AsSpan(previousEnd, match.Index - previousEnd))) return null;
                var date = ParseDate(match.Value, localDate);
                if (date is null && match.Groups["listDay"].Success && previous is { } prior)
                {
                    var day = ReadNumber(match, "listDay");
                    if (day >= prior.Day && day <= DateTime.DaysInMonth(prior.Year, prior.Month))
                        date = new(prior.Year, prior.Month, day);
                }
                if (date is null || date < localDate || !options.TryAdd(date.Value, match.Value)) return null;
                previous = date;
                previousEnd = match.Index + match.Length;
            }
        }
        return options.Count > 1 ? new(options.Keys.Order().ToImmutableArray(), options, evidence.Trim()) : null;
    }

    private static bool DateOptionsMatch(DateOptionReply?[] proposed, DateChoiceEvidence grounded)
    {
        if (proposed.Length != grounded.Dates.Length) return false;
        var matched = new HashSet<DateOnly>();
        foreach (var option in proposed)
        {
            if (option is null || !DateOnly.TryParseExact(option.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date) || !grounded.Quotes.TryGetValue(date, out var quote) ||
                option.DateQuote != quote || !matched.Add(date)) return false;
        }
        return true;
    }

    private sealed record DateChoiceEvidence(ImmutableArray<DateOnly> Dates, IReadOnlyDictionary<DateOnly, string> Quotes, string Evidence);

    private static ScheduleEvidence ReadSchedule(string quote, string message, AcademicItemKind kind,
        AcademicChange change, DateOnly localDate, string? topic = null)
    {
        if (change == AcademicChange.Cancel) return default;
        var context = FindQuoteContext(quote, message, 0);
        var repeated = message.IndexOf(quote, context.AbsoluteStart + quote.Length, StringComparison.Ordinal) >= 0;
        // A model may include a later, separate instruction with the deadline-bearing
        // action. Re-anchor on the first action instead of widening across that instruction.
        if (!repeated && kind == AcademicItemKind.Task && change == AcademicChange.Create &&
            quote.IndexOfAny(ClauseBreaks) is > 0 and var split && SeparateItem.IsMatch(quote.AsSpan(split + 1)))
        {
            var firstAction = quote[..split].TrimEnd();
            if (firstAction.Length != 0 && (topic is null || firstAction.Contains(topic, StringComparison.Ordinal) ||
                !quote.Contains(topic, StringComparison.Ordinal)))
            {
                var bounded = ReadSchedule(firstAction, message, kind, change, localDate, topic);
                if (bounded.Time == AcademicClockTime.EndOfDay)
                    return bounded with { Evidence = bounded.Evidence ?? firstAction };
            }
        }
        if (!repeated) context = IncludeLabeledScheduleLines(context, message);
        if (!repeated && kind == AcademicItemKind.Event && change == AcademicChange.Create)
            context = IncludeAnnouncementScheduleFields(context, message, topic, localDate);
        var clause = context.Clause;
        var update = change == AcademicChange.Update ? Reschedule.Match(quote) : Match.Empty;
        if (change == AcademicChange.Update && !update.Success) return default;
        var allDates = ScheduleDateTokens(clause);
        if (change == AcademicChange.Create && allDates.Length > 1 && clause.IndexOfAny(SegmentBreaks) >= 0 &&
            topic is { Length: >= 2 } && quote.IndexOf(topic, StringComparison.Ordinal) is var subject && subject >= 0 &&
            quote.IndexOf(topic, subject + topic.Length, StringComparison.Ordinal) < 0)
        {
            var offset = context.Offset + subject;
            var narrowed = context with { Offset = offset, EndOffset = offset + topic.Length, AbsoluteStart = context.AbsoluteStart + subject };
            // A multi-sentence signup notice often puts the event title + event date in sentence 1 and an explicit
            // "报名截止到..." deadline in a later sentence of the same quote. Do not narrow onto the title when doing
            // so drops the quote's only explicit deadline statement.
            var keepMultiSentenceDeadline = kind == AcademicItemKind.Task &&
                DeadlineStatement.IsMatch(quote) &&
                quote.IndexOfAny(['。', '！', '!', '；', ';', '\r', '\n']) >= 0 &&
                !allDates.Any(match => IsDateConnectedToQuote(clause, narrowed, match) && IsTaskDeadline(clause, match)) &&
                allDates.Where(match => IsWithin(match, context.Offset, context.EndOffset) && IsTaskDeadline(clause, match))
                    .Select(match => ParseDate(match.Value, localDate)).OfType<DateOnly>().Distinct().Take(2).Count() == 1;
            if (!keepMultiSentenceDeadline) context = narrowed;
        }
        var canWiden = !repeated && clause.Length <= 2400 && !SeparateItem.IsMatch(clause);
        var from = update.Success ? context.Offset + update.Index + update.Length : canWiden ? 0 : context.Offset;
        var to = canWiden ? clause.Length : context.EndOffset;
        var dates = allDates.Where(match => IsWithin(match, from, to) && (IsDateConnectedToQuote(clause, context, match) ||
                kind == AcademicItemKind.Task && allDates.Length == 1 && IsWrappedDeadlineConnectedToQuote(clause, context, match)))
            .Select(match => (Match: match, Date: ParseDate(match.Value, localDate),
                Deadline: IsTaskDeadline(clause, match)))
            .Where(item => item.Date is not null)
            .ToArray();
        if (dates.Length > 0)
        {
            var possibleRangeEnds = ScheduleDateTokens(clause, OptionDateToken);
            foreach (var (match, day, _) in dates)
            {
                if (day is not { } rangeStart || FindDateRangeEnd(clause, match, rangeStart, localDate, to, possibleRangeEnds) is not { } rangeEnd)
                    continue;
                var endsAt = rangeEnd.Day <= rangeStart ? null : rangeEnd.HasStartClock
                    ? ReadDateRangeBoundary(clause, rangeEnd.Token, rangeEnd.Day, to)
                    : NextDayBoundary(rangeEnd.Day, TimeOnly.MinValue);
                return new(day, match.Value, null, null, null, null, clause.Trim(), false, UnrepresentableRange: new(endsAt));
            }
        }
        dates = dates.Where(item => item.Date >= localDate).ToArray();
        var scheduleRoleMatches = true;
        if (change == AcademicChange.Create)
        {
            var roleDates = dates.Where(item => item.Deadline == (kind == AcademicItemKind.Task)).ToArray();
            scheduleRoleMatches = roleDates.Length > 0;
            if (scheduleRoleMatches) dates = roleDates;
        }
        if (dates.Length == 0)
            return change == AcademicChange.Create && allDates.Length == 0 ? ReadUndatedWording(context) : default;
        if (dates.Select(item => item.Date).Distinct().Skip(1).Any()) return default;
        var selected = dates.FirstOrDefault(item => IsWithin(item.Match, context.Offset, context.EndOffset));
        if (selected.Match is null) selected = dates[0];
        if (HasConflictingDateAnnotation(clause, selected.Match, selected.Date!.Value, localDate)) return default;

        var otherDates = allDates.Where(match => IsWithin(match, from, to) && ParseDate(match.Value, localDate) != selected.Date)
            .ToArray();
        var after = selected.Match.Index + selected.Match.Length;
        var nearestNextDate = otherDates.FirstOrDefault(match => match.Index > selected.Match.Index);
        if (otherDates.Length != 0) from = after;
        if (nearestNextDate is not null) to = nearestNextDate.Index;
        var times = new List<Match>();
        foreach (Match clock in TimeToken.Matches(clause))
        {
            if (!IsWithin(clock, from, to)) continue;
            if (IsClockConnectedToDate(clause, selected.Match, clock) ||
                times.Count > 0 && HasClockRangeSeparator(clause, times[^1], clock)) times.Add(clock);
        }
        var implicitPeriod = times.Count > 0 && IsClockImmediatelyAfterDate(clause, selected.Match, times[0])
            ? ImplicitPeriodOfDate(selected.Match.Value) : null;
        var time = times.Count == 1
            ? ParseTimeWithImplicitPeriod(times[0].Value, implicitPeriod, allowEndOfDay: kind == AcademicItemKind.Task && selected.Deadline)
            : null;
        TimeOnly? endTime = null;
        if (times is [var start, var end])
        {
            var afterStart = start.Index + start.Length;
            var separator = clause.AsSpan(afterStart, end.Index - afterStart);
            var overnight = OvernightTimeRange.IsMatch(separator);
            if (overnight || TimeRange.IsMatch(separator))
            {
                var possibleStart = ParseTimeWithImplicitPeriod(start.Value, implicitPeriod);
                var possibleEnd = overnight ? ParseTime(end.Value) : ParseRangeEnd(start.Value, end.Value, implicitPeriod);
                // EndTime has no date of its own. Keep incomplete or overnight ranges for review.
                if (overnight || possibleStart is null || possibleEnd is null || possibleEnd <= possibleStart)
                {
                    var endsAt = ReadClockRangeBoundary(selected.Date!.Value, start.Value, end.Value, overnight, possibleStart, possibleEnd);
                    return new(selected.Date, selected.Match.Value, null, start.Value, null, end.Value, clause.Trim(), true,
                        UnrepresentableRange: new(endsAt));
                }
                time = possibleStart;
                endTime = possibleEnd;
            }
        }
        // A misclassified legacy item can still be corrected to review when the exact interval is unrepresentable.
        if (!scheduleRoleMatches) return default;
        var wording = times.Count == 0 ? ReadDatedWording(clause, selected.Match, to) : null;
        var extendsQuote = !IsWithin(selected.Match, context.Offset, context.EndOffset) ||
            times.Any(match => !IsWithin(match, context.Offset, context.EndOffset)) ||
            wording is not null && !quote.Contains(wording, StringComparison.Ordinal);
        return new(selected.Date, selected.Match.Value, time, time is null ? null : times[0].Value,
            endTime, endTime is null ? null : times[1].Value, extendsQuote ? clause.Trim() : null, times.Count > 0, wording,
            AmbiguousMidnight: times.Count == 1 && IsAmbiguousMidnight(times[0], implicitPeriod));
    }

    private static (DateOnly Day, Match Token, bool HasStartClock)? FindDateRangeEnd(string clause, Match start,
        DateOnly startDay, DateOnly localDate, int limit, IReadOnlyList<Match> possibleEnds)
    {
        var afterStart = SkipDateAnnotation(clause, start.Index + start.Length);
        var clock = TimeToken.Match(clause, afterStart);
        var hasStartClock = IsAdjacent(clause, afterStart, clock);
        if (hasStartClock) afterStart = clock.Index + clock.Length;
        var end = possibleEnds.FirstOrDefault(match => match.Index >= afterStart);
        if (end is null || end.Index + end.Length > limit ||
            !TimeRange.IsMatch(clause.AsSpan(afterStart, end.Index - afterStart))) return null;
        var endDay = ParseDate(end.Value, localDate);
        if (endDay is null && end.Groups["listDay"].Success)
        {
            var day = ReadNumber(end, "listDay");
            if (day >= 1 && day <= DateTime.DaysInMonth(startDay.Year, startDay.Month))
                endDay = new(startDay.Year, startDay.Month, day);
        }
        return endDay is { } dayAtEnd && dayAtEnd != startDay ? (dayAtEnd, end, hasStartClock) : null;
    }

    private static DateTimeOffset? ReadDateRangeBoundary(string clause, Match endDate, DateOnly day, int limit)
    {
        var afterDate = SkipDateAnnotation(clause, endDate.Index + endDate.Length);
        var clock = TimeToken.Match(clause, afterDate);
        if (IsAdjacent(clause, afterDate, clock) && IsWithin(clock, afterDate, limit))
        {
            var following = TimeToken.Match(clause, clock.Index + clock.Length);
            // A daily interval can extend through the last stated date. Do not use its opening clock as the end.
            if (!following.Success || !IsWithin(following, clock.Index + clock.Length, limit) ||
                !HasClockRangeSeparator(clause, clock, following))
            {
                if (ParseTimeWithImplicitPeriod(clock.Value, ImplicitPeriodOfDate(endDate.Value)) is { } time)
                    return BeijingUtc(day, time);
            }
        }
        return NextDayBoundary(day, TimeOnly.MinValue);
    }

    private static DateTimeOffset? ReadClockRangeBoundary(DateOnly day, string start, string end, bool overnight,
        TimeOnly? startTime, TimeOnly? endTime)
    {
        var endClock = ClockTime.Match(end);
        if (IsBareColonClock(endClock) && ReadClockNumber(endClock, "hour") == 24 && ReadClockNumber(endClock, "minute") == 0)
            return day == DateOnly.MaxValue ? null : NextDayBoundary(overnight ? day.AddDays(1) : day, TimeOnly.MinValue);
        if (endTime is not { } finish) return null;
        if (overnight || startTime is { Hour: 23 } && finish.Hour == 0 &&
            IsBareColonClock(ClockTime.Match(start)) && IsBareColonClock(endClock))
            return NextDayBoundary(day, finish);
        return null;
    }

    private static bool IsBareColonClock(Match clock) => clock.Groups["colon"].Success && !clock.Groups["period"].Success;

    private static DateTimeOffset? NextDayBoundary(DateOnly day, TimeOnly time) =>
        day == DateOnly.MaxValue ? null : BeijingUtc(day.AddDays(1), time);

    private static DateTimeOffset? BeijingUtc(DateOnly day, TimeOnly time) =>
        day == DateOnly.MinValue && time.ToTimeSpan() < BeijingOffset ? null : new DateTimeOffset(day.ToDateTime(time), BeijingOffset).ToUniversalTime();

    private static bool HasClockRangeSeparator(string clause, Match start, Match end)
    {
        var after = start.Index + start.Length;
        var separator = clause.AsSpan(after, end.Index - after);
        return TimeRange.IsMatch(separator) || OvernightTimeRange.IsMatch(separator);
    }

    private static Match[] ScheduleDateTokens(string clause, Regex? datePattern = null)
    {
        var dates = new List<Match>();
        var clocks = TimeToken.Matches(clause);
        var clockIndex = 0;
        foreach (Match match in (datePattern ?? DateToken).Matches(clause))
        {
            // A hyphenated clock range can contain a false short date, e.g. 30-14 in 10:30-14:00.
            while (clockIndex < clocks.Count && clocks[clockIndex].Index + clocks[clockIndex].Length <= match.Index)
                clockIndex++;
            if (clockIndex < clocks.Count && clocks[clockIndex].Index < match.Index + match.Length) continue;
            if (dates.Count > 0 && AbsoluteDate.IsMatch(dates[^1].Value) &&
                match.Index < SkipDateAnnotation(clause, dates[^1].Index + dates[^1].Length)) continue;
            dates.Add(match);
        }
        return dates.ToArray();
    }

    private static int SkipDateAnnotation(string clause, int after)
    {
        var annotation = DateAnnotation.Match(clause, after);
        return IsAdjacent(clause, after, annotation) ? annotation.Index + annotation.Length : after;
    }

    private static bool IsAdjacent(string clause, int after, Match match) =>
        match.Success && clause.AsSpan(after, match.Index - after).Trim().IsEmpty;

    private static bool IsClockConnectedToDate(string clause, Match date, Match clock)
    {
        var from = date.Index < clock.Index ? date.Index + date.Length : clock.Index + clock.Length;
        var to = Math.Max(date.Index, clock.Index);
        var gap = clause.AsSpan(from, to - from);
        var lastSeparator = gap.LastIndexOfAny(SegmentBreaks);
        return lastSeparator < 0 || clock.Index > date.Index && (gap[(lastSeparator + 1)..].Trim().IsEmpty ||
            ScheduleLink.IsMatch(gap[(lastSeparator + 1)..]));
    }

    private readonly record struct ScheduleEvidence(DateOnly? Date, string? DateSource, TimeOnly? Time, string? TimeSource,
        TimeOnly? EndTime, string? EndTimeSource, string? Evidence, bool HasTimeClue, string? Wording = null,
        AcademicUnrepresentableRange? UnrepresentableRange = null, bool AmbiguousMidnight = false);
}
