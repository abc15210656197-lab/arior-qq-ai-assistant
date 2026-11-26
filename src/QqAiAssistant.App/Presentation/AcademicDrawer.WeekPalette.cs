using System.Windows.Media;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private static readonly (string Code, string[] NamePrefixes, WeekCardColors Colors)[] WeekCoursePalette =
    [
        ("00010011A", ["微积分I"], new(0xEBF1FF, 0x728BB8)),
        ("00030250", ["智能程序设计", "程序设计C语言"], new(0xFFFFDB, 0x968D4C)),
        ("00010011C", ["线性代数"], new(0xFFF3DD, 0xA58150)),
        ("90311101", ["信息科学中的物理学", "信物"], new(0xECFAE0, 0x729154)),
        ("00020032A", ["基础学术英语听说", "基础英语听说"], new(0xF8EDFE, 0x9A7CA9)),
        ("00020022A", ["基础学术英语读写", "基础英语读写"], new(0xFFE5E4, 0xAE7474)),
        ("00040050A", ["鼓楼排球", "排球初级"], new(0xFFEBF4, 0xAC7893)),
        ("00399190", ["科学之光"], new(0xDAFAF5, 0x519489)),
        ("00600010", ["人工智能通识"], new(0xFFEBE0, 0xAF7E65)),
        ("17010960", ["追梦大气"], new(0xFFF8DB, 0x9F8C4B))
    ];

    private static readonly WeekCardColors DefaultCourseColors = new(0xF0ECE4, 0x96856E);
    private static readonly WeekCardColors OfficialEventColors = new(0xEBCFA3, 0x805B24);
    // Tasks use the same brown as events (the user's choice on 11-17); manual and chat-imported items use
    // the same rich official brown so they match official schedule cards in the week calendar.
    private static readonly WeekCardColors OfficialTaskColors = OfficialEventColors;
    private static readonly WeekCardColors CommunityEventColors = new(0xF8ECD8, 0xA48254);
    private static readonly WeekCardColors CommunityTaskColors = CommunityEventColors;
    private static readonly WeekCardColors ManualEventColors = OfficialEventColors;
    private static readonly WeekCardColors ManualTaskColors = OfficialEventColors;
    private static readonly WeekCardColors ImportedCardColors = OfficialEventColors;

    internal static SolidColorBrush? WeekCourseBackground(AcademicItem item) => GetWeekCourseColors(item)?.Background;

    private static WeekCardColors GetWeekCardColors(AcademicItem item)
    {
        if (item.Timetable is not null) return GetWeekCourseColors(item) ?? DefaultCourseColors;
        if (item.IsChatImported) return ImportedCardColors;

        var task = item.Value.Kind == AcademicItemKind.Task;
        if (item.Sources.Count == 0) return task ? ManualTaskColors : ManualEventColors;
        if (item.Sources.Any(source => !source.IsCommunity)) return task ? OfficialTaskColors : OfficialEventColors;
        return task ? CommunityTaskColors : CommunityEventColors;
    }

    private static WeekCardColors? GetWeekCourseColors(AcademicItem item)
    {
        if (item.Timetable is not { } origin) return null;

        var occurrence = origin.Occurrence;
        var byCode = WeekCoursePalette.FirstOrDefault(entry =>
            string.Equals(entry.Code, occurrence.CourseCode, StringComparison.OrdinalIgnoreCase)).Colors;
        if (byCode is not null) return byCode;

        var key = AcademicProfileDiscoveryService.CourseKey(occurrence.Course);
        return WeekCoursePalette.FirstOrDefault(entry => entry.NamePrefixes.Any(prefix =>
            key.StartsWith(prefix, StringComparison.Ordinal))).Colors;
    }

    private sealed class WeekCardColors(int backgroundRgb, int accentRgb)
    {
        internal SolidColorBrush Background { get; } = CreateBrush(backgroundRgb);
        internal SolidColorBrush Accent { get; } = CreateBrush(accentRgb);

        private static SolidColorBrush CreateBrush(int rgb)
        {
            var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            brush.Freeze();
            return brush;
        }
    }
}
