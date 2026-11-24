using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicItemTitleTests
{
    // The subject comes from the extraction: the course the notice names, or the one its group is
    // dedicated to (checked there against the group's name). Nothing here recognises particular courses.
    [Theory]
    [InlineData("提交所有作业", "信物")]
    [InlineData("请交全部的作业。", "信物")]
    [InlineData("补交作业", "数据结构")]
    [InlineData("完成课程作业", "大学英语")]
    [InlineData("提交作业", "线代")]
    public void Generic_homework_title_is_preserved_alongside_course_metadata(string title, string groupCourse)
    {
        var item = Item(title, groupCourse);
        Assert.Equal(title, AcademicItemTitle.Display(item));
        Assert.Equal(title, item.Value.Title);
        Assert.Equal("请于今晚提交所有作业。", item.Value.Evidence);
    }

    [Theory]
    [InlineData("提交微积分作业", "信物")]
    [InlineData("提交第 3 次作业", "信物")]
    [InlineData("提交作业", null)]
    [InlineData("提交作业", "  ")]
    public void Specific_titles_or_groups_without_a_course_are_preserved(string title, string? groupCourse) =>
        Assert.Equal(title, AcademicItemTitle.Display(Item(title, groupCourse)));

    [Fact]
    public void A_group_name_alone_never_supplies_a_subject()
    {
        // A built-in list used to recognise these names here; now only a course the extraction returned counts.
        Assert.Null(AcademicItemTitle.Subject(Item("答疑", null, group: "2026级信物群")));
        Assert.Equal("提交作业", AcademicItemTitle.Display(Item("提交作业", null, group: "2026级线代课程群")));
    }

    [Fact]
    public void Conflicting_course_manual_and_event_titles_are_preserved()
    {
        const string title = "提交所有作业";
        var item = Item(title, "信物");
        Assert.Equal(title, AcademicItemTitle.Display(item with { IsManual = true }));
        Assert.Equal(title, AcademicItemTitle.Display(item with { Value = item.Value with { Course = "微积分" } }));
        Assert.Equal(title, AcademicItemTitle.Display(item with { Value = item.Value with { Kind = AcademicItemKind.Event } }));
        Assert.Equal(title, AcademicItemTitle.Display(item with
        {
            Value = item.Value with { Course = "线性代数A", GroupCourse = "线性代数" }
        }));
    }

    [Theory]
    [InlineData("线性代数", null, "线性代数", false)]
    [InlineData(null, "信物", "信物", false)]
    [InlineData("微积分", "信物", "微积分", false)]
    [InlineData(null, "悦读平台", "悦读平台", true)]
    [InlineData(null, null, null, false)]
    public void Subject_prefers_the_course_in_the_notice_then_the_groups_course(string? course, string? groupCourse,
        string? expected, bool platform)
    {
        var item = Item("答疑", groupCourse);
        item = item with { Value = item.Value with { Course = course } };
        Assert.Equal(expected, AcademicItemTitle.Subject(item));
        if (expected is not null) Assert.Equal(platform, AcademicItemTitle.IsPlatformSubject(expected));
    }

    [Theory]
    [InlineData("第五章练习题", "悦读平台")]
    [InlineData("完成第5章练习题", "悦读平台")]
    [InlineData("悦读平台第五章练习题", "悦读平台")]
    [InlineData("第五章练习题", null)]
    [InlineData("时间：11月13日", null)]
    [InlineData("周四停课，周五运动会！", null)]
    public void Model_display_title_is_used_as_written(string title, string? groupCourse)
    {
        var item = Item("原归档标题", groupCourse);
        item = item with { Value = item.Value with { DisplayTitle = title } };
        Assert.Equal(title, AcademicItemTitle.Display(item));
        Assert.Equal(title, item.Value.DisplayTitle);
    }

    [Fact]
    public void Extracted_course_subject_does_not_rewrite_a_generic_exam_title()
    {
        var item = Item("第五章测验", null);
        item = item with { Value = item.Value with { Course = "微积分", Kind = AcademicItemKind.Event } };
        Assert.Equal("第五章测验", AcademicItemTitle.Display(item));
    }

    [Theory]
    [InlineData("日程待核对", "周四全校体育课停课")]
    [InlineData("事项待核对", "周五提交第二版！")]
    [InlineData("待核对的学业事项", "报名截止：11月20日下午")]
    [InlineData("  ", "周日全天停电检修")]
    public void Legacy_generated_placeholder_uses_the_existing_title_without_reprocessing_it(string legacyDisplay, string original)
    {
        var item = Item(original, null);
        item = item with { Value = item.Value with { DisplayTitle = legacyDisplay } };
        Assert.Equal(original, AcademicItemTitle.Display(item));
        Assert.Equal(legacyDisplay, item.Value.DisplayTitle);
    }

    [Theory]
    [InlineData("完成第五章练习题。\n只做奇数题。", null, "悦读平台第五章练习题")]
    [InlineData("请完成第五章练习题。", "请完成悦读平台第五章练习题。", "请完成悦读平台第五章练习题。")]
    [InlineData("完成第五章练习题。", "悦读平台第五章练习题", "悦读平台第五章练习题")]
    public void Primary_statement_shows_the_saved_title_and_details_without_extracting_requirements(string evidence, string? details,
        string expected)
    {
        var item = Item("悦读平台第五章练习题", "悦读平台");
        item = item with { Value = item.Value with { Evidence = evidence, Details = details } };
        Assert.Equal(expected, AcademicItemSynopsis.Display(item));
    }

    [Theory]
    [InlineData("听说和读写", "群友称听说和读写的考试相当于用同一张卷。", "群友称听说和读写的考试相当于用同一张卷。")]
    [InlineData("招新考核任务书", "电控、机械、视觉和硬件组各有任务书，请按意向组别查看。", "招新考核任务书：电控、机械、视觉和硬件组各有任务书，请按意向组别查看。")]
    [InlineData("日程待核对", "实验报告成绩预计下周公布。", "实验报告成绩预计下周公布。")]
    [InlineData("比赛调期！", "原定周五，改到下周一。", "比赛调期！ 原定周五，改到下周一。")]
    public void Legacy_items_have_one_complete_statement_without_losing_the_subject(string title, string details, string expected)
    {
        var item = Item(title, null);
        item = item with { Value = item.Value with { Details = details } };
        Assert.Equal(expected, AcademicItemSynopsis.Display(item));
        Assert.Equal(title, item.Value.Title);
        Assert.Equal(details, item.Value.Details);
    }

    [Fact]
    public void Dated_event_without_a_clock_shows_its_date_in_the_existing_statement()
    {
        var item = Item("借阅培训", null);
        item = item with { Value = item.Value with { Kind = AcademicItemKind.Event, Date = new(2026, 12, 8),
            Evidence = "12月8号举办借阅培训。", Details = "借阅培训的场地待通知。" } };

        Assert.Equal("12月8日 · 借阅培训的场地待通知。", AcademicItemSynopsis.Display(item));
        Assert.Equal("借阅培训", item.Value.Title);
        Assert.Null(item.Value.Time);
        Assert.Equal("12 月 08 号的借阅培训", AcademicItemSynopsis.Display(item with
        {
            Value = item.Value with { Details = "12 月 08 号的借阅培训" }
        }));
        Assert.Equal("借阅培训的场地待通知。", AcademicItemSynopsis.Display(item with
        {
            Value = item.Value with { Time = new(14, 30) }
        }));
    }

    [Fact]
    public void Week_details_show_verbatim_repeated_text_once_without_changing_the_model_summary()
    {
        const string detail = "需要自带计算器。";
        var item = Item("期末考试", null);
        item = item with { Value = item.Value with { Evidence = "下周一开始考试。" + detail, Details = detail } };
        Assert.Null(AcademicItemSynopsis.WeekDetails(item, item.Value.Details));
        Assert.Contains(detail, AcademicItemSynopsis.Display(item), StringComparison.Ordinal);
        Assert.Equal(detail, item.Value.Details);
        Assert.Equal("请带文具。", AcademicItemSynopsis.WeekDetails(item, "请带文具。"));
        Assert.Null(AcademicItemSynopsis.WeekDetails(item, item.Value.Title));
    }

    private static AcademicItem Item(string title, string? groupCourse, string group = "学院通知群") => new("item",
        new(title, AcademicItemKind.Task, "请于今晚提交所有作业。") { GroupCourse = groupCourse }, AcademicItemStatus.Active,
        [new("message", "group", group, DateTimeOffset.UnixEpoch)]);
}
