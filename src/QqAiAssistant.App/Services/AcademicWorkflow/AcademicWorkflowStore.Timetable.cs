using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private const int MaximumTimetableTerms = 64;
    private const int MaximumOccurrencesPerTerm = 2500;
    private const int MaximumTimetableOccurrences = 20000;
    private AcademicItem[] _timetableItems = [];

    public bool ReplaceTimetable(string termId, string termName, string sourceUrl,
        IReadOnlyCollection<AcademicCourseOccurrence> occurrences, DateTimeOffset importedAtUtc)
    {
        var timetable = NormalizeTimetable(termId, termName, sourceUrl, occurrences, importedAtUtc);
        lock (_sync)
        {
            var previous = _state.Timetables.FirstOrDefault(term => term.TermId == timetable.TermId);
            if (previous is not null && previous.TermName == timetable.TermName && previous.SourceUrl == timetable.SourceUrl &&
                previous.Occurrences.SequenceEqual(timetable.Occurrences)) return false;

            var next = _state.Timetables.Where(term => term.TermId != timetable.TermId).Append(timetable)
                .OrderBy(term => term.TermId, StringComparer.Ordinal).ToArray();
            if (next.Length > MaximumTimetableTerms || next.Sum(term => term.Occurrences.Count) > MaximumTimetableOccurrences)
                throw new InvalidOperationException("本机课表已达到存储数量上限。");

            var projected = ProjectTimetables(next);
            Persist(_state with { Timetables = next });
            _timetableItems = projected;
            return true;
        }
    }

    private static AcademicTimetable[] ReadTimetables(AcademicTimetable[]? terms)
    {
        if (terms is null || terms.Length > MaximumTimetableTerms)
            throw new InvalidDataException("Invalid academic timetables.");
        AcademicTimetable[] result;
        try
        {
            result = terms.Select(term =>
            {
                ArgumentNullException.ThrowIfNull(term);
                return NormalizeTimetable(term.TermId, term.TermName, term.SourceUrl, term.Occurrences, term.ImportedAtUtc);
            }).ToArray();
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("Invalid academic timetable data.", exception);
        }
        if (result.Select(term => term.TermId).Distinct(StringComparer.Ordinal).Count() != result.Length ||
            result.Sum(term => term.Occurrences.Count) > MaximumTimetableOccurrences)
            throw new InvalidDataException("Invalid academic timetable identities or size.");
        return result;
    }

    private static AcademicTimetable NormalizeTimetable(string termId, string termName, string sourceUrl,
        IReadOnlyCollection<AcademicCourseOccurrence> occurrences, DateTimeOffset importedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(occurrences);
        if (!ValidIdentifier(termId) || importedAtUtc == default || occurrences.Count is < 1 or > MaximumOccurrencesPerTerm)
            throw new ArgumentException("课表学期、导入时间或课程数量无效。");
        var name = NormalizeTimetableField(termName, 150) ?? throw new ArgumentException("缺少课表学期名称。", nameof(termName));
        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var source) || source.Scheme != Uri.UriSchemeHttps ||
            !source.IsDefaultPort || source.UserInfo.Length != 0 ||
            !(source.IdnHost.Equals("nju.edu.cn", StringComparison.OrdinalIgnoreCase) ||
                source.IdnHost.EndsWith(".nju.edu.cn", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("课表来源须为南京大学 HTTPS 网站。", nameof(sourceUrl));
        var canonicalSource = source.GetLeftPart(UriPartial.Path);
        if (canonicalSource.Length > 512) throw new ArgumentException("课表来源网址过长。", nameof(sourceUrl));

        var normalized = occurrences.Select(NormalizeCourseOccurrence).Distinct()
            .OrderBy(item => item.Date).ThenBy(item => item.StartTime).ThenBy(item => item.EndTime)
            .ThenBy(item => item.Course, StringComparer.Ordinal).ThenBy(item => item.Location, StringComparer.Ordinal)
            .ThenBy(item => item.Teacher, StringComparer.Ordinal).ThenBy(item => item.CourseCode, StringComparer.Ordinal)
            .ThenBy(item => item.ClassCode, StringComparer.Ordinal).ThenBy(item => item.TeachingWeek)
            .ThenBy(item => item.StartPeriod).ThenBy(item => item.EndPeriod).ToArray();
        return new(termId.Trim(), name, canonicalSource, importedAtUtc.ToUniversalTime(), Array.AsReadOnly(normalized));
    }

    private static AcademicCourseOccurrence NormalizeCourseOccurrence(AcademicCourseOccurrence item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Date == default || item.EndTime <= item.StartTime || item.TeachingWeek is < 1 or > 60 ||
            item.StartPeriod is < 1 or > 32 || item.EndPeriod is < 1 or > 32 ||
            item.StartPeriod is { } start && item.EndPeriod is { } end && end < start)
            throw new ArgumentException("课表日期、时间或节次无效。", nameof(item));
        return item with
        {
            Course = NormalizeTimetableField(item.Course, 150) ?? throw new ArgumentException("缺少课程名称。", nameof(item)),
            Location = NormalizeTimetableField(item.Location, 200),
            Teacher = NormalizeTimetableField(item.Teacher, 200),
            CourseCode = NormalizeTimetableField(item.CourseCode, 120),
            ClassCode = NormalizeTimetableField(item.ClassCode, 120)
        };
    }

    private static string? NormalizeTimetableField(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Length > maximumLength || value.Any(character => char.IsControl(character) && !char.IsWhiteSpace(character)))
            throw new ArgumentException("课表字段长度或字符无效。");
        return string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static AcademicItem[] ProjectTimetables(IEnumerable<AcademicTimetable> timetables) => timetables
        .SelectMany(term => term.Occurrences.Select(item =>
        {
            var identity = term.TermId + "\n" + JsonSerializer.Serialize(item, JsonOptions);
            var id = "timetable:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            return new AcademicItem(id, new(item.Course, AcademicItemKind.Event, "", item.Course, item.Date,
                item.StartTime, item.Location, EndTime: item.EndTime), AcademicItemStatus.Active, [],
                Timetable: new(term.TermId, term.TermName, term.SourceUrl, term.ImportedAtUtc, item));
        })).ToArray();
}
