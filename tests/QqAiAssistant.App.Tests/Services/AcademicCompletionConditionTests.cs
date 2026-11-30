using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicCompletionConditionTests
{
    [Theory]
    [InlineData("如果还没提交请于11月13日前补交实验报告。")]
    [InlineData("如果你尚未完成实验报告请于11月13日前提交。")]
    [InlineData("假如同学们已经提交实验报告请于11月13日前核对回执。")]
    [InlineData("如果已完成实验报告请于11月13日前提交完成记录。")]
    public async Task ARecipientCompletionConditionDoesNotMakeAnExplicitDeadlineTentative(string original)
    {
        var candidate = await Extract(original);

        Assert.False(candidate.NeedsReview);
        Assert.Null(candidate.ReviewReason);
        Assert.Equal(new DateOnly(2026, 11, 13), candidate.Date);
    }

    [Theory]
    [InlineData("如果11月13日有课请提交实验报告。")]
    [InlineData("如果周五有课请于11月13日前提交实验报告。")]
    [InlineData("如果尚未提交实验报告请暂定11月13日前补交。")]
    [InlineData("如果尚未提交实验报告请于11月13日前补交是否可以？")]
    [InlineData("听说如果还没提交请于11月13日前补交实验报告。")]
    [InlineData("如果尚未提交实验报告请注意不是11月13日前截止。")]
    public async Task AConditionalOrDisputedScheduleIsNoLongerHeldByDoubtWords(string original)
    {
        // Whether a conditional or disputed date is tentative is the model's call (needs_review); the program's doubt-word
        // list no longer holds it. Other fact checks (for example the cited date) still apply.
        var candidate = await Extract(original);

        Assert.NotEqual(AcademicNoticeExtractor.TentativeScheduleReviewReason, candidate.ReviewReason);
    }

    [Theory]
    [InlineData("如果已完成实验报告请取消11月13日的实验报告提交安排。", "cancel")]
    [InlineData("实验报告提交日期改为11月13日，如果已完成请忽略。", "update")]
    public async Task ChangesAreNoLongerHeldByDoubtWords(string original, string change)
    {
        var candidate = await Extract(original, change);

        Assert.NotEqual(AcademicNoticeExtractor.TentativeScheduleReviewReason, candidate.ReviewReason);
        Assert.NotEqual(AcademicCandidate.UnresolvedScheduleChangeReviewReason, candidate.ReviewReason);
    }

    private static async Task<AcademicCandidate> Extract(string original, string change = "create")
    {
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", disposition = "actionable", items = new[]
            {
                new { title = "实验报告", kind = "task", evidence = original, change,
                    needs_review = false, date = "2026-11-13", date_quote = "11月13日" }
            } }
        });
        var notice = new AcademicNotice(new AcademicSource("notice", "group", "课程通知群",
            new DateTimeOffset(2026, 11, 12, 0, 0, 0, TimeSpan.Zero)), original);
        var result = await new AcademicNoticeExtractor(new Client(reply)).ExtractAsync([notice]);
        return Assert.Single(result["notice"]);
    }

    private sealed class Client(string reply) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(reply, AiCompletionStatus.Completed, "stop"));
    }
}
