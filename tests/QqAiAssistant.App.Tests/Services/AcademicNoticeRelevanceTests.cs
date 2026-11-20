using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicNoticeRelevanceTests
{
    private static readonly AcademicProfile Profile = new("Brad", "南京大学", "健雄书院", "2026级", "技术科学9班",
        [new("线性代数", "第一层次 2班")], Gender: "男", ExcludedAudiences: ["体育舞蹈"]);

    [Theory]
    [InlineData("仅限2025级本科生，周五提交。", "2025级本科生", null, "2025")]
    [InlineData("参加体育舞蹈的同学请填写名单。", "参加体育舞蹈的同学", null, "体育舞蹈")]
    [InlineData("仅限女生，今日内报名。", "女生", null, "女生")]
    [InlineData("线性代数：仅面向3班同学，提交作业。", "3班同学", "线性代数", "3班")]
    public void Explicit_exclusive_audience_can_be_filtered(string evidence, string audience, string? course, string expected) =>
        Assert.Contains(expected, AcademicNoticeRelevance.ExclusionReason(Item(evidence, audience, course), Profile));

    [Theory]
    [InlineData("群里有2025级本科生负责组织，请同学们周五提交。", "2025级本科生")]
    [InlineData("面向2025级及以后学生，周五提交。", "2025级及以后学生")]
    [InlineData("仅限非2025级同学，周五提交。", "非2025级同学")]
    [InlineData("面向2025级和2026级同学，周五提交。", "2025级")]
    [InlineData("面向2025级同学，全校学生也可参加。", "2025级同学")]
    [InlineData("所有同学在考试前查座位。", "女生")]
    [InlineData("3班同学请提交材料。", "3班同学")]
    public void Unclear_or_broad_scope_stays_visible(string evidence, string audience) =>
        Assert.Null(AcademicNoticeRelevance.ExclusionReason(Item(evidence, audience), Profile));

    [Fact]
    public void Unknown_courses_require_a_confirmed_complete_course_list()
    {
        var item = Item("仅限修读大学化学的同学，务必登记。", "修读大学化学的同学", "大学化学");
        Assert.Null(AcademicNoticeRelevance.ExclusionReason(item, Profile));
        Assert.NotNull(AcademicNoticeRelevance.ExclusionReason(item, Profile with { IsCourseListComplete = true }));
    }

    [Fact]
    public void Manual_and_restored_items_remain_visible()
    {
        var source = new AcademicSource("message", "official", "通知", DateTimeOffset.UtcNow);
        var value = Item("仅限2025级本科生，周五提交。", "2025级本科生");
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
        var value = Item("仅限女生，今日内报名。", "女生");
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

    [Theory]
    [InlineData("请留意材料提交安排，女生同个时间交给值班老师。", "女生")]
    [InlineData("女生可于12:45到办公室领取。", "女生")]
    [InlineData("女生同学可在下午两点领取。", "女生同学")]
    public void An_exclusive_gender_instruction_overrides_a_previous_model_match(string evidence, string audience)
    {
        const string memory = "我在技术科学9班。";
        var value = Item(evidence, audience) with
        {
            MemoryRelevance = new(AcademicRelevanceKind.Relevant, audience, memory, "本班学业通知",
                AcademicNoticeRelevance.MemoryFingerprint(memory)!)
        };
        Assert.Equal("通知仅面向女生", Assert.Single(AcademicNoticeRelevance.Classify(SingleItemWorkflow(value), Profile,
            new HashSet<string>(), memory)).Value);
    }

    [Theory]
    [InlineData("女生同个时间交给值班老师。男生请联系班长。", "女生")]
    [InlineData("仅限女生，周五提交。男同学另外交给班长。", "女生")]
    [InlineData("女生可于12:45领取，其余同学下午也可领取。", "女生")]
    [InlineData("请联系女生。可于12:45到办公室领取。", "女生")]
    [InlineData("女生可于12:45领取。", "男生")]
    [InlineData("女生同个时间交给值班老师。", null)]
    public void Gender_inference_does_not_hide_a_mixed_or_unbound_instruction(string evidence, string? audience) =>
        Assert.Null(AcademicNoticeRelevance.ExclusionReason(Item(evidence, audience), Profile));

    [Fact]
    public void Gender_branches_are_separated_only_when_the_applicable_instruction_is_retained_from_the_same_source()
    {
        const string ownClause = "请男生于11.04（周三）中午12：45到13：15将承诺书（撕下只有半张）交到办公室给我";
        var female = Item(ownClause + "，女生同个时间交给值班老师。", "女生");
        var workflow = SingleItemWorkflow(female);
        var kept = new HashSet<string>();
        Assert.Empty(AcademicNoticeRelevance.Classify(workflow, Profile, kept));

        var source = Assert.Single(workflow.Items[0].Sources);
        var male = new AcademicItem("male", Item(ownClause, "男生"), AcademicItemStatus.Review, [source]);
        var split = workflow with { Items = [workflow.Items[0], male] };
        Assert.Equal("item", Assert.Single(AcademicNoticeRelevance.Classify(split, Profile, kept)).Key);
        Assert.Equal("item", Assert.Single(AcademicNoticeRelevance.Classify(split, Profile, kept, onlyItemId: "item")).Key);
        Assert.Empty(AcademicNoticeRelevance.Classify(split, Profile, kept, onlyItemId: "male"));
        Assert.Empty(AcademicNoticeRelevance.Classify(split with
        {
            Items = [workflow.Items[0], male with { Sources = [source with { MessageId = "different" }] }]
        }, Profile, kept));
        Assert.Empty(AcademicNoticeRelevance.Classify(split with
        {
            Items = [workflow.Items[0], male with { Status = AcademicItemStatus.Dismissed }]
        }, Profile, kept));
    }

    [Fact]
    public void Memory_exclusion_requires_the_current_document_and_can_be_overridden()
    {
        const string memory = "我修读物理学 3 班。";
        var value = WithHint(Item("物理学作业仅限2班同学，周五提交。", "2班同学", "物理学"), memory);
        var workflow = SingleItemWorkflow(value);
        Assert.Equal("仅适用物理学2班", Assert.Single(AcademicNoticeRelevance.Classify(workflow, Profile, new HashSet<string>(), memory)).Value);
        Assert.Empty(AcademicNoticeRelevance.Classify(workflow, Profile, new HashSet<string>(), memory + "已调整班级。"));
        Assert.Empty(AcademicNoticeRelevance.Classify(workflow, Profile, new HashSet<string> { "item" }, memory));
        Assert.Empty(AcademicNoticeRelevance.Classify(workflow, Profile, new HashSet<string>(), ""));
        Assert.Empty(AcademicNoticeRelevance.Classify(SingleItemWorkflow(value with
        {
            MemoryRelevance = value.MemoryRelevance! with { MemoryQuote = "没写在记忆里的班级" }
        }), Profile, new HashSet<string>(), memory));
    }

    [Theory]
    [InlineData("物理学作业面向2班同学及3班同学，周五提交。")]
    [InlineData("物理学作业仅限2班同学，周五提交。其他学生也可参加。")]
    [InlineData("物理学作业仅限2班同学，或接受其他学生报名。")]
    [InlineData("物理学2班同学负责收集资料，请大家周五提交。")]
    public void Model_does_not_hide_a_notice_with_unconfirmed_or_broad_scope(string evidence)
    {
        const string memory = "我修读物理学 3 班。";
        var value = WithHint(Item(evidence, "2班同学", "物理学"), memory);
        Assert.Empty(AcademicNoticeRelevance.Classify(SingleItemWorkflow(value), Profile, new HashSet<string>(), memory));
    }

    [Fact]
    public void Model_does_not_override_a_confirmed_course_section_match()
    {
        const string memory = "我修读物理学 3 班。";
        var profile = Profile with { Courses = [new("物理学", "2班")] };
        var value = WithHint(Item("物理学作业仅限2班同学，周五提交。", "2班同学", "物理学"), memory);
        Assert.Empty(AcademicNoticeRelevance.Classify(SingleItemWorkflow(value), profile, new HashSet<string>(), memory));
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
        Assert.Empty(AcademicNoticeRelevance.Classify(SingleItemWorkflow(value with { Evidence = "周六有一个考试。" }),
            Profile, new HashSet<string>(), learnedRules: rules));
        Assert.Empty(AcademicNoticeRelevance.Classify(SingleItemWorkflow(value with { DateRole = AcademicDateRole.Deadline }),
            Profile, new HashSet<string>(), learnedRules: rules));
    }

    private static AcademicCandidate WithHint(AcademicCandidate value, string memory) => value with
    {
        MemoryRelevance = new(AcademicRelevanceKind.Unrelated, "2班同学", memory, "仅适用物理学2班",
            AcademicNoticeRelevance.MemoryFingerprint(memory)!)
    };

    private static AcademicWorkflowSnapshot SingleItemWorkflow(AcademicCandidate value)
    {
        var now = DateTimeOffset.UtcNow;
        return new(true, now, ["official"], [new("item", value, AcademicItemStatus.Active,
            [new("message", "official", "通知", now)])], 0, 0, true, true, null, 1);
    }

    private static AcademicCandidate Item(string evidence, string? audience, string? course = null) =>
        new("测试事项", AcademicItemKind.Task, evidence, Course: course, Audience: audience);
}
