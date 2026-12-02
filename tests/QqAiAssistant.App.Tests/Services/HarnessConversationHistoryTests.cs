using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Only in-memory synthetic history. No archive, QQ, files, or model calls.</summary>
public sealed class HarnessConversationHistoryTests
{
    private const string Session = "synthetic-selected-session";
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-27T00:00:00Z");
    private static QueryScope Current => new(["synthetic-group", "second-group"], Start, Start.AddDays(2));

    [Fact]
    public async Task ReadsEveryFiftyTurnPageOfOnlyTheRequestedSessionAndKeepsStoredChronology()
    {
        var turns = Enumerable.Range(0, 123).Select(Turn).ToArray();
        // Persisted sequence determines order, including same-time turns or clock adjustments.
        turns[0] = turns[0] with { StartedAtUtc = Start.AddYears(1), CompletedAtUtc = Start.AddYears(1).AddSeconds(1) };
        var store = new Store(turns);
        var result = await HarnessConversationHistory.ReadEligibleAsync(store, Session, Current);
        Assert.Equal(123, result.Count);
        Assert.Equal(turns.Select(turn => turn.Question), result.Select(turn => turn.Question));
        Assert.Equal([null, 74L, 24L], store.Reads.Select(read => read.Before).ToArray());
        Assert.All(store.Reads, read => { Assert.Equal(Session, read.Session); Assert.Equal(50, read.Count); });
        Assert.Equal(0, store.ListCalls); Assert.Equal(0, store.SaveCalls);
        Assert.Equal(123, store.Turns.Count);
    }

    [Fact]
    public async Task ExcludesOtherAccountsUncoveredRangesContextPrivilegesAndUnfinishedTurns()
    {
        var scope = ChatHistoryScope.Capture("10001", new QueryScope(["synthetic-group"], Start, Start.AddDays(1)));
        var turns = new[]
        {
            Turn(0),
            Turn(1) with { Scope = scope with { AccountId = "20002" } },
            Turn(2) with { Scope = scope with { ConversationIds = ["unselected-group"] } },
            Turn(3) with { Scope = scope with { StartUtcInclusive = Start.AddTicks(-1) } },
            Turn(4) with { Scope = scope with { EndUtcExclusive = Start.AddDays(3) } },
            Turn(5) with { Scope = scope with { AllowContext = true } },
            Turn(6) with { Status = ChatHistoryTurnStatus.Pending, Answer = "" },
            Turn(7) with { Status = ChatHistoryTurnStatus.Interrupted },
            Turn(8) with { Scope = null },
            Turn(9)
        };
        var result = await HarnessConversationHistory.ReadEligibleAsync(new Store(turns), Session, Current);
        Assert.Equal(["问题0", "问题9"], result.Select(turn => turn.Question));
    }

    [Fact]
    public async Task DerivedHistoryRequiresVerifiedScopeAndCurrentMediaAndOrdinaryHistoryChecksItsSources()
    {
        var scope = ChatHistoryScope.Capture("10001", new QueryScope(["synthetic-group"], Start, Start.AddDays(1)));
        var attachment = new string('a', 64);
        ChatHistoryTurn Recording(int index) => Turn(index) with { Scope = null, ContextScope = scope, IsAcademicChatContext = true };
        AiEvidence FromGroup(string group) =>
            new("message", "原文", Metadata: new("群聊", "成员", Start, []) { GroupId = group });
        var store = new Store([
            Recording(0),
            Recording(1) with { ContextScope = null },
            Recording(2) with { ContextScope = scope with { ConversationIds = ["other-group"] } },
            Recording(3) with { ContextScope = scope with { AccountId = "20002" } },
            Recording(4) with { MediaScope = new([attachment], false, false) },
            Turn(5) with { Sources = [FromGroup("other-group")] },
            Turn(6) with { Sources = [new("mentioned-items", "显式提到的卡片")] },
            Turn(7) with { Sources = [FromGroup("synthetic-group")] }
        ]);
        var selected = new HashSet<string> { attachment };
        var withoutAttachment = await HarnessConversationHistory.ReadEligibleAsync(store, Session, Current);
        Assert.Equal(["问题0", "问题7"], withoutAttachment.Select(turn => turn.Question));
        var withAttachment = await HarnessConversationHistory.ReadEligibleAsync(store, Session, Current, selectedAttachmentIds: selected);
        Assert.Equal(["问题0", "问题4", "问题7"], withAttachment.Select(turn => turn.Question));
    }

    [Fact]
    public async Task RemovedOrOtherAttachmentsExcludeTheEntireOldAnswerEvenInTheSameQqScope()
    {
        var selected = new string('A', 64); var removed = new string('B', 64);
        var turns = new[]
        {
            Turn(0),
            Turn(1) with { Sources = [new("attachment_" + selected + "_1", "synthetic selected file")] },
            Turn(2) with { Sources = [new("attachment_" + removed + "_1", "synthetic removed file")] },
            Turn(3) with { Sources = [new("attachment_" + selected + "_2", "selected"), new("attachment_" + removed + "_2", "removed")] },
            Turn(4) with { Sources = [new("synthetic-qq-message", "QQ only")] }
        };
        var result = await HarnessConversationHistory.ReadEligibleAsync(new Store(turns), Session, Current,
            selectedAttachmentIds: new HashSet<string> { selected.ToLowerInvariant() });
        Assert.Equal(["问题0", "问题1", "问题4"], result.Select(turn => turn.Question));
        var withoutSelection = await HarnessConversationHistory.ReadEligibleAsync(new Store(turns), Session, Current);
        Assert.Equal(["问题0", "问题4"], withoutSelection.Select(turn => turn.Question));
    }

    [Theory]
    [InlineData("已处理 2 个材料单元（1条已归档消息与1个用户附件文字单元）")]
    [InlineData("另含1个本次选定的用户附件文字单元；")]
    [InlineData("已处理 2 个材料单元（1条已归档消息与1个附加材料单元）")]
    [InlineData("本次另含1个附加材料单元；")]
    public async Task UncitedMediaRequiresTheRecordedSelectionAndUnprovenMaterialStaysLocal(string notice)
    {
        var document = new string('A', 64);
        var turns = new[]
        {
            Turn(0),
            Turn(1) with { MediaScope = new([document], false, false), EvidenceNotice = notice },
            Turn(2) with { MediaScope = new([], true, false) },
            Turn(3) with { MediaScope = new([], false, true) },
            Turn(4) with { EvidenceNotice = notice }
        };
        var store = new Store(turns);
        Assert.Equal(["问题0"], (await HarnessConversationHistory.ReadEligibleAsync(store, Session, Current))
            .Select(turn => turn.Question));
        var selected = await HarnessConversationHistory.ReadEligibleAsync(new Store(turns), Session, Current,
            selectedAttachmentIds: new HashSet<string> { document }, qqFiles: true);
        Assert.Equal(["问题0", "问题1", "问题3"], selected.Select(turn => turn.Question));
    }

    [Fact]
    public async Task AttachmentSelectionIsCapturedAtCallAndMalformedAttachmentSourcesAreExcluded()
    {
        var id = new string('A', 64);
        var selection = new HashSet<string>();
        var store = new Store([
            Turn(0) with { Sources = [new("attachment_" + id + "_1", "synthetic file")] },
            Turn(1) with { Sources = [new("attachment_" + id + "_not-a-unit", "synthetic malformed file")] },
            Turn(2) with { Sources = [new("attachment_bad_1", "synthetic malformed identity")] }, Turn(3)])
        { BeforeRead = () => selection.Add(id) };
        var result = await HarnessConversationHistory.ReadEligibleAsync(store, Session, Current, selectedAttachmentIds: selection);
        Assert.Equal("问题3", Assert.Single(result).Question);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(100)]
    [InlineData(101)]
    public async Task NonPositiveRepeatedOrIncreasingCursorFailsWithoutReturningAPartialHistory(long badNext)
    {
        var store = new Store([])
        {
            Pages = call => call == 1 ? new([Turn(1)], 100) : new([Turn(2)], badNext)
        };
        var error = await Assert.ThrowsAsync<LocalAiException>(() => HarnessConversationHistory.ReadEligibleAsync(store, Session, Current));
        Assert.Equal("harness_history_invalid", error.Code);
        Assert.Equal(2, store.Reads.Count);
    }

    [Fact]
    public async Task AnEmptyPageWithAnOlderCursorIsNotTreatedAsCompleted()
    {
        var store = new Store([]) { Pages = _ => new([], 10) };
        var error = await Assert.ThrowsAsync<LocalAiException>(() => HarnessConversationHistory.ReadEligibleAsync(store, Session, Current));
        Assert.Equal("harness_history_invalid", error.Code);
        Assert.Single(store.Reads);
    }

    [Fact]
    public async Task EmptyCompletedHistoryReturnsEmptyWithoutWriting()
    {
        var store = new Store([]);
        Assert.Empty(await HarnessConversationHistory.ReadEligibleAsync(store, Session, Current));
        Assert.Single(store.Reads);
        Assert.Equal(0, store.SaveCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateTurnIdentityIsRejectedWithinAndAcrossPagesEvenIfOneTurnWasIneligible(bool separatePages)
    {
        var first = Turn(1);
        var duplicate = first with { Scope = null };
        var store = new Store([])
        {
            Pages = call => separatePages ? call == 1 ? new([first], 100) : new([duplicate], null) : new([first, duplicate], null)
        };
        var error = await Assert.ThrowsAsync<LocalAiException>(() => HarnessConversationHistory.ReadEligibleAsync(store, Session, Current));
        Assert.Equal("harness_history_invalid", error.Code);
    }

    [Fact]
    public async Task StoreAccountChangeDuringReadFailsClosed()
    {
        var store = new Store([Turn(0)]);
        store.AfterRead = () => store.AccountId = "20002";
        var error = await Assert.ThrowsAsync<LocalAiException>(() => HarnessConversationHistory.ReadEligibleAsync(store, Session, Current));
        Assert.Equal("harness_history_invalid", error.Code);
    }

    [Fact]
    public async Task ExactlyTenThousandTurnsAreAllowedButAnOlderPageIsNotSilentlyOmitted()
    {
        var turns = Enumerable.Range(0, HarnessConversationHistory.MaximumTurns).Select(Turn).ToArray();
        var result = await HarnessConversationHistory.ReadEligibleAsync(new Store(turns), Session, Current);
        Assert.Equal(HarnessConversationHistory.MaximumTurns, result.Count);
        var overflowing = new Store([..turns, Turn(turns.Length)]);
        var error = await Assert.ThrowsAsync<LocalAiException>(() => HarnessConversationHistory.ReadEligibleAsync(overflowing, Session, Current));
        Assert.Equal("harness_history_limit", error.Code);
        Assert.Equal(200, overflowing.Reads.Count);
        Assert.Contains("没有静默截断", error.Message);
    }

    [Fact]
    public async Task Utf8BudgetUsesBytesRatherThanCharactersAndCountsRowsExcludedFromOutput()
    {
        var oversized = Turn(0) with
        {
            Answer = new string('中', HarnessConversationHistory.MaximumUtf8Bytes / 3 + 1),
            Scope = null
        };
        var error = await Assert.ThrowsAsync<LocalAiException>(() =>
            HarnessConversationHistory.ReadEligibleAsync(new Store([oversized]), Session, Current));
        Assert.Equal("harness_history_limit", error.Code);
    }

    [Fact]
    public async Task ExactlyTwoMebibytesOfQuestionAndAnswerAreReturnedWhole()
    {
        var turn = Turn(0) with { Question = "q", Answer = new string('a', HarnessConversationHistory.MaximumUtf8Bytes - 1) };
        var result = Assert.Single(await HarnessConversationHistory.ReadEligibleAsync(new Store([turn]), Session, Current));
        Assert.Equal(turn.Question, result.Question);
        Assert.Equal(turn.Answer, result.Answer);
    }

    [Fact]
    public async Task CancelledBeforeStartDoesNotReadAnyHistory()
    {
        var store = new Store([Turn(0)]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HarnessConversationHistory.ReadEligibleAsync(store, Session, Current, new CancellationToken(true)));
        Assert.Empty(store.Reads);
    }

    [Fact]
    public async Task CancellationIsCheckedForEveryRowAndNeverReadsTheNextPage()
    {
        using var cancellation = new CancellationTokenSource();
        var store = new Store([])
        {
            Pages = _ => new(new CancellingRows([Turn(0), Turn(1), Turn(2)], cancellation), 100)
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HarnessConversationHistory.ReadEligibleAsync(store, Session, Current, cancellation.Token));
        Assert.Single(store.Reads);
    }

    [Fact]
    public async Task SynchronousStoreReadsRunInBackgroundAndDoNotBlockTheCaller()
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store([Turn(0)])
        {
            BeforeRead = () =>
            {
                started.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Synthetic history release timed out.");
            }
        };
        var operation = HarnessConversationHistory.ReadEligibleAsync(store, Session, Current);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(operation.IsCompleted);
        }
        finally { release.Set(); }
        Assert.Single(await operation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreFailureUsesFixedErrorWithoutLeakingSourceTextOrPath(bool storeThrowsModelError)
    {
        var store = new Store([])
        {
            BeforeRead = () =>
            {
                if (storeThrowsModelError) throw new LocalAiException("unexpected-store-error", @"SECRET D:\private\question.txt");
                throw new IOException(@"SECRET D:\private\question.txt");
            }
        };
        var error = await Assert.ThrowsAsync<LocalAiException>(() => HarnessConversationHistory.ReadEligibleAsync(store, Session, Current));
        Assert.Equal("harness_history_unavailable", error.Code);
        Assert.DoesNotContain("SECRET", error.Message);
        Assert.DoesNotContain(@"D:\", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task AnOversizedPageOrInvalidCompletedTurnCannotBeAcceptedAsWholeHistory()
    {
        var oversizedPage = new Store([]) { Pages = _ => new(Enumerable.Range(0, 51).Select(Turn).ToArray(), null) };
        var pageError = await Assert.ThrowsAsync<LocalAiException>(() => HarnessConversationHistory.ReadEligibleAsync(oversizedPage, Session, Current));
        Assert.Equal("harness_history_invalid", pageError.Code);
        var invalidText = new Store([Turn(0) with { Answer = "invalid\0answer" }]);
        var textError = await Assert.ThrowsAsync<LocalAiException>(() => HarnessConversationHistory.ReadEligibleAsync(invalidText, Session, Current));
        Assert.Equal("harness_history_invalid", textError.Code);
    }

    [Fact]
    public async Task AnAnswerThatUsedAConversationsMediaStaysOutOnceThatPaperclipIsOff()
    {
        // Turn 1 used conversation A's images; turn 2 used B's; turn 3 used no QQ media.
        var turns = new[]
        {
            Turn(1) with { MediaScope = new([], true, true) { MediaGroupIds = ["group-a"] } },
            Turn(2) with { MediaScope = new([], true, true) { MediaGroupIds = ["group-b"] } },
            Turn(3) with { MediaScope = new([], false, false) }
        };
        // A is off, B still on: A's answer is not resent even though the question still offers media.
        var result = await HarnessConversationHistory.ReadEligibleAsync(new Store(turns), Session, Current,
            qqImages: true, qqFiles: true, mediaGroupIds: new HashSet<string> { "group-b" });
        Assert.Equal(["问题2", "问题3"], result.Select(turn => turn.Question));
    }

    private static ChatHistoryTurn Turn(int number) => new(number.ToString("x32"), $"问题{number}", $"答案{number}",
        "synthetic citations", "synthetic notice", "synthetic model", [],
        ChatHistoryScope.Capture("10001", new QueryScope(["synthetic-group"], Start, Start.AddDays(1))),
        Start.AddSeconds(number), Start.AddSeconds(number + 1), 0, null, 0, 0, ChatHistoryTurnStatus.Completed);

    private sealed record Read(string Session, long? Before, int Count);
    private sealed class Store(IReadOnlyList<ChatHistoryTurn> turns) : IChatHistoryStore
    {
        public string AccountId { get; set; } = "10001";
        public IReadOnlyList<ChatHistoryTurn> Turns { get; } = turns;
        public List<Read> Reads { get; } = [];
        public Func<int, ChatHistoryPage>? Pages { get; init; }
        public Action? BeforeRead { get; init; }
        public Action? AfterRead { get; set; }
        public int ListCalls { get; private set; }
        public int SaveCalls { get; private set; }
        public IReadOnlyList<ChatHistorySession> ListSessions(int offset = 0, int count = 50)
        { ListCalls++; throw new InvalidOperationException("Do not enumerate other sessions."); }
        public ChatHistoryPage ReadTurns(string sessionId, long? beforeSequence = null, int count = 50)
        {
            if (sessionId != Session) throw new InvalidOperationException("Do not read another session.");
            Reads.Add(new(sessionId, beforeSequence, count));
            BeforeRead?.Invoke();
            var end = beforeSequence.HasValue ? checked((int)beforeSequence.Value - 1) : Turns.Count;
            var first = Math.Max(0, end - count);
            var result = Pages?.Invoke(Reads.Count) ?? new(Turns.Skip(first).Take(end - first).ToArray(), first > 0 ? first + 1 : null);
            AfterRead?.Invoke();
            return result;
        }
        public void SaveTurn(ChatHistorySession session, ChatHistoryTurn turn)
        { SaveCalls++; throw new InvalidOperationException("History collection is read-only."); }
    }
    private sealed class CancellingRows(ChatHistoryTurn[] rows, CancellationTokenSource cancellation) : IReadOnlyList<ChatHistoryTurn>
    {
        public int Count => rows.Length;
        public ChatHistoryTurn this[int index] => rows[index];
        public IEnumerator<ChatHistoryTurn> GetEnumerator()
        {
            for (var index = 0; index < rows.Length; index++)
            {
                if (index == 1) cancellation.Cancel();
                yield return rows[index];
            }
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
