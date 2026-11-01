using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ArchiveRefreshRunTrackerTests
{
    [Fact]
    public void PriorSuccessDoesNotExistInANewRunWithoutNewTypedCompletion()
    {
        var previous = new ArchiveRefreshRunTracker(["10001"]);
        previous.Observe(new("10001", 1, 0, "synthetic completed", RequestFinished: true));
        Assert.True(previous.Snapshot().RequestsFinished);
        var current = new ArchiveRefreshRunTracker(["10001"]);
        Assert.False(current.Snapshot().RequestsFinished);
        Assert.Equal(HistoryFailureCode.StateInvalid, Assert.Single(current.Snapshot().Issues).ErrorCode);
    }

    [Fact]
    public void PageLimitPauseMarksUnreachedConversationsIncompleteNotAStateChange()
    {
        var run = new ArchiveRefreshRunTracker(["10001", "10002"]);
        run.Observe(new("10001", 10, 0, "synthetic page-limit pause"));
        run.MarkUnvisitedIncomplete();
        var issues = run.Snapshot().Issues;
        Assert.Equal(2, issues.Count);
        Assert.All(issues, issue => Assert.Equal(HistoryFailureCode.Incomplete, issue.ErrorCode));
    }

    [Fact]
    public void ReturnedSourceFailureWithoutAnExceptionStillListsTheConversation()
    {
        var run = new ArchiveRefreshRunTracker(["10001", "10002"]);
        run.Observe(new("10001", 1, 0, "synthetic source failed", HistoryFailureCode.SourceUnavailable));
        run.Observe(new("10002", 2, 0, "synthetic completed", RequestFinished: true));
        var result = run.Snapshot();
        Assert.False(result.RequestsFinished);
        Assert.Equal(new ArchiveSyncIssue("10001", HistoryFailureCode.SourceUnavailable), Assert.Single(result.Issues));
    }

    [Fact]
    public void StalledCursorWithoutErrorCodeIsStillIncomplete()
    {
        var run = new ArchiveRefreshRunTracker(["10001"]);
        run.Observe(new("10001", 2, 50, "synthetic cursor stalled"));
        Assert.False(run.Snapshot().RequestsFinished);
        Assert.Equal(HistoryFailureCode.Incomplete, Assert.Single(run.Snapshot().Issues).ErrorCode);
    }

    [Theory]
    [InlineData(HistoryFailureCode.StorageWriteDenied)]
    [InlineData(HistoryFailureCode.MessageIdentityConflict)]
    public void FatalMidRunFailureKeepsPriorSuccessButListsFailedAndUnattemptedConversations(HistoryFailureCode code)
    {
        var run = new ArchiveRefreshRunTracker(["10001", "10002", "10003"]);
        run.Observe(new("10001", 1, 3, "synthetic completed", RequestFinished: true));
        run.Observe(new("10002", 2, 3, "synthetic checking"));
        run.FailLatest("10002", code);
        Assert.Equal(new[] { new ArchiveSyncIssue("10002", code),
            new ArchiveSyncIssue("10003", HistoryFailureCode.StateInvalid) }, run.Snapshot().Issues);
    }

    [Fact]
    public void MetadataFailureAfterCompletionIsNotSilentlyReportedAsThisRunSuccess()
    {
        var run = new ArchiveRefreshRunTracker(["10001"]);
        run.Observe(new("10001", 1, 3, "synthetic completed", RequestFinished: true));
        run.FailLatest("10001", HistoryFailureCode.StorageIo);
        Assert.False(run.Snapshot().RequestsFinished);
        Assert.Equal(HistoryFailureCode.StorageIo, Assert.Single(run.Snapshot().Issues).ErrorCode);
    }

    [Fact]
    public void EverySelectedConversationRequiresItsOwnNewCompletionSignal()
    {
        var run = new ArchiveRefreshRunTracker(["10001", "10002"]);
        run.Observe(new("10001", 1, 0, "synthetic empty completed", RequestFinished: true));
        Assert.False(run.Snapshot().RequestsFinished);
        run.Observe(new("10002", 2, 0, "synthetic empty completed", RequestFinished: true));
        Assert.True(run.Snapshot().RequestsFinished);
        Assert.Empty(run.Snapshot().Issues);
    }
}
