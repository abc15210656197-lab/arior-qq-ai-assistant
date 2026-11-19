using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicReadingRuleReviewTests
{
    [Fact]
    public void ReviewFollowsTheModeUntilSetAndAnExplicitChoiceWins()
    {
        var defaults = AcademicReadingRule.Defaults();
        Assert.True(defaults[0].ReviewsAnswers);   // 官方通知
        Assert.False(defaults[1].ReviewsAnswers);  // 其他群聊
        Assert.False((defaults[0] with { ReviewAnswers = false }).ReviewsAnswers);
        Assert.True((defaults[1] with { ReviewAnswers = true }).ReviewsAnswers);
        Assert.False(AcademicReadingRule.Same(defaults[1], defaults[1] with { ReviewAnswers = true }));
        Assert.True(AcademicReadingRule.Same(defaults[1], defaults[1] with { ReviewAnswers = false }));
    }

    [Fact]
    public void AChatFollowsItsOwnRuleThenItsCategoryThenTheFallback()
    {
        var rules = new[]
        {
            new AcademicReadingRule("course", "课程", AcademicReadingMode.Community, "", [], ["10001"], ReviewAnswers: true),
            new AcademicReadingRule("official", "官方通知", AcademicReadingMode.Official, "", ["academic"], []),
            new AcademicReadingRule("other", "其他群聊", AcademicReadingMode.Community, "", [], [], IsFallback: true)
        };
        Assert.Equal("course", AcademicReadingRule.For(rules, "10001", "academic").Id);
        Assert.Equal("official", AcademicReadingRule.For(rules, "20002", "academic").Id);
        Assert.Equal("other", AcademicReadingRule.For(rules, "30003", "social").Id);
    }

    [Fact]
    public void ARuleSavedBeforeTheSwitchExistedKeepsItsModeDefault()
    {
        const string earlier = """{"Id":"official","Name":"官方通知","Mode":0,"Instructions":"","CategoryIds":["academic"],"GroupIds":[],"IsFallback":false}""";
        var rule = JsonSerializer.Deserialize<AcademicReadingRule>(earlier)!;
        Assert.Null(rule.ReviewAnswers);
        Assert.True(rule.ReviewsAnswers);
    }
}
