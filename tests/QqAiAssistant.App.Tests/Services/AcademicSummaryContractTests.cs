using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicSummaryContractTests
{
    [Theory]
    [InlineData("上一次练习使用过ai的同学在问卷里做，我现在发布了，截止日期一样", "在问卷里做", "悦读平台第五章练习问卷", "上一次练习使用过ai的同学")]
    [InlineData("写没用AI的再去第五章做一下内部链接", "第五章做一下内部链接", "悦读平台第五章制作内部链接", "写没用AI的")]
    public async Task DisplaySummaryCanUseItsBoundContextWithoutChangingVerbatimIdentity(
        string original, string identity, string display, string audience)
    {
        const string context = "老师正在说明悦读平台第五章练习，按上一次是否使用AI分别办理。";
        var response = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        {
            title = identity, display_title = display, kind = "task", evidence = original, change = "create", audience,
            display_title_sources = new[] { new { source = "m1", quote = original }, new { source = "m2", quote = context } }
        } } } });
        var notice = Notice("notice", original) with { Context = [Notice("context", context)] };
        var item = Assert.Single((await new AcademicNoticeExtractor(new Client(response)).ExtractAsync([notice]))["notice"]);
        Assert.Equal(identity, item.Title);
        Assert.Equal(original, item.Evidence);
        Assert.Equal(display, item.DisplayTitle);
        Assert.Equal(audience, item.Audience);
        Assert.Null(item.Date);
        Assert.Null(item.ScheduleEvidence);
    }

    [Theory]
    [InlineData("m4", "另一条通知的主题是悦读平台第五章练习。")]
    [InlineData("m3", "编造的第五章主题")]
    [InlineData("m404", "授权来源之外")]
    public async Task DisplaySummaryIsPreservedForReviewWhenItsCitationDoesNotMatchThisNotice(string source, string quote)
    {
        const string original = "请填写问卷。";
        var response = JsonSerializer.Serialize(new object[]
        {
            new { source = "m1", items = new[] { new { title = "问卷", display_title = "悦读平台第五章练习问卷",
                kind = "task", evidence = original, change = "create", display_title_sources = new[]
                { new { source = "m1", quote = original }, new { source, quote } } } } },
            new { source = "m2", items = Array.Empty<object>() }
        });
        var one = Notice("one", original) with { Context = [Notice("first-context", "仅说明一份问卷。") ] };
        var two = Notice("two", "另一条通知。") with { Context = [Notice("other-context", "另一条通知的主题是悦读平台第五章练习。") ] };
        var item = Assert.Single((await new AcademicNoticeExtractor(new Client(response)).ExtractAsync([one, two]))["one"]);
        Assert.Equal("问卷", item.Title);
        Assert.Equal("悦读平台第五章练习问卷", item.DisplayTitle);
        Assert.True(item.NeedsReview);
        Assert.Contains("标题引用", item.ReviewReason);
        Assert.Null(item.SubjectEvidence);
        Assert.Equal(original, item.Evidence);
    }

    [Fact]
    public async Task HistoricalContextAloneCannotVerifyTheNewDisplayTitleOfAnUnrelatedItem()
    {
        const string response = """[{"source":"m1","items":[{"title":"问卷","display_title":"悦读平台第五章练习问卷","kind":"task","evidence":"请填写问卷。","change":"create","display_title_sources":[{"source":"m2","quote":"悦读平台第五章练习"}]}]}]""";
        var notice = Notice("notice", "请填写问卷。") with { Context = [Notice("context", "悦读平台第五章练习")] };
        var item = Assert.Single((await new AcademicNoticeExtractor(new Client(response)).ExtractAsync([notice]))["notice"]);
        Assert.Equal("问卷", item.Title);
        Assert.Equal("悦读平台第五章练习问卷", item.DisplayTitle);
        Assert.True(item.NeedsReview);
        Assert.Contains("标题引用", item.ReviewReason);
        Assert.Null(item.SubjectEvidence);
    }

    [Fact]
    public async Task CommunityDisplaySummaryKeepsItsTextButCannotCiteAnotherAuthorizedGroup()
    {
        const string response = """[{"source":"m1","items":[{"title":"问卷","display_title":"悦读平台第五章练习问卷","kind":"task","evidence":"听说需要填写问卷。","change":"create","display_title_sources":[{"source":"m1","quote":"填写问卷"},{"source":"m2","quote":"悦读平台第五章练习"}]}]}]""";
        var notice = Notice("notice", "听说需要填写问卷。") with { Source = Notice("notice", "").Source with { IsCommunity = true } };
        var other = Notice("other", "悦读平台第五章练习") with { Source = Notice("other", "").Source with { GroupId = "other-group", IsCommunity = true } };
        var item = Assert.Single((await new AcademicNoticeExtractor(new Client(response)).ExtractCommunityAsync([notice, other]))["notice"]);
        Assert.Equal("问卷", item.Title);
        Assert.Equal("悦读平台第五章练习问卷", item.DisplayTitle);
        Assert.True(item.NeedsReview);
        Assert.Contains("标题引用", item.ReviewReason);
        Assert.Null(item.SubjectEvidence);
        Assert.NotEqual(AcademicCandidate.CommunityReviewReason, item.ReviewReason);
    }

    [Theory]
    [InlineData("请填写问卷，截止日期一样。", "deadline", AcademicDateRole.Deadline)]
    [InlineData("请填写问卷，截止时间尚未公布。", "deadline", AcademicDateRole.Deadline)]
    [InlineData("请填写问卷。", "deadline", AcademicDateRole.Unspecified)]
    public async Task MissingDeadlineValueIsNotAContradictoryDateRole(string original, string role, AcademicDateRole expected)
    {
        var response = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        { title = "问卷", kind = "task", evidence = original, change = "create", date_role = role, date = (string?)null } } } });
        var item = Assert.Single((await new AcademicNoticeExtractor(new Client(response)).ExtractAsync([Notice("notice", original)]))["notice"]);
        Assert.Equal(expected, item.DateRole);
        Assert.Null(item.Date);
        Assert.Null(item.Time);
        Assert.DoesNotContain("时间用途与原文不符", item.ReviewReason ?? "");
    }

    [Fact]
    public async Task AVerifiedStartTimeStillRejectsAnOppositeDeclaredDeadline()
    {
        const string response = """[{"source":"m1","items":[{"title":"说明会","kind":"event","evidence":"说明会于明天14:30开始。","change":"create","date_role":"deadline"}]}]""";
        var item = Assert.Single((await new AcademicNoticeExtractor(new Client(response))
            .ExtractAsync([Notice("notice", "说明会于明天14:30开始。")]))["notice"]);
        Assert.Equal(AcademicDateRole.Start, item.DateRole);
        Assert.True(item.NeedsReview);
        Assert.Contains("时间用途与原文不符", item.ReviewReason);
    }

    private static AcademicNotice Notice(string id, string text) => new(
        new(id, "group", "课程群", DateTimeOffset.Parse("2026-11-09T01:00:00Z")), text);

    private sealed class Client(string response) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(response, AiCompletionStatus.Completed, "stop"));
    }
}
