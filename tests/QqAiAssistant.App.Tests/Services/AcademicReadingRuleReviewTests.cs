using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicReadingRuleReviewTests
{
    [Fact]
    public void AChatFollowsItsOwnRuleThenItsCategoryThenTheFallback()
    {
        var rules = new[]
        {
            new AcademicReadingRule("course", "课程", AcademicReadingMode.Community, "", [], ["10001"]),
            new AcademicReadingRule("official", "官方通知", AcademicReadingMode.Official, "", ["academic"], []),
            new AcademicReadingRule("other", "其他群聊", AcademicReadingMode.Community, "", [], [], IsFallback: true)
        };
        Assert.Equal("course", AcademicReadingRule.For(rules, "10001", "academic").Id);
        Assert.Equal("official", AcademicReadingRule.For(rules, "20002", "academic").Id);
        Assert.Equal("other", AcademicReadingRule.For(rules, "30003", "social").Id);
    }
}
