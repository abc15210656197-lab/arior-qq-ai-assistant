using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicItemTitleTests
{
    // The subject comes from the extraction: the course the notice names, or the one its group is
    // dedicated to (checked there against the group's name). Nothing here recognises particular courses.
    [Theory]
    [InlineData("提交所有作业", "信物", "提交信物作业")]
    [InlineData("请交全部的作业。", "信物", "提交信物作业")]
    [InlineData("补交作业", "数据结构", "补交数据结构作业")]
    [InlineData("完成课程作业", "大学英语", "完成大学英语作业")]
    [InlineData("提交作业", "线代", "提交线代作业")]
    public void Generic_homework_names_the_course_its_group_is_dedicated_to(string title, string groupCourse, string expected)
    {
        var item = Item(title, groupCourse);
        Assert.Equal(expected, AcademicItemTitle.Display(item));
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
        // The notice and the group naming the same course in a longer and a shorter form do not conflict.
        Assert.Equal("提交线性代数A作业", AcademicItemTitle.Display(item with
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
    [InlineData("第五章练习题", "悦读平台", "悦读平台第五章练习题")]
    [InlineData("完成第5章练习题", "悦读平台", "完成悦读平台第5章练习题")]
    [InlineData("悦读平台第五章练习题", "悦读平台", "悦读平台第五章练习题")]
    [InlineData("第五章练习题", null, "第五章练习题")]
    [InlineData("时间：11月13日", null, "待核对的学业事项")]
    public void A_generic_display_title_gains_the_subject_without_changing_the_saved_title(string title, string? groupCourse,
        string expected)
    {
        var item = Item("原归档标题", groupCourse);
        item = item with { Value = item.Value with { DisplayTitle = title } };
        Assert.Equal(expected, AcademicItemTitle.Display(item));
        Assert.Equal(title, item.Value.DisplayTitle);
    }

    [Fact]
    public void Extracted_course_subject_qualifies_a_generic_exam_title()
    {
        var item = Item("第五章测验", null);
        item = item with { Value = item.Value with { Course = "微积分", Kind = AcademicItemKind.Event } };
        Assert.Equal("微积分第五章测验", AcademicItemTitle.Display(item));
    }

    [Theory]
    [InlineData("完成第五章练习题。\n只做奇数题。", null, "悦读平台第五章练习题：只做奇数题。")]
    [InlineData("请完成第五章练习题。", "请完成悦读平台第五章练习题。", "请完成悦读平台第五章练习题。")]
    [InlineData("完成第五章练习题。", "悦读平台第五章练习题", "悦读平台第五章练习题")]
    public void Primary_statement_combines_the_subject_and_requirements_once(string evidence, string? details, string expected)
    {
        var item = Item("第五章练习题", "悦读平台");
        item = item with { Value = item.Value with { Evidence = evidence, Details = details } };
        Assert.Equal(expected, AcademicItemSynopsis.Display(item));
    }

    [Theory]
    [InlineData("听说和读写", "群友称听说和读写的考试相当于用同一张卷。", "群友称听说和读写的考试相当于用同一张卷。")]
    [InlineData("招新考核任务书", "电控、机械、视觉和硬件组各有任务书，请按意向组别查看。", "招新考核任务书：电控、机械、视觉和硬件组各有任务书，请按意向组别查看。")]
    [InlineData("日程待核对", "实验报告成绩预计下周公布。", "实验报告成绩预计下周公布。")]
    public void Legacy_items_have_one_complete_statement_without_losing_the_subject(string title, string details, string expected)
    {
        var item = Item(title, null);
        item = item with { Value = item.Value with { Details = details } };
        Assert.Equal(expected, AcademicItemSynopsis.Display(item));
        Assert.Equal(title, item.Value.Title);
        Assert.Equal(details, item.Value.Details);
    }

    private static AcademicItem Item(string title, string? groupCourse, string group = "学院通知群") => new("item",
        new(title, AcademicItemKind.Task, "请于今晚提交所有作业。") { GroupCourse = groupCourse }, AcademicItemStatus.Active,
        [new("message", "group", group, DateTimeOffset.UnixEpoch)]);
}
