using System.Text;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal static class AcademicExamPreparation
{
    private const string ExamWords = "期中考试?|期末考试?|补考|缓考|重考|考试";
    private const string Arrangement = "(?:考场(?:安排|信息|座位|地点|编号|号|[，。；;\\r\\n]|$)|考位|准考证|(?:" + ExamWords + ")的?[^。；;\\r\\n]{0,16}(?:安排|时间|日期|地点|科目|场次|座位|信息))";
    private const string Check = "(?:查阅|查找|查看|查询|查一下|查查|查|核对|确认)";
    private static readonly Regex Exam = Pattern(ExamWords);
    private static readonly Regex Lookup = Pattern(Check + "[^。；;\\r\\n]{0,48}" + Arrangement + "|" + Arrangement + "[^。；;\\r\\n]{0,48}" + Check);
    private static readonly Regex ExplicitDeadline = Pattern(
        @"截止|截至|最晚|最迟|逾期|上课前|课前|(?:提前|考前|(?:开考|考试(?:开始)?)(?:之前|前))\s*[0-9０-９一二两三四五六七八九十半]+\s*(?:分|小时|天)|" +
        @"(?:今天|今晚|明天|明晚|后天|(?:周|星期)[一二三四五六日天]|[0-9０-９]{1,2}\s*[日号点时]|[0-9０-９]{1,2}[:：][0-9０-９]{2})(?:\s*[（(][^）)\r\n]{1,8}[）)])?\s*(?:之前|以前|前)");
    private static readonly Regex SeparateLookupDeadline = Pattern(@"(?:查询|查看|核对|确认)(?:的)?(?:截止|最迟|最晚)");
    private static readonly char[] ClauseBreaks = ['。', '！', '!', '；', ';', '\r', '\n'];
    private static readonly Regex NotExam = Pattern("考前|备考|复习|答疑|辅导|模拟|讲.{0,8}试卷|真题|阅卷|成绩|报名|准考证|安排查询|打印|待定|暂定|传闻|听说|取消");
    private static readonly Regex Section = Pattern(@"(?:第\s*)?(?<number>[0-9]{1,3})\s*(?<unit>班|组)");
    private static readonly string[] UniversalAudiences = ["全体", "全体同学", "各位同学", "同学们", "所有同学", "大家", "全班", "全体学生", "所有学生"];
    private static readonly (string Key, string[] Aliases)[] KnownCourses =
    [
        ("微积分", ["微积分"]), ("线性代数", ["线性代数", "线代"]),
        ("信息科学中的物理学", ["信息科学中的物理学", "信物"]),
        ("智能程序设计", ["智能程序设计", "智能程序设计C语言", "程序设计C语言"]),
        ("大学物理", ["大学物理", "大物"]), ("高等数学", ["高等数学", "高数"]),
        ("工业文明的社会问题", ["工业文明的社会问题"]), ("人工智能通识", ["人工智能通识"])
    ];

    // This projection is recalculated from the current exam schedule. It never saves a derived cutoff as a published deadline.
    internal static IEnumerable<AcademicItem> Project(IReadOnlyList<AcademicItem> items, Func<AcademicSource, string, bool> quoteExists)
    {
        var exams = items.Select(ExamOccurrence.From).OfType<ExamOccurrence>().ToArray();
        var byCourse = exams.Where(exam => exam.Course.Length > 0).ToLookup(exam => exam.Course, StringComparer.Ordinal);
        var byGroup = exams.SelectMany(exam => OfficialSources(exam.Item).Select(source => (source.GroupId, Exam: exam)))
            .ToLookup(entry => entry.GroupId, entry => entry.Exam, StringComparer.Ordinal);
        var evidence = new Dictionary<string, AcademicScheduleEvidence?>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var value = item.Value;
            if (item.Status is not (AcademicItemStatus.Active or AcademicItemStatus.Review or AcademicItemStatus.Preview) ||
                value.Kind != AcademicItemKind.Task || value.Change != AcademicChange.Create || !OfficialSources(item).Any() ||
                value.Date is not null || value.Time is not null || value.DateOptions is not null || value.UnrepresentableRange is not null)
            {
                yield return item;
                continue;
            }
            var clauses = value.Evidence.Split(ClauseBreaks, StringSplitOptions.RemoveEmptyEntries);
            var lookupClauses = clauses.Where(clause => Lookup.IsMatch(clause)).ToArray();
            if (lookupClauses.Length == 0)
            {
                yield return item;
                continue;
            }
            if (lookupClauses.Any(clause => ExplicitDeadline.IsMatch(clause)) ||
                clauses.Any(clause => SeparateLookupDeadline.IsMatch(clause)))
            {
                yield return item with { Value = value with { DateRole = AcademicDateRole.PublishedDeadlinePending } };
                continue;
            }

            var lookupEvidence = string.Join('\n', lookupClauses);
            var course = Course(item, lookupEvidence);
            var stage = Stage(lookupEvidence);
            var audience = Audience(value, lookupEvidence);
            var published = BeijingTime.Of(OfficialSources(item).Max(source => source.SentAtUtc)).DateTime;
            IEnumerable<ExamOccurrence> eligible = course switch
            {
                null => [],
                "" => OfficialSources(item).SelectMany(source => byGroup[source.GroupId]).DistinctBy(exam => exam.Item.Id),
                _ => byCourse[course]
            };
            var matches = eligible.Where(exam => Matches(exam, item, stage, audience, published))
                .GroupBy(exam => (exam.Course, exam.Stage, exam.Audience, exam.Date, exam.Start)).Take(2).ToArray();
            if (matches is [var one])
            {
                var source = one.Select(exam => EvidenceFor(exam.Item)).FirstOrDefault(source => source is not null);
                if (source is not null)
                {
                    yield return item with { Value = value with { Date = one.Key.Date, Time = one.Key.Start,
                        DateRole = AcademicDateRole.ExamStartCutoff, ScheduleEvidence = source } };
                    continue;
                }
            }
            yield return item with { Value = value with { DateRole = AcademicDateRole.ExamStartCutoff } };
        }

        AcademicScheduleEvidence? EvidenceFor(AcademicItem exam)
        {
            if (evidence.TryGetValue(exam.Id, out var previous)) return previous;
            var linked = exam.Value.ScheduleEvidence;
            var found = linked is not null && !linked.Source.IsCommunity && quoteExists(linked.Source, linked.Quote) ? linked :
                OfficialSources(exam).Where(source => quoteExists(source, exam.Value.Evidence))
                    .Select(source => new AcademicScheduleEvidence(source, exam.Value.Evidence)).FirstOrDefault();
            evidence.Add(exam.Id, found);
            return found;
        }
    }

    private static IEnumerable<AcademicSource> OfficialSources(AcademicItem item) =>
        item.Sources.Where(source => !source.IsCommunity);

    private static bool Matches(ExamOccurrence exam, AcademicItem task, string stage, string audience, DateTime published)
    {
        if (exam.Item.Status == AcademicItemStatus.Preview && task.Status != AcademicItemStatus.Preview) return false;
        if (stage == "ambiguous" || exam.Stage == "ambiguous" || stage.Length > 0 && stage != exam.Stage) return false;
        if (exam.Audience.Length > 0 && exam.Audience != audience) return false;
        var day = DateOnly.FromDateTime(published);
        return exam.Date.DayNumber - day.DayNumber is >= 0 and <= 60 &&
            (exam.Date != day || exam.Start is null || exam.Start > TimeOnly.FromDateTime(published));
    }

    private static string? Course(AcademicItem item, string? relevantEvidence = null)
    {
        if (!string.IsNullOrWhiteSpace(item.Value.Course)) return CourseKey(item.Value.Course);
        var inNotice = KnownCourseKeys(item.Value.Title + "\n" + (relevantEvidence ?? item.Value.Evidence)).Take(2).ToArray();
        if (inNotice.Length > 1) return null;
        return inNotice.FirstOrDefault() ?? CourseKey(AcademicItemTitle.Subject(item) ?? "");
    }

    private static string CourseKey(string name)
    {
        var known = KnownCourseKeys(name).Take(2).ToArray();
        if (known is [var key]) return key;
        var normal = name.Normalize(NormalizationForm.FormKC);
        return Normalize(Section.Replace(normal, ""));
    }

    private static IEnumerable<string> KnownCourseKeys(string text)
    {
        var normal = Normalize(text);
        return KnownCourses.Where(course => course.Aliases.Any(alias => normal.Contains(alias.ToUpperInvariant(), StringComparison.Ordinal)))
            .Select(course => course.Key);
    }

    private static string Audience(AcademicCandidate value, string? relevantEvidence = null)
    {
        var text = string.Join("\n", value.Title, value.Course, value.Audience, relevantEvidence ?? value.Evidence).Normalize(NormalizationForm.FormKC);
        var sections = Section.Matches(text).Select(match => match.Groups["number"].Value.TrimStart('0') + match.Groups["unit"].Value)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (sections.Length > 0) return string.Join(',', sections);
        var explicitAudience = Normalize(value.Audience ?? "");
        return UniversalAudiences.Contains(explicitAudience, StringComparer.Ordinal) ? "" : explicitAudience;
    }

    private static string Stage(string text)
    {
        var stages = Exam.Matches(text).Select(match => match.Value switch
            { "期中考" or "期中考试" => "期中", "期末考" or "期末考试" => "期末", "考试" => "", var other => other })
            .Where(stage => stage.Length > 0).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return stages.Length > 1 ? "ambiguous" : stages.FirstOrDefault() ?? "";
    }

    private static string Normalize(string text) =>
        string.Concat(text.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static Regex Pattern(string text) => new(text, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        TimeSpan.FromSeconds(1));

    private sealed record ExamOccurrence(AcademicItem Item, string Course, string Stage, string Audience, DateOnly Date, TimeOnly? Start)
    {
        internal static ExamOccurrence? From(AcademicItem item)
        {
            var value = item.Value;
            if (item.Status is not (AcademicItemStatus.Active or AcademicItemStatus.Preview) || item.IsManual ||
                !OfficialSources(item).Any() || value.NeedsReview || value.Kind != AcademicItemKind.Event || value.Change != AcademicChange.Create ||
                value.Date is not { } date || value.DateRole == AcademicDateRole.Deadline || string.IsNullOrWhiteSpace(value.Evidence)) return null;
            var title = value.DisplayTitle ?? value.Title;
            if (!Exam.IsMatch(title) || !Exam.IsMatch(value.Evidence) || NotExam.IsMatch(title) || Lookup.IsMatch(title)) return null;
            var stage = AcademicExamPreparation.Stage(title);
            if (stage.Length == 0) stage = AcademicExamPreparation.Stage(value.Evidence);
            var course = AcademicExamPreparation.Course(item);
            return course is null ? null : new(item, course, stage, AcademicExamPreparation.Audience(value), date, value.Time);
        }
    }
}
