using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicExamPreparationTests
{
    private static readonly DateTimeOffset Published = new(2026, 11, 8, 3, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly ExamDay = new(2026, 11, 12);

    [Fact]
    public void ConnectsTheMatchingCourseAndSectionAndProjectsTheNewDateAfterRescheduling()
    {
        var task = Task("请查看线代2班期中考试座位");
        var right = Exam("exam", "线性代数", audience: "第２班");
        var other = Exam("other", "线性代数", audience: "12班");
        var result = Project(task, right, other).Value;

        Assert.Equal(AcademicDateRole.ExamStartCutoff, result.DateRole);
        Assert.Equal(ExamDay, result.Date);
        Assert.Equal(new TimeOnly(14, 30), result.Time);
        Assert.Equal(right.Sources[0], result.ScheduleEvidence?.Source);
        Assert.Equal(right.Value.Evidence, result.ScheduleEvidence?.Quote);
        Assert.Null(task.Value.Date);

        var revised = right with { Value = right.Value with { Date = ExamDay.AddDays(2), Time = null } };
        var rescheduled = Project(task, revised, other).Value;
        Assert.Equal(ExamDay.AddDays(2), rescheduled.Date);
        Assert.Null(rescheduled.Time);
        Assert.Null(Project(task, right with { Status = AcademicItemStatus.Cancelled }, other).Value.Date);
    }

    [Fact]
    public void KeepsGeneralLookupPendingWhenThereIsMoreThanOneExamOrNoVerifiedQuote()
    {
        var task = Task("考试安排可在教服平台查询");
        var linear = Exam("linear", "线性代数");
        var calculus = Exam("calculus", "微积分");
        var ambiguous = Project(task, linear, calculus).Value;

        Assert.Equal(AcademicDateRole.ExamStartCutoff, ambiguous.DateRole);
        Assert.Null(ambiguous.Date);
        Assert.Null(ambiguous.ScheduleEvidence);
        Assert.Null(Project(task, linear with { Sources = [Source("external", "20002")] }).Value.Date);
        Assert.Equal(ExamDay, Project(task, linear).Value.Date);
        Assert.Null(Assert.Single(AcademicExamPreparation.Project([task, linear], (_, _) => false),
            item => item.Id == task.Id).Value.Date);
    }

    [Theory]
    [InlineData("最晚明天查线代考试座位")]
    [InlineData("请在11月10日前查询线代考试座位")]
    [InlineData("请在考试开始前30分钟查看考试安排")]
    [InlineData("请查看线代期中考试时间。查询截止时间另行通知。")]
    public void DoesNotReplaceAnUnparsedPublishedDeadline(string evidence)
    {
        var task = Task(evidence);
        var result = Project(task, Exam("exam", "线性代数")).Value;
        Assert.Equal(AcademicDateRole.PublishedDeadlinePending, result.DateRole);
        Assert.Null(result.Date);
    }

    [Theory]
    [InlineData("请提前登录网上办事大厅查看考试时间、考试科目和考试地点。")]
    [InlineData("补考报名截止时间另行通知。请提前登录网上办事大厅查看考试时间和座位。")]
    public void GeneralAdvanceReminderOrAnotherDeadlineStillShowsTheExamAssociation(string evidence)
    {
        var task = Task(evidence);
        Assert.Equal(AcademicDateRole.ExamStartCutoff, Project(task).Value.DateRole);
        Assert.Equal(ExamDay, Project(task, Exam("exam", "线性代数")).Value.Date);
    }

    [Theory]
    [InlineData("请查看线代考试成绩")]
    [InlineData("请查看考场纪律")]
    public void KeepsDifferentTasksUnchanged(string evidence)
    {
        var task = Task(evidence);
        Assert.Equal(task, Project(task, Exam("exam", "线性代数")));
    }

    [Fact]
    public void DoesNotOverwriteAnExplicitDateOrMistakeExamReviewForExam()
    {
        var task = Task("请查看线性代数期中考试的座位") with
        {
            Value = Task("请查看线性代数期中考试的座位").Value with
            { Date = ExamDay.AddDays(-2), DateRole = AcademicDateRole.Deadline }
        };
        var exam = Exam("exam", "线性代数");
        Assert.Equal(task, Project(task, exam));
        var undated = Task("请查看线性代数期中考试的座位");
        var reviewClass = exam with { Value = exam.Value with { Title = "线性代数期中考试复习辅导" } };
        var finalExam = exam with { Value = exam.Value with { Title = "线性代数期末考试" } };
        Assert.Null(Project(undated, reviewClass, finalExam).Value.Date);
    }

    private static AcademicItem Project(AcademicItem task, params AcademicItem[] exams) =>
        Assert.Single(AcademicExamPreparation.Project([task, .. exams], (_, _) => true), item => item.Id == task.Id);

    private static AcademicItem Task(string evidence) => new("task", new("查看考试安排", AcademicItemKind.Task, evidence),
        AcademicItemStatus.Active, [Source("lookup")]);

    private static AcademicItem Exam(string id, string course, string? audience = null) => new(id,
        new(course + "期中考试", AcademicItemKind.Event, $"{course}期中考试于11月12日14:30开始", course,
            ExamDay, new TimeOnly(14, 30), Audience: audience, DateRole: AcademicDateRole.Start),
        AcademicItemStatus.Active, [Source(id)]);

    private static AcademicSource Source(string id, string group = "10001") => new(id, group, "技科班群", Published);
}
