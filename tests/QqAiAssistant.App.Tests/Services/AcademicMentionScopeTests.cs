using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicMentionScopeTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 24, 2, 0, 0, TimeSpan.Zero);
    private static readonly AcademicSource Selected = new("m1", "7001", "实验班", Start);
    private static readonly AcademicSource Outside = new("m2", "7002", "讨论组", Start);
    private static readonly AcademicSource AtEnd = new("m3", Selected.GroupId, Selected.GroupName, Start.AddDays(1));
    private static readonly QueryScope Scope = new([Selected.GroupId], Start, AtEnd.SentAtUtc);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportCarriesExplicitCardAndOnlySourcesWithinSelectedGroupAndTime(bool selectGroup)
    {
        var outsideEvidence = new AcademicScheduleEvidence(Outside, "冲突来源引文")
        {
            LinkedMaterial = new("https://outside.example/poster", "报名海报", true)
        };
        var value = new AcademicCandidate("选中的卡片", AcademicItemKind.Task, "无法归属单条消息的引文",
            Details: "当前卡面说明")
        {
            ScheduleProposals = [new(false, "备用日期建议", null, null, null, null, outsideEvidence, "需要进一步确认")]
        };
        var previous = new AcademicRevision(value with { Title = "往期活动标题" }, Outside, Start);
        var card = new AcademicItem("item-1", value, AcademicItemStatus.Review, [Selected, Outside, AtEnd],
            PreviousValues: [previous]);
        var details = new[] { Detail(Selected, "范围内原文"), Detail(Outside, "其他群原文"), Detail(AtEnd, "截止后原文") }
            .ToDictionary(d => d.MessageId);
        var client = new Capture();
        await AcademicChatImportService.ParseAsync(client, "model", null, "更新这张卡", [], [], [card], null,
            CancellationToken.None, mentionedSourceDetails: details, sourceScope: selectGroup ? Scope : null);

        var question = Assert.IsType<AiRequest>(client.Request).Question;
        Assert.Contains(card.Id, question);
        Assert.Contains("选中的卡片", question);
        Assert.Contains("当前卡面说明", question);
        foreach (var hidden in new[] { Outside.GroupName, "其他群原文", "截止后原文", "无法归属单条消息的引文",
                     "往期活动标题", "备用日期建议", "冲突来源引文", "报名海报", "https://outside.example/poster" })
            Assert.DoesNotContain(hidden, question);
        if (selectGroup)
        {
            Assert.Contains(Selected.GroupName, question);
            Assert.Contains("范围内原文", question);
            Assert.Contains("附件-m1.pdf", question);
        }
        else
        {
            Assert.DoesNotContain(Selected.GroupName, question);
            Assert.DoesNotContain("范围内原文", question);
            Assert.DoesNotContain("附件-m1.pdf", question);
        }
        Assert.DoesNotContain("附件-m2.pdf", question);
        Assert.DoesNotContain("附件-m3.pdf", question);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DetailWithMatchingMessageIdButDifferentGroupOrTimeIsExcluded(bool otherGroup)
    {
        var card = new AcademicItem("item-2", new("周会", AcademicItemKind.Event, "本次安排"),
            AcademicItemStatus.Active, [Selected]);
        var different = Selected with
        {
            GroupId = otherGroup ? Outside.GroupId : Selected.GroupId,
            SentAtUtc = otherGroup ? Selected.SentAtUtc : Selected.SentAtUtc.AddMinutes(1)
        };
        var detail = Detail(different, "不匹配的原文");
        var text = AcademicChatImportService.BuildMentionContextBlock([card],
            new Dictionary<string, MentionedSourceDetail> { [Selected.MessageId] = detail }, Scope);
        Assert.Contains(card.Value.Title, text);
        Assert.DoesNotContain(detail.FullText, text);
        Assert.DoesNotContain(Assert.Single(detail.Resources).Title, text);
    }

    private static MentionedSourceDetail Detail(AcademicSource source, string text) =>
        new(source.MessageId, source.GroupId, source.GroupName, "发信者", source.SentAtUtc, text,
            [new AiSourceResource($"附件-{source.MessageId}.pdf", null, "文件")]);

    private sealed class Capture : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new AiCompletion("""{"reply":"已整理","proposals":[]}""", AiCompletionStatus.Completed, "stop"));
        }
    }
}
