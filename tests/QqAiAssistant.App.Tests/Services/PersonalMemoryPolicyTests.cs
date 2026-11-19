using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class PersonalMemoryPolicyTests
{
    private static AcademicProfile Legacy(params AcademicProfileCourse[] courses) => new(null, null, null, null, null, courses);

    [Fact]
    public void EmptyOtherCourseSlotIsFilledByCourseKeyWithoutSectionsOrDuplicates()
    {
        var markdown = "# 个人资料\n- 课程：微积分Ⅰ（第一层次）\n- 其他课程包括：\n\n## 回答规则\n- 简明回答，保留依据。";
        var legacy = Legacy(new("微积分I", "2班"), new("线代", "8班", "测试教师"),
            new("线性代数", "9班", "测试教师"), new("校区排球初级14", "14班"));

        var result = PersonalMemoryPolicy.CompleteLegacyProfile(markdown, legacy);

        Assert.Contains("- 课程：微积分Ⅰ（第一层次）", result, StringComparison.Ordinal);
        Assert.Contains("- 其他课程包括：线代（教师：测试教师）、校区排球初级", result, StringComparison.Ordinal);
        Assert.DoesNotContain("14", result, StringComparison.Ordinal);
        Assert.DoesNotContain("2班", result, StringComparison.Ordinal);
        Assert.DoesNotContain("8班", result, StringComparison.Ordinal);
        Assert.DoesNotContain("9班", result, StringComparison.Ordinal);
        Assert.EndsWith("## 回答规则\n- 简明回答，保留依据。", result, StringComparison.Ordinal);
        Assert.Equal(result, PersonalMemoryPolicy.CompleteLegacyProfile(result, legacy));
    }

    [Theory]
    [InlineData("- 课程：我手写的新课程")]
    [InlineData("- 其他课程包括：暂无")]
    [InlineData("- 我没有其他课程。\n- 其他课程包括：")]
    [InlineData("- 我不修读旧课程。")]
    public void ExplicitCourseStatementOrNegativeIsNeverExpandedFromLegacy(string markdown)
    {
        Assert.Equal(markdown, PersonalMemoryPolicy.CompleteLegacyProfile(markdown, Legacy(new AcademicProfileCourse("旧课程", "3班"))));
    }

    [Fact]
    public void HandwrittenPersonalValuesAndRefusalsWinOverLegacy()
    {
        var markdown = "- 姓名：手写姓名\n- 性别：不公开\n- 不要记录学校\n- 书院：手写书院\n- 行政班：实验班8班";
        var legacy = Legacy() with
        {
            DisplayName = "旧姓名", Gender = "男", University = "旧大学", College = "旧书院", ClassName = "旧行政班2班"
        };

        Assert.Equal(markdown, PersonalMemoryPolicy.CompleteLegacyProfile(markdown, legacy));
    }

    [Fact]
    public void MissingFieldsAreAddedOnceWithoutTouchingRules()
    {
        var markdown = AriorMemoryDocument.DefaultTemplate;
        var legacy = Legacy(new AcademicProfileCourse("课程甲", "99班", "合成教师")) with
        { DisplayName = "合成姓名", Cohort = "2026级", ClassName = "技术科学试验班8班" };

        var result = PersonalMemoryPolicy.CompleteLegacyProfile(markdown, legacy);

        Assert.StartsWith(markdown, result, StringComparison.Ordinal);
        Assert.Contains("姓名：合成姓名", result, StringComparison.Ordinal);
        Assert.Contains("行政班：技术科学试验班8班", result, StringComparison.Ordinal);
        Assert.Contains("课程：课程甲（教师：合成教师）", result, StringComparison.Ordinal);
        Assert.DoesNotContain("99班", result, StringComparison.Ordinal);
        Assert.Equal(result, PersonalMemoryPolicy.CompleteLegacyProfile(result, legacy));
    }

    [Fact]
    public void CourseNumbersAreRemovedWhileLevelAdministrativeClassAndOtherNumbersStay()
    {
        var markdown = "- 行政班：技术科学试验班8班\n- 年级：2026级\n- 宿舍：602\n- 时间：10:30\n" +
            "- 课程：微积分I（第一层次）（实验2班）、排球初级14、Python3\n- 回答规则：保留 2026-11-13 日期。";

        var result = PersonalMemoryPolicy.CompleteLegacyProfile(markdown, null);

        Assert.Contains("技术科学试验班8班", result, StringComparison.Ordinal);
        Assert.Contains("2026级", result, StringComparison.Ordinal);
        Assert.Contains("宿舍：602", result, StringComparison.Ordinal);
        Assert.Contains("时间：10:30", result, StringComparison.Ordinal);
        Assert.Contains("微积分I（第一层次）、排球初级、Python3", result, StringComparison.Ordinal);
        Assert.Contains("2026-11-13", result, StringComparison.Ordinal);
    }

    [Fact]
    public void OldScreenshotSectionClausesAreRemovedAsWholeClauses()
    {
        const string markdown = "- 物理以合成教师班为准。截图标为 3 班，旧教务课表标为 2 班。遇到按班号发布的通知，先核对授课教师和最新正式通知。";

        var result = PersonalMemoryPolicy.CompleteLegacyProfile(markdown, null);

        Assert.Equal("- 物理以合成教师班为准。遇到按班号发布的通知，先核对授课教师和最新正式通知。", result);
        Assert.DoesNotContain("标为", result, StringComparison.Ordinal);
    }

    [Fact]
    public void LatestSavedCompleteCourseTextDoesNotRegainAnOlderCourse()
    {
        const string markdown = "- 其他课程包括：当前课程甲、当前课程乙\n- 遇到按班号发布的通知，先核对授课教师和最新正式通知。";

        Assert.Equal(markdown, PersonalMemoryPolicy.CompleteLegacyProfile(markdown, Legacy(new AcademicProfileCourse("已不再修读的课程", "2班"))));
    }

    [Fact]
    public void ExistingPersonalParagraphAndCourseNarrativesNeverAppendAnOlderProfile()
    {
        const string markdown = "- 称呼 Alex。是男生，宿舍602，就读于示例大学，示例书院大一新生，技术科学试验班8班\n" +
            "- 四门主课是微积分Ⅰ（第一层次）、线性代数、物理学、程序设计\n" +
            "- 本学期课表还包括阅读课53班、校区排球初级14\n- 回答规则：按 2026-11-13 10:30 的原文核对。";
        var legacy = Legacy(new AcademicProfileCourse("旧课程", "2班")) with
        { DisplayName = "旧称呼", University = "旧大学", College = "旧书院", ClassName = "旧行政班2班", Gender = "女" };

        var result = PersonalMemoryPolicy.CompleteLegacyProfile(markdown, legacy);

        Assert.Equal(markdown.Replace("阅读课53班", "阅读课", StringComparison.Ordinal)
            .Replace("排球初级14", "排球初级", StringComparison.Ordinal), result);
        Assert.Equal(result, PersonalMemoryPolicy.CompleteLegacyProfile(result, legacy));
        Assert.Equal(result, PersonalMemoryPolicy.CompleteLegacyProfile(markdown, null));
        var projected = PersonalMemoryPolicy.ForRelevance(result);
        Assert.Equal("Alex", projected.DisplayName);
        Assert.Equal("男", projected.Gender);
        Assert.Equal("示例大学", projected.University);
        Assert.Null(projected.ClassName); // The unlabeled paragraph is kept for AI; projection does not guess its class role.
        Assert.All(projected.Courses, course => Assert.Null(course.Section));
    }

    [Fact]
    public void AnExistingAliasInTheDocumentIsNotAddedAgainToTheEmptyOtherSlot()
    {
        const string markdown = "- 课程：线代\n- 其他课程包括：";

        var result = PersonalMemoryPolicy.CompleteLegacyProfile(markdown,
            Legacy(new("线性代数", "3班"), new("课程乙", "4班")));

        Assert.Equal("- 课程：线代\n- 其他课程包括：课程乙", result);
    }

    [Fact]
    public void RelevanceUsesOnlyExplicitDocumentFieldsAndNeverCourseSections()
    {
        const string markdown = "- 姓名：合成姓名\n- 学校：示例大学\n- 书院：示例书院\n- 年级：2026级\n" +
            "- 行政班：技科8班\n- 性别：男生\n- 课程：线性代数2班（教师：合成教师）、排球初级14\n" +
            "- 已确认身份：普通学生\n- 不适用对象：体育舞蹈\n- 课程清单已完整。";

        var result = PersonalMemoryPolicy.ForRelevance(markdown);

        Assert.Equal("合成姓名", result.DisplayName);
        Assert.Equal("示例大学", result.University);
        Assert.Equal("示例书院", result.College);
        Assert.Equal("2026级", result.Cohort);
        Assert.Equal("技科8班", result.ClassName);
        Assert.Equal("男", result.Gender);
        Assert.Equal(new[] { "线性代数", "排球初级" }, result.Courses.Select(course => course.Name));
        Assert.Equal("合成教师", result.Courses[0].Teacher);
        Assert.All(result.Courses, course => Assert.Null(course.Section));
        Assert.False(result.IsCourseListComplete);
        Assert.Equal("普通学生", Assert.Single(result.AudienceMemberships!));
        Assert.Equal("体育舞蹈", Assert.Single(result.ExcludedAudiences!));
    }

    [Fact]
    public void UnknownContradictoryAndThirdPartyDataStayUnknown()
    {
        const string markdown = "- 姓名：不公开\n- 性别：男\n- 性别：女\n- 朋友的学校：朋友大学\n- 朋友的课程：他人课程\n" +
            "> 姓名：引用姓名\n```\n学校：示例大学\n课程：代码示例课程\n```\n- 宿舍：602";

        var result = PersonalMemoryPolicy.ForRelevance(markdown);

        Assert.Null(result.DisplayName);
        Assert.Null(result.Gender);
        Assert.Null(result.University);
        Assert.Null(result.ClassName);
        Assert.Empty(result.Courses);
        Assert.False(result.IsCourseListComplete);
    }

    [Fact]
    public void EmptyDocumentDoesNotFallBackToAnyOldProfileOrGuessDemographics()
    {
        var result = PersonalMemoryPolicy.ForRelevance(null);

        Assert.Null(result.DisplayName);
        Assert.Null(result.University);
        Assert.Null(result.College);
        Assert.Null(result.Cohort);
        Assert.Null(result.ClassName);
        Assert.Null(result.MajorOrTrack);
        Assert.Null(result.Gender);
        Assert.Empty(result.Courses);
        Assert.False(result.IsCourseListComplete);
    }

    [Fact]
    public void ExplicitNaturalSelfStatementsAreProjectedWithoutInferringAnythingElse()
    {
        const string markdown = "我叫合成姓名。\n我是2026级学生。\n我的行政班是实验班8班。\n我这学期选修了《线性代数》。";

        var result = PersonalMemoryPolicy.ForRelevance(markdown);

        Assert.Equal("合成姓名", result.DisplayName);
        Assert.Equal("2026级", result.Cohort);
        Assert.Equal("实验班8班", result.ClassName);
        Assert.Equal("线性代数", Assert.Single(result.Courses).Name);
        Assert.Null(result.Gender);
    }

    [Theory]
    [InlineData("- 称呼 小余。就读于示例大学，示例书院大一新生。", "示例书院")]
    [InlineData("我是独立学院本科学生。", "独立学院")]
    [InlineData("书院或院系：示例书院", "示例书院")]
    [InlineData("朋友是示例书院大一新生。", null)]
    [InlineData("- 称呼 小余。就读于示例大学，朋友是示例书院大一新生。", null)]
    public void ExplicitPersonalEnrollmentCanSupplyCollege(string markdown, string? college) =>
        Assert.Equal(college, PersonalMemoryPolicy.ForRelevance(markdown).College);

    [Fact]
    public void CleanupPreservesNewlinesIndentationAndNonCourseText()
    {
        const string markdown = "# 背景\r\n  - 课程：课程甲2班\r\n  - 宿舍：602\r\n\r\n## 回答规则\r\n保持这里的原文。\r\n";

        var result = PersonalMemoryPolicy.CompleteLegacyProfile(markdown, null);

        Assert.Equal(markdown.Replace("课程甲2班", "课程甲", StringComparison.Ordinal), result);
    }
}
