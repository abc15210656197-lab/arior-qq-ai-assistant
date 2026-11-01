using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class ConversationInboxViewModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public void AllGroupsAndFriendsIncludingZeroMessageContactsAreVisibleAndFilterable()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        Assert.True(vm.IsAiMode);
        Assert.Equal(6, vm.FilteredConversations.Count());
        vm.ConversationFilter = "好友";
        Assert.Equal(3, vm.FilteredConversations.Count());
        vm.ConversationSearch = "室友";
        Assert.Single(vm.FilteredConversations);
        vm.ConversationSearch = "10002";
        Assert.Single(vm.FilteredConversations);
        Assert.All(vm.Groups, item => Assert.Equal(0, item.ArchivedMessages));
        Assert.Equal(0, session.ConnectCalls);
    }

    [Fact]
    public void SelectAllSupportsMoreThanThreeAndFiltersOnlyAffectVisibleSelection()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        vm.SelectAllConversationsCommand.Execute(null);
        Assert.Equal(6, vm.SelectedCount);
        vm.ConversationFilter = "好友";
        vm.ClearConversationSelectionCommand.Execute(null);
        Assert.Equal(3, vm.SelectedCount);
        Assert.All(vm.Groups.Where(item => item.Kind == ConversationKind.Private), item => Assert.False(item.IsSelected));
        Assert.Equal(0, session.StopCalls);
    }

    [Fact]
    public void CatalogRefreshUpdatesInPlaceWithoutClearingSelectionOrActiveAiGeneration()
    {
        var session = new InboxSession();
        using var vm = Create(session, autoAuthorize: true);
        var selected = vm.Groups[0];
        selected.IsSelected = true;
        var generation = session.ScopeManager.GetCurrent()!.Generation;
        var updated = session.Catalog.Select((item, index) => index == 0 ? item with { DisplayName = "改名后的课程群", UnreadMessages = 12 } : item).ToArray();
        session.EmitCatalog(updated);
        Assert.Same(selected, vm.Groups[0]);
        Assert.True(selected.IsSelected);
        Assert.Equal("改名后的课程群", selected.DisplayName);
        Assert.Equal(12, selected.UnreadMessages);
        Assert.Equal(generation, session.ScopeManager.GetCurrent()!.Generation);
        Assert.Equal(0, session.StopCalls);
    }

    [Fact]
    public void RepeatedCountSnapshotsKeepOneStableFilteredItemsSource()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        var itemsSource = vm.FilteredConversations;
        var selected = vm.Groups[0];
        selected.IsSelected = true;
        var filteredNotifications = 0;
        var unrelatedNotifications = 0;
        vm.PropertyChanged += (_, args) =>
        { if (args.PropertyName == nameof(vm.FilteredConversations)) filteredNotifications++; };
        vm.Groups[1].PropertyChanged += (_, _) => unrelatedNotifications++;

        for (var iteration = 1; iteration <= 100; iteration++)
            session.EmitCatalog(session.Catalog.Select((item, index) => index == 0
                ? item with { ArchivedMessages = iteration } : item).ToArray());

        Assert.Same(itemsSource, vm.FilteredConversations);
        Assert.Same(selected, vm.FilteredConversations[0]);
        Assert.True(selected.IsSelected);
        Assert.Equal(0, filteredNotifications);
        Assert.Equal(0, unrelatedNotifications);
        Assert.Equal(100, selected.ArchivedMessages);
    }

    [Fact]
    public void RenameWithoutMembershipChangeKeepsFilteredItemsSourceButUpdatesDisplayedName()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        var itemsSource = vm.FilteredConversations;

        session.EmitCatalog(session.Catalog.Select((item, index) => index == 0
            ? item with { DisplayName = "改名后的课程群" } : item).ToArray());

        Assert.Same(itemsSource, vm.FilteredConversations);
        Assert.Equal("改名后的课程群", itemsSource[0].DisplayName);
    }

    [Fact]
    public void UpdatedRemarkCanEnterAndLeaveCurrentSearchWithoutReplacingExistingOptions()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        vm.ConversationSearch = "室友";
        var original = Assert.Single(vm.FilteredConversations);
        var changed = session.Catalog.Select((item, index) => index == 4
            ? item with { Conversation = new ConversationDescriptor(item.Conversation!.Identity, item.DisplayName, "室友二号") }
            : item).ToArray();

        session.EmitCatalog(changed);

        Assert.Equal(2, vm.FilteredConversations.Count);
        Assert.Same(original, vm.FilteredConversations[0]);
        Assert.Same(vm.Groups[4], vm.FilteredConversations[1]);
        session.EmitCatalog(session.Catalog);
        Assert.Same(original, Assert.Single(vm.FilteredConversations));
    }

    [Fact]
    public void DirectoryAddsAndRemovalsRefreshFilteredMembershipAndRetainSelectedObjects()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        vm.ConversationFilter = "好友";
        var selected = vm.Groups[3];
        selected.IsSelected = true;
        var descriptor = new ConversationDescriptor(new("55555", ConversationKind.Private, "10099"), "新增好友");
        var added = new DesktopGroup(descriptor.Identity.ScopeKey, descriptor.DisplayName, descriptor);

        session.EmitCatalog(session.Catalog.Skip(1).Append(added).ToArray());

        Assert.Equal(4, vm.FilteredConversations.Count);
        Assert.Contains(vm.FilteredConversations, item => item.GroupId == added.GroupId);
        Assert.Same(selected, vm.FilteredConversations[0]);
        Assert.True(selected.IsSelected);
        Assert.DoesNotContain(vm.Groups, item => item.GroupId == session.Catalog[0].GroupId);
    }

    [Fact]
    public void RemovingSelectedContactRevokesOldScopeButDoesNotStopGlobalInbox()
    {
        var session = new InboxSession();
        using var vm = Create(session, autoAuthorize: true);
        vm.Groups[0].IsSelected = true;
        var generation = session.ScopeManager.GetCurrent()!.Generation;
        session.EmitCatalog(session.Catalog.Skip(1).ToArray());
        Assert.Null(session.ScopeManager.GetCurrent());
        Assert.Throws<NoActiveScopeException>(() => session.ScopeManager.GetActive(generation));
        Assert.Equal(0, session.StopCalls);
    }

    [Fact]
    public void QuerySelectionTimeAndContextChangesNeverStopAllConversationReceipt()
    {
        var session = new InboxSession();
        using var vm = Create(session, autoAuthorize: true);
        vm.Groups[0].IsSelected = true;
        vm.TimeRange.SetRange(Start.AddHours(1), Start.AddDays(1));
        vm.Groups[4].IsSelected = true;
        vm.AllowContext = true;
        Assert.Equal(0, session.StopCalls);
        vm.StopCollectionCommand.Execute(null);
        Assert.Equal(1, session.StopCalls);
    }

    [Fact]
    public async Task InboxLoadsNewestFirstAndAppendsOlderPagesWithoutDuplicatesOrAiUploads()
    {
        var session = new InboxSession();
        var key = session.Catalog[3].GroupId;
        var identity = session.Catalog[3].Conversation!.Identity;
        var older = Message(identity, "old", Start);
        var newer = Message(identity, "new", Start.AddHours(1));
        session.Page = (_, cursor, _) => Task.FromResult(cursor is null
            ? new DesktopInboxPage([newer], "next") : new DesktopInboxPage([older, newer], null));
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[3];
        await vm.InboxRefreshTask;
        Assert.Single(vm.InboxMessages);
        vm.LoadOlderInboxCommand.Execute(null);
        Assert.Equal(new[] { newer.MessageId, older.MessageId }, vm.InboxMessages.Select(item => item.MessageId));
        Assert.Equal(new[] { (key, (string?)null), (key, "next") }, session.PageRequests);
        Assert.False(vm.LoadOlderInboxCommand.CanExecute(null));
        Assert.Empty(vm.ChatTurns);
        Assert.Equal(0, session.ConnectCalls);
        Assert.Equal(0, session.StartCalls);
    }

    [Fact]
    public async Task NewMessageRefreshKeepsLoadedOlderPagesAndTheirCursor()
    {
        var session = new InboxSession();
        var identity = session.Catalog[3].Conversation!.Identity;
        var archive = Enumerable.Range(1, 5).Select(minute => Message(identity, $"m{minute}", Start.AddMinutes(minute))).ToList();
        session.Page = PagedArchive(archive);
        session.WindowCount = WindowCount(archive);
        using var vm = Create(session);
        session.EmitCatalog(WithArchivedCount(session, archive.Count));
        vm.ActiveConversation = vm.Groups[3];
        await vm.InboxRefreshTask;
        vm.LoadOlderInboxCommand.Execute(null);
        Assert.Equal(new[] { "m5", "m4", "m3", "m2" }, NativeIds(vm, identity));

        archive.Add(Message(identity, "m6", Start.AddMinutes(6)));
        session.EmitCatalog(WithArchivedCount(session, archive.Count));
        await vm.InboxRefreshTask;

        Assert.Equal(new[] { "m6", "m5", "m4", "m3", "m2" }, NativeIds(vm, identity));
        Assert.True(vm.LoadOlderInboxCommand.CanExecute(null));
        vm.LoadOlderInboxCommand.Execute(null);
        Assert.Equal(new[] { "m6", "m5", "m4", "m3", "m2", "m1" }, NativeIds(vm, identity));
    }

    [Theory]
    // A backfill inside the loaded window, or more new messages than one page,
    // cannot be merged without a hidden gap; the list restarts at the newest page.
    [InlineData("inside")]
    [InlineData("burst")]
    public async Task UnmergeableRefreshRestartsFromTheNewestPageInsteadOfHidingAGap(string change)
    {
        var session = new InboxSession();
        var identity = session.Catalog[3].Conversation!.Identity;
        var archive = Enumerable.Range(1, 5).Select(minute => Message(identity, $"m{minute}", Start.AddMinutes(minute))).ToList();
        session.Page = PagedArchive(archive);
        session.WindowCount = WindowCount(archive);
        using var vm = Create(session);
        session.EmitCatalog(WithArchivedCount(session, archive.Count));
        vm.ActiveConversation = vm.Groups[3];
        await vm.InboxRefreshTask;
        vm.LoadOlderInboxCommand.Execute(null);

        if (change == "inside") archive.Insert(3, Message(identity, "backfilled", Start.AddMinutes(3.5)));
        else archive.AddRange(Enumerable.Range(6, 3).Select(minute => Message(identity, $"m{minute}", Start.AddMinutes(minute))));
        session.EmitCatalog(WithArchivedCount(session, archive.Count));
        await vm.InboxRefreshTask;

        Assert.Equal(change == "inside" ? new[] { "m5", "m4" } : new[] { "m8", "m7" }, NativeIds(vm, identity));
        Assert.True(vm.LoadOlderInboxCommand.CanExecute(null));
    }

    [Fact]
    public async Task MessageStoredAfterTheCatalogSnapshotStillMergesWithoutDroppingOlderPages()
    {
        var session = new InboxSession();
        var identity = session.Catalog[3].Conversation!.Identity;
        var archive = Enumerable.Range(1, 7).Select(minute => Message(identity, $"m{minute}", Start.AddMinutes(minute))).ToList();
        var paged = PagedArchive(archive, pageSize: 3);
        session.Page = paged;
        session.WindowCount = WindowCount(archive);
        using var vm = Create(session);
        session.EmitCatalog(WithArchivedCount(session, archive.Count));
        vm.ActiveConversation = vm.Groups[3];
        await vm.InboxRefreshTask;
        vm.LoadOlderInboxCommand.Execute(null);
        Assert.Equal(new[] { "m7", "m6", "m5", "m4", "m3", "m2" }, NativeIds(vm, identity));

        // The catalog counts m8 only; m9 is stored between that snapshot and the page read.
        archive.Add(Message(identity, "m8", Start.AddMinutes(8)));
        session.Page = (key, cursor, token) =>
        {
            if (cursor is null && archive.Count == 8) archive.Add(Message(identity, "m9", Start.AddMinutes(9)));
            return paged(key, cursor, token);
        };
        session.EmitCatalog(WithArchivedCount(session, 8));
        await vm.InboxRefreshTask;

        Assert.Equal(new[] { "m9", "m8", "m7", "m6", "m5", "m4", "m3", "m2" }, NativeIds(vm, identity));
        Assert.True(vm.LoadOlderInboxCommand.CanExecute(null));
    }

    /// <summary>Archived messages from the given one to the newest, as the archive counts them after a page read.</summary>
    private static Func<string, long?> WindowCount(List<CanonicalMessage> archive) => oldest =>
    {
        var index = archive.FindIndex(item => item.MessageId == oldest);
        return index < 0 ? null : archive.Count - index;
    };

    /// <summary>Pages over a chronological list; the cursor counts the older messages left.</summary>
    private static Func<string, string?, CancellationToken, Task<DesktopInboxPage>> PagedArchive(List<CanonicalMessage> archive,
        int pageSize = 2) =>
        (_, cursor, _) =>
        {
            var end = cursor is null ? archive.Count : int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture);
            var start = Math.Max(0, end - pageSize);
            return Task.FromResult(new DesktopInboxPage(archive.GetRange(start, end - start).ToArray(),
                start == 0 ? null : start.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        };

    private static DesktopGroup[] WithArchivedCount(InboxSession session, int count) =>
        session.Catalog.Select((item, index) => index == 3 ? item with { ArchivedMessages = count } : item).ToArray();

    private static string[] NativeIds(MainWindowViewModel vm, ConversationRef identity) =>
        vm.InboxMessages.Select(item => Enumerable.Range(1, 9).Select(minute => $"m{minute}").Append("backfilled")
            .Single(id => MessageIdentity.CreateStableNative(identity.ScopeKey, id).MessageId == item.MessageId)).ToArray();

    [Fact]
    public async Task LatePageFromPreviousConversationCannotAppearInNewConversation()
    {
        var session = new InboxSession();
        var delayed = new TaskCompletionSource<DesktopInboxPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Page = (key, _, _) => key == session.Catalog[0].GroupId ? delayed.Task
            : Task.FromResult(new DesktopInboxPage([], null));
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        var oldTask = vm.InboxRefreshTask;
        vm.ActiveConversation = vm.Groups[3];
        await vm.InboxRefreshTask;
        delayed.SetResult(new DesktopInboxPage([Message(session.Catalog[0].Conversation!.Identity, "late", Start)], null));
        await oldTask;
        Assert.Empty(vm.InboxMessages);
        Assert.Equal(session.Catalog[3].GroupId, vm.ActiveConversation!.GroupId);
    }

    [Fact]
    public async Task LatestInboxPageIsSortedByTimestampEvenIfTheSourcePageIsChronological()
    {
        var session = new InboxSession();
        var identity = session.Catalog[3].Conversation!.Identity;
        var old = Message(identity, "old", Start);
        var middle = Message(identity, "middle", Start.AddMinutes(1));
        var latest = Message(identity, "latest", Start.AddMinutes(2));
        session.Page = (_, _, _) => Task.FromResult(new DesktopInboxPage([old, middle, latest], null));
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[3];
        await vm.InboxRefreshTask;
        Assert.Equal(new[] { latest.MessageId, middle.MessageId, old.MessageId }, vm.InboxMessages.Select(item => item.MessageId));
    }

    [Fact]
    public async Task PrivateConversationCanBeSearchedWithExactAccountQualifiedScope()
    {
        var session = new InboxSession();
        var identity = session.Catalog[3].Conversation!.Identity;
        var privateMessage = Message(identity, "private", Start.AddHours(1));
        using var vm = Create(session, messages: [privateMessage]);
        vm.Groups[3].IsSelected = true;
        vm.SearchText = "课程";
        vm.SearchCommand.Execute(null);
        await vm.SearchTask;
        Assert.Equal(identity.ScopeKey, Assert.Single(vm.Results).GroupId);
        Assert.Equal(0, session.ConnectCalls);
    }

    [Fact]
    public void FullReadIncludesPrivateOriginalsButNeverOtherAccountWithSamePeer()
    {
        var session = new InboxSession();
        var identity = session.Catalog[3].Conversation!.Identity;
        var other = new ConversationRef("66666", ConversationKind.Private, identity.PeerId);
        var messages = new[] { Message(identity, "private", Start.AddHours(1)), Message(other, "crossAccount", Start.AddHours(1)) };
        var proposal = session.ScopeManager.Propose(new QueryScope([identity.ScopeKey], Start, Start.AddDays(1)));
        var active = session.ScopeManager.Apply(proposal, session.ScopeManager.Confirm(proposal));
        var plan = new FullReadPlanner(session.ScopeManager, new Store(messages)).Build(active.Generation, "总结全部课程通知");
        Assert.Equal(1, plan.MessageCount);
        Assert.Equal(messages[0].MessageId, Assert.Single(plan.Batches.SelectMany(item => item.Evidence)).MessageId);
    }

    [Fact]
    public void StartAllReceiptIsExplicitAndDoesNotRequireAnyQuerySelection()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        Assert.Equal(0, session.StartCalls);
        vm.StartAllCollectionCommand.Execute(null);
        Assert.Equal(1, session.ConnectCalls);
        Assert.Equal(1, session.StartCalls);
        Assert.Equal(0, vm.SelectedCount);
        Assert.Empty(vm.ChatTurns);
    }

    [Fact]
    public void ConnectCommandStartsAllReceiptWithoutAnyQuerySelection()
    {
        var session = new InboxSession();
        using var vm = Create(session);

        vm.ConnectCommand.Execute(null);

        Assert.Equal(1, session.ConnectCalls);
        Assert.Equal(1, session.StartCalls);
        Assert.Equal(0, vm.SelectedCount);
        Assert.Empty(vm.ChatTurns);
        Assert.Contains("自动收件", vm.StatusMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedOrCancelledConnectDoesNotStartAllReceipt(bool cancelled)
    {
        var session = new InboxSession
        {
            ConnectFailure = cancelled ? new OperationCanceledException() : new InvalidOperationException("connection failed")
        };
        using var vm = Create(session);

        vm.ConnectCommand.Execute(null);

        Assert.Equal(1, session.ConnectCalls);
        Assert.Equal(0, session.StartCalls);
        Assert.Equal(0, vm.SelectedCount);
        Assert.Empty(vm.ChatTurns);
        Assert.Contains("未连接", vm.ConnectionStatus);
    }

    [Fact]
    public async Task IncomingMessageOnAiTabRemainsUnreadUntilReturningToInbox()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        await vm.InboxRefreshTask;
        Assert.Single(session.PageRequests);
        vm.ShowAiCommand.Execute(null);
        session.EmitCatalog(session.Catalog.Select((item, index) => index == 0 ? item with { UnreadMessages = 1 } : item).ToArray());
        Assert.False(vm.IsInboxMode);
        Assert.Single(session.PageRequests);
        Assert.Equal(1, vm.Groups[0].UnreadMessages);
        vm.ShowInboxCommand.Execute(null);
        await vm.InboxRefreshTask;
        Assert.Equal(2, session.PageRequests.Count);
    }

    [Fact]
    public async Task IncomingMessageWhileWindowIsInBackgroundRemainsUnreadUntilForeground()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        await vm.InboxRefreshTask;
        vm.IsInboxForeground = false;
        session.EmitCatalog(session.Catalog.Select((item, index) => index == 0 ? item with { UnreadMessages = 4 } : item).ToArray());
        Assert.True(vm.IsInboxMode);
        Assert.Single(session.PageRequests);
        Assert.Equal(4, vm.Groups[0].UnreadMessages);
        vm.IsInboxForeground = true;
        await vm.InboxRefreshTask;
        Assert.Equal(2, session.PageRequests.Count);
    }

    [Fact]
    public async Task OwnMessageRefreshesActiveInboxWithoutIncreasingUnread()
    {
        var session = new InboxSession();
        var identity = session.Catalog[0].Conversation!.Identity;
        var original = Message(identity, "original", Start);
        var own = Message(identity, "own", Start.AddMinutes(1));
        session.Page = (_, _, _) => Task.FromResult(new DesktopInboxPage([original], null));
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        await vm.InboxRefreshTask;
        session.Page = (_, _, _) => Task.FromResult(new DesktopInboxPage([original, own], null));

        session.EmitCatalog(session.Catalog.Select((item, index) => index == 0
            ? item with { ArchivedMessages = 2, LastMessageUtc = own.ServerTimestampUtc } : item).ToArray());
        await vm.InboxRefreshTask;

        Assert.Equal(0, vm.Groups[0].UnreadMessages);
        Assert.Equal(2, session.PageRequests.Count);
        Assert.Equal(new[] { own.MessageId, original.MessageId }, vm.InboxMessages.Select(item => item.MessageId));
    }

    [Fact]
    public async Task LatestMessageTimestampChangeRefreshesEvenWhenCountAndUnreadStayUnchanged()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        await vm.InboxRefreshTask;
        session.EmitCatalog(session.Catalog.Select((item, index) => index == 0
            ? item with { LastMessageUtc = Start } : item).ToArray());
        await vm.InboxRefreshTask;
        var reads = session.PageRequests.Count;

        session.EmitCatalog(session.Catalog.Select((item, index) => index == 0
            ? item with { LastMessageUtc = Start.AddMinutes(1) } : item).ToArray());
        await vm.InboxRefreshTask;

        Assert.Equal(reads + 1, session.PageRequests.Count);
    }

    [Fact]
    public async Task CatalogChangesDuringReadCoalesceIntoOneTrailingLatestPageRead()
    {
        var session = new InboxSession();
        var identity = session.Catalog[0].Conversation!.Identity;
        var delayed = new TaskCompletionSource<DesktopInboxPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = Message(identity, "original", Start);
        var latest = Message(identity, "latest", Start.AddMinutes(2));
        var reads = 0;
        session.Page = (_, _, _) => ++reads == 1 ? delayed.Task
            : Task.FromResult(new DesktopInboxPage([original, latest], null));
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        var initialRead = vm.InboxRefreshTask;
        session.EmitCatalog(session.Catalog.Select((item, index) => index == 0
            ? item with { ArchivedMessages = 1, LastMessageUtc = Start.AddMinutes(1) } : item).ToArray());
        session.EmitCatalog(session.Catalog.Select((item, index) => index == 0
            ? item with { ArchivedMessages = 2, LastMessageUtc = latest.ServerTimestampUtc } : item).ToArray());
        Assert.Single(session.PageRequests);

        delayed.SetResult(new DesktopInboxPage([original], null));
        await initialRead;

        Assert.Equal(2, session.PageRequests.Count);
        Assert.Equal(latest.MessageId, vm.InboxMessages.First().MessageId);
    }

    [Fact]
    public async Task LocalUnreadMarkerCatalogUpdateDoesNotTriggerRefreshLoop()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        await vm.InboxRefreshTask;
        var changed = session.Catalog.Select((item, index) => index == 0
            ? item with { ArchivedMessages = 1, UnreadMessages = 1, LastMessageUtc = Start } : item).ToArray();
        session.Page = (_, _, _) =>
        {
            session.EmitCatalog(changed.Select(item => item with { UnreadMessages = 0 }).ToArray());
            return Task.FromResult(new DesktopInboxPage([], null));
        };

        session.EmitCatalog(changed);
        await vm.InboxRefreshTask;

        Assert.Equal(2, session.PageRequests.Count);
        Assert.Equal(0, vm.Groups[0].UnreadMessages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingCatalogRefreshWaitsUntilReturningToForegroundInbox(bool leaveForeground)
    {
        var session = new InboxSession();
        var delayed = new TaskCompletionSource<DesktopInboxPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        session.Page = (_, _, _) => ++reads == 1 ? delayed.Task
            : Task.FromResult(new DesktopInboxPage([], null));
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        var pending = vm.InboxRefreshTask;
        session.EmitCatalog(session.Catalog.Select((item, index) => index == 0
            ? item with { ArchivedMessages = 1, UnreadMessages = 1, LastMessageUtc = Start } : item).ToArray());
        if (leaveForeground) vm.IsInboxForeground = false;
        else vm.ShowAiCommand.Execute(null);

        delayed.SetResult(new DesktopInboxPage([], null));
        await pending;
        Assert.Single(session.PageRequests);
        Assert.Equal(1, vm.Groups[0].UnreadMessages);

        if (leaveForeground) vm.IsInboxForeground = true;
        else vm.ShowInboxCommand.Execute(null);
        await vm.InboxRefreshTask;
        Assert.Equal(2, session.PageRequests.Count);
    }

    [Fact]
    public async Task LeavingForegroundCancelsPendingInboxReadAndRejectsItsLateResult()
    {
        var session = new InboxSession();
        var delayed = new TaskCompletionSource<DesktopInboxPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken readToken = default;
        session.Page = (_, _, token) => { readToken = token; return delayed.Task; };
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        var pending = vm.InboxRefreshTask;
        vm.IsInboxForeground = false;
        Assert.True(readToken.IsCancellationRequested);
        delayed.SetResult(new DesktopInboxPage([Message(session.Catalog[0].Conversation!.Identity, "lateForeground", Start)], null));
        await pending;
        Assert.Empty(vm.InboxMessages);
    }

    [Fact]
    public async Task SwitchingToAiCancelsPendingInboxReadBeforeUnreadWriteAndRejectsLateResult()
    {
        var session = new InboxSession();
        var delayed = new TaskCompletionSource<DesktopInboxPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken readToken = default;
        session.Page = (_, _, token) => { readToken = token; return delayed.Task; };
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        var pending = vm.InboxRefreshTask;
        vm.ShowAiCommand.Execute(null);
        Assert.True(readToken.IsCancellationRequested);
        Assert.True(vm.IsAiMode);
        Assert.True(vm.IsInboxForeground);
        delayed.SetResult(new DesktopInboxPage([Message(session.Catalog[0].Conversation!.Identity, "lateAiTab", Start)], null));
        await pending;
        Assert.Empty(vm.InboxMessages);
    }

    [Fact]
    public async Task ClearingActiveConversationAfterAReadCannotStrandBothTabsOnADisposedCancellationSource()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        await vm.InboxRefreshTask;
        vm.ActiveConversation = null;
        await vm.InboxRefreshTask;
        var aiNotifications = 0;
        vm.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(vm.IsAiMode)) aiNotifications++; };

        for (var index = 0; index < 4; index++)
        {
            vm.ShowAiCommand.Execute(null);
            Assert.True(vm.IsAiMode); Assert.False(vm.IsInboxMode);
            vm.ShowInboxCommand.Execute(null);
            await vm.InboxRefreshTask;
            Assert.True(vm.IsInboxMode); Assert.False(vm.IsAiMode);
        }

        Assert.Equal(8, aiNotifications);
        Assert.Single(session.PageRequests);
    }

    [Fact]
    public async Task BackgroundEarlyReturnThenRepeatedTabChangesDoNotReuseADisposedSourceAndForegroundReadRecovers()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        await vm.InboxRefreshTask;
        vm.IsInboxForeground = false;
        vm.ActiveConversation = vm.Groups[1];
        await vm.InboxRefreshTask; // Background branch intentionally performs no read.

        vm.ShowAiCommand.Execute(null);
        Assert.True(vm.IsAiMode);
        vm.ShowInboxCommand.Execute(null);
        Assert.True(vm.IsInboxMode);
        vm.ShowAiCommand.Execute(null);
        vm.ShowInboxCommand.Execute(null);
        Assert.Single(session.PageRequests);
        vm.IsInboxForeground = true;
        await vm.InboxRefreshTask;

        Assert.Equal(2, session.PageRequests.Count);
        Assert.Equal(vm.Groups[1].GroupId, session.PageRequests[^1].Key);
        Assert.True(vm.IsInboxMode);
    }

    [Fact]
    public async Task CatalogRemovingTheActiveConversationDoesNotBreakSubsequentChatAndInboxCommands()
    {
        var session = new InboxSession();
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        await vm.InboxRefreshTask;
        session.EmitCatalog(session.Catalog.Skip(1).ToArray());
        await vm.InboxRefreshTask;

        Assert.Null(vm.ActiveConversation);
        vm.ShowAiCommand.Execute(null);
        Assert.True(vm.IsAiMode);
        vm.ShowInboxCommand.Execute(null);
        vm.ActiveConversation = vm.Groups[0];
        await vm.InboxRefreshTask;
        Assert.True(vm.IsInboxMode);
        Assert.Equal(2, session.PageRequests.Count);
    }

    [Fact]
    public async Task FinishingACanceledReadCannotClearTheNewerReadsCancellationBeforeLeavingItsTab()
    {
        var session = new InboxSession();
        var first = new TaskCompletionSource<DesktopInboxPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<DesktopInboxPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        CancellationToken secondToken = default;
        session.Page = (_, _, token) =>
        {
            if (++calls == 1) return first.Task;
            secondToken = token;
            return second.Task;
        };
        using var vm = Create(session);
        vm.ActiveConversation = vm.Groups[0];
        var oldRead = vm.InboxRefreshTask;
        vm.ActiveConversation = vm.Groups[1];
        var newRead = vm.InboxRefreshTask;
        first.SetResult(new DesktopInboxPage([], null));
        await oldRead;
        Assert.False(secondToken.IsCancellationRequested);

        vm.ShowAiCommand.Execute(null);
        Assert.True(secondToken.IsCancellationRequested);
        second.SetResult(new DesktopInboxPage([Message(session.Catalog[1].Conversation!.Identity, "synthetic-late-after-tab", Start)], null));
        await newRead;
        Assert.Empty(vm.InboxMessages);
        Assert.True(vm.IsAiMode);
    }

    [Fact]
    public async Task DisposedViewModelCancelsThePendingReadAndIgnoresLaterTabConversationAndForegroundEvents()
    {
        var session = new InboxSession();
        var delayed = new TaskCompletionSource<DesktopInboxPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        session.Page = (_, _, cancellation) => { token = cancellation; return delayed.Task; };
        var vm = Create(session);
        var selected = vm.Groups[0];
        vm.ActiveConversation = selected;
        var pending = vm.InboxRefreshTask;
        vm.Dispose();

        Assert.True(token.IsCancellationRequested);
        Assert.False(vm.ShowAiCommand.CanExecute(null));
        Assert.False(vm.ShowInboxCommand.CanExecute(null));
        vm.ShowAiCommand.Execute(null);
        vm.ShowInboxCommand.Execute(null);
        vm.ActiveConversation = vm.Groups[1];
        vm.IsInboxForeground = false;
        delayed.SetResult(new DesktopInboxPage([Message(session.Catalog[0].Conversation!.Identity, "synthetic-disposed-late", Start)], null));
        await pending;
        vm.Dispose();

        Assert.Same(selected, vm.ActiveConversation);
        Assert.Single(session.PageRequests);
        Assert.Empty(vm.InboxMessages);
    }

    [Fact]
    public void LegacyArchiveDirectoryClearlyDisclosesIncompleteContactCatalogBeforeConnection()
    {
        var session = new InboxSession();
        using var vm = new MainWindowViewModel(new LocalMessageQueryService(new Store([])),
            [new GroupOptionViewModel("20001", "已有归档群")],
            new TimeRangeViewModel(Start, Start.AddDays(2), TimeZoneInfo.Utc), liveSession: session);
        Assert.Contains("尚未连接完整通讯录", vm.ConversationCatalogSummary);
        Assert.DoesNotContain("0 位好友", vm.ConversationCatalogSummary);
    }

    private static MainWindowViewModel Create(InboxSession session, bool autoAuthorize = false,
        IReadOnlyList<CanonicalMessage>? messages = null) => new(new LocalMessageQueryService(new Store(messages ?? [])),
            session.Catalog.Select(item => new GroupOptionViewModel(item)),
            new TimeRangeViewModel(Start, Start.AddDays(2), TimeZoneInfo.Utc, allowSampleFallback: false),
            liveSession: session, autoAuthorizeSelectedScope: autoAuthorize);

    private static CanonicalMessage Message(ConversationRef identity, string id, DateTimeOffset timestamp) =>
        new(MessageIdentity.CreateStableNative(identity.ScopeKey, id), identity.ScopeKey, "课程会话", "30001", "同学",
            timestamp, timestamp, timestamp, [new MessageElement(0, MessageElementKind.Text, "课程通知")], identity);

    private sealed class Store(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => messages;
    }

    private sealed class InboxSession : IConversationDesktopSession, IInboxWindowCountSession
    {
        public IReadOnlyList<DesktopGroup> Catalog { get; } = Enumerable.Range(1, 6).Select(index =>
        {
            var identity = new ConversationRef("55555", index <= 3 ? ConversationKind.Group : ConversationKind.Private,
                (index <= 3 ? 20000 + index : 9998 + index).ToString());
            var descriptor = new ConversationDescriptor(identity, $"会话 {index}", index == 4 ? "室友" : null);
            return new DesktopGroup(identity.ScopeKey, descriptor.DisplayName, descriptor);
        }).ToArray();
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged;
        public event Action<IReadOnlyList<DesktopGroup>>? CatalogChanged;
        public int ConnectCalls { get; private set; }
        public Exception? ConnectFailure { get; set; }
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public List<(string Key, string? Cursor)> PageRequests { get; } = [];
        public Func<string, string?, CancellationToken, Task<DesktopInboxPage>> Page { get; set; } = (_, _, _) => Task.FromResult(new DesktopInboxPage([], null));
        public void EmitCatalog(IReadOnlyList<DesktopGroup> catalog) => CatalogChanged?.Invoke(catalog);
        public Func<string, long?>? WindowCount { get; set; }
        public Task<long?> CountInboxWindowAsync(string scopeKey, string oldestShownMessageId, CancellationToken cancellationToken) =>
            Task.FromResult(WindowCount?.Invoke(oldestShownMessageId));
        public IReadOnlyList<DesktopGroup> GetCachedConversations() => Catalog;
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken)
        {
            ConnectCalls++;
            if (ConnectFailure is not null) throw ConnectFailure;
            StatusChanged?.Invoke(new(true, "连接已验证", "未开始收件"));
            return Task.FromResult(Catalog);
        }
        public Task StartAllCollectionAsync(CancellationToken cancellationToken) { StartCalls++; return Task.CompletedTask; }
        public Task<DesktopInboxPage> ReadInboxPageAsync(string scopeKey, string? olderCursor, CancellationToken cancellationToken)
        {
            PageRequests.Add((scopeKey, olderCursor));
            return Page(scopeKey, olderCursor, cancellationToken);
        }
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) => Task.CompletedTask;
        public void StopCollection() => StopCalls++;
    }
}
