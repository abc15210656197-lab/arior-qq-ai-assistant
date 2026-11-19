using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services;

/// <summary>Checks exact dates in model answers to explicit exam-date questions.</summary>
internal sealed class ExamScheduleEvidence
{
    private const string Exam = "(?:期中考试|期末考试|考试|期中考|期末考|补考|重考)";
    private const string When = "(?:在?什么时候|何时|哪一天|哪天|几月几[日号]|几号|几点)";
    private const string Prefix = @"^(?:请问\s*|帮我查(?:一下)?\s*|帮我看(?:一下)?\s*|查一下\s*)?";
    private const string Day = @"(?:(?<year>20\d{2})\s*[年/-]\s*)?(?<month>\d{1,2})\s*(?:月|[-/])\s*(?<day>\d{1,2})\s*(?:[日号]|$|[^\d])";
    private static readonly Regex AfterExam = Pattern(Prefix + @"(?<course>.+?)(?<exam>" + Exam +
        @")(?:的)?\s*(?:时间|日期|" + When + @")(?:是什么时候|是什么|是几号|[吗呢])?$");
    private static readonly Regex BeforeExam = Pattern(Prefix + @"(?<course>.*?)\s*" + When +
        @"\s*(?<exam>" + Exam + @"|考)(?<after>.*?)$");
    private static readonly Regex ExamDate = Pattern(Exam +
        @"\s*(?:(?:时间|日期|安排|将|定于|定在|安排在|在|于|为|是|[：:])\s*)*" + Day);
    private static readonly Regex DateField = Pattern(@"^(?:考试)?(?:时间|日期)\s*[：:]\s*" + Day);
    private static readonly Regex Preparation = Pattern("考前|复习|辅导|答疑|模拟|讲.{0,8}试卷|讲.{0,8}真题|习题课");
    private static readonly Regex Uncertain = Pattern("听说|据说|好像|大概|应该|可能|暂定|待定|不确定|尚未|无法确认|不能确认|是否|取消|推迟|改期|延期|[？?]");
    private static readonly Regex Citation = Pattern(@"\[message_id:([^\[\]\r\n]+)\]");
    private static readonly char[] Breaks = ['\r', '\n', '。', '！', '；', ';'];
    private readonly string[] _courseNames;
    private readonly Regex _courseExam;
    private readonly Regex _examAtStart;

    private ExamScheduleEvidence(string course, string requestedExam)
    {
        _courseNames = course is "线性代数" or "线代" ? ["线性代数", "线代"] : [course];
        var exam = requestedExam switch
        {
            "期中考" or "期中考试" => "期中考试?",
            "期末考" or "期末考试" => "期末考试?",
            "补考" or "重考" => requestedExam,
            _ => Exam
        };
        _courseExam = Pattern("(?:" + string.Join("|", _courseNames.Select(Regex.Escape)) +
            @")\s*(?:(?:[（(][^）)\r\n]{1,24}[）)]|的)\s*)*(?<exam>" + exam + ")");
        _examAtStart = Pattern("^" + exam);
    }

    internal static ExamScheduleEvidence? ForQuestion(string question)
    {
        var text = question.Trim().TrimEnd('？', '?', '。', '！', '!');
        if (text.Length > 100) return null;
        var match = AfterExam.Match(text);
        if (!match.Success) match = BeforeExam.Match(text);
        if (!match.Success) return null;
        var course = match.Groups["course"].Value.Trim().TrimEnd('的').Trim();
        if (course.Length == 0) course = match.Groups["after"].Value.Trim();
        return course.Length == 0 || course is "这门课" or "我们" or "咱们" or "期中" or "期末"
            ? null : new(course, match.Groups["exam"].Value);
    }

    internal string Review(string answer, IReadOnlyDictionary<string, AiEvidence> sources,
        IReadOnlySet<string> allowedIds, IReadOnlySet<string> readMedia)
    {
        // Keep the model's explanation and cited clues. Only withhold a concrete date claim
        // whose own citations don't show that date for the requested exam.
        var lines = answer.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Replace("**", string.Empty, StringComparison.Ordinal);
            var claims = ExamDate.Matches(line).Where(match =>
            {
                var clauseStart = line.LastIndexOfAny(Breaks, Math.Max(0, match.Index - 1)) + 1;
                var clause = line[clauseStart..(match.Index + match.Length)];
                return !Preparation.IsMatch(clause) && !Uncertain.IsMatch(clause);
            }).ToArray();
            if (claims.Length == 0) continue;

            var cited = Citation.Matches(line).Select(match => match.Groups[1].Value)
                .Where(allowedIds.Contains).Distinct(StringComparer.Ordinal).ToArray();
            if (cited.Any(readMedia.Contains)) continue;
            if (claims.Any(claim => !cited.Any(id =>
                    sources.TryGetValue(id, out var source) && SupportsDate(source, claim))))
                lines[i] = "这条考试日期缺少对应的原文依据。";
        }
        return string.Join('\n', lines);
    }

    private bool SupportsDate(AiEvidence source, Match claim)
    {
        if (source.SourceLabel?.Contains("【历史留存", StringComparison.Ordinal) == true) return false;
        var group = source.Metadata?.GroupDisplayName;
        var courseGroup = group is not null && _courseNames.Any(name => group.Contains(name, StringComparison.OrdinalIgnoreCase));

        var followsCourseHeading = false;
        foreach (var line in source.Text.Split(Breaks, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var courseExam = _courseExam.Match(line);
            var isExamLine = courseExam.Success || (courseGroup && _examAtStart.IsMatch(line));
            var date = courseExam.Success
                ? ExamDate.Match(line[courseExam.Groups["exam"].Index..])
                : isExamLine ? ExamDate.Match(line) : followsCourseHeading ? DateField.Match(line) : Match.Empty;
            var clear = !Preparation.IsMatch(line) && !Uncertain.IsMatch(line);
            if (clear && date.Success && date.Index == 0 && SameDay(date, claim)) return true;
            followsCourseHeading = clear && isExamLine &&
                line[(courseExam.Success ? courseExam.Index + courseExam.Length : _examAtStart.Match(line).Length)..]
                    .Trim(' ', ':', '：') is "" or "安排" or "通知";
        }
        return false;
    }

    private static bool SameDay(Match left, Match right) =>
        left.Groups["month"].Value.TrimStart('0') == right.Groups["month"].Value.TrimStart('0') &&
        left.Groups["day"].Value.TrimStart('0') == right.Groups["day"].Value.TrimStart('0') &&
        (!left.Groups["year"].Success || !right.Groups["year"].Success ||
            left.Groups["year"].Value == right.Groups["year"].Value);

    private static Regex Pattern(string expression) => new(expression,
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
}
