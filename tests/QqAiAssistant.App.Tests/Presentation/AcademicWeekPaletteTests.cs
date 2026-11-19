using System.Windows.Media;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicWeekPaletteTests
{
    [Theory]
    [InlineData(AcademicItemKind.Event)]
    [InlineData(AcademicItemKind.Task)]
    public void OfficialSourcesUseDeeperFillAndAccentThanCommunitySources(AcademicItemKind kind)
    {
        var official = new AcademicSource("official", "official-group", "官方群", DateTimeOffset.UnixEpoch);
        var community = new AcademicSource("community", "community-group", "普通群", DateTimeOffset.UnixEpoch, IsCommunity: true);
        var item = new AcademicItem("item", new("事项", kind, ""), AcademicItemStatus.Active, []);
        var officialRow = new AcademicDrawer.AcademicDrawerRow(item with { Sources = [official] }, null);
        var communityRow = new AcademicDrawer.AcademicDrawerRow(item with { Sources = [community] }, null);
        var combinedRow = new AcademicDrawer.AcademicDrawerRow(item with { Sources = [community, official] }, null);

        Assert.True(Luminance(officialRow.WeekBackground.Color) < Luminance(communityRow.WeekBackground.Color));
        Assert.True(Luminance(officialRow.WeekAccent.Color) < Luminance(communityRow.WeekAccent.Color));
        Assert.Same(officialRow.WeekBackground, combinedRow.WeekBackground);
        Assert.Same(officialRow.WeekAccent, combinedRow.WeekAccent);
        Assert.True(officialRow.WeekBackground.IsFrozen);
        Assert.True(communityRow.WeekAccent.IsFrozen);
    }

    [Theory]
    [InlineData("00030250", "智能程序设计", 255, 255, 219)]
    [InlineData("17010960", "追梦大气", 255, 248, 219)]
    public void YellowCoursesKeepTheirFillAndUseAWarmAccent(string courseCode, string name, int red, int green, int blue)
    {
        var occurrence = new AcademicCourseOccurrence(name, new(2026, 11, 11), new(8, 0), new(9, 50), CourseCode: courseCode);
        var origin = new AcademicCourseOrigin("term", "学期", "https://example.test", DateTimeOffset.UnixEpoch, occurrence);
        var item = new AcademicItem("item", new(name, AcademicItemKind.Event, ""), AcademicItemStatus.Active, [], Timetable: origin);
        var row = new AcademicDrawer.AcademicDrawerRow(item, null);

        Assert.Equal(Color.FromRgb((byte)red, (byte)green, (byte)blue), row.WeekBackground.Color);
        Assert.True(row.WeekAccent.Color.R >= row.WeekAccent.Color.G);
        Assert.True(row.WeekAccent.Color.G > row.WeekAccent.Color.B);
    }

    private static double Luminance(Color color) => (0.2126 * color.ScR) + (0.7152 * color.ScG) + (0.0722 * color.ScB);
}
