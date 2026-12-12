using System.Runtime.CompilerServices;
using QqAiAssistant.App.Services;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ConversationHistoryBackfillTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");
    private static readonly DateTimeOffset End = Start.AddDays(2);
    private static readonly ConversationDescriptor Private = new(new ConversationRef("55555", ConversationKind.Private, "10001"), "室友");
    private static readonly ConversationDescriptor Group = new(new ConversationRef("55555", ConversationKind.Group, "20001"), "班群");

    [Fact]
    public async Task ReadsMoreThanOneThousandPrivateMessagesAndPersistsEveryPageBeforeCursor()
    {
        var client = new Client();
        for (var page = 0; page < 25; page++)
            client.Pages.Enqueue(new(Enumerable.Range(0, 50).Select(index => Message(Private,
                (page * 50 + index).ToString(), End.AddHours(-1).AddSeconds(-page * 50 - index))).ToArray(), $"cursor{page}"));
        client.Pages.Enqueue(new([], null));
        var stored = new List<SourceMessageEnvelope>();
        var checkpoints = new List<ConversationBackfillCheckpoint>();
        var result = await new ConversationHistoryBackfill(client, _ => null, (_, checkpoint) =>
        {
            if (checkpoint.OlderCursor == "cursor0") Assert.Equal(50, stored.Count);
            checkpoints.Add(checkpoint);
        }, batch => stored.AddRange(batch)).RunAsync([Private], Start, End, CancellationToken.None);
        Assert.Equal(1250, stored.Count);
        Assert.Equal(26, result.Pages);
        Assert.Equal(0, result.Failed);
        Assert.True(checkpoints[^1].Completed);
        Assert.Equal("cursor0", client.Cursors[1]);
        Assert.All(client.Requested, item => Assert.Equal(Private.Identity, item.Identity));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SwitchingAccountsDuringAPagePreservesOnlyThePreviousVerifiedCheckpoint(bool emptyPage, bool forwardFailed)
    {
        var client = new Client();
        client.Pages.Enqueue(new([Message(Group, "1", End.AddMinutes(-1))], "previous"));
        OneBotHistoryPage next = emptyPage ? new([], null) : new([Message(Group, "2", End.AddMinutes(-2))], "next");
        if (forwardFailed)
            next = next with
            {
                ForwardContinuationCursor = "forward",
                ForwardReadFailure = new("synthetic timeout", OneBotGatewayFailure.Timeout)
            };
        client.Pages.Enqueue(next);
        client.Logins.Enqueue(new(Group.Identity.AccountId, "原账号"));
        client.Logins.Enqueue(new("99999", "另一个账号"));
        var writes = new List<SourceMessageEnvelope>();
        var checkpoints = new List<ConversationBackfillCheckpoint>();
        var backfill = new ConversationHistoryBackfill(client, _ => null, (_, checkpoint) => checkpoints.Add(checkpoint),
            writes.AddRange, verifyPageAccount: (expected, token) => LiveDesktopSession.VerifySourceAccountAsync(client, expected, token));
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() => backfill.RunAsync([Group, Private], Start, End, CancellationToken.None));
        Assert.Equal(SourceValidationField.AccountId, error.ValidationField);
        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, error.Failure);
        Assert.Single(writes);
        Assert.Equal("previous", Assert.Single(checkpoints).OlderCursor);
        Assert.False(checkpoints[0].Completed);
        Assert.All(client.Requested, item => Assert.Equal(Group, item));
    }

    [Fact]
    public async Task ResourcePauseSavesCursorAndNextRunResumesRatherThanTruncatingSilently()
    {
        var client = new Client();
        client.Pages.Enqueue(new([Message(Private, "1", Start.AddHours(4))], "cursor1"));
        client.Pages.Enqueue(new([Message(Private, "2", Start.AddHours(3))], "cursor2"));
        client.Pages.Enqueue(new([], null));
        ConversationBackfillCheckpoint? saved = null;
        var service = new ConversationHistoryBackfill(client, _ => saved, (_, checkpoint) => saved = checkpoint, _ => { }, maximumPages: 1);
        var first = await service.RunAsync([Private], Start, End, CancellationToken.None);
        Assert.True(first.Paused);
        Assert.False(saved!.Completed);
        Assert.Equal("cursor1", saved.OlderCursor);
        var second = await service.RunAsync([Private], Start, End, CancellationToken.None);
        Assert.True(second.Paused);
        Assert.Equal("cursor1", client.Cursors[1]);
        Assert.Equal("cursor2", saved.OlderCursor);
        var third = await service.RunAsync([Private], Start, End, CancellationToken.None);
        Assert.False(third.Paused);
        Assert.True(saved.Completed);
    }

    [Fact]
    public async Task RunBudgetGivesEveryConversationItsFirstRequestThenDefersPastTheSharedPool()
    {
        var third = new ConversationDescriptor(new ConversationRef("55555", ConversationKind.Group, "20002"), "社团");
        var client = new Client();
        client.Pages.Enqueue(new([Message(Private, "p0", End.AddHours(-1))], "cursor0"));
        client.Pages.Enqueue(new([Message(Private, "p1", End.AddHours(-1).AddMinutes(-1))], "cursor1"));
        client.Pages.Enqueue(new([Message(Group, "g0", End.AddHours(-1))], "group-cursor0"));
        client.Pages.Enqueue(new([Message(third, "t0", End.AddHours(-1))], "third-cursor0"));
        var saved = new Dictionary<string, ConversationBackfillCheckpoint>();
        var progress = new List<ConversationBackfillProgress>();
        var budget = new HistoryPageBudget(extraPages: 1, pagesPerConversation: 2);

        var result = await new ConversationHistoryBackfill(client, _ => null, (key, checkpoint) => saved[key] = checkpoint,
            _ => { }, progress.Add, budget: budget).RunAsync([Private, Group, third], Start, End, CancellationToken.None);

        // Private: first page plus the only shared extra page; the others still get their first page.
        Assert.Equal(4, result.Pages);
        Assert.Equal(4, client.Requested.Count);
        Assert.Equal(3, result.Failed);
        Assert.All(new[] { Private, Group, third }, conversation =>
            Assert.Contains(progress, item => item.ScopeKey == conversation.Identity.ScopeKey && item.ErrorCode == HistoryFailureCode.RateLimitDeferred));
        Assert.Equal("cursor1", saved[Private.Identity.ScopeKey].OlderCursor);
        Assert.Equal("third-cursor0", saved[third.Identity.ScopeKey].OlderCursor);
        // The per-conversation share counts across separate runs (one per gap), not per run.
        Assert.False(budget.TryTake(Private.Identity.ScopeKey));
    }

    [Fact]
    public async Task BudgetCountsConsecutiveTimeoutsAcrossSingleConversationRunsAndThenStopsAsking()
    {
        // Startup runs one conversation per window; the count must span runs to ever trigger.
        var budget = new HistoryPageBudget(extraPages: 40, pagesPerConversation: 3);
        var backoffs = 0;
        var client = new Client { ThrowTimeout = true };
        var conversations = Enumerable.Range(0, 4).Select(index =>
            new ConversationDescriptor(new ConversationRef("55555", ConversationKind.Group, "4000" + index), "合成群" + index)).ToArray();
        var codes = new List<HistoryFailureCode>();
        foreach (var conversation in conversations)
        {
            var progress = new List<ConversationBackfillProgress>();
            await new ConversationHistoryBackfill(client, _ => null, (_, _) => { }, _ => { }, progress.Add,
                sourceBackoff: () => backoffs++, budget: budget).RunAsync([conversation], Start, End, CancellationToken.None);
            codes.Add(progress.Last(item => item.ErrorCode != HistoryFailureCode.None).ErrorCode);
        }

        Assert.Equal(1, backoffs);
        Assert.Equal(HistoryPageBudget.SourceFailuresBeforeBackoff, client.Requested.Count);
        Assert.Equal(HistoryFailureCode.RateLimitDeferred, codes[^1]);
        Assert.True(budget.BackingOff);
        // A definite answer between timeouts resets the count.
        var fresh = new HistoryPageBudget(extraPages: 0, pagesPerConversation: 1);
        Assert.False(fresh.ObserveFailure(HistoryFailureCode.SourceTimeout));
        Assert.False(fresh.ObserveFailure(HistoryFailureCode.SourceTimeout));
        Assert.False(fresh.ObserveFailure(HistoryFailureCode.SourceApiRejected));
        Assert.False(fresh.ObserveFailure(HistoryFailureCode.SourceTimeout));
        Assert.False(fresh.BackingOff);
    }

    [Fact]
    public async Task RepeatedQqTimeoutsStopTheRunAndRequestABackoff()
    {
        var others = Enumerable.Range(0, 3).Select(index =>
            new ConversationDescriptor(new ConversationRef("55555", ConversationKind.Group, "3000" + index), "合成群" + index)).ToArray();
        var client = new Client { ThrowTimeout = true };
        var backoffs = 0;
        var progress = new List<ConversationBackfillProgress>();
        var result = await new ConversationHistoryBackfill(client, _ => null, (_, _) => { }, _ => { }, progress.Add,
            sourceBackoff: () => backoffs++).RunAsync([Private, Group, .. others], Start, End, CancellationToken.None);

        Assert.Equal(1, backoffs);
        Assert.Equal(ConversationHistoryBackfill.SourceFailuresBeforeBackoff, client.Requested.Count);
        Assert.Equal(5, result.Failed);
        Assert.Equal(2, progress.Where(item => item.ErrorCode == HistoryFailureCode.RateLimitDeferred).Select(item => item.ScopeKey).Distinct().Count());
    }

    [Fact]
    public async Task ExplicitRepeatRechecksCompletedWindowFromNewestPage()
    {
        var client = new Client();
        client.Pages.Enqueue(new([Message(Private, "laterFetched", Start.AddHours(1))], "cursor"));
        client.Pages.Enqueue(new([], null));
        var stored = new List<SourceMessageEnvelope>();
        var result = await new ConversationHistoryBackfill(client,
            _ => new("oldCompletedCursor", true, "来源当时为空"), (_, _) => { }, batch => stored.AddRange(batch))
            .RunAsync([Private], Start, End, CancellationToken.None);
        Assert.Null(client.Cursors[0]);
        Assert.Single(stored);
        Assert.Equal(2, result.Pages);
    }

    [Fact]
    public async Task CheckpointCursorFromAnotherKernelIsNotResumed()
    {
        // A NapCat short ID saved before switching kernels is not a SnowLuma anchor.
        var client = new Client { Accepts = cursor => cursor.StartsWith("sl:", StringComparison.Ordinal) };
        client.Pages.Enqueue(new([Message(Private, "fresh", Start.AddHours(1))], "sl:5"));
        client.Pages.Enqueue(new([], null));
        var result = await new ConversationHistoryBackfill(client,
            _ => new("-71", false, "NapCat 时的断点"), (_, _) => { }, _ => { })
            .RunAsync([Private], Start, End, CancellationToken.None);
        Assert.Null(client.Cursors[0]);
        Assert.Equal("sl:5", client.Cursors[1]);
        Assert.Equal(0, result.Failed);
    }

    [Fact]
    public async Task ForwardPagingResumesAfterTheBudgetAndThenChecksOlderHistory()
    {
        var client = new Client();
        var recovered = Message(Group, "recovered", Start.AddHours(1));
        var later = Message(Group, "later", Start.AddHours(2));
        var older = Message(Group, "older", Start.AddMinutes(1));
        client.Pages.Enqueue(new([recovered], "older") { ForwardContinuationCursor = "forward-1" });
        client.Pages.Enqueue(new([later], "older") { ForwardContinuationCursor = "forward-2" });
        client.Pages.Enqueue(new([], "older")); // The forward source echoed only its anchor.
        client.Pages.Enqueue(new([older], "before-start"));
        client.Pages.Enqueue(new([Message(Group, "before", Start.AddSeconds(-1))], "end"));
        var stored = new List<SourceMessageEnvelope>();
        var progress = new List<ConversationBackfillProgress>();
        ConversationBackfillCheckpoint? checkpoint = null;
        var service = new ConversationHistoryBackfill(client, _ => checkpoint, (_, saved) => checkpoint = saved,
            batch => stored.AddRange(batch), progress.Add, maximumPages: 1);

        var first = await service.RunAsync([Group], Start, End, CancellationToken.None);
        Assert.True(first.Paused);
        Assert.Same(recovered, Assert.Single(stored));
        Assert.False(checkpoint!.Completed);
        Assert.Equal("forward-1", checkpoint.OlderCursor);
        Assert.DoesNotContain(progress, row => row.RequestFinished || row.ErrorCode != HistoryFailureCode.None);

        var second = await new ConversationHistoryBackfill(client, _ => checkpoint, (_, saved) => checkpoint = saved,
            batch => stored.AddRange(batch), progress.Add).RunAsync([Group], Start, End, CancellationToken.None);
        Assert.Equal(new string?[] { null, "forward-1", "forward-2", "older", "before-start" }, client.Cursors);
        Assert.Equal(new[] { recovered, later, older }, stored);
        Assert.Equal(0, second.Failed);
        Assert.True(checkpoint.Completed);
        Assert.Single(progress, row => row.RequestFinished);
    }

    [Fact]
    public async Task ForwardTimeoutPersistsOnlyTheVerifiedOlderPageAndResumesFromItsForwardAnchor()
    {
        var client = new Client();
        var recovered = Message(Group, "recovered", Start.AddHours(1));
        var later = Message(Group, "later", Start.AddHours(2));
        client.Pages.Enqueue(new([recovered], "older")
        {
            ForwardContinuationCursor = "forward",
            ForwardReadFailure = new("synthetic timeout", OneBotGatewayFailure.Timeout)
        });
        client.Pages.Enqueue(new([later], "older"));
        client.Pages.Enqueue(new([Message(Group, "before", Start.AddSeconds(-1))], "end"));
        var stored = new List<SourceMessageEnvelope>();
        var progress = new List<ConversationBackfillProgress>();
        ConversationBackfillCheckpoint? checkpoint = null;
        var service = new ConversationHistoryBackfill(client, _ => checkpoint, (_, saved) => checkpoint = saved,
            stored.AddRange, progress.Add);

        var first = await service.RunAsync([Group], Start, End, CancellationToken.None);
        Assert.Equal(1, first.Failed);
        Assert.Equal(1, first.Stored);
        Assert.Same(recovered, Assert.Single(stored));
        Assert.Equal("forward", checkpoint!.OlderCursor);
        Assert.False(checkpoint.Completed);
        Assert.Equal(HistoryFailureCode.SourceTimeout, progress[^1].ErrorCode);
        Assert.DoesNotContain(progress, row => row.RequestFinished);

        var second = await service.RunAsync([Group], Start, End, CancellationToken.None);
        Assert.Equal(new string?[] { null, "forward", "older" }, client.Cursors);
        Assert.Equal(new[] { recovered, later }, stored);
        Assert.Equal(0, second.Failed);
        Assert.True(checkpoint.Completed);
        Assert.Single(progress, row => row.RequestFinished);
    }


    [Fact]
    public async Task HalfOpenTimeFilterStoresStartButNotEndOrOlderMessages()
    {
        var client = new Client();
        client.Pages.Enqueue(new([Message(Group, "before", Start.AddTicks(-1)), Message(Group, "start", Start),
            Message(Group, "end", End)], "older"));
        var stored = new List<SourceMessageEnvelope>();
        ConversationBackfillCheckpoint? saved = null;
        await new ConversationHistoryBackfill(client, _ => null, (_, checkpoint) => saved = checkpoint,
            batch => stored.AddRange(batch)).RunAsync([Group], Start, End, CancellationToken.None);
        Assert.Equal(MessageIdentity.CreateStableNative(Group.Identity.ScopeKey, "start").MessageId, Assert.Single(stored).Message.MessageId);
        Assert.True(saved!.Completed);
    }

    [Fact]
    public async Task SmallGapRetainsLateAvailableMessagesFromTheOriginalWindowWithoutPagingFarther()
    {
        var gapStart = Start.AddDays(1);
        var client = new Client();
        client.Pages.Enqueue(new([
            Message(Group, "outside-before", Start.AddSeconds(-1)),
            Message(Group, "late-notice", Start.AddHours(4)),
            Message(Group, "gap-notice", gapStart.AddHours(1)),
            Message(Group, "outside-end", End)], "oldest"));
        client.Pages.Enqueue(new([Message(Group, "not-requested", Start.AddHours(2))], "older"));
        var stored = new List<SourceMessageEnvelope>();
        ConversationBackfillCheckpoint? saved = null;
        var result = await new ConversationHistoryBackfill(client, _ => null, (_, checkpoint) => saved = checkpoint,
            batch => stored.AddRange(batch), readOptions: new(Start, End))
            .RunAsync([Group], gapStart, End, CancellationToken.None);

        Assert.Equal(new[] { "late-notice", "gap-notice" }.Select(native =>
            MessageIdentity.CreateStableNative(Group.Identity.ScopeKey, native).MessageId),
            stored.Select(item => item.Message.MessageId));
        Assert.Equal(1, result.Pages);
        Assert.Single(client.Pages);
        Assert.True(saved!.Completed);
    }

    [Fact]
    public async Task WiderOriginalWindowStillRespectsTheUsersClearedHistoryBoundary()
    {
        var gapStart = Start.AddDays(1);
        var clearedBefore = Start.AddHours(8);
        var client = new Client();
        client.Pages.Enqueue(new([
            Message(Group, "manually-cleared", Start.AddHours(4)),
            Message(Group, "retained-notice", clearedBefore),
            Message(Group, "gap-notice", gapStart.AddHours(1))], "oldest"));
        var stored = new List<SourceMessageEnvelope>();
        await new ConversationHistoryBackfill(client, _ => null, (_, _) => { }, batch => stored.AddRange(batch),
            readOptions: new(Start, End), readRetentionCutoff: _ => clearedBefore)
            .RunAsync([Group], gapStart, End, CancellationToken.None);

        Assert.Equal(new[] { clearedBefore, gapStart.AddHours(1) },
            stored.Select(item => item.Message.ServerTimestampUtc));
        Assert.Single(client.Cursors);
    }

    [Fact]
    public async Task QuestionRetryResumesTheExactCheckpointBeyondTheOldPageLimits()
    {
        var client = new Client();
        for (var page = 0; page < 65; page++)
            client.Pages.Enqueue(new([Message(Group, $"resume-{page}", End.AddMinutes(-1 - page))], $"cursor-{page}"));
        client.Pages.Enqueue(new([Message(Group, "older-than-start", Start.AddTicks(-1))], "boundary"));
        ConversationBackfillCheckpoint? saved = new("old-resume", false, "paused");
        var stored = new List<SourceMessageEnvelope>();
        var result = await new ConversationHistoryBackfill(client, _ => saved, (_, checkpoint) => saved = checkpoint,
            batch => stored.AddRange(batch), budget: HistoryPageBudget.WithoutPageLimit(),
            readOptions: new(Start, End, StartFromNewest: true, RetryFromCheckpoint: true))
            .RunAsync([Group], Start, End, CancellationToken.None);

        Assert.Equal("old-resume", client.Cursors[0]);
        Assert.Equal(66, result.Pages);
        Assert.Equal(65, stored.Count);
        Assert.True(saved!.Completed);
        Assert.Equal(0, result.Failed);
    }

    [Fact]
    public async Task QuestionFreshnessIgnoresAnIncompleteOlderCursorAndStartsWithTheNewestPage()
    {
        var client = new Client();
        client.Pages.Enqueue(new([Message(Group, "new-correction", End.AddMinutes(-1)),
            Message(Group, "older-boundary", Start.AddSeconds(-1))], "oldest"));
        var stored = new List<SourceMessageEnvelope>();
        var result = await new ConversationHistoryBackfill(client, _ => new("old-resume", false, "paused"),
            (_, _) => { }, batch => stored.AddRange(batch), readOptions: new(Start, End, StartFromNewest: true))
            .RunAsync([Group], Start, End, CancellationToken.None);

        Assert.Null(Assert.Single(client.Cursors));
        Assert.Equal(MessageIdentity.CreateStableNative(Group.Identity.ScopeKey, "new-correction").MessageId,
            Assert.Single(stored).Message.MessageId);
        Assert.Equal(0, result.Failed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InclusiveStartSpanningPagesIsFullyReadUntilStrictlyOlderMessageAppears(bool privateConversation)
    {
        var conversation = privateConversation ? Private : Group;
        var client = new Client();
        var expected = new List<SourceMessageEnvelope>();
        for (var page = 0; page < 3; page++)
        {
            var atStart = Enumerable.Range(0, 50)
                .Select(index => Message(conversation, $"start-{page}-{index}", Start)).ToArray();
            expected.AddRange(atStart);
            client.Pages.Enqueue(new(atStart, $"start-page-{page}"));
        }
        var finalAtStart = new[] { Message(conversation, "start-final-1", Start),
            Message(conversation, "start-final-2", Start) };
        expected.AddRange(finalAtStart);
        client.Pages.Enqueue(new([.. finalAtStart, Message(conversation, "before-start", Start.AddSeconds(-1))], "strictly-older"));
        client.Pages.Enqueue(new([Message(conversation, "must-not-read", Start.AddSeconds(-2))], "not-consumed"));
        var stored = new List<SourceMessageEnvelope>();
        var checkpoints = new List<ConversationBackfillCheckpoint>();

        var result = await new ConversationHistoryBackfill(client, _ => null,
            (_, checkpoint) => checkpoints.Add(checkpoint), batch => stored.AddRange(batch))
            .RunAsync([conversation], Start, End, CancellationToken.None);

        Assert.Equal(4, result.Pages);
        Assert.Equal(152, result.Stored);
        Assert.Equal(0, result.Failed);
        Assert.False(result.Paused);
        Assert.Equal(expected.Select(item => item.Message.MessageId), stored.Select(item => item.Message.MessageId));
        Assert.All(stored, item => Assert.Equal(Start, item.Message.ServerTimestampUtc));
        Assert.Equal(new string?[] { null, "start-page-0", "start-page-1", "start-page-2" }, client.Cursors);
        Assert.Equal(4, checkpoints.Count);
        Assert.All(checkpoints.Take(3), checkpoint => Assert.False(checkpoint.Completed));
        Assert.True(checkpoints[^1].Completed);
        Assert.Equal("strictly-older", checkpoints[^1].OlderCursor);
        Assert.Single(client.Pages);
    }

    [Fact]
    public async Task StalledCursorDisclosesIncompleteAndDoesNotClaimCompleted()
    {
        var client = new Client();
        client.Pages.Enqueue(new([Message(Private, "1", Start.AddHours(1))], "same"));
        client.Pages.Enqueue(new([Message(Private, "1", Start.AddHours(1))], "same"));
        ConversationBackfillCheckpoint? saved = null;
        var result = await new ConversationHistoryBackfill(client, _ => null, (_, checkpoint) => saved = checkpoint, _ => { })
            .RunAsync([Private], Start, End, CancellationToken.None);
        Assert.Equal(1, result.Failed);
        Assert.False(saved!.Completed);
        Assert.Contains("游标", saved.Status);
    }

    [Fact]
    public async Task ChangingCursorsWithThreeFullyOverlappingPagesPreservesPagesAndContinuesOtherConversations()
    {
        var client = new Client();
        var repeated = new[] { Message(Private, "one", Start.AddHours(2)), Message(Private, "two", Start.AddHours(1)) };
        foreach (var cursor in new[] { "cursor-a", "cursor-b", "cursor-c", "cursor-d" })
            client.Pages.Enqueue(new(repeated, cursor));
        client.Pages.Enqueue(new([Message(Group, "group", Start), Message(Group, "older", Start.AddSeconds(-1))], "group-end"));
        var stored = new List<SourceMessageEnvelope>();
        var checkpoints = new Dictionary<string, ConversationBackfillCheckpoint>();
        var updates = new List<ConversationBackfillProgress>();

        var result = await new ConversationHistoryBackfill(client, _ => null,
            (key, checkpoint) => checkpoints[key] = checkpoint, batch => stored.AddRange(batch), updates.Add)
            .RunAsync([Private, Group], Start, End, default);

        Assert.Equal(5, result.Pages);
        Assert.Equal(9, result.Stored);
        Assert.Equal(1, result.Failed);
        Assert.False(result.Paused);
        Assert.Equal(8, stored.Count(item => item.Message.Conversation == Private.Identity));
        Assert.Single(stored, item => item.Message.Conversation == Group.Identity);
        Assert.False(checkpoints[Private.Identity.ScopeKey].Completed);
        Assert.Equal("cursor-d", checkpoints[Private.Identity.ScopeKey].OlderCursor);
        Assert.Contains("连续 3 批", checkpoints[Private.Identity.ScopeKey].Status, StringComparison.Ordinal);
        Assert.True(checkpoints[Group.Identity.ScopeKey].Completed);
        Assert.DoesNotContain(updates, item => item.ScopeKey == Private.Identity.ScopeKey && item.RequestFinished);
        Assert.Contains(updates, item => item.ScopeKey == Private.Identity.ScopeKey && item.ErrorCode == HistoryFailureCode.CursorRepeated);
        Assert.Equal(Group.Identity, client.Requested[^1].Identity);
        Assert.Equal(new string?[] { null, "cursor-a", "cursor-b", "cursor-c", null }, client.Cursors);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OneOrTwoFullyOverlappingPagesCanBeFollowedByNewIdentitiesAndResetTheStallCount(int overlappingPages)
    {
        var client = new Client();
        var first = Message(Private, "first", Start.AddHours(1));
        var later = Message(Private, "new-identity", Start.AddHours(1));
        client.Pages.Enqueue(new([first], "initial"));
        for (var index = 0; index < overlappingPages; index++)
            client.Pages.Enqueue(new([first], "overlap-before-" + index));
        client.Pages.Enqueue(new([first, later], "new-identity-cursor"));
        for (var index = 0; index < 2; index++)
            client.Pages.Enqueue(new([first, later], "overlap-after-" + index));
        client.Pages.Enqueue(new([Message(Private, "older", Start.AddSeconds(-1))], "finished"));
        var stored = new List<SourceMessageEnvelope>();
        var updates = new List<ConversationBackfillProgress>();
        ConversationBackfillCheckpoint? saved = null;

        var result = await new ConversationHistoryBackfill(client, _ => null,
            (_, checkpoint) => saved = checkpoint, batch => stored.AddRange(batch), updates.Add)
            .RunAsync([Private], Start, End, default);

        Assert.Equal(overlappingPages + 5, result.Pages);
        Assert.Equal(overlappingPages + 7, result.Stored);
        Assert.Equal(0, result.Failed);
        Assert.True(saved!.Completed);
        Assert.Equal(3, stored.Count(item => item.Message.MessageId == later.Message.MessageId));
        Assert.DoesNotContain(updates, item => item.ErrorCode == HistoryFailureCode.CursorRepeated);
        Assert.Empty(client.Pages);
    }

    [Fact]
    public async Task NewMessageIdentitiesAtTheSameSecondAdvanceEvenWhenTheirContentsConflictWithTheArchive()
    {
        var client = new Client();
        for (var index = 0; index < 5; index++)
            client.Pages.Enqueue(new([Message(Group, "unique-" + index, Start)], "cursor-" + index));
        client.Pages.Enqueue(new([Message(Group, "strictly-older", Start.AddSeconds(-1))], "finished"));
        var persisted = new List<SourceMessageEnvelope>();
        var updates = new List<ConversationBackfillProgress>();
        ConversationBackfillCheckpoint? saved = null;

        var result = await new ConversationHistoryBackfill(client, _ => null,
            (_, checkpoint) => saved = checkpoint, _ => throw new InvalidOperationException("Use the conflict-preserving report path."),
            updates.Add, storeWithReport: batch =>
            {
                persisted.AddRange(batch);
                return new(0, batch.Count);
            }).RunAsync([Group], Start, End, default);

        Assert.Equal(6, result.Pages);
        Assert.Equal(5, result.Conflicts);
        Assert.Equal(0, result.Stored);
        Assert.Equal(0, result.Failed);
        Assert.Equal(5, persisted.Select(item => item.Message.MessageId).Distinct(StringComparer.Ordinal).Count());
        Assert.All(persisted, item => Assert.Equal(Start, item.Message.ServerTimestampUtc));
        Assert.True(saved!.Completed);
        Assert.Single(updates, item => item.RequestFinished);
        Assert.DoesNotContain(updates, item => item.ErrorCode == HistoryFailureCode.CursorRepeated);
    }

    [Fact]
    public async Task CrossAccountOrConversationPageCannotBePersisted()
    {
        var otherAccount = new ConversationDescriptor(new ConversationRef("66666", ConversationKind.Private, "10001"), "其他账号");
        var client = new Client();
        client.Pages.Enqueue(new([Message(otherAccount, "crossed", Start)], null));
        var storeCalls = 0;
        var result = await new ConversationHistoryBackfill(client, _ => null, (_, _) => { }, _ => storeCalls++)
            .RunAsync([Private], Start, End, CancellationToken.None);
        Assert.Equal(0, storeCalls);
        Assert.Equal(1, result.Failed);
    }

    [Fact]
    public async Task StorageFailureStopsImmediatelyAndDoesNotAdvanceCheckpointOrConsumeMorePages()
    {
        var client = new Client();
        client.Pages.Enqueue(new([Message(Private, "1", Start.AddHours(1))], "uncommitted"));
        client.Pages.Enqueue(new([], null));
        var checkpoints = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ConversationHistoryBackfill(client,
            _ => null, (_, _) => checkpoints++, _ => throw new IOException("private storage details"))
            .RunAsync([Private, Group], Start, End, CancellationToken.None));
        Assert.Equal(0, checkpoints);
        Assert.Single(client.Requested);
    }

    [Fact]
    public async Task SourceFailureForOneConversationDoesNotPreventOtherConversationBackfill()
    {
        var client = new Client { FailFirst = true };
        client.Pages.Enqueue(new([Message(Group, "1", Start), Message(Group, "before", Start.AddSeconds(-1))], null));
        var stored = new List<SourceMessageEnvelope>();
        var result = await new ConversationHistoryBackfill(client, _ => null, (_, _) => { }, batch => stored.AddRange(batch))
            .RunAsync([Private, Group], Start, End, CancellationToken.None);
        Assert.Equal(1, result.Failed);
        Assert.Equal(Group.Identity, Assert.Single(stored).Message.Conversation);
    }

    [Fact]
    public async Task CancellationAfterPageStoredKeepsLastCommittedCursorAndNeverClaimsCompleted()
    {
        using var cancel = new CancellationTokenSource();
        var client = new Client();
        client.Pages.Enqueue(new([Message(Private, "1", Start.AddHours(1))], "committed"));
        ConversationBackfillCheckpoint? saved = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ConversationHistoryBackfill(client,
            _ => null, (_, checkpoint) => { saved = checkpoint; cancel.Cancel(); }, _ => { })
            .RunAsync([Private], Start, End, cancel.Token));
        Assert.Equal("committed", saved!.OlderCursor);
        Assert.False(saved.Completed);
        Assert.Single(client.Requested);
    }

    [Fact]
    public async Task FinishedReceiptSignalOnlyFollowsCommittedTerminalCheckpointEvenForEmptyConversation()
    {
        var client = new Client();
        client.Pages.Enqueue(new([], null));
        var committed = false;
        var finished = new List<ConversationBackfillProgress>();
        await new ConversationHistoryBackfill(client, _ => null,
            (_, checkpoint) => committed = checkpoint.Completed, _ => { }, update =>
            {
                if (!update.RequestFinished) return;
                Assert.True(committed);
                finished.Add(update);
            }).RunAsync([Private], Start, End, CancellationToken.None);
        Assert.Equal(Private.Identity.ScopeKey, Assert.Single(finished).ScopeKey);
    }

    [Fact]
    public async Task StalledCursorNeverEmitsFinishedReceiptSignal()
    {
        var client = new Client();
        client.Pages.Enqueue(new([Message(Private, "1", Start.AddHours(1))], "same"));
        client.Pages.Enqueue(new([Message(Private, "1", Start.AddHours(1))], "same"));
        var progress = new List<ConversationBackfillProgress>();
        var result = await new ConversationHistoryBackfill(client, _ => null, (_, _) => { }, _ => { }, progress.Add)
            .RunAsync([Private], Start, End, CancellationToken.None);
        Assert.Equal(1, result.Failed);
        Assert.DoesNotContain(progress, item => item.RequestFinished);
    }

    [Fact]
    public async Task FailedTerminalCheckpointCannotEmitFinishedReceiptSignal()
    {
        var client = new Client();
        client.Pages.Enqueue(new([], null));
        var progress = new List<ConversationBackfillProgress>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ConversationHistoryBackfill(client,
            _ => null, (_, _) => throw new IOException("synthetic checkpoint failure"), _ => { }, progress.Add)
            .RunAsync([Private], Start, End, CancellationToken.None));
        Assert.DoesNotContain(progress, item => item.RequestFinished);
    }

    [Fact]
    public async Task ExpiredSavedSourceCursorRestartsNewestOnlyOnceWithoutEarlyFinishedSignal()
    {
        var client = new Client { FailFirst = true };
        client.Pages.Enqueue(new([Message(Private, "rechecked", Start.AddHours(1))], "fresh"));
        client.Pages.Enqueue(new([], null));
        var updates = new List<ConversationBackfillProgress>();
        var stored = new List<SourceMessageEnvelope>();
        var result = await new ConversationHistoryBackfill(client, _ => new("expired", false, "paused"),
            (_, _) => { }, batch => stored.AddRange(batch), updates.Add)
            .RunAsync([Private], Start, End, CancellationToken.None);
        Assert.Equal(new string?[] { "expired", null, "fresh" }, client.Cursors);
        Assert.Equal(0, result.Failed);
        Assert.Single(stored);
        Assert.Single(updates, update => update.RequestFinished);
        Assert.Contains(updates, update => update.Status.Contains("旧续传游标", StringComparison.Ordinal) && !update.RequestFinished);
    }

    [Fact]
    public async Task UnavailableSnowLumaSavedAnchorRestartsNewestAndKeepsTheNewMessages()
    {
        var client = new Client { MissingSavedAnchor = true };
        client.Pages.Enqueue(new([Message(Group, "later-notice", Start.AddHours(1))], "fresh"));
        client.Pages.Enqueue(new([], null));
        var stored = new List<SourceMessageEnvelope>();
        var updates = new List<ConversationBackfillProgress>();
        var result = await new ConversationHistoryBackfill(client, _ => new("expired", false, "paused"),
            (_, _) => { }, batch => stored.AddRange(batch), updates.Add)
            .RunAsync([Group], Start, End, CancellationToken.None);

        Assert.Equal(new string?[] { "expired", null, "fresh" }, client.Cursors);
        Assert.Equal(0, result.Failed);
        Assert.Equal(MessageIdentity.CreateStableNative(Group.Identity.ScopeKey, "later-notice").MessageId,
            Assert.Single(stored).Message.MessageId);
        Assert.Single(updates, update => update.RequestFinished);
        Assert.Contains(updates, update => update.ErrorCode == HistoryFailureCode.SourceNoHistoryAnchor && !update.RequestFinished);
    }

    [Fact]
    public async Task MissingSnowLumaAnchorAlsoOnNewestStopsAfterOneRecoveryWithoutClaimingCompletion()
    {
        var client = new Client { MissingEveryAnchor = true };
        var updates = new List<ConversationBackfillProgress>();
        ConversationBackfillCheckpoint? saved = null;
        var result = await new ConversationHistoryBackfill(client, _ => new("expired", false, "paused"),
            (_, checkpoint) => saved = checkpoint, _ => { }, updates.Add)
            .RunAsync([Group], Start, End, CancellationToken.None);

        Assert.Equal(new string?[] { "expired", null }, client.Cursors);
        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.Pages);
        Assert.Null(saved!.OlderCursor);
        Assert.False(saved.Completed);
        Assert.DoesNotContain(updates, update => update.RequestFinished);
        Assert.Equal(HistoryFailureCode.SourceNoHistoryAnchor, updates[^1].ErrorCode);
    }

    [Fact]
    public async Task LaterStartupEndReadsNewMessagesFromNewestAndResumesTheUnchangedOldWindow()
    {
        var key = Private.Identity.ScopeKey;
        var oldEnd = Start.AddDays(1);
        var scope = new QueryScope([key], Start, End);
        var timeline = new ArchiveCoverageTimeline(Private.Identity.AccountId, Start, End, 4,
            [new(key, Private.DisplayName)], [], []);
        var windows = StartupHistoryReusePolicy.PlanStartup(scope, timeline, [new(key, Start, oldEnd)]);
        var checkpoints = new Dictionary<(DateTimeOffset Start, DateTimeOffset End), ConversationBackfillCheckpoint>
            { [(Start, oldEnd)] = new("old-saved", false, "paused") };
        var client = new Client();
        client.Pages.Enqueue(new([Message(Private, "new-tail", oldEnd.AddHours(1))], "tail-next"));
        client.Pages.Enqueue(new([], null));
        client.Pages.Enqueue(new([Message(Private, "old-history", Start.AddHours(1))], "old-next"));
        client.Pages.Enqueue(new([], null));
        var stored = new List<SourceMessageEnvelope>();
        foreach (var window in windows)
        {
            var exact = (window.StartUtc, window.EndUtc);
            var run = await new ConversationHistoryBackfill(client, _ => checkpoints.GetValueOrDefault(exact),
                (_, checkpoint) => checkpoints[exact] = checkpoint, batch => stored.AddRange(batch))
                .RunAsync([Private], window.StartUtc, window.EndUtc, default);
            Assert.Equal(0, run.Failed);
        }

        Assert.Equal(new string?[] { null, "tail-next", "old-saved", "old-next" }, client.Cursors);
        Assert.Equal(new[] { oldEnd.AddHours(1), Start.AddHours(1) }, stored.Select(item => item.Message.ServerTimestampUtc));
        Assert.True(checkpoints[(Start, oldEnd)].Completed);
        Assert.True(checkpoints[(oldEnd, End)].Completed);
        Assert.False(checkpoints.ContainsKey((Start, End)));
        Assert.Empty(client.Pages);
    }

    [Fact]
    public async Task UnavailableSourceAfterSavedCursorResetIsStillFailedAndNeverFinished()
    {
        var client = new Client { AlwaysUnavailable = true };
        var updates = new List<ConversationBackfillProgress>();
        var result = await new ConversationHistoryBackfill(client, _ => new("expired", false, "paused"),
            (_, _) => { }, _ => { }, updates.Add).RunAsync([Private], Start, End, CancellationToken.None);
        Assert.Equal(new string?[] { "expired", null }, client.Cursors);
        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.Pages);
        Assert.DoesNotContain(updates, update => update.RequestFinished);
        Assert.Equal(HistoryFailureCode.SourceUnavailable, updates[^1].ErrorCode);
    }

    [Fact]
    public async Task SavedCursorStorageFailureCannotTriggerSourceResetOrConsumeAnotherPage()
    {
        var client = new Client();
        client.Pages.Enqueue(new([Message(Private, "valid", Start.AddHours(1))], "fresh"));
        var saves = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ConversationHistoryBackfill(client,
            _ => new("saved", false, "paused"), (_, _) => saves++, _ => throw new IOException("synthetic failure"))
            .RunAsync([Private], Start, End, CancellationToken.None));
        Assert.Equal(new[] { "saved" }, client.Cursors);
        Assert.Equal(0, saves);
    }

    [Fact]
    public void NormalHistoryBatchUsesOneTransactionAndConflictFallsBackWithoutDoubleCounting()
    {
        var messages = Enumerable.Range(0, 50).Select(index => Message(Private, index.ToString(), Start.AddMinutes(index))).ToArray();
        var calls = 0;
        var committed = 0;
        var normal = HistoryPageWriter.Store(messages, (batch, context) =>
            { Assert.Null(context); calls++; return new(batch.Count, 0, batch.Count, 0); },
            _ => throw new InvalidOperationException(), report => committed += report.NewMessages, default);
        Assert.Equal(new HistoryPageStoreResult(50, 0), normal);
        Assert.Equal(1, calls);
        Assert.Equal(50, committed);
        calls = committed = 0;
        var conflicts = 0;
        EncryptedMessageArchive.HistoryPageMergeContext? retries = null;
        var recovered = HistoryPageWriter.Store(messages, (batch, context) =>
        {
            calls++;
            if (batch.Count > 1) Assert.Null(context);
            else
            {
                Assert.NotNull(context);
                retries ??= context;
                Assert.Same(retries, context);
            }
            if (batch.Count > 1 || ReferenceEquals(batch[0], messages[12])) throw new MessageIdentityConflictException("synthetic conflict");
            return new(1, 0, 1, 0);
        }, _ => conflicts++, report => committed += report.NewMessages, default);
        Assert.Equal(new HistoryPageStoreResult(49, 1), recovered);
        Assert.Equal(51, calls);
        Assert.Equal(49, committed);
        Assert.Equal(1, conflicts);
    }

    [Fact]
    public void StorageFailureDoesNotFallBackAndConsumeMoreWrites()
    {
        var calls = 0;
        Assert.Throws<IOException>(() => HistoryPageWriter.Store([Message(Private, "one", Start)], (_, _) =>
        { calls++; throw new IOException("synthetic"); }, _ => throw new InvalidOperationException(), _ => { }, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SavedCursorThatReturnsSuccessfullyButDoesNotAdvanceRestartsAtMostOnce()
    {
        var client = new Client();
        client.Pages.Enqueue(new([Message(Private, "same", Start.AddHours(1))], "saved"));
        client.Pages.Enqueue(new([Message(Private, "same", Start.AddHours(1))], "newest"));
        client.Pages.Enqueue(new([Message(Private, "same", Start.AddHours(1))], "newest"));
        ConversationBackfillCheckpoint? last = null;
        var progress = new List<ConversationBackfillProgress>();
        var result = await new ConversationHistoryBackfill(client, _ => new("saved", false, "paused"),
            (_, checkpoint) => last = checkpoint, _ => { }, progress.Add).RunAsync([Private], Start, End, default);
        Assert.Equal(new string?[] { "saved", null, "newest" }, client.Cursors);
        Assert.Equal(1, result.Failed);
        Assert.Null(last!.OlderCursor);
        Assert.False(last.Completed);
        Assert.Equal(HistoryFailureCode.CursorRepeated, progress[^1].ErrorCode);
        Assert.DoesNotContain(progress, item => item.RequestFinished);
    }

    [Fact]
    public async Task RestartFromNewestClearsTheOldAnchorIdentityBaselineBeforeTheNewTraversal()
    {
        var client = new Client();
        var alreadyRead = Enumerable.Range(0, 3)
            .Select(index => Message(Private, "anchor-identity-" + index, Start.AddHours(1))).ToArray();
        // The saved anchor yields a valid page, but cannot continue. Its
        // identities belong to the abandoned traversal, not the new baseline.
        client.Pages.Enqueue(new(alreadyRead, "saved"));
        for (var index = 0; index < alreadyRead.Length; index++)
            client.Pages.Enqueue(new([alreadyRead[index]], "fresh-" + index));
        client.Pages.Enqueue(new([Message(Private, "past-start", Start.AddSeconds(-1))], "finished"));
        var stored = new List<SourceMessageEnvelope>();
        var updates = new List<ConversationBackfillProgress>();
        ConversationBackfillCheckpoint? saved = null;

        var result = await new ConversationHistoryBackfill(client,
            _ => new("saved", false, "paused"), (_, checkpoint) => saved = checkpoint,
            batch => stored.AddRange(batch), updates.Add).RunAsync([Private], Start, End, default);

        Assert.Equal(new string?[] { "saved", null, "fresh-0", "fresh-1", "fresh-2" }, client.Cursors);
        Assert.Equal(5, result.Pages);
        Assert.Equal(6, result.Stored);
        Assert.Equal(0, result.Failed);
        Assert.Equal(6, stored.Count);
        Assert.True(saved!.Completed);
        Assert.Single(updates, update => update.Status.Contains("旧续传游标", StringComparison.Ordinal));
        Assert.Single(updates, update => update.RequestFinished);
        Assert.DoesNotContain(updates, update => update.Status.Contains("连续 3 批", StringComparison.Ordinal));
        Assert.Empty(client.Pages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheSourceEarliestAnchorEchoFinishesARepeatedCursorWithoutClaimingCompleteHistory(bool sourceEarliest)
    {
        var client = new Client();
        var oldest = Message(Private, "oldest", Start.AddHours(1));
        client.Pages.Enqueue(new([Message(Private, "newest", Start.AddHours(2)), oldest], "oldest"));
        client.Pages.Enqueue(new([oldest], "oldest") { SourceEarliestReached = sourceEarliest });
        var updates = new List<ConversationBackfillProgress>();
        ConversationBackfillCheckpoint? saved = null;

        var result = await new ConversationHistoryBackfill(client, _ => null, (_, checkpoint) => saved = checkpoint,
            _ => { }, updates.Add).RunAsync([Private], Start, End, default);

        Assert.Equal(new string?[] { null, "oldest" }, client.Cursors);
        Assert.Equal(2, result.Pages);
        if (sourceEarliest)
        {
            Assert.Equal(0, result.Failed);
            Assert.True(saved!.Completed);
            Assert.Contains("来源已无更早记录", saved.Status, StringComparison.Ordinal);
            Assert.Contains("不代表 QQ 历史完整", saved.Status, StringComparison.Ordinal);
            Assert.Single(updates, update => update.RequestFinished);
            Assert.DoesNotContain(updates, update => update.ErrorCode == HistoryFailureCode.CursorRepeated);
        }
        else
        {
            Assert.Equal(1, result.Failed);
            Assert.False(saved!.Completed);
            Assert.DoesNotContain(updates, update => update.RequestFinished);
            Assert.Equal(HistoryFailureCode.CursorRepeated, updates[^1].ErrorCode);
        }
    }

    [Fact]
    public async Task RepeatedRunRechecksAlreadyCompletedWindowsOnlyAfterUnfinishedOnes()
    {
        var client = new Client();
        client.Pages.Enqueue(new([], null));
        client.Pages.Enqueue(new([], null));
        var checkpoints = new Dictionary<string, ConversationBackfillCheckpoint>
            { [Private.Identity.ScopeKey] = new("done", true, "已完成") };

        await new ConversationHistoryBackfill(client, key => checkpoints.GetValueOrDefault(key), (_, _) => { }, _ => { })
            .RunAsync([Private, Group], Start, End, default);

        Assert.Equal(new[] { Group.Identity, Private.Identity }, client.Requested.Select(item => item.Identity));
    }

    [Fact]
    public async Task SavedAnchorThatIsTheSourcesEarliestRecordFinishesWithoutRestartingFromNewest()
    {
        var client = new Client();
        client.Pages.Enqueue(new([Message(Private, "boundary", Start.AddHours(1))], "saved") { SourceEarliestReached = true });
        var updates = new List<ConversationBackfillProgress>();
        ConversationBackfillCheckpoint? saved = null;

        var result = await new ConversationHistoryBackfill(client, _ => new("saved", false, "paused"),
            (_, checkpoint) => saved = checkpoint, _ => { }, updates.Add).RunAsync([Private], Start, End, default);

        Assert.Equal(new string?[] { "saved" }, client.Cursors);
        Assert.Equal(0, result.Failed);
        Assert.True(saved!.Completed);
        Assert.Single(updates, update => update.RequestFinished);
        Assert.DoesNotContain(updates, update => update.Status.Contains("旧续传游标", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WindowEntirelyOlderThanTheSourcesEarliestRecordFinishesWithNothingStored()
    {
        var client = new Client();
        var earliest = Message(Group, "earliest", End.AddHours(1));
        client.Pages.Enqueue(new([Message(Group, "latest", End.AddHours(2)), earliest], "earliest"));
        client.Pages.Enqueue(new([earliest], "earliest") { SourceEarliestReached = true });
        var stored = new List<SourceMessageEnvelope>();
        ConversationBackfillCheckpoint? saved = null;

        var result = await new ConversationHistoryBackfill(client, _ => null, (_, checkpoint) => saved = checkpoint,
            batch => stored.AddRange(batch)).RunAsync([Group], Start, End, default);

        Assert.Empty(stored);
        Assert.Equal(0, result.Failed);
        Assert.True(saved!.Completed);
    }

    private static SourceMessageEnvelope Message(ConversationDescriptor conversation, string native, DateTimeOffset timestamp)
    {
        var identity = MessageIdentity.CreateStableNative(conversation.Identity.ScopeKey, native);
        var message = new CanonicalMessage(identity, conversation.Identity.ScopeKey, conversation.DisplayName, "30001", "同学",
            timestamp, timestamp, timestamp, [new MessageElement(0, MessageElementKind.Text, "课程通知")], conversation.Identity);
        return new(message, new MessageObservation("observation_" + native, identity.MessageId, MessageSourceType.NapCatBackfill,
            "batch_test", native, new string('a', 64), "onebot_v11", "test_v1",
            new SourceTimestampMetadata(timestamp.ToUnixTimeSeconds().ToString(), SourceTimestampKind.UnixSeconds,
                SourceTimeZoneStatus.Absent, null, 0), [], timestamp));
    }

    private sealed class Client : IReadOnlyOneBotClient
    {
        public Queue<OneBotHistoryPage> Pages { get; } = new();
        public List<string?> Cursors { get; } = [];
        public List<ConversationDescriptor> Requested { get; } = [];
        public bool FailFirst { get; init; }
        public bool AlwaysUnavailable { get; init; }
        public bool ThrowTimeout { get; init; }
        public bool MissingSavedAnchor { get; init; }
        public bool MissingEveryAnchor { get; init; }
        public Func<string, bool>? Accepts { get; init; }
        public bool AcceptsHistoryCursor(string cursor) => Accepts?.Invoke(cursor) ?? true;
        public Task<OneBotHistoryPage> GetConversationHistoryPageAsync(ConversationDescriptor conversation,
            string? olderCursor = null, int count = 50, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requested.Add(conversation);
            Cursors.Add(olderCursor);
            if (MissingEveryAnchor || MissingSavedAnchor && olderCursor == "expired")
                throw new OneBotGatewayException("synthetic missing anchor", OneBotGatewayFailure.HistoryAnchorUnavailable);
            if (ThrowTimeout) throw new OneBotGatewayException("synthetic timeout", OneBotGatewayFailure.Timeout);
            if (AlwaysUnavailable || FailFirst && Requested.Count == 1) throw new OneBotGatewayException("source unavailable");
            return Task.FromResult(Pages.Dequeue());
        }
        public Queue<OneBotLoginInfo> Logins { get; } = new();
        public Task<OneBotLoginInfo> GetLoginInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Logins.Dequeue());
        public Task<IReadOnlyList<OneBotGroup>> GetGroupsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OneBotHistoryPage> GetGroupHistoryPageAsync(string groupId, string groupName, string? olderCursor = null,
            int count = 50, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OneBotHistoryRead> ReadGroupHistoryAsync(string groupId, string groupName, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OneBotForwardNode>> GetForwardMessagesAsync(string forwardId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OneBotGroupFiles> GetGroupRootFilesAsync(string groupId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Uri> GetGroupFileUrlAsync(string groupId, string fileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async IAsyncEnumerable<SourceMessageEnvelope> ReadGroupEventsAsync(IReadOnlyDictionary<string, string> selectedGroups,
            [EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
    }
}
