using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicLearningScheduleTests
{
    [Fact]
    public void IntervalWaitsForDueTimeButDoesNotDelayRemainingBatchesInOneCycle()
    {
        var learned = DateTimeOffset.Parse("2026-11-09T02:00:00Z");
        Assert.False(AcademicWorkflowController.LearningIsDue(learned, 30, learned.AddMinutes(29)));
        Assert.True(AcademicWorkflowController.LearningIsDue(learned, 30, learned.AddMinutes(30)));
        Assert.True(AcademicWorkflowController.LearningIsDue(learned, 30, learned.AddSeconds(1), true));
        Assert.True(AcademicWorkflowController.LearningIsDue(learned, 0, learned));
        Assert.True(AcademicWorkflowController.LearningIsDue(null, 30, learned));
    }

    [Fact]
    public void CommunityFrequencyUsesSavedIntervalAndNeverMovesReadStartPastUnreadMessages()
    {
        var cursor = DateTimeOffset.Parse("2026-11-09T02:00:00Z");
        Assert.Null(AcademicWorkflowController.CommunityReadStart(cursor, cursor.AddMinutes(59), 60));
        Assert.Equal(cursor, AcademicWorkflowController.CommunityReadStart(cursor, cursor.AddHours(1), 60));
        Assert.Equal(cursor, AcademicWorkflowController.CommunityReadStart(cursor, cursor.AddHours(20), 60));
        Assert.Null(AcademicWorkflowController.CommunityReadStart(cursor, cursor.AddHours(2)));
        Assert.Null(AcademicWorkflowController.CommunityReadStart(cursor, cursor.AddHours(24).AddSeconds(-1), 1440));
        Assert.Equal(cursor, AcademicWorkflowController.CommunityReadStart(cursor, cursor.AddHours(24), 1440));
    }

    [Fact]
    public void CommunityTranscriptReadsThreeDaysWithoutSkippingAnOlderUnreadBacklog()
    {
        var now = DateTimeOffset.Parse("2026-11-14T10:00:00Z");
        Assert.Equal(now.AddDays(-3), AcademicWorkflowController.CommunityTranscriptStart(now.AddDays(-1), now, now.AddDays(-7)));
        Assert.Equal(now.AddDays(-2), AcademicWorkflowController.CommunityTranscriptStart(now.AddDays(-1), now, now.AddDays(-2)));
        Assert.Equal(now.AddDays(-6), AcademicWorkflowController.CommunityTranscriptStart(now.AddDays(-6), now, now.AddDays(-7)));
    }

    [Fact]
    public void RepeatedUnexpectedFailuresPauseTheMainWorkerLongerUpToFifteenMinutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), AcademicWorkflowController.FailurePause(1));
        Assert.Equal(TimeSpan.FromSeconds(60), AcademicWorkflowController.FailurePause(2));
        Assert.Equal(TimeSpan.FromSeconds(480), AcademicWorkflowController.FailurePause(5));
        Assert.Equal(TimeSpan.FromMinutes(15), AcademicWorkflowController.FailurePause(6));
        Assert.Equal(TimeSpan.FromMinutes(15), AcademicWorkflowController.FailurePause(int.MaxValue));
        Assert.Equal(TimeSpan.FromSeconds(30), AcademicWorkflowController.FailurePause(0));
    }

    [Fact]
    public void AFailedLearningBatchIsResentLessOftenEachTimeUpToOncePerHour()
    {
        // The failed batch stays first in the queue; a fixed two minutes would call the model 720 times a day.
        Assert.Equal(new[] { 2, 4, 8, 16, 32, 60, 60 }, Enumerable.Range(1, 7)
            .Select(failures => (int)AcademicWorkflowController.LearningRetryPause(failures).TotalMinutes));
        Assert.Equal(TimeSpan.FromMinutes(2), AcademicWorkflowController.LearningRetryPause(0));
        Assert.Equal(TimeSpan.FromHours(1), AcademicWorkflowController.LearningRetryPause(int.MaxValue));
    }

    [Fact]
    public void AFailedCommunityRunIsResentLessOftenEachTimeAndTheStatusStatesThePause()
    {
        Assert.Equal(new[] { 15, 30, 60, 120, 240, 240 }, Enumerable.Range(1, 6)
            .Select(failures => (int)AcademicWorkflowController.CommunityRetryPause(failures).TotalMinutes));
        Assert.Equal(TimeSpan.FromHours(4), AcademicWorkflowController.CommunityRetryPause(int.MaxValue));
        Assert.Equal("15 分钟", AcademicWorkflowController.PauseText(AcademicWorkflowController.CommunityRetryPause(1)));
        Assert.Equal("30 分钟", AcademicWorkflowController.PauseText(AcademicWorkflowController.CommunityRetryPause(2)));
        Assert.Equal("1 小时", AcademicWorkflowController.PauseText(AcademicWorkflowController.CommunityRetryPause(3)));
        Assert.Equal("4 小时", AcademicWorkflowController.PauseText(AcademicWorkflowController.CommunityRetryPause(9)));
    }

    [Fact]
    public void CommunityFailureReasonsUseFixedWordingForModelAndLocalErrors()
    {
        const string rawDetail = "QQ message text and secret upstream details";
        var errors = new (Exception Error, DiagnosticFailure Reason, string Label)[]
        {
            (new LocalAiException("timeout", rawDetail), DiagnosticFailure.ModelTimeout, "模型响应超时"),
            (new LocalAiException("input_too_large", rawDetail), DiagnosticFailure.ModelResourceLimit, "批次超过模型输入限制"),
            (new LocalAiException("model_not_listed", rawDetail), DiagnosticFailure.ModelUnavailable, "所选模型服务或模型不可用"),
            (new LocalAiException("provider_error", rawDetail), DiagnosticFailure.ModelProviderError, "模型服务请求失败，未提供可识别的原因"),
            (new InvalidDataException(rawDetail), DiagnosticFailure.InvalidData, "本机整理数据未通过核验")
        };
        foreach (var (error, expectedReason, expectedLabel) in errors)
        {
            var reason = AcademicWorkflowController.CommunityFailureReason(error);
            Assert.Equal(expectedReason, reason);
            Assert.Equal(expectedLabel, AcademicWorkflowController.CommunityFailureLabel(reason));
        }
    }

    [Fact]
    public void CommunityBatchSplitsOnlyForSizeErrorsAndKeepsEveryNoticeInOrder()
    {
        var time = DateTimeOffset.UnixEpoch;
        var batch = Enumerable.Range(1, 5).Select(index =>
            new AcademicNotice(new($"message-{index}", "group", "群", time.AddSeconds(index), "sender", IsCommunity: true),
                $"测试消息 {index}")).ToArray();
        foreach (var code in new[] { "input_too_large", "output_limit", "response_too_large" })
        {
            var error = new LocalAiException(code, "Fixture");
            var split = AcademicWorkflowController.SplitCommunityBatch(batch, error);
            Assert.NotNull(split);
            Assert.Equal(2, split.Value.First.Length);
            Assert.Equal(3, split.Value.Second.Length);
            Assert.Equal(batch, split.Value.First.Concat(split.Value.Second));
            Assert.Null(AcademicWorkflowController.SplitCommunityBatch([batch[0]], error));
        }

        Assert.Null(AcademicWorkflowController.SplitCommunityBatch(batch, new LocalAiException("authentication_failed", "Fixture")));
        Assert.Null(AcademicWorkflowController.SplitCommunityBatch(batch, new LocalAiException("rate_limited", "Fixture")));
    }

    [Theory]
    [InlineData("provider_rate_limited", true)]
    [InlineData("rate_limited", true)]
    [InlineData("provider_unavailable", true)]
    [InlineData("provider_transport_failed", true)]
    [InlineData("connection_failed", true)]
    [InlineData("cli_unavailable", true)]
    // One long notice can time out by itself; its bounded attempts must still run out.
    [InlineData("timeout", false)]
    [InlineData("invalid_response", false)]
    [InlineData("citation_unknown", false)]
    public void OnlyModelServiceOutagesHoldNoticesWithoutSpendingTheirAttempts(string code, bool outage) =>
        Assert.Equal(outage, AcademicWorkflowController.IsModelOutage(code));

    [Fact]
    public void AModelOutagePausesTheWorkerLongerEachTimeUpToOneHour()
    {
        // Quota windows last hours; checking every 10-40 s would mark all notices failed within a minute.
        Assert.Equal(new[] { 5, 10, 20, 40, 60, 60 }, Enumerable.Range(1, 6)
            .Select(outages => (int)AcademicWorkflowController.ModelOutagePause(outages).TotalMinutes));
    }

    [Fact]
    public void AGrowingPauseNeverExceedsItsMaximumOrFallsBelowItsFirstStep()
    {
        var first = TimeSpan.FromSeconds(10);
        var maximum = TimeSpan.FromSeconds(25);
        Assert.Equal(first, AcademicWorkflowController.GrowingPause(first, maximum, -3));
        Assert.Equal(TimeSpan.FromSeconds(20), AcademicWorkflowController.GrowingPause(first, maximum, 2));
        Assert.Equal(maximum, AcademicWorkflowController.GrowingPause(first, maximum, 3));
        Assert.Equal(maximum, AcademicWorkflowController.GrowingPause(first, maximum, int.MaxValue));
    }
}
