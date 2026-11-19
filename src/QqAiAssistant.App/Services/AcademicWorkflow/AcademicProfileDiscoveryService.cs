using System.Text;
using System.Text.RegularExpressions;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal static class AcademicProfileDiscoveryService
{
    private const int MaximumChatSuggestions = 64;
    private const int MaximumTimetableCourses = 128;
    private const string ChatSource = "本人发送的本机 QQ 消息";
    private const RegexOptions PatternOptions = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private const string End = @"[。！!]?\z";

    private static readonly (string Field, Regex Pattern)[] PersonalStatements =
    [
        (nameof(AcademicProfile.DisplayName), new(@"\A我叫\s*(?<value>[\p{L}· ]{1,24})" + End, PatternOptions)),
        (nameof(AcademicProfile.University), new(@"\A我(?:现在)?(?:就读于|在)\s*(?<value>[\p{IsCJKUnifiedIdeographs}]{2,24}(?:大学|学院))(?:读书|上学|读本科)?" + End, PatternOptions)),
        (nameof(AcademicProfile.College), new(@"\A我的(?:书院|学院)(?:是|为|[：:])\s*(?<value>[\p{IsCJKUnifiedIdeographs}]{2,24}(?:书院|学院))" + End, PatternOptions)),
        (nameof(AcademicProfile.Cohort), new(@"\A我(?:是|为)\s*(?<value>20\d{2}\s*级)(?:新生|学生)?" + End, PatternOptions)),
        (nameof(AcademicProfile.ClassName), new(@"\A我(?:在|是|属于)\s*(?<value>[\p{L}\d ·]{1,26}班)(?:的学生|的)?" + End, PatternOptions)),
        (nameof(AcademicProfile.MajorOrTrack), new(@"\A我的(?:专业|培养方向)(?:是|为|[：:])\s*(?<value>[\p{L}\d ·]{2,26})" + End, PatternOptions)),
        (nameof(AcademicProfile.Courses), new(@"\A我(?:这学期|本学期)?(?:已选修|选修了|选了|在修|正在修)\s*《(?<value>[^《》\r\n]{2,110})》" + End, PatternOptions))
    ];
    private static readonly Regex TimetableSectionSuffix = new(
        @"(?:\((?<section>第[一二三四五六七八九十\d]+层次|(?:健雄)?(?:第)?\(?\d{1,3}\)?班)\)|(?<section>(?:健雄)?(?:第)?\(?\d{1,3}\)?班))\s*\z", PatternOptions);
    private static readonly Regex CourseSectionOnly = new(@"\A\s*\(?0*(?<section>[1-9]\d*)\)?班\s*\z", PatternOptions);
    private static readonly Regex TimetableSectionNumber = new(@"0*(?<section>[1-9]\d*)班\z", PatternOptions);
    private static readonly Regex TimetableSectionLevel = new(@"第[一二三四五六七八九十\d]+层次", PatternOptions);

    internal static AcademicProfile CreateDefault(string? displayName, IReadOnlyList<AcademicTimetable>? timetables)
    {
        var courses = TimetableCourses(timetables);
        return new(string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim(),
            courses.Length == 0 ? null : "南京大学", null, null, null, Array.AsReadOnly(courses));
    }

    internal static AcademicProfileDiscovery Discover(string accountId, AcademicProfile? profile,
        IReadOnlyList<AcademicTimetable>? timetables, string? displayName, IEnumerable<CanonicalMessage> ownMessages, CancellationToken token)
    {
        var confirmed = profile ?? CreateDefault(displayName, timetables);
        var confirmedCourses = confirmed.Courses.ToLookup(course => CourseKey(course.Name), StringComparer.Ordinal);
        var timetable = TimetableCourses(timetables).Select(course =>
        {
            var sameCourse = confirmedCourses[CourseKey(course.Name)].ToArray();
            if (sameCourse.Length == 0) return new AcademicProfileSuggestion(nameof(AcademicProfile.Courses), course.Name, "教务课表", Course: course);
            var sameSection = sameCourse.Any(saved => SectionsMatch(saved.Section, course.Section));
            return !sameSection && course.Section is not null
                ? new AcademicProfileSuggestion(nameof(AcademicProfile.Courses), course.Name, "教务课表 · 班级与当前档案不同", Course: course)
                : null;
        }).OfType<AcademicProfileSuggestion>();

        var chat = new Dictionary<(string Field, string Value), AcademicProfileSuggestion>();
        foreach (var message in ownMessages)
        {
            token.ThrowIfCancellationRequested();
            if (message.SenderId != accountId || message.Conversation is { } conversation && conversation.AccountId != accountId) continue;
            foreach (var candidate in ReadStatements(message))
            {
                var course = candidate.Course;
                var valueKey = course is null ? candidate.Value : CourseKey(course.Name);
                if (course is null ? candidate.Value == ConfirmedValue(confirmed, candidate.Field) : confirmedCourses.Contains(valueKey)) continue;
                var key = (candidate.Field, valueKey);
                if (chat.TryGetValue(key, out var previous))
                {
                    if (previous.Message!.SentAtUtc >= candidate.Message!.SentAtUtc) continue;
                }
                else if (chat.Count >= MaximumChatSuggestions)
                {
                    var oldest = chat.MinBy(entry => entry.Value.Message!.SentAtUtc);
                    if (oldest.Value.Message!.SentAtUtc >= candidate.Message!.SentAtUtc) continue;
                    chat.Remove(oldest.Key);
                }
                chat[key] = candidate;
            }
        }

        token.ThrowIfCancellationRequested();
        return new(confirmed, Array.AsReadOnly(timetable.Concat(chat.Values.OrderByDescending(item => item.Message!.SentAtUtc)
            .ThenBy(item => item.Field, StringComparer.Ordinal).ThenBy(item => item.Value, StringComparer.Ordinal)).ToArray()));
    }

    private static IEnumerable<AcademicProfileSuggestion> ReadStatements(CanonicalMessage message)
    {
        // Inspect independent text elements. Content in images, forwarded cards, quoted messages and links is not self-attestation.
        foreach (var element in message.Elements.Where(element => element.Kind == MessageElementKind.Text))
        {
            var text = SourceTextEncoding.GetVisibleText(element).Trim();
            if (text.Length is < 3 or > 512 || !text.StartsWith('我')) continue;
            foreach (var (field, pattern) in PersonalStatements)
            {
                var match = pattern.Match(text);
                if (!match.Success) continue;
                var value = match.Groups["value"].Value.Trim();
                if (value.Length == 0) continue;
                var source = new AcademicSource(message.MessageId, message.GroupId, message.GroupDisplayName, message.ServerTimestampUtc);
                yield return new(field, value, ChatSource, source,
                    field == nameof(AcademicProfile.Courses) ? new(value) : null);
            }
        }
    }

    private static string? ConfirmedValue(AcademicProfile profile, string field) => field switch
    {
        nameof(AcademicProfile.DisplayName) => profile.DisplayName,
        nameof(AcademicProfile.University) => profile.University,
        nameof(AcademicProfile.College) => profile.College,
        nameof(AcademicProfile.Cohort) => profile.Cohort,
        nameof(AcademicProfile.ClassName) => profile.ClassName,
        nameof(AcademicProfile.MajorOrTrack) => profile.MajorOrTrack,
        _ => null
    };

    private static AcademicProfileCourse[] TimetableCourses(IReadOnlyList<AcademicTimetable>? timetables)
    {
        var latest = timetables?.OrderByDescending(term => term.TermId, StringComparer.Ordinal).FirstOrDefault();
        return latest?.Occurrences.Select(FromOccurrence).Distinct()
            .GroupBy(course => (CourseKey(course.Name), course.Section))
            .Select(group => group.FirstOrDefault(course => course.Teacher is not null) ?? group.First())
            .OrderBy(course => course.Name, StringComparer.Ordinal).ThenBy(course => course.Section, StringComparer.Ordinal)
            .Take(MaximumTimetableCourses).ToArray() ?? [];
    }

    private static AcademicProfileCourse FromOccurrence(AcademicCourseOccurrence occurrence)
    {
        var (name, sectionParts) = SplitCourseName(occurrence.Course);
        var classCode = sectionParts.Count == 0 ? occurrence.ClassCode : string.Join('·', sectionParts);
        return new(name, classCode, occurrence.Teacher);
    }

    private static (string Name, Stack<string> SectionParts) SplitCourseName(string value)
    {
        var name = value.Normalize(NormalizationForm.FormKC).Trim();
        var sectionParts = new Stack<string>();
        for (var suffix = TimetableSectionSuffix.Match(name); suffix.Success; suffix = TimetableSectionSuffix.Match(name))
        {
            if (suffix.Index == 0) break;
            var section = suffix.Groups["section"].Value;
            var plainSection = CourseSectionOnly.Match(section);
            sectionParts.Push(plainSection.Success ? plainSection.Groups["section"].Value + "班" : section);
            name = name[..suffix.Index].TrimEnd();
        }
        return (name, sectionParts);
    }

    internal static string CourseKey(string name)
    {
        var compact = string.Concat(SplitCourseName(name).Name.Where(char.IsLetterOrDigit)).ToUpperInvariant();
        return compact switch
        {
            "线代" => "线性代数",
            "微积分1" => "微积分I",
            "智能程序设计C" => "智能程序设计C语言",
            _ => compact
        };
    }

    private static bool SectionsMatch(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return true;
        left = left.Normalize(NormalizationForm.FormKC);
        right = right.Normalize(NormalizationForm.FormKC);
        if (left == right) return true;
        var firstLevel = TimetableSectionLevel.Match(left);
        var secondLevel = TimetableSectionLevel.Match(right);
        if (firstLevel.Success && secondLevel.Success && firstLevel.Value != secondLevel.Value) return false;
        var first = TimetableSectionNumber.Match(left);
        var second = TimetableSectionNumber.Match(right);
        return first.Success && second.Success && first.Groups["section"].Value == second.Groups["section"].Value;
    }
}
