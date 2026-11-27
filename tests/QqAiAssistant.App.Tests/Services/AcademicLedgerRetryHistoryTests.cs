using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicLedgerRetryHistoryTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SeventeenFailuresShareOneCardUntilBothNoticesAreSettledAndUsageStaysRecorded()
    {
        var failed = Enumerable.Range(1, 17).Reverse()
            .Select(index => Run(index, AcademicProcessingRunStatus.Failed, Entry("a"), Entry("b"))).ToArray();
        var before = Snapshot(failed);
        var last = Assert.Single(before.ProcessingLedger);
        Assert.Equal(16, last.PreviousFailedAttempts.Count);
        var card = new AcademicDrawer.LedgerRunViewModel(last);
        Assert.True(card.IsFailed);
        Assert.Contains("失败 17 次", card.SummaryLabel);
        Assert.Contains("原因17", card.SummaryLabel);
        Assert.Equal(17, card.ErrorSummary.Split(Environment.NewLine).Length);
        Assert.Contains("原因1", card.ErrorSummary);
        Assert.Equal(2, AcademicLedgerRetryHistory.FindForRetry(failed, last.Id)!.Entries.Length);

        var ok = Run(18, AcademicProcessingRunStatus.Succeeded, Entry("a", AcademicProcessingEntryOutcome.Created),
            Entry("b", AcademicProcessingEntryOutcome.Background));
        var after = Snapshot([ok, .. failed]);
        Assert.Equal(ok.Id, Assert.Single(after.ProcessingLedger).Id);
        Assert.Equal(18, after.RecordedProcessingLedger.Count);
        Assert.Equal(1800, after.RecordedProcessingLedger.Sum(run => run.TokenUsage!.InputTokens));
        Assert.Null(AcademicLedgerRetryHistory.FindForRetry(after.RecordedProcessingLedger, last.Id));
        Assert.Equal(2, failed[0].Entries.Length);
    }

    [Fact]
    public void PartialRetriesOnlyClaimFailedEntriesAndScopeIsPerGroupModeAndOriginalMessage()
    {
        var initial = Run(1, AcademicProcessingRunStatus.Rejected, Entry("a"), Entry("b"), Entry("c"));
        var otherGroup = Run(2, AcademicProcessingRunStatus.Succeeded, Entry("b", AcademicProcessingEntryOutcome.Created)) with { GroupId = "other" };
        var otherMode = otherGroup with { Id = "other-mode", GroupId = initial.GroupId, Mode = AcademicProcessingRunMode.ChatSummary };
        var otherMessage = Run(3, AcademicProcessingRunStatus.Succeeded,
            Entry("c", AcademicProcessingEntryOutcome.Updated) with { SentAtUtc = Sent.AddMinutes(2) });
        var partial = Run(4, AcademicProcessingRunStatus.Succeeded,
            Entry("a", AcademicProcessingEntryOutcome.RejectedByRule), Entry("b"));
        AcademicProcessingRunRecord[] raw = [partial, otherMessage, otherMode, otherGroup, initial];
        var rows = AcademicLedgerRetryHistory.VisibleRuns(raw);
        var remaining = Assert.Single(rows, row => row.Id == initial.Id);
        Assert.Equal("c", Assert.Single(remaining.Entries).MessageId);
        Assert.Equal(1, remaining.MessageCount);
        var current = Assert.Single(rows, row => row.Id == partial.Id);
        Assert.Equal("b", Assert.Single(Assert.Single(current.PreviousFailedAttempts).Entries).MessageId);
        Assert.Equal("b", Assert.Single(AcademicLedgerRetryHistory.FindForRetry(raw, partial.Id)!.Entries).MessageId);
        Assert.Equal("c", Assert.Single(AcademicLedgerRetryHistory.FindForRetry(raw, initial.Id)!.Entries).MessageId);
    }

    [Fact]
    public void ANewFailureAfterSuccessStartsFreshAndUnidentifiedOldRowsStayVisible()
    {
        var old = Run(1, AcademicProcessingRunStatus.Failed, Entry("a")) with { MessageCount = 2 };
        var ok = Run(2, AcademicProcessingRunStatus.Succeeded, Entry("a", AcademicProcessingEntryOutcome.Notice));
        var fresh = Run(3, AcademicProcessingRunStatus.Failed, Entry("a"));
        var rows = AcademicLedgerRetryHistory.VisibleRuns([old, fresh, ok]);
        var earlier = Assert.Single(rows, run => run.Id == old.Id);
        Assert.Equal(1, earlier.MessageCount);
        Assert.Empty(earlier.Entries);
        Assert.Empty(Assert.Single(rows, run => run.Id == fresh.Id).PreviousFailedAttempts);
    }

    [Theory]
    [InlineData(AcademicProcessingRunMode.Official, AcademicProcessingRunMode.Community)]
    [InlineData(AcademicProcessingRunMode.Community, AcademicProcessingRunMode.Official)]
    public void MovingAGroupBetweenNoticeRulesDoesNotStrandItsOldFailures(AcademicProcessingRunMode first, AcademicProcessingRunMode next)
    {
        var old = Run(1, AcademicProcessingRunStatus.Failed, Entry("a"), Entry("b")) with { Mode = first };
        var resolved = Run(2, AcademicProcessingRunStatus.Succeeded, Entry("a", AcademicProcessingEntryOutcome.Background)) with { Mode = next };
        var snapshot = Snapshot([resolved, old]);
        Assert.Equal("b", Assert.Single(Assert.Single(snapshot.ProcessingLedger, row => row.Id == old.Id).Entries).MessageId);
        Assert.Equal(200, snapshot.RecordedProcessingLedger.Sum(run => run.TokenUsage!.InputTokens));
    }

    private static AcademicDrawerSnapshot Snapshot(AcademicProcessingRunRecord[] runs) =>
        new(null, [], "", false) { ProcessingLedger = runs };

    private static AcademicProcessingRunEntry Entry(string id, AcademicProcessingEntryOutcome outcome = AcademicProcessingEntryOutcome.Failed) =>
        new(id, Sent, null, id, outcome, outcome == AcademicProcessingEntryOutcome.Failed ? "模型没有完成" : null, []);

    private static AcademicProcessingRunRecord Run(int index, AcademicProcessingRunStatus status, params AcademicProcessingRunEntry[] entries) =>
        new($"run-{index}", Sent.AddMinutes(index), Sent.AddMinutes(index).AddSeconds(10),
            AcademicProcessingRunMode.Official, "group", "课程群", "test-model", status,
            entries.Length, 0, 0, 0, 0, status == AcademicProcessingRunStatus.Succeeded ? null : $"原因{index}", entries)
        { TokenUsage = new AcademicRunTokenUsage(1, 100, 10, 0, 0) };
}
