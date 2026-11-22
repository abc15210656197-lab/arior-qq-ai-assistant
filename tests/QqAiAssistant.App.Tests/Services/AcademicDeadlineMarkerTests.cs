using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Synthetic group posts and fake model replies only; no storage, network or real archive.</summary>
public sealed class AcademicDeadlineMarkerTests
{
    // Wednesday 2026-11-18 10:00 Beijing time; "本周日" is 2026-11-22.
    private static readonly DateTimeOffset Sent = new(2026, 11, 18, 2, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("【ddl：最晚本周日11.22中午】", "11.22")]
    [InlineData("【ddl：11.22】", "11.22")]
    [InlineData("DDL: 11.22", "11.22")]
    [InlineData("最晚11.22中午", "11.22")]
    [InlineData("最晚本周日11.22", "11.22")]
    [InlineData("deadline：11月22日", "11月22日")]
    [InlineData("【ddl：最晚本周日11月22日中午】", "11月22日")]
    public async Task A_shorthand_cutoff_word_verifies_the_stated_date_as_a_deadline(string cutoff, string dateQuote)
    {
        var candidate = await Extract("请联系总监报名" + cutoff, dateQuote);

        Assert.Equal(new DateOnly(2026, 11, 22), candidate.Date);
        Assert.Equal(AcademicDateRole.Deadline, candidate.DateRole);
        Assert.Empty(candidate.ScheduleProposals ?? []);
    }

    [Fact]
    public async Task A_bare_date_without_any_cutoff_word_rests_on_its_citation_and_waits_for_the_independent_review()
    {
        var candidate = await Extract("请联系总监报名【本周日11.22】", "11.22");

        Assert.Equal(new DateOnly(2026, 11, 22), candidate.Date);
        Assert.True(candidate.AwaitsScheduleReview);
        Assert.Equal(AcademicNoticeExtractor.PendingScheduleReviewReason, candidate.ReviewReason);
    }

    private static async Task<AcademicCandidate> Extract(string text, string dateQuote)
    {
        var notice = new AcademicNotice(new("m-post", "30001", "合成社团群", Sent), text, "合成发件人");
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", disposition = "actionable", decision_reason = "报名截止。", items = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["title"] = "联系总监报名", ["kind"] = "task", ["evidence"] = text, ["change"] = "create",
                    ["date_role"] = "deadline", ["date"] = "2026-11-22", ["date_quote"] = dateQuote
                }
            } }
        });
        var result = await new AcademicNoticeExtractor(new FakeClient(new AiCompletion(reply, AiCompletionStatus.Completed, "stop")))
            .ExtractAsync([notice]);
        return Assert.Single(result["m-post"]);
    }

    private sealed class FakeClient(AiCompletion completion) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(completion);
    }
}
