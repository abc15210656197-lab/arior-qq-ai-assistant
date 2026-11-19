using System.Globalization;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed record NjuTimetableImport(string TermId, string TermName, AcademicCourseOccurrence[] Occurrences)
{
    public const string SourceUrl = "https://ehallapp.nju.edu.cn/jwapp/sys/wdkb/";
    public const string KnownTerm = "2026-2027-1";
    public static readonly DateOnly KnownFirstMonday = new(2026, 8, 24);

    private static readonly Regex Term = new(@"(?<year>\d{4})\s*[-–]\s*(?<next>\d{4})\s*学年\s*第\s*(?<term>[12])\s*学期");
    private static readonly Regex Period = new(@"第\s*(?<number>\d{1,2})\s*节\s*[(（]\s*(?<start>\d{1,2}:\d{2})\s*[~～—–-]\s*(?<end>\d{1,2}:\d{2})\s*[)）]");
    private static readonly Regex Card = new(@"^[ \u00a0]*(?<code>[0-9][0-9A-Z]{5,11})(?:[ \u00a0]+|[ \u00a0]*\n[ \u00a0]*|(?=[^\x00-\x7F]))(?<course>[^\n]+)$", RegexOptions.Multiline);
    private static readonly Regex Slot = new(@"^周(?<day>[一二三四五六日天])\s*(?<first>\d{1,2})(?:\s*[-–—]\s*(?<last>\d{1,2}))?\s*节\s*(?<weeks>.+)周\s*$");
    private static readonly Regex WeekRange = new(@"^(?<first>\d{1,2})(?:\s*[-–—]\s*(?<last>\d{1,2}))?(?:\s*[(（]?(?<parity>[单双])(?:周)?[)）]?)?$");

    public static NjuTimetableImport Parse(string text, DateOnly firstMonday)
    {
        if (text.Length > 200_000) throw new FormatException("请只复制南大「我的课表」页面。");
        text = text.Replace("\r", "").Replace('\t', '\n');
        var term = Term.Match(text);
        if (!term.Success || Regex.IsMatch(text, @"切换为\s*[:：]\s*学期课表"))
            throw new FormatException("请切换到学期课表，并复制包含学期、节次和课程的完整页面。");
        var year = Number(term, "year");
        var semester = Number(term, "term");
        var termId = $"{year}-{year + 1}-{semester}";
        if (year != Number(term, "next") - 1 || firstMonday.DayOfWeek != DayOfWeek.Monday ||
            Math.Abs(firstMonday.Year - year) > 1 || termId == KnownTerm && firstMonday != KnownFirstMonday)
            throw new FormatException("请核对教务校历中的教学第 1 周周一。");

        var periods = new Dictionary<int, (TimeOnly Start, TimeOnly End)>();
        foreach (Match match in Period.Matches(text))
        {
            var times = (TimeOnly.ParseExact(match.Groups["start"].Value, "H:mm", CultureInfo.InvariantCulture),
                TimeOnly.ParseExact(match.Groups["end"].Value, "H:mm", CultureInfo.InvariantCulture));
            var number = Number(match, "number");
            if (times.Item1 >= times.Item2 || periods.TryGetValue(number, out var existing) && existing != times)
                throw new FormatException("课表包含冲突的节次时间。");
            periods[number] = times;
        }

        var cards = Card.Matches(text);
        var courses = new HashSet<AcademicCourseOccurrence>();
        var parsedSlots = 0;
        for (var i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            var end = i + 1 < cards.Count ? cards[i + 1].Index : text.Length;
            var lines = text[(card.Index + card.Length)..end].Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            for (var line = 0; line < lines.Length; line++)
            {
                var slot = Slot.Match(lines[line]);
                if (!slot.Success) continue;
                parsedSlots++;
                var first = Number(slot, "first");
                var last = slot.Groups["last"].Success ? Number(slot, "last") : first;
                if (first > last || !periods.TryGetValue(first, out var start) || !periods.TryGetValue(last, out var finish))
                    throw new FormatException("缺少课程对应的节次时间，请复制课表的完整内容。");
                var day = "一二三四五六日天".IndexOf(slot.Groups["day"].Value, StringComparison.Ordinal);
                var teacher = line == 1 ? lines[0] : null;
                var location = line + 1 < lines.Length ? lines[line + 1] : null;
                if (location is not null && (Period.IsMatch(location) || Slot.IsMatch(location) || location.StartsWith("后续调课", StringComparison.Ordinal))) location = null;
                foreach (var week in Weeks(slot.Groups["weeks"].Value))
                {
                    var date = firstMonday.AddDays(7 * (week - 1) + Math.Min(day, 6));
                    if (termId == KnownTerm)
                    {
                        if (AdjustKnownDate(date) is not { } adjusted) continue;
                        date = adjusted;
                    }
                    courses.Add(new(card.Groups["course"].Value.Trim(), date, start.Start, finish.End,
                        LocationInWeek(location, week), teacher, card.Groups["code"].Value,
                        TeachingWeek: week, StartPeriod: first, EndPeriod: last));
                }
            }
        }

        var totalSlots = text.Split('\n').Count(line => Slot.IsMatch(line.Trim()));
        var unmatchedSlots = text.Split('\n').Any(line => Regex.IsMatch(line.Trim(), @"^周[一二三四五六日天]\s*\d.*节") && !Slot.IsMatch(line.Trim()));
        if (courses.Count == 0 || parsedSlots != totalSlots || unmatchedSlots)
            throw new FormatException("未能完整识别课程。请重新复制南大的学期课表。");
        return new(termId, $"{year}-{year + 1}学年 第{semester}学期",
            courses.OrderBy(course => course.Date).ThenBy(course => course.StartTime).ThenBy(course => course.Course).ToArray());
    }

    private static DateOnly? AdjustKnownDate(DateOnly date) => (date.Month, date.Day) switch
    {
        (10, 6) => new DateOnly(2026, 9, 20),
        (10, 7) => new DateOnly(2026, 10, 10),
        (10, >= 1 and <= 5) or (9, >= 25 and <= 27) => null,
        _ => date
    };

    private static string? LocationInWeek(string? location, int week)
    {
        if (location is null || !Regex.IsMatch(location, @"\d+周\s*[:：]")) return location;
        foreach (var entry in location.Split([';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split([':', '：'], 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2) throw new FormatException("课表中的分周地点格式无法识别。");
            if (Weeks(parts[0]).Contains(week)) return parts[1];
        }
        return null;
    }

    private static HashSet<int> Weeks(string text)
    {
        var result = new HashSet<int>();
        foreach (var fragment in text.Replace("第", "").Replace("周", "").Split([',', '，', '、'], StringSplitOptions.TrimEntries))
        {
            var match = WeekRange.Match(fragment);
            if (!match.Success) throw new FormatException("课表中的课程周次格式无法识别。");
            var first = Number(match, "first");
            var last = match.Groups["last"].Success ? Number(match, "last") : first;
            if (first < 1 || last < first || last > 53) throw new FormatException("课表中的课程周次超出范围。");
            var parity = match.Groups["parity"].Value;
            for (var week = first; week <= last; week++)
                if (parity.Length == 0 || week % 2 == (parity == "单" ? 1 : 0)) result.Add(week);
        }
        return result;
    }

    private static int Number(Match match, string name) => int.Parse(match.Groups[name].Value, CultureInfo.InvariantCulture);
}
