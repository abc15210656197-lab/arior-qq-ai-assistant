using System.Globalization;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static readonly Regex DateAnnotation = Pattern(
        @"[（(](?:(?:本|这|下|上)?(?:周|星期|礼拜))[一二三四五六日天][）)]|[（(](?<relative>今天|今日|今早|今晚|明天|明日|明早|明晚|大?后天|后晚)[）)]");

    private const string WrittenDatePattern =
        @"(?:(?<year>[0-9０-９]{4})[ \t]*年[ \t]*|(?<relativeYear>今年|明年|来年|后年)[ \t]*)?(?<month>[0-9０-９]{1,2})[ \t]*月[ \t]*(?<day>[0-9０-９]{1,2})(?:[ \t]*[日号])?";
    private const string DateSeparator = @"[-/.．\u2010\u2011\u2012\u2013\u2014\uFF0D]";
    private const string NumericDatePattern =
        @"(?:(?<year>[0-9０-９]{4})" + DateSeparator + @")?(?<month>[0-9０-９]{1,2})" + DateSeparator + @"(?<day>[0-9０-９]{1,2})";
    private const string AbsoluteDatePattern = WrittenDatePattern + "|" + NumericDatePattern;
    private static readonly Regex AbsoluteDate = Pattern("^(?:" + AbsoluteDatePattern + ")$");
    private const string RelativeDatePattern = "今天|今日|今早|今晚|明天|明日|明早|明晚|大?后天|后晚|(?:上上|下下|上|本|这|下)?(?:周|星期|礼拜)[一二三四五六日天]";
    // Bound numeric components when scanning prose. A room like 1-304 must never supply January 30.
    // The fixed-width lookarounds require the standard regex engine; all numeric components are bounded.
    private const string InTextDatePattern = WrittenDatePattern + @"|(?<![0-9０-９])(?:" +
        NumericDatePattern + @")(?![0-9０-９])|" + RelativeDatePattern;
    private static readonly Regex DateToken = new(InTextDatePattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex OptionDateToken = new(InTextDatePattern + @"|(?<![0-9０-９])(?<listDay>[0-9０-９]{1,2})[日号]",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex WeekDate = Pattern(@"^(?<week>上上|下下|上|本|这|下)?(?:周|星期|礼拜)(?<day>[一二三四五六日天])$");
    private const string ClockTimePattern =
        // Also "7pm", "7:30 p.m.", "19点一刻", "下午16： 00" (optional spaces around colon), and 清晨/早晨/午后/晚间/夜间/夜里.
        @"(?:(?<period>凌晨|清晨|早晨|早上|上午|中午|午后|下午|傍晚|晚间|晚上|夜间|夜里|(?<![最不更稍较太过今明后])晚)\s*)?(?:(?:(?<hour>[0-9０-９]{1,2})\s*(?<colon>[:：])\s*(?<minute>[0-9０-９]{2})|(?<hour>[0-9０-９]{1,2}|[零〇一二两三四五六七八九十]{1,3})[点时](?:(?<minute>[0-9０-９]{1,2})分?|(?<minute>[零〇一二两三四五六七八九十]{1,3})分|(?<half>半)|(?<quarter>一刻|三刻))?)(?:\s*(?<meridiem>[aApP])\.?[mM]\.?)?|(?<hour>[0-9０-９]{1,2})\s*(?<meridiem>[aApP])\.?[mM]\.?)";
    // The single-character evening prefix has a boundary check so 最晚7:00 remains a deadline at 07:00.
    private static readonly Regex ClockTime = new("^" + ClockTimePattern + "$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex TimeToken = new(ClockTimePattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static DateOnly? UseInferredDate(string? value, string? quote, ScheduleEvidence inferred) =>
        (quote is null || MatchesDateQuote(quote, inferred.DateSource, inferred.Wording)) &&
        (value is null || DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expected) &&
            expected == inferred.Date) ? inferred.Date : null;

    private static bool MatchesDateQuote(string quote, string? source, string? wording)
    {
        if (quote == source || quote == wording) return true;
        if (source is null || !quote.StartsWith(source, StringComparison.Ordinal)) return false;
        var rest = quote[source.Length..].Trim();
        return rest.Length > 0 && DateAnnotation.Match(rest) is { Success: true, Index: 0 } match && match.Length == rest.Length;
    }

    private static bool HasConflictingDateAnnotation(string clause, Match dateToken, DateOnly date, DateOnly localDate)
    {
        var after = dateToken.Index + dateToken.Length;
        var annotation = DateAnnotation.Match(clause, after);
        if (!IsAdjacent(clause, after, annotation) || !annotation.Groups["relative"].Success) return false;
        var relative = ParseDate(annotation.Groups["relative"].Value, localDate);
        return relative is { } annotatedDay && annotatedDay != date;
    }

    private static TimeOnly? UseInferredTime(string? value, string? quote, TimeOnly? time, string? source) =>
        (quote is null || MatchesInferredClockQuote(quote, source)) &&
        (value is null || ParseModelTime(value, allowEndOfDay: time == AcademicClockTime.EndOfDay) is { } expected &&
            expected == time) ? time : null;

    private static bool MatchesInferredClockQuote(string quote, string? source)
    {
        if (source is null) return false;
        if (quote == source) return true;
        if (quote.Length > 2 && ImplicitPeriodOfDate(quote[..2]) is not null &&
            quote.AsSpan(2).TrimStart().SequenceEqual(source.AsSpan()))
            return true;
        // The cited clock may omit its day period. Compare the complete clock body, while
        // the inferred value above still comes from the full source (e.g. 下午4:10 = 16:10).
        var clock = ClockTime.Match(source);
        return clock.Success && clock.Groups["period"].Success &&
            source.AsSpan(clock.Groups["hour"].Index).SequenceEqual(quote.AsSpan());
    }

    private static DateOnly? GroundedDate(string? value, string? dateQuote, QuoteContext context, DateOnly localDate)
    {
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expected) ||
            !IsText(dateQuote, 48)) return null;
        var matched = ScheduleDateTokens(context.Clause).FirstOrDefault(match =>
            IsWithin(match, context.Offset, context.EndOffset) &&
            MatchesDateQuote(dateQuote, match.Value, null) &&
            context.Clause.AsSpan(match.Index).StartsWith(dateQuote, StringComparison.Ordinal));
        if (matched is null || ParseDate(matched.Value, localDate) != expected) return null;
        return HasConflictingDateAnnotation(context.Clause, matched, expected, localDate) ? null : expected;
    }

    private static DateOnly? ParseDate(string source, DateOnly localDate)
    {
        var explicitDate = AbsoluteDate.Match(source);
        if (explicitDate.Success)
        {
            var year = explicitDate.Groups["year"].Success ? ReadNumber(explicitDate, "year") :
                localDate.Year + (explicitDate.Groups["relativeYear"].Value switch { "明年" or "来年" => 1, "后年" => 2, _ => 0 });
            var formatted = FormattableString.Invariant($"{year:D4}-{ReadNumber(explicitDate, "month"):D2}-{ReadNumber(explicitDate, "day"):D2}");
            if (!DateOnly.TryParseExact(formatted, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return null;
            // "1月5日" written in late December means next January, not eleven months ago.
            if (!explicitDate.Groups["year"].Success && explicitDate.Groups["relativeYear"].Value.Length == 0 &&
                date.DayNumber < localDate.DayNumber - 183 && year < DateOnly.MaxValue.Year &&
                DateOnly.TryParseExact(FormattableString.Invariant($"{year + 1:D4}{formatted[4..]}"), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var nextYear))
                return nextYear;
            return date;
        }
        var delta = source switch
        {
            "今天" or "今日" or "今早" or "今晚" => 0,
            "明天" or "明日" or "明早" or "明晚" => 1,
            "后天" or "后晚" => 2,
            "大后天" => 3,
            _ => int.MinValue
        };
        if (delta == int.MinValue)
        {
            var week = WeekDate.Match(source);
            if (!week.Success) return null;
            var dayIndex = "一二三四五六日天".IndexOf(week.Groups["day"].Value[0]);
            var todayIndex = ((int)localDate.DayOfWeek + 6) % 7;
            var weekdayDifference = Math.Min(6, dayIndex) - todayIndex;
            delta = week.Groups["week"].Value switch
            {
                "上上" => weekdayDifference - 14,
                "上" => weekdayDifference - 7,
                "下下" => weekdayDifference + 14,
                "下" => weekdayDifference + 7,
                "" => (weekdayDifference + 7) % 7,
                _ => weekdayDifference
            };
        }
        var dayNumber = localDate.DayNumber + delta;
        return dayNumber >= DateOnly.MinValue.DayNumber && dayNumber <= DateOnly.MaxValue.DayNumber
            ? DateOnly.FromDayNumber(dayNumber) : null;
    }

    private static TimeOnly? ParseModelTime(string? value, bool allowEndOfDay) =>
        allowEndOfDay && value == AcademicClockTime.EndOfDayText ? AcademicClockTime.EndOfDay :
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

    private static TimeOnly? GroundedTime(string? value, string? timeQuote, QuoteContext context, bool allowEndOfDay = false)
    {
        if (ParseModelTime(value, allowEndOfDay) is not { } expected || !IsText(timeQuote, 48)) return null;
        string? prefixedDay = timeQuote.Length > 2 && ImplicitPeriodOfDate(timeQuote[..2]) is not null ? timeQuote[..2] : null;
        var strippedQuote = prefixedDay is not null ? timeQuote[2..].TrimStart() : timeQuote;
        foreach (Match match in TimeToken.Matches(context.Clause))
        {
            if (match.Index < context.Offset || match.Index + match.Length > context.EndOffset) continue;
            if (match.Value != strippedQuote) continue;
            var implicitPeriod = ImplicitPeriodPreceding(context.Clause, match.Index);
            if (prefixedDay is not null && implicitPeriod != ImplicitPeriodOfDate(prefixedDay)) continue;
            if (ParseTimeWithImplicitPeriod(match.Value, implicitPeriod, allowEndOfDay) == expected) return expected;
        }
        return null;
    }

    private static string? ImplicitPeriodOfDate(string? dateToken) => dateToken switch
    {
        "今晚" or "明晚" or "后晚" => "晚上",
        "今早" or "明早" => "早上",
        _ => null
    };

    private static bool IsClockImmediatelyAfterDate(string clause, Match date, Match clock) =>
        clock.Index >= date.Index + date.Length &&
        IsAdjacent(clause, SkipDateAnnotation(clause, date.Index + date.Length), clock);

    private static string? ImplicitPeriodPreceding(string clause, int clockIndex)
    {
        var end = clockIndex;
        while (end > 0 && char.IsWhiteSpace(clause[end - 1])) end--;
        if (end < 2) return null;
        return ImplicitPeriodOfDate(clause.Substring(end - 2, 2));
    }

    private static bool IsAmbiguousMidnight(Match clock, string? implicitPeriod) =>
        !clock.Groups["meridiem"].Success && ReadClockNumber(clock, "hour") == 12 &&
        (clock.Groups["period"].Success ? clock.Groups["period"].Value : implicitPeriod)
            is "晚上" or "晚间" or "夜间" or "夜里" or "晚" or "傍晚";

    private static TimeOnly? ParseTimeWithImplicitPeriod(string source, string? implicitPeriod, bool allowEndOfDay = false)
    {
        // In “明晚 8:30” the period belongs to the date token. Apply it before a bare colon
        // clock can be accepted as 08:30. Explicit periods and 24-hour times keep their own reading.
        if (implicitPeriod is not null && ClockTime.Match(source) is { Success: true } clock &&
            !clock.Groups["period"].Success && !clock.Groups["meridiem"].Success)
        {
            if (IsAmbiguousMidnight(clock, implicitPeriod)) return null;
            if (ReadClockNumber(clock, "hour") is > 0 and < 12)
                return ParseTime(implicitPeriod + source, allowEndOfDay);
        }
        return ParseTime(source, allowEndOfDay);
    }

    private static bool IsShortEvening(string? clock) => clock is not null && ClockTime.Match(clock).Groups["period"].Value == "晚";

    private static TimeOnly? ParseTime(string source, bool allowEndOfDay = false)
    {
        var clock = ClockTime.Match(source);
        if (!clock.Success) return null;
        var hour = ReadClockNumber(clock, "hour");
        var minute = clock.Groups["minute"].Success ? ReadClockNumber(clock, "minute") : clock.Groups["half"].Success ? 30 :
            clock.Groups["quarter"].Success ? (clock.Groups["quarter"].Value == "一刻" ? 15 : 45) : 0;
        if (allowEndOfDay && IsBareColonClock(clock) && hour == 24 && minute == 0) return AcademicClockTime.EndOfDay;
        var period = clock.Groups["period"].Value switch
        {
            "清晨" or "早晨" => "早上",
            "午后" => "下午",
            "晚间" or "夜间" or "夜里" or "晚" => "晚上",
            var other => other
        };
        if (clock.Groups["meridiem"].Success)
        {
            // "7pm", "12 a.m.": a twelve-hour clock with its own half of the day; a day period must agree with it.
            var afternoon = clock.Groups["meridiem"].Value is "p" or "P";
            if (hour is < 1 or > 12 || period.Length != 0 && (period is "下午" or "傍晚" or "晚上") != afternoon) return null;
            hour = afternoon ? hour % 12 + 12 : hour % 12;
            return minute is >= 0 and < 60 ? new TimeOnly(hour, minute) : null;
        }
        if (period == "中午")
        {
            if (hour is < 1 or > 23) return null;
            // "中午11:10" is 11:10 before noon, never 23:10 at night; only 1..9 after "中午" shift to PM.
            if (hour < 10) hour += 12;
        }
        else if (period is "下午" or "傍晚" or "晚上")
        {
            if (hour is < 1 or > 23) return null;
            // "晚上12点" is midnight, never noon; it is ambiguous about the day, so it is not taken as a time.
            if (hour == 12 && period is "晚上" or "傍晚") return null;
            if (hour < 12) hour += 12;
        }
        else if (period is "凌晨" or "早上" or "上午")
        {
            if (hour == 12 && period == "凌晨") hour = 0;
            if (hour >= 12) return null;
        }
        else if (hour is > 0 and < 12 && !clock.Groups["colon"].Success)
            return null;
        return hour is >= 0 and < 24 && minute is >= 0 and < 60 ? new TimeOnly(hour, minute) : null;
    }

    private static TimeOnly? ParseRangeEnd(string start, string end, string? implicitPeriod = null)
    {
        var period = ClockTime.Match(start).Groups["period"].Value;
        return ParseTimeWithImplicitPeriod(end, period.Length == 0 ? implicitPeriod : period);
    }

    private static int ReadClockNumber(Match clock, string group)
    {
        var digits = clock.Groups[group].ValueSpan;
        if (digits[0] is >= '0' and <= '9' or >= '０' and <= '９') return ReadNumber(clock, group);
        if (digits.Length == 1) return digits[0] == '十' ? 10 : ChineseDigit(digits[0]);
        if (digits.Length == 2 && digits[0] is '零' or '〇') return ChineseDigit(digits[1]);
        var tens = digits.IndexOf('十');
        if (tens is not (0 or 1) || digits.Length > tens + 2) return -1;
        var high = tens == 0 ? 1 : ChineseDigit(digits[0]);
        var low = digits.Length == tens + 1 ? 0 : ChineseDigit(digits[^1]);
        return high > 0 && low >= 0 ? high * 10 + low : -1;
    }

    private static int ChineseDigit(char digit) => digit switch
    {
        '〇' => 0,
        '两' => 2,
        _ => "零一二三四五六七八九".IndexOf(digit)
    };

    private static int ReadNumber(Match match, string group)
    {
        var number = 0;
        foreach (var character in match.Groups[group].ValueSpan)
            number = number * 10 + (character >= '０' ? character - '０' : character - '0');
        return number;
    }

    private static Regex Pattern(string pattern) =>
        new(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
}
