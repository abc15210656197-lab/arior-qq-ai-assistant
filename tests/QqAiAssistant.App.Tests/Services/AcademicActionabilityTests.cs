using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicActionabilityTests
{
    [Theory]
    [InlineData(false, "微积分A可以替代B，只是培养方案的课程替代关系。")]
    [InlineData(false, "跨专业准出需满足培养要求，这里解释的是准出规则。")]
    [InlineData(true, "准入考四门主课，大家讨论的是要求，不是本次考试安排。")]
    [InlineData(true, "微积分A可以替代B，只是培养方案的课程替代关系。")]
    public async Task PolicyBackgroundProducesNoTaskButKeepsTheSourceDecision(bool community, string original)
    {
        var client = new ReplyClient("""[{"source":"m1","disposition":"background","decision_reason":"仅解释长期规则，没有提出当前具体行动或事件。","items":[]}]""");
        var result = await Extract(community, original, client);
        Assert.Empty(result["original"]);
        Assert.Equal(community ? AcademicExtractionPrompt.CommunityQuestion : AcademicExtractionPrompt.OfficialQuestion,
            client.Request!.Question);
        Assert.Equal(original, Assert.Single(client.Request.Evidence).Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConcreteUndatedActionAboutTheSamePolicyIsStillKept(bool community)
    {
        const string original = "请本次申请课程替代的同学填写确认表。";
        var client = new ReplyClient(JsonSerializer.Serialize(new[]
        {
            new { source = "m1", disposition = "actionable", decision_reason = "要求本次申请人填写具体表单，日期未说明。",
                items = new[] { new { title = "确认表", display_title = "课程替代申请确认表", kind = "task",
                    evidence = original, change = "create", needs_review = true, review_reason = "未说明此次确认表的截止日期。" } } }
        }));
        var item = Assert.Single((await Extract(community, original, client))["original"]);
        Assert.Equal(AcademicItemKind.Task, item.Kind);
        Assert.Null(item.Date);
        Assert.Equal(original, item.Evidence);
    }

    [Fact]
    public async Task ConcreteCommunityEventIsNotLostBecauseItIsUnverified()
    {
        const string original = "听说学院将举办转专业说明会，具体时间还没通知。";
        var client = new ReplyClient(JsonSerializer.Serialize(new[]
        {
            new { source = "m1", disposition = "actionable", decision_reason = "转述将举办一场具体说明会。",
                items = new[] { new { title = "转专业说明会", kind = "event", evidence = original,
                    change = "create", needs_review = true, review_reason = "群友转述，尚无正式时间通知。" } } }
        }));
        var item = Assert.Single((await Extract(true, original, client))["original"]);
        Assert.Equal(AcademicItemKind.Event, item.Kind);
        Assert.True(item.NeedsReview);
        Assert.Null(item.Date);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConcreteConditionalPhotoTaskIsNotDeletedByItsWording(bool community)
    {
        const string original = "本次系统校验：没有原照片的参与者可上传空白照片完成校验。";
        var client = new ReplyClient(JsonSerializer.Serialize(new[]
        {
            new { source = "m1", disposition = "actionable", items = new[]
            {
                new { title = "空白照片", kind = "task", evidence = original, change = "create",
                    audience = "没有原照片的参与者", summary = "没有原照片的参与者按本次校验要求上传空白照片。" }
            } }
        }));
        var item = Assert.Single((await Extract(community, original, client))["original"]);
        Assert.Equal("空白照片", item.Title);
        Assert.Equal("没有原照片的参与者", item.Audience);
        Assert.Equal(original, item.Evidence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContainedEvidenceDoesNotDeleteAnIndependentAudienceBranch(bool community)
    {
        const string original = "已报名同学参加志愿服务；未报名同学填写报名表。";
        var client = new ReplyClient(JsonSerializer.Serialize(new[]
        {
            new { source = "m1", disposition = "actionable", items = new[]
            {
                new { title = "志愿服务", kind = "event", evidence = original, change = "create", audience = "已报名同学" },
                new { title = "填写报名表", kind = "task", evidence = "未报名同学填写报名表", change = "create", audience = "未报名同学" }
            } }
        }));
        var items = (await Extract(community, original, client))["original"];
        Assert.Equal(2, items.Count);
        Assert.Equal("已报名同学", Assert.Single(items, item => item.Title == "志愿服务").Audience);
        Assert.Equal("未报名同学", Assert.Single(items, item => item.Title == "填写报名表").Audience);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameTitleAndDeadlineRetainTheModelsDifferentAudienceBranches(bool community)
    {
        const string first = "本科生11月12日18:30前提交报告";
        const string second = "研究生11月12日18:30前提交报告";
        var client = new ReplyClient(JsonSerializer.Serialize(new[]
        {
            new { source = "m1", disposition = "actionable", items = new[]
            {
                new { title = "提交报告", kind = "task", evidence = first, change = "create", audience = "本科生" },
                new { title = "提交报告", kind = "task", evidence = second, change = "create", audience = "研究生" }
            } }
        }));
        var items = (await Extract(community, first + "；" + second + "。", client))["original"];
        Assert.Equal(2, items.Count);
        Assert.Equal(new[] { "本科生", "研究生" }, items.Select(item => item.Audience));
        Assert.All(items, item =>
        {
            Assert.Equal("提交报告", item.Title);
            Assert.Equal(new DateOnly(2026, 11, 12), item.Date);
            Assert.Equal(new TimeOnly(18, 30), item.Time);
        });
    }

    [Theory]
    [InlineData(false, "background")]
    [InlineData(true, "background")]
    [InlineData(false, "uncertain")]
    [InlineData(true, "uncertain")]
    public async Task BackgroundOrInvalidDecisionCannotSmuggleAnItemIntoPending(bool community, string disposition)
    {
        const string original = "微积分A可以替代B，这只是课程替代关系。";
        var client = new ReplyClient(JsonSerializer.Serialize(new[]
        {
            new { source = "m1", disposition, items = new[] { new { title = "课程替代关系", kind = "task",
                evidence = original, change = "create", needs_review = true } } }
        }));
        var rejected = await Assert.ThrowsAsync<InvalidDataException>(() => Extract(community, original, client));
        Assert.Equal(DiagnosticFailure.ExtractionDisposition, AcademicNoticeExtractor.RejectionReason(rejected));
    }

    private static Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> Extract(bool community,
        string original, ReplyClient client)
    {
        var notice = new AcademicNotice(new AcademicSource("original", "group", "学业交流",
            DateTimeOffset.Parse("2026-11-09T01:00:00Z"), IsCommunity: community), original);
        var extractor = new AcademicNoticeExtractor(client);
        return community ? extractor.ExtractCommunityAsync([notice]) : extractor.ExtractAsync([notice]);
    }

    private sealed class ReplyClient(string json) : ILocalAiClient
    {
        public AiRequest? Request { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new AiCompletion(json, AiCompletionStatus.Completed, "stop"));
        }
    }
}
