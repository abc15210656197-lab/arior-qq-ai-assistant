using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class NjuTimetableImportTests
{
    private const string Timetable = """
        2026-2027学年 第1学期
        第1节 (08:00~08:50)
        第2节
        (09:00~09:50)

        00012345 编程
        老师
        周二 1-2节 7-9周
        第7周、第9周：教室一; 第8周：教室二

        00012346文学
        老师
        周五 1-2节 6-7周
        教室三
        """;

    [Fact]
    public void ExpandsCourseWeeksAndLocationsAndAppliesOfficialMakeupDays()
    {
        var parsed = NjuTimetableImport.Parse(Timetable, NjuTimetableImport.KnownFirstMonday);
        Assert.Equal(NjuTimetableImport.KnownTerm, parsed.TermId);
        Assert.Equal(4, parsed.Occurrences.Length);
        var makeup = parsed.Occurrences[0];
        Assert.Equal(new DateOnly(2026, 9, 20), makeup.Date);
        Assert.Equal(new TimeOnly(8, 0), makeup.StartTime);
        Assert.Equal(new TimeOnly(9, 50), makeup.EndTime);
        Assert.Equal(7, makeup.TeachingWeek);
        Assert.Equal("教室一", makeup.Location);
        Assert.Contains(parsed.Occurrences, course => course.Date == new DateOnly(2026, 10, 13) && course.Location == "教室二");
        Assert.DoesNotContain(parsed.Occurrences, course => course.Date.Month == 10 && course.Date.Day is >= 1 and <= 7);
    }

    [Fact]
    public void RejectsWeeklyOrIncompleteCopiesAndWrongSemesterAnchor()
    {
        Assert.Throws<FormatException>(() => NjuTimetableImport.Parse(Timetable + "\n切换为：学期课表", NjuTimetableImport.KnownFirstMonday));
        Assert.Throws<FormatException>(() => NjuTimetableImport.Parse(Timetable.Replace("1-2节 6-7周", "1-3节 6-7周"), NjuTimetableImport.KnownFirstMonday));
        Assert.Throws<FormatException>(() => NjuTimetableImport.Parse(Timetable, NjuTimetableImport.KnownFirstMonday.AddDays(7)));
    }
}
