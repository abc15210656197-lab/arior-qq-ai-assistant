using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Services;

/// <summary>Pure migration and conservative projection of the user-authored personal memory.</summary>
internal static class PersonalMemoryPolicy
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
    private const RegexOptions Options = RegexOptions.CultureInvariant;
    private static Regex Pattern(string expression) => new(expression, Options, MatchTimeout);
    private static readonly Regex CourseLabel = Pattern(@"^\s*(?:[-*+]\s*)?(?:其他课程|所修课程|选修课程|当前课程|本学期课程|我的课程|课程|选课)(?:包括|有)?\s*[：:]");
    private static readonly Regex CourseSelfStatement = Pattern(@"^\s*(?:[-*+]\s*)?我(?:本学期|这学期|目前)?(?:只)?(?:已选修|选修了?|已修读|修读|在修|正在修|上的课(?:是|有))\s*(?<value>.+)$");
    private static readonly Regex CourseNarrative = Pattern(@"^\s*(?:[-*+]\s*)?(?:(?:[一二三四五六七八九十\d]+门)?主课(?:是|有|包括)|(?:本学期|我的)?课表(?:还)?包括)\s*(?<value>.+)$");
    private static readonly Regex EmptyCourseSlot = Pattern(@"(?<label>^\s*(?:[-*+]\s*)?(?:其他课程|所修课程|选修课程|当前课程|本学期课程|我的课程|课程|选课)(?:包括|有)?\s*[：:])(?<blank>[ \t]*)$");
    private static readonly Regex NegativeCourses = Pattern(@"(?:^|[。；;])\s*(?:[-*+]\s*)?(?:我(?:本学期|这学期|目前)?)?(?:本学期|目前)?(?:没有|未|不|并不|不再|不想|无需|不用)\s*(?:选修|修读|其他课程|课程|选课)");
    private static readonly Regex CourseHeader = Pattern(@"^#{1,6}\s*(?:我的|当前|本学期|其他)?(?:课程|选课)(?:清单|资料|信息)?\s*$");
    private static readonly Regex HistoricalSectionClause = Pattern(@"(?:截图|旧(?:教务)?课表|教务课表|课表)(?:中)?(?:标(?:为|注(?:为)?)|写作|显示(?:为)?|记(?:为|作))\s*(?:第)?\d{1,3}\s*班[ \t]*[，,。；;]?[ \t]*");
    private static readonly Regex SectionWithBrackets = Pattern(@"[（(]\s*(?:[\p{L}]{0,8})?(?:第)?\d{1,3}\s*班\s*[）)]");
    private static readonly Regex SectionNumber = Pattern(@"(?<!\d)(?:第)?\d{1,3}\s*班");
    private static readonly Regex LevelSectionNumber = Pattern(@"(?<level>初级|中级|高级)\s*\d{1,3}(?=[\s，,、；;。()（）]|$)");
    private static readonly Regex Teacher = Pattern(@"[（(]\s*(?:授课教师|教师|老师)\s*[：:]\s*(?<value>[^（）()\r\n]{1,60})\s*[）)]");
    private static readonly Regex Unknown = Pattern(@"^(?:未知|不详|待定|未定|未填|未填写|暂未填写|暂不填写|不公开|不提供|暂无|无|没有|不确定|尚未确定|待补充|暂不提供|不想提供|不想填写|不愿提供|不愿填写|暂不公开)[。！!]*$");
    private const string CollegeStudent = @"(?<value>(?!(?:朋友|同学|室友|亲友|对方|他们|她们|他是|她是|曾经|以前|曾在|原来|过去|不是|并非))[\p{L}]{2,30}(?:书院|学院))(?:大[一二三四五]|本科|研究生)?(?:新生|学生|在读)";
    private static readonly Regex EducationCollege = Pattern("^" + CollegeStudent + "$");
    private static readonly (string Key, string Label, string Aliases)[] Fields =
    [
        ("name", "姓名", "姓名|名字|称呼"),
        ("university", "学校", "学校|大学"),
        ("college", "书院", "书院或院系|书院|学院"),
        ("cohort", "年级", "年级|入学年级"),
        ("class", "行政班", "行政班"),
        ("major", "专业或方向", "专业或方向|专业|培养方向|专业方向"),
        ("gender", "性别", "性别"),
        ("audiences", "已确认身份", "已确认身份|适用身份|所属群体"),
        ("excluded", "不适用对象", "不适用对象|排除对象")
    ];

    internal static string CompleteLegacyProfile(string? markdown, AcademicProfile? legacyProfile)
    {
        var text = markdown ?? string.Empty;
        // A free-form personal paragraph may already cover fields we cannot safely parse.
        // Only an empty document or the untouched starter template receives an appended
        // legacy profile. Handwritten documents are completed solely at an explicit slot.
        var appendLegacyProfile = string.IsNullOrWhiteSpace(text) ||
            text.Trim().Replace("\r\n", "\n", StringComparison.Ordinal) ==
            AriorMemoryDocument.DefaultTemplate.Trim().Replace("\r\n", "\n", StringComparison.Ordinal);
        var protectedClass = FieldValues(text, "class").Append(legacyProfile?.ClassName)
            .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToArray();
        text = CleanPersonalCourseLines(text, legacyProfile?.Courses ?? [], protectedClass);
        if (legacyProfile is null) return text;

        var courses = legacyProfile.Courses.Select(course => new AcademicProfileCourse(
                CleanCourseName(course.Name), Teacher: CleanValue(course.Teacher)))
            .Where(course => course.Name.Length > 0)
            .GroupBy(course => AcademicProfileDiscoveryService.CourseKey(course.Name), StringComparer.Ordinal)
            .Select(group => group.FirstOrDefault(course => course.Teacher is not null) ?? group.First()).ToArray();
        var additions = new List<string>();
        foreach (var field in Fields)
        {
            if (!appendLegacyProfile) break;
            var value = field.Key switch
            {
                "name" => legacyProfile.DisplayName,
                "university" => legacyProfile.University,
                "college" => legacyProfile.College,
                "cohort" => legacyProfile.Cohort,
                "class" => legacyProfile.ClassName,
                "major" => legacyProfile.MajorOrTrack,
                "gender" => legacyProfile.Gender,
                "audiences" => JoinLabels(legacyProfile.AudienceMemberships),
                "excluded" => JoinLabels(legacyProfile.ExcludedAudiences),
                _ => null
            };
            value = CleanValue(value);
            if (value is null) continue;
            additions.Add("- " + field.Label + "：" + value);
        }

        var mentioned = AcademicProfileDiscoveryService.CourseKey(text);
        var mentionedCourses = ReadCourses(text).Select(course => AcademicProfileDiscoveryService.CourseKey(course.Name))
            .ToHashSet(StringComparer.Ordinal);
        var missingCourses = courses.Where(course => !mentionedCourses.Contains(AcademicProfileDiscoveryService.CourseKey(course.Name)) &&
            !mentioned.Contains(AcademicProfileDiscoveryService.CourseKey(course.Name), StringComparison.Ordinal)).ToArray();
        if (missingCourses.Length > 0 && !ReadableLines(text).Any(line => NegativeCourses.IsMatch(line)))
        {
            var formatted = string.Join("、", missingCourses.Select(FormatCourse));
            var filled = false;
            text = TransformLines(text, (line, readable) =>
            {
                if (!readable || filled || !EmptyCourseSlot.IsMatch(line)) return line;
                filled = true;
                return EmptyCourseSlot.Replace(line, match => match.Groups["label"].Value + formatted, 1);
            });
            if (!filled && appendLegacyProfile) additions.Add("- 课程：" + formatted);
        }
        if (additions.Count == 0) return text;
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return text + (text.Length == 0 ? "" : text.EndsWith('\n') ? newline : newline + newline) +
            "## 个人资料" + newline + string.Join(newline, additions);
    }

    internal static AcademicProfile ForRelevance(string? markdown)
    {
        var text = markdown ?? string.Empty;
        var courses = ReadCourses(text).GroupBy(course => AcademicProfileDiscoveryService.CourseKey(course.Name), StringComparer.Ordinal)
            .Select(group => group.FirstOrDefault(course => course.Teacher is not null) ?? group.First()).ToArray();
        var gender = SingleField(text, "gender") switch
        {
            "男" or "男生" or "男性" => "男",
            "女" or "女生" or "女性" => "女",
            _ => null
        };
        return new(SingleField(text, "name"), SingleField(text, "university"), SingleField(text, "college"),
            SingleField(text, "cohort"), SingleField(text, "class"), courses,
            SingleField(text, "major"), gender, ReadLabels(text, "audiences"), false, ReadLabels(text, "excluded"));
    }

    private static string? JoinLabels(IReadOnlyList<string>? values) => values is { Count: > 0 }
        ? string.Join("、", values.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal)) : null;

    private static string? CleanValue(string? value)
    {
        value = value?.Trim().TrimEnd('。', '；', ';');
        return string.IsNullOrWhiteSpace(value) || value.Contains('\n') || value.Contains('\r') ||
            value.Contains('\0') || Unknown.IsMatch(value) ? null : value;
    }

    private static string? SingleField(string text, string key)
    {
        var values = FieldValues(text, key).Select(CleanValue).Distinct(StringComparer.Ordinal).ToArray();
        return values is [var only] ? only : null;
    }

    private static IEnumerable<string> FieldValues(string text, string key)
    {
        var aliases = Fields.Single(field => field.Key == key).Aliases;
        var labeled = Pattern(@"^\s*(?:[-*+]\s*)?(?:\*\*)?(?:" + aliases + @")(?:\*\*)?\s*[：:]\s*(?<value>[^\r\n]*)$");
        foreach (var line in ReadableLines(text))
        {
            var match = labeled.Match(line);
            if (match.Success) { yield return match.Groups["value"].Value.Trim(); continue; }
            var body = Pattern(@"^\s*(?:[-*+]\s*)?").Replace(line, "", 1).Trim();
            var natural = NaturalFieldPattern(key)?.Match(body);
            if (natural?.Success == true) { yield return natural.Groups["value"].Value.Trim(); continue; }
            if (!Pattern(@"^(?:称呼\s|我叫)").IsMatch(body)) continue;
            var clauses = Regex.Split(body, "[。；;，,]", Options, MatchTimeout);
            for (var index = 0; index < clauses.Length; index++)
            {
                var clause = clauses[index].Trim();
                if (NaturalFieldPattern(key)?.Match(clause) is { Success: true } explicitClause)
                    yield return explicitClause.Groups["value"].Value.Trim();
                else if (key == "college" && index > 0 &&
                    NaturalFieldPattern("university")?.IsMatch(clauses[index - 1].Trim()) == true &&
                    EducationCollege.Match(clause) is { Success: true } education)
                    yield return education.Groups["value"].Value;
            }
        }
    }

    private static Regex? NaturalFieldPattern(string key) => key switch
    {
        "name" => Pattern(@"^(?:我叫\s*|称呼\s+)(?<value>[\p{L}·]{1,24})[。！!]?$") ,
        "university" => Pattern(@"^(?:我(?:现在)?(?:就读于|在)|就读于)\s*(?<value>[\p{L}]{2,30}(?:大学|学院))(?:读书|上学|读本科)?[。！!]?$") ,
        "college" => Pattern(@"^(?:我的(?:书院|学院)(?:是|为)\s*(?<value>[\p{L}]{2,30}(?:书院|学院))|我是\s*" + CollegeStudent + @")[。！!]?$") ,
        "cohort" => Pattern(@"^我是\s*(?<value>20\d{2}\s*级)(?:新生|学生)?[。！!]?$") ,
        "class" => Pattern(@"^我的行政班(?:是|为)\s*(?<value>[^。；;\r\n]{1,60})[。！!]?$") ,
        "major" => Pattern(@"^我的(?:专业|培养方向)(?:是|为)\s*(?<value>[^。；;\r\n]{1,60})[。！!]?$") ,
        "gender" => Pattern(@"^(?:我是|是)\s*(?<value>男生|女生|男性|女性)[。！!]?$") ,
        _ => null
    };

    private static IReadOnlyList<string> ReadLabels(string text, string key) => FieldValues(text, key)
        .Select(CleanValue).Where(value => value is not null).SelectMany(value => SplitCourseList(value!))
        .Select(CleanValue).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    private static IEnumerable<AcademicProfileCourse> ReadCourses(string text)
    {
        var inCourses = false;
        foreach (var line in ReadableLines(text))
        {
            if (line.TrimStart().StartsWith('#')) { inCourses = CourseHeader.IsMatch(line.Trim()); continue; }
            if (NegativeCourses.IsMatch(line)) continue;
            string? value = null;
            var label = CourseLabel.Match(line);
            if (label.Success) value = line[(label.Index + label.Length)..];
            else if (CourseSelfStatement.Match(line) is { Success: true } self) value = self.Groups["value"].Value;
            else if (CourseNarrative.Match(line) is { Success: true } narrative) value = narrative.Groups["value"].Value;
            else if (inCourses && Pattern(@"^\s*[-*+]\s+").IsMatch(line)) value = Pattern(@"^\s*[-*+]\s+").Replace(line, "", 1);
            if (CleanValue(value) is not { } list) continue;
            foreach (var item in SplitCourseList(list))
            {
                var teacherMatch = Teacher.Match(item);
                var teacher = teacherMatch.Success ? CleanValue(teacherMatch.Groups["value"].Value) : null;
                var name = CleanCourseName(Teacher.Replace(item, "")).Trim().Trim('《', '》', '。', '*', ' ');
                if (name.Length is < 2 or > 120 || Unknown.IsMatch(name) ||
                    Pattern(@"(?:不修|未修|没选|不选|待定|未知|尚未|暂不|没有|不是|是否|\?|？|[：:])").IsMatch(name)) continue;
                yield return new(name, Section: null, Teacher: teacher);
            }
        }
    }

    private static IEnumerable<string> SplitCourseList(string value)
    {
        var depth = 0;
        var start = 0;
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] is '(' or '（' or '《') depth++;
            else if (value[index] is ')' or '）' or '》') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && value[index] is '、' or '，' or ',' or '；' or ';')
            { yield return value[start..index].Trim(); start = index + 1; }
        }
        yield return value[start..].Trim();
    }

    private static string FormatCourse(AcademicProfileCourse course) => course.Name +
        (course.Teacher is { } teacher ? "（教师：" + teacher + "）" : "");

    private static string CleanCourseName(string name) => RemoveSectionNumbers(name, []).Trim();

    private static string RemoveSectionNumbers(string value, IReadOnlyList<string> protectedClasses)
    {
        bool IsProtected(Match match)
        {
            foreach (var protectedClass in protectedClasses)
                for (var index = value.IndexOf(protectedClass, StringComparison.Ordinal); index >= 0;
                    index = value.IndexOf(protectedClass, index + protectedClass.Length, StringComparison.Ordinal))
                    if (match.Index >= index && match.Index + match.Length <= index + protectedClass.Length) return true;
            return false;
        }
        value = SectionWithBrackets.Replace(value, match => IsProtected(match) ? match.Value : "");
        value = SectionNumber.Replace(value, match => IsProtected(match) ? match.Value : "");
        value = LevelSectionNumber.Replace(value, match => match.Groups["level"].Value);
        return value;
    }

    private static string CleanPersonalCourseLines(string text, IReadOnlyList<AcademicProfileCourse> legacyCourses,
        IReadOnlyList<string> protectedClasses)
    {
        var inCourses = false;
        return TransformLines(text, (line, readable) =>
        {
            if (!readable) return line;
            if (line.TrimStart().StartsWith('#')) { inCourses = CourseHeader.IsMatch(line.Trim()); return line; }
            var courseLine = inCourses || CourseLabel.IsMatch(line) || CourseSelfStatement.IsMatch(line) || CourseNarrative.IsMatch(line) ||
                line.Contains("课表", StringComparison.Ordinal) && HistoricalSectionClause.IsMatch(line) ||
                legacyCourses.Any(course => !string.IsNullOrWhiteSpace(course.Name) && CleanCourseName(course.Name) is { Length: >= 2 } name &&
                    line.Contains(name, StringComparison.Ordinal));
            if (!courseLine || Pattern(@"^\s*(?:[-*+]\s*)?行政班\s*[：:]").IsMatch(line)) return line;
            var cleaned = HistoricalSectionClause.Replace(line, "");
            return RemoveSectionNumbers(cleaned, protectedClasses);
        });
    }

    private static IEnumerable<string> ReadableLines(string text)
    {
        var lines = new List<string>();
        TransformLines(text, (line, readable) => { if (readable) lines.Add(line); return line; });
        return lines;
    }

    private static string TransformLines(string text, Func<string, bool, string> transform)
    {
        var fenced = false;
        return Regex.Replace(text, @"[^\r\n]+|(?<=\n)(?=\n)", match =>
        {
            var line = match.Value;
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal) || line.TrimStart().StartsWith("~~~", StringComparison.Ordinal))
            { fenced = !fenced; return line; }
            return transform(line, !fenced && !line.TrimStart().StartsWith('>'));
        }, Options, MatchTimeout);
    }
}
