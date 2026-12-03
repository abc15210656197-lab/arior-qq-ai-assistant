using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicLayeredPresentationTests
{
    private static readonly DateTimeOffset Published = new(2029, 6, 4, 3, 0, 0, TimeSpan.Zero);
    private static readonly AcademicSource First = new("first", "group", "课程群", Published);
    private static readonly AcademicSource Later = First with { MessageId = "update", SentAtUtc = Published.AddDays(1) };

    [Fact]
    public void Compact_content_keeps_the_saved_summary_and_each_evidence_source()
    {
        var original = new AcademicCandidate("讲座的完整名称", AcademicItemKind.Task, "举办研究经验讲座，请同学们在群里报名。",
            Details: "可选 08:30–09:00 或 12:30–13:00，没课的同学也可在 10:10–12:00 到场。")
            { SubjectEvidence = new(First, "举办研究经验讲座") };
        var current = original with
        {
            LayeredText = new("科研讲座报名", ["群里回复姓名", "现场带笔记本"], []),
            LayeredTextEvidence = new(Later, "请回复姓名，现场带笔记本。")
        };
        var row = new AcademicDrawer.AcademicDrawerRow(new("item", current, AcademicItemStatus.Active, [First, Later]), null);

        Assert.Equal("科研讲座报名", row.CardTitle);
        Assert.Equal(Later, Assert.Single(row.TitleEvidenceBadge!.Excerpts).Source);
        Assert.Equal(original.Details, row.CardDetails);
        Assert.Equal(new[] { "群里回复姓名", "现场带笔记本" }, row.LayeredCardKeyPoints.Select(point => point.Text));
        Assert.All(row.LayeredCardKeyPoints, point =>
        {
            Assert.Equal("参加要点依据", point.EvidenceBadge?.Label);
            Assert.Equal(Later, Assert.Single(point.EvidenceBadge!.Excerpts).Source);
        });
    }

    [Fact]
    public void A_card_with_only_saved_key_points_uses_them_as_its_summary()
    {
        var value = new AcademicCandidate("办理证件", AcademicItemKind.Task, "领到后填写并保管。")
        {
            LayeredText = new("办理证件", ["领到后填写", "妥善保管"], [])
        };
        var row = new AcademicDrawer.AcademicDrawerRow(new("item", value, AcademicItemStatus.Active, [First]), null);

        Assert.Equal("领到后填写\n妥善保管", row.CardDetails);
    }

    [Fact]
    public void Invalid_model_output_shows_the_saved_word_for_word_description_and_its_own_source()
    {
        var value = new AcademicCandidate("科研讲座报名", AcademicItemKind.Task, "请在群里报名。", Details: "旧描述。")
        {
            OriginalDetails = "出席请回复姓名，并于开始前十分钟到场。",
            LayeredTextEvidence = new(Later, "出席请回复姓名，并于开始前十分钟到场。")
        };
        var row = new AcademicDrawer.AcademicDrawerRow(new("item", value, AcademicItemStatus.Active, [First, Later]), null);

        Assert.Equal(value.OriginalDetails, row.CardDetails);
        Assert.Empty(row.LayeredCardKeyPoints);
        Assert.Equal(Later, Assert.Single(row.DetailsEvidenceBadge!.Excerpts).Source);
    }

    [Theory]
    [InlineData("完成练习 7(b)、11(a)。")]
    [InlineData(null)]
    public void Legacy_image_status_uses_the_saved_assignment_summary_when_available(string? summary)
    {
        const string status = AcademicMediaText.VisualOnlyStatus;
        var value = new AcademicCandidate("练习", AcademicItemKind.Task, status, Details: summary)
        {
            OriginalDetails = status,
            LayeredTextEvidence = new(First, status)
        };
        var row = new AcademicDrawer.AcademicDrawerRow(new("item", value, AcademicItemStatus.Active, [First]), null);

        Assert.Equal(summary, row.CardDetails);
        Assert.Null(row.DetailsEvidenceBadge);
    }

    [Fact]
    public void A_manual_item_continues_to_show_its_saved_title_and_notes()
    {
        var value = new AcademicCandidate("手填标题", AcademicItemKind.Notice, "", Details: "手填详情。")
        {
            LayeredText = new("模型标题", ["模型要点"], []), OriginalDetails = "模型整理前原文。"
        };
        var row = new AcademicDrawer.AcademicDrawerRow(new("manual", value, AcademicItemStatus.Active, [], IsManual: true), null);

        Assert.Equal("手填标题", row.CardTitle);
        Assert.Equal("手填详情。", row.CardDetails);
        Assert.Empty(row.LayeredCardKeyPoints);
    }

    [Fact]
    public void Key_dates_follow_the_beijing_day_and_keep_their_own_provenance()
    {
        var date = new DateOnly(2029, 6, 5);
        var announced = new AcademicCardKeyDate("名单公布", date, new(Later, "6 月 5 日公布名单。"));
        var value = new AcademicCandidate("讲座", AcademicItemKind.Notice, "见讲座通知。")
            { LayeredText = new(null, [], [announced]) };
        var beforeMidnight = new DateTimeOffset(2029, 6, 5, 15, 59, 0, TimeSpan.Zero);
        var row = new AcademicDrawer.AcademicDrawerRow(new("item", value, AcademicItemStatus.Active, [First]), null);

        var before = Assert.Single(AcademicCardStatus.For(value, beforeMidnight).Chips);
        var after = Assert.Single(AcademicCardStatus.For(value, beforeMidnight.AddMinutes(1)).Chips);
        Assert.Equal("名单公布 06-05", before.Text);
        Assert.Equal(AcademicStatusTone.Highlight, before.Tone);
        Assert.Equal(AcademicStatusTone.Passed, after.Tone);
        var chip = Assert.Single(row.StatusChips);
        Assert.Equal(("名单公布依据", Later, announced.Evidence.Quote), (chip.EvidenceBadge?.Label,
            Assert.Single(chip.EvidenceBadge!.Excerpts).Source, chip.EvidenceBadge.Excerpts[0].Quote));
    }

    [Theory]
    [InlineData(false, "带笔记本", "带笔记本")]
    [InlineData(false, null, "请与会同学把笔记本带到现场")]
    [InlineData(true, "带笔记本", "地点 北厅 → 南厅")]
    public void A_compact_change_describes_text_supplements_without_replacing_structural_changes(bool moved,
        string? description, string expected)
    {
        var original = new AcademicCandidate("科研讲座", AcademicItemKind.Event, "讲座在北厅举行。", Location: "北厅");
        var current = original with { Location = moved ? "南厅" : original.Location };
        var revision = new AcademicRevision(original, First, Later.SentAtUtc)
        {
            ResultValue = current,
            FollowUp = new(new(First, original.Evidence), new(Later, "请与会同学把笔记本带到现场。"), "请与会同学把笔记本带到现场", null),
            ChangeDescription = description
        };
        var row = new AcademicDrawer.AcademicDrawerRow(new("item", current, AcademicItemStatus.Active, [First, Later],
            PreviousValues: [revision]), null);

        Assert.Equal(expected, Assert.Single(Assert.Single(row.UpdateTimeline, entry => entry.IsCurrent).ChangeLines));
    }
}
