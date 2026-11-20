using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicContextExpansionPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 12, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public void EmptyExtractionStillSearchesAnExplicitUnresolvedReference()
    {
        var notice = Notice("地点还是之前那里。") with
        {
            Context = [Notice("请问机器人工作坊地点在哪里？", "question", Now.AddMinutes(-1)) with { IsExplicitReplyContext = true }]
        };
        var request = AcademicContextExpansionPolicy.Analyze(notice, []);
        Assert.True(request.ShouldExpand);
        Assert.True(request.MissingFields.HasFlag(AcademicInformationGap.Reference));
        Assert.Contains("机器人工作坊", request.QueryTerms);
    }

    [Fact]
    public void UnresolvedNameDateAndOldLocationProduceOneBoundedSearchRequest()
    {
        var notice = Notice("机器人工作坊和上次安排一样，地点也照旧。");
        var candidate = new AcademicCandidate("日程待核对", AcademicItemKind.Event, notice.Text, NeedsReview: true,
            Details: "活动名称和具体地点仍需核实。");
        var request = AcademicContextExpansionPolicy.Analyze(notice, [candidate]);
        Assert.True(request.ShouldExpand);
        Assert.True(request.MissingFields.HasFlag(AcademicInformationGap.Subject));
        Assert.True(request.MissingFields.HasFlag(AcademicInformationGap.Date));
        Assert.True(request.MissingFields.HasFlag(AcademicInformationGap.Location));
        Assert.True(request.MissingFields.HasFlag(AcademicInformationGap.Reference));
        Assert.Contains("机器人工作坊", request.QueryTerms);
        Assert.DoesNotContain("日程待核对", request.QueryTerms);
    }

    [Theory]
    [InlineData("请完成阅读笔记。", "完成阅读笔记")]
    [InlineData("有空记得报名志愿服务。", "报名志愿服务")]
    [InlineData("整理实验照片，留作报告材料。", "整理实验照片")]
    public void OrdinaryTasksDoNotRequireAnInventedDeadlineOrLocation(string text, string title)
    {
        var request = AcademicContextExpansionPolicy.Analyze(Notice(text), [new(title, AcademicItemKind.Task, text)]);
        Assert.False(request.ShouldExpand);
        Assert.Empty(request.QueryTerms);
    }

    [Fact]
    public void MissingDateForAnExplicitDeadlineIsWorthLookingUp()
    {
        const string text = "实验报告截止时间见之前的通知。";
        var candidate = new AcademicCandidate("实验报告", AcademicItemKind.Task, text, NeedsReview: true)
        { ReviewReason = "未找到这项任务的截止日期。", ReviewReasonOrigin = AcademicReviewReasonOrigin.Model };
        var request = AcademicContextExpansionPolicy.Analyze(Notice(text), [candidate]);
        Assert.True(request.MissingFields.HasFlag(AcademicInformationGap.Date));
        Assert.False(request.MissingFields.HasFlag(AcademicInformationGap.Time));
        Assert.Contains("实验报告", request.QueryTerms);
    }

    [Theory]
    [InlineData("实验中心305室", true)]
    [InlineData("实验中心306室", false)]
    public void AnUnnamedEventSearchesItsQuotedVenueBeforeGenericReminderText(string modelVenue, bool present)
    {
        const string text = "请准时到实验中心305室参加活动。";
        var candidate = new AcademicCandidate("参加活动", AcademicItemKind.Event, text, Location: modelVenue);
        var request = AcademicContextExpansionPolicy.Analyze(Notice(text), [candidate]);
        Assert.True(request.MissingFields.HasFlag(AcademicInformationGap.Subject));
        Assert.DoesNotContain("参加活动", request.QueryTerms);
        if (present) Assert.Equal(modelVenue, request.QueryTerms.First());
        else Assert.DoesNotContain(modelVenue, request.QueryTerms);
    }

    [Fact]
    public void CommunityReviewAloneAndAnAbsentLocationDoNotTriggerAnotherSearch()
    {
        const string text = "机器人工作坊11月14日19点开始。";
        var candidate = new AcademicCandidate("机器人工作坊", AcademicItemKind.Event, text,
            Date: new(2026, 11, 14), Time: new(19, 0)).RequireReview(AcademicCandidate.CommunityReviewReason);
        Assert.False(AcademicContextExpansionPolicy.Analyze(Notice(text), [candidate]).ShouldExpand);
    }

    [Theory]
    [InlineData("晚上", "机器人工作坊11月14日晚上举行。")]
    [InlineData(null, "机器人工作坊11月14日全天开放。")]
    public void AnExplicitBroadPeriodOrAllDayEventDoesNotNeedAnInventedClock(string? wording, string text)
    {
        var candidate = new AcademicCandidate("机器人工作坊", AcademicItemKind.Event, text,
            Date: new(2026, 11, 14), NeedsReview: true) { ScheduleWording = wording };
        Assert.False(AcademicContextExpansionPolicy.Analyze(Notice(text), [candidate]).ShouldExpand);
    }

    [Fact]
    public void ADayOnlyTaskDeadlineIsCompleteWithoutAClock()
    {
        const string text = "11月14日前提交实验报告。";
        var candidate = new AcademicCandidate("实验报告", AcademicItemKind.Task, text,
            Date: new(2026, 11, 14), DateRole: AcademicDateRole.Deadline);
        Assert.False(AcademicContextExpansionPolicy.Analyze(Notice(text), [candidate]).ShouldExpand);
    }

    [Fact]
    public void AnExplicitRequestToCheckHistoricalTimingCanExpandAnEveningEvent()
    {
        const string text = "机器人工作坊11月14日晚上举行，和上次安排一样。";
        var candidate = new AcademicCandidate("机器人工作坊", AcademicItemKind.Event, text,
            Date: new(2026, 11, 14), NeedsReview: true)
        {
            ScheduleWording = "晚上", ReviewReason = "需回查历史通知核实具体时间。", ReviewReasonOrigin = AcademicReviewReasonOrigin.Model
        };
        var request = AcademicContextExpansionPolicy.Analyze(Notice(text), [candidate]);
        Assert.True(request.ShouldExpand);
        Assert.True(request.MissingFields.HasFlag(AcademicInformationGap.Time));
        Assert.True(request.MissingFields.HasFlag(AcademicInformationGap.Reference));
    }

    [Theory]
    [InlineData("机器人工作坊活动时间待定，具体安排另行通知。")]
    [InlineData("机器人工作坊暂定11月14日19点，最终时间以后通知。")]
    public void ExplicitlyTentativeTimingDoesNotAskHistoryToSupplyAFinalTime(string text)
    {
        var candidate = new AcademicCandidate("机器人工作坊", AcademicItemKind.Event, text, NeedsReview: true);
        var request = AcademicContextExpansionPolicy.Analyze(Notice(text), [candidate]);
        Assert.False(request.MissingFields.HasFlag(AcademicInformationGap.Date));
        Assert.False(request.MissingFields.HasFlag(AcademicInformationGap.Time));
        Assert.False(request.ShouldExpand);
    }

    [Fact]
    public void AModelCanAskForMissingHistoryWithoutTreatingEveryReviewAsAGap()
    {
        const string text = "机器人工作坊11月14日19点开始。";
        var candidate = new AcademicCandidate("机器人工作坊", AcademicItemKind.Event, text,
            Date: new(2026, 11, 14), Time: new(19, 0), NeedsReview: true)
        { ReviewReason = "需要查阅原通知核实对应场次。", ReviewReasonOrigin = AcademicReviewReasonOrigin.Model };
        Assert.Equal(AcademicInformationGap.Reference, AcademicContextExpansionPolicy.Analyze(Notice(text), [candidate]).MissingFields);
    }

    [Fact]
    public void QueriesAreBoundedAndCannotUseAnUnboundGroupOrAnInventedTitle()
    {
        const string text = "机器人工作坊、纸桥竞赛、摄影展览、科学沙龙、读书分享的日期在哪里？";
        var notice = Notice(text) with
        {
            Context = [Notice("秘密项目晚会", "other") with { Source = new("other", "10003", "其他群", Now.AddMinutes(-1)) }]
        };
        var candidate = new AcademicCandidate("虚构跨校大会", AcademicItemKind.Event, text, Course: "秘密项目晚会");
        var request = AcademicContextExpansionPolicy.Analyze(notice, [candidate]);
        Assert.True(request.ShouldExpand);
        Assert.InRange(request.QueryTerms.Count, 1, AcademicContextExpansionPolicy.MaximumQueryTerms);
        Assert.All(request.QueryTerms, term => Assert.InRange(term.Length, 2, AcademicContextExpansionPolicy.MaximumQueryTermLength));
        Assert.DoesNotContain("虚构跨校大会", request.QueryTerms);
        Assert.DoesNotContain("秘密项目晚会", request.QueryTerms);
        Assert.Equal(request.QueryTerms.Count, request.QueryTerms.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void EmptyChatterCancellationAndRepresentationalLimitsAreNotMissingInformation()
    {
        Assert.False(AcademicContextExpansionPolicy.Analyze(Notice("收到，谢谢！"), []).ShouldExpand);
        const string cancelled = "取消机器人工作坊。";
        Assert.False(AcademicContextExpansionPolicy.Analyze(Notice(cancelled),
            [new("机器人工作坊", AcademicItemKind.Event, cancelled, Change: AcademicChange.Cancel)]).ShouldExpand);
        const string longRange = "机器人工作坊从11月14日晚持续至15日凌晨。";
        var candidate = new AcademicCandidate("机器人工作坊", AcademicItemKind.Event, longRange, NeedsReview: true)
            { UnrepresentableRange = new(Now.AddDays(3)) };
        Assert.False(AcademicContextExpansionPolicy.Analyze(Notice(longRange), [candidate]).ShouldExpand);
    }

    private static AcademicNotice Notice(string text, string id = "anchor", DateTimeOffset? sent = null) =>
        new(new(id, "10002", "测试活动群", sent ?? Now), text);
}
