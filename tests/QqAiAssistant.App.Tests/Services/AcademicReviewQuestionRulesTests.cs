using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicReviewQuestionRulesTests
{
    private static readonly string[] ConditionalRules =
    [
        AcademicNoticeExtractor.CancellationRule, AcademicNoticeExtractor.RescheduledSessionRule,
        AcademicNoticeExtractor.UserSetTimeRule, AcademicNoticeExtractor.ReadingsRule
    ];

    [Fact]
    public void TheDefaultQuestionKeepsEveryConditionalRule()
    {
        var question = AcademicNoticeExtractor.ReviewQuestion(AcademicAdvancedOptions.Default);

        Assert.StartsWith(AcademicNoticeExtractor.ScheduleReviewQuestion, question, StringComparison.Ordinal);
        Assert.All(ConditionalRules, rule => Assert.Contains(rule, question, StringComparison.Ordinal));
    }

    [Fact]
    public void RulesNoItemNeedsAreLeftOutBehindTheSameHead()
    {
        var question = AcademicNoticeExtractor.ReviewQuestion(AcademicAdvancedOptions.Default, includeCancellationRule: false,
            includeRescheduledSessionRule: false, includeUserSetTimeRule: false, includeReadingsRule: false);

        Assert.StartsWith(AcademicNoticeExtractor.ScheduleReviewQuestion, question, StringComparison.Ordinal);
        Assert.All(ConditionalRules, rule => Assert.DoesNotContain(rule, question, StringComparison.Ordinal));
        Assert.Contains(AcademicNoticeExtractor.TentativeRule, question, StringComparison.Ordinal);
        Assert.EndsWith("待核对事项：\n", question, StringComparison.Ordinal);
    }
}
