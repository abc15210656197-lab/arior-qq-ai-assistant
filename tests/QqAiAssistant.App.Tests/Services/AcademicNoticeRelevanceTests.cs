using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicNoticeRelevanceTests
{
    private static readonly AcademicProfile Profile = new("Brad", "南京大学", "健雄书院", "2026级", "技术科学9班",
        [new("线性代数", "第一层次 2班")], Gender: "男", ExcludedAudiences: ["体育舞蹈"]);

    private static readonly AcademicModelUnrelated OnlyGirls = new("仅限女生", "通知仅面向女生，你的资料是男生。");

    [Theory]
    [InlineData("仅限2025级本科生，周五提交。", "2025级本科生")]
    [InlineData("参加体育舞蹈的同学请填写名单。", "参加体育舞蹈的同学")]
    [InlineData("仅限女生，今日内报名。", "女生")]
    [InlineData("线性代数：仅面向3班同学，提交作业。", "3班同学")]
    [InlineData("仅限修读大学化学的同学，务必登记。", "修读大学化学的同学")]
    public void The_program_no_longer_hides_a_card_by_comparing_its_audience_with_the_profile(string evidence, string audience) =>
        Assert.Empty(AcademicNoticeRelevance.Classify(SingleItemWorkflow(Item(evidence, audience)), Profile, new HashSet<string>()));

    [Fact]
    public void A_card_the_model_marked_unrelated_lands_in_unrelated_with_the_model_reason()
    {
        var value = Item("仅限女生，今日内报名。", "女生") with { ModelUnrelated = OnlyGirls };
        Assert.Equal(OnlyGirls.Reason,
            Assert.Single(AcademicNoticeRelevance.Classify(SingleItemWorkflow(value), Profile, new HashSet<string>())).Value);
        // The user keeping it, or adopting it, puts it back.
        Assert.Empty(AcademicNoticeRelevance.Classify(SingleItemWorkflow(value), Profile, new HashSet<string> { "item" }));
    }

    [Fact]
    public void A_manual_reject_rule_hit_names_the_rule()
    {
        var value = Item("拼多多砍一刀，帮忙点一下。", null) with
        {
            ModelUnrelated = new AcademicModelUnrelated("拼多多砍一刀", "命中“别记拼多多链接”。") { RejectRuleId = "reject-1" }
        };
        Assert.Equal(AcademicNoticeRelevance.RejectRuleReasonPrefix + "命中“别记拼多多链接”。",
            Assert.Single(AcademicNoticeRelevance.Classify(SingleItemWorkflow(value), Profile, new HashSet<string>())).Value);
    }

    [Fact]
    public void A_malformed_stored_mark_does_not_hide_the_card()
    {
        var value = Item("仅限女生，今日内报名。", "女生") with { ModelUnrelated = OnlyGirls with { Reason = "第一行\n第二行" } };
        Assert.Empty(AcademicNoticeRelevance.Classify(SingleItemWorkflow(value), Profile, new HashSet<string>()));
    }

    [Fact]
    public void Manual_and_restored_items_remain_visible()
    {
        var source = new AcademicSource("message", "official", "通知", DateTimeOffset.UtcNow);
        var value = Item("仅限女生，周五提交。", "女生") with { ModelUnrelated = OnlyGirls };
        var workflow = new AcademicWorkflowSnapshot(true, DateTimeOffset.UtcNow, ["official"],
            [new("keep", value, AcademicItemStatus.Active, [source]), new("manual", value, AcademicItemStatus.Active, [source], IsManual: true),
             new("hide", value, AcademicItemStatus.Review, [source]), new("unverified", value, AcademicItemStatus.Active, [source with { GroupId = "other" }])],
            0, 0, true, true, null, 1);
        var filtered = AcademicNoticeRelevance.Classify(workflow, Profile, new HashSet<string> { "keep" });
        Assert.Equal("hide", Assert.Single(filtered).Key);
    }

    [Fact]
    public void Official_corroboration_uses_official_scope_and_community_only_items_use_community_scope()
    {
        var now = DateTimeOffset.UtcNow;
        var official = new AcademicSource("official-message", "official", "通知", now);
        var community = new AcademicSource("community-message", "community", "交流", now, IsCommunity: true);
        var value = Item("仅限女生，今日内报名。", "女生") with { ModelUnrelated = OnlyGirls };
        var workflow = new AcademicWorkflowSnapshot(true, now, ["official"],
            [new("official-only", value, AcademicItemStatus.Review, [official]),
             new("mixed", value, AcademicItemStatus.Review, [official, community]),
             new("unauthorized-official", value, AcademicItemStatus.Review, [official with { GroupId = "unknown" }, community]),
             new("community-only", value, AcademicItemStatus.Review, [community]),
             new("wrong-tier", value, AcademicItemStatus.Review, [community with { GroupId = "official" }]),
             new("unverified-community", value, AcademicItemStatus.Review, [community, community with { GroupId = "unknown" }])],
            0, 0, true, true, null, 1);
        var kept = new HashSet<string>();
        Assert.Equal(["mixed", "official-only"], AcademicNoticeRelevance.Classify(workflow, Profile, kept).Keys.Order().ToArray());
        Assert.Equal(["community-only", "mixed", "official-only"], AcademicNoticeRelevance.Classify(workflow, Profile, kept,
            communityGroupIds: new HashSet<string> { "community" }).Keys.Order().ToArray());
    }

    [Fact]
    public void LearnedRoutingRequiresCurrentSameGroupRuleOriginalQuoteAndUserHasNotKeptIt()
    {
        const string evidence = "周六有个旧展回放，仅供参考。";
        var value = Item(evidence, null) with
        {
            LearnedRelevance = new("rule", "official", "message", "仅供参考", "你通常略过展览回放。")
        };
        var workflow = SingleItemWorkflow(value);
        var rule = new AcademicLearnedMemory("rule", "展览回放", "仅供参考的回放", "relevance_rule", [], ["official"], DateTimeOffset.UtcNow);
        var rules = new Dictionary<string, AcademicLearnedMemory> { [rule.Id] = rule };
        Assert.StartsWith(AcademicNoticeRelevance.LearnedReasonPrefix,
            Assert.Single(AcademicNoticeRelevance.Classify(workflow, Profile, new HashSet<string>(), learnedRules: rules)).Value);
        Assert.Empty(AcademicNoticeRelevance.Classify(workflow, Profile, new HashSet<string>()));
        Assert.Empty(AcademicNoticeRelevance.Classify(workflow, Profile, new HashSet<string> { "item" }, learnedRules: rules));
        // The quote must still be in the card's original.
        Assert.Empty(AcademicNoticeRelevance.Classify(SingleItemWorkflow(value with { Evidence = "周六有一个考试。" }),
            Profile, new HashSet<string>(), learnedRules: rules));
    }

    [Fact]
    public void A_learned_rule_the_model_applied_to_a_deadline_or_a_revised_card_still_routes_it()
    {
        var value = Item("周六有个旧展回放，仅供参考。", null) with
        {
            LearnedRelevance = new("rule", "official", "message", "仅供参考", "你通常略过展览回放。"),
            DateRole = AcademicDateRole.Deadline, Date = new DateOnly(2026, 12, 5), Change = AcademicChange.Update
        };
        var rule = new AcademicLearnedMemory("rule", "展览回放", "仅供参考的回放", "relevance_rule", [], ["official"], DateTimeOffset.UtcNow);
        var rules = new Dictionary<string, AcademicLearnedMemory> { [rule.Id] = rule };
        var workflow = SingleItemWorkflow(value);
        var revised = workflow with
        {
            Items = [workflow.Items[0] with { PreviousValues = [new(value with { Date = new DateOnly(2026, 12, 4) },
                workflow.Items[0].Sources[0], DateTimeOffset.UtcNow)] }]
        };
        Assert.StartsWith(AcademicNoticeRelevance.LearnedReasonPrefix,
            Assert.Single(AcademicNoticeRelevance.Classify(workflow, Profile, new HashSet<string>(), learnedRules: rules)).Value);
        Assert.Single(AcademicNoticeRelevance.Classify(revised, Profile, new HashSet<string>(), learnedRules: rules));
    }

    private static AcademicWorkflowSnapshot SingleItemWorkflow(AcademicCandidate value)
    {
        var now = DateTimeOffset.UtcNow;
        return new(true, now, ["official"], [new("item", value, AcademicItemStatus.Active,
            [new("message", "official", "通知", now)])], 0, 0, true, true, null, 1);
    }

    private static AcademicCandidate Item(string evidence, string? audience, string? course = null) =>
        new("测试事项", AcademicItemKind.Task, evidence, Course: course, Audience: audience);
}
