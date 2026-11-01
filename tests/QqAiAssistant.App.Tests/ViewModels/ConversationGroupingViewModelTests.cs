using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class ConversationGroupingViewModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public void AllGroupsReceiveOneCategoryAndPrivateContactsRemainSeparate()
    {
        using var vm = Create();
        Assert.Equal(new[] { "通知与学业", "民间水群", "兴趣社团", "校园生活", "待分类" }, vm.ConversationCategories.Select(item => item.Name));
        Assert.Equal(6, vm.GroupingAssignments.Count);
        Assert.Equal(6, vm.SidebarRows.Count(item => item.IsHeader));
        Assert.Equal(6, vm.SidebarRows.Count(item => item.IsConversation));
        Assert.Equal("academic", vm.GroupingAssignments.Single(item => item.Conversation.DisplayName == "2026级通知群").SelectedCategory.Id);
        Assert.Equal("friends", vm.SidebarRows.Last(item => item.IsHeader).Category!.Id);
        Assert.Equal("friends", Assert.Single(vm.GroupingAssignments, item => item.Conversation.Kind == ConversationKind.Private).SelectedCategory.Id);
    }

    [Fact]
    public void FoldingAndRegroupingPreserveSelectionAndAuthorizedScopeWithoutStoppingReceipt()
    {
        var session = new Session();
        using var vm = Create(session, true);
        var assignment = vm.GroupingAssignments[0];
        assignment.Conversation.IsSelected = true;
        var generation = session.ScopeManager.GetCurrent()!.Generation;

        assignment.SelectedCategory.IsExpanded = false;
        assignment.SelectedCategory = vm.ConversationCategories.Single(item => item.Id == "clubs");

        Assert.True(assignment.Conversation.IsSelected);
        Assert.Same(assignment.Conversation, vm.Groups[0]);
        Assert.Equal(generation, session.ScopeManager.GetCurrent()!.Generation);
        Assert.Equal(0, session.StopCalls);
        Assert.True(vm.AutoReceiveEnabled);
    }

    [Fact]
    public void GroupSelectionUsesFilteredMembersEvenWhenFoldedAndDoesNotSelectFriends()
    {
        using var vm = Create();
        var academic = vm.ConversationCategories.Single(item => item.Id == "academic");
        academic.IsExpanded = false;
        vm.ConversationSearch = "通知";
        academic.SelectAllCommand.Execute(null);
        Assert.Equal(1, vm.SelectedCount);
        Assert.True(vm.Groups[0].IsSelected);
        Assert.Equal("1/1", academic.SelectionSummary);
        Assert.All(vm.Groups.Skip(1), item => Assert.False(item.IsSelected));
        academic.ClearSelectionCommand.Execute(null);
        Assert.Equal(0, vm.SelectedCount);
    }

    [Fact]
    public void CountsOnlyCatalogRefreshKeepsSidebarRowsAndItemsSourceStable()
    {
        var session = new Session();
        using var vm = Create(session);
        var items = vm.SidebarRows;
        var row = items.First(item => item.IsConversation);
        for (var iteration = 1; iteration <= 20; iteration++)
            session.Emit(session.Catalog.Select((item, index) => index == 0 ? item with { ArchivedMessages = iteration } : item).ToArray());
        Assert.Same(items, vm.SidebarRows);
        Assert.Same(row, vm.SidebarRows.First(item => item.IsConversation));
        Assert.Equal(20, row.Conversation!.ArchivedMessages);
    }

    [Fact]
    public void ManualAssignmentSurvivesRenameAndNewGroupIsAutomaticallyCategorized()
    {
        var session = new Session();
        using var vm = Create(session);
        var assignment = vm.GroupingAssignments[0];
        assignment.SelectedCategory = vm.ConversationCategories.Single(item => item.Id == "social");
        var added = Group(99, "微积分课程群");
        session.Emit(session.Catalog.Select((item, index) => index == 0 ? item with { DisplayName = "数学老师小队" } : item).Append(added).ToArray());
        Assert.Equal("social", assignment.SelectedCategory.Id);
        Assert.Equal("academic", vm.GroupingAssignments.Single(item => item.Conversation.GroupId == added.GroupId).SelectedCategory.Id);
        Assert.Equal(7, vm.SidebarRows.Count(item => item.IsConversation));
    }

    [Fact]
    public void CustomCategoryRenameMoveCollapseAndDeletionPersistWithoutChangingMessagesOrSelection()
    {
        var preferences = new Preferences();
        using var vm = Create();
        vm.ConfigureConversationGrouping("account-a", preferences);
        vm.NewCategoryName = "实践项目";
        vm.CreateCategoryCommand.Execute(null);
        var custom = vm.SelectedManagedCategory!;
        Assert.False(custom.IsBuiltIn);
        var assignment = vm.GroupingAssignments[0];
        assignment.Conversation.IsSelected = true;
        assignment.SelectedCategory = custom;
        custom.IsExpanded = false;
        vm.NewCategoryName = "科研实践";
        vm.RenameCategoryCommand.Execute(null);
        Assert.Equal("科研实践", preferences.States["account-a"].Categories.Single(item => item.Id == custom.Id).Name);
        Assert.Contains(custom.Id, preferences.States["account-a"].CollapsedCategoryIds);

        using var restored = Create();
        restored.ConfigureConversationGrouping("account-a", preferences);
        var restoredAssignment = restored.GroupingAssignments[0];
        Assert.Equal(custom.Id, restoredAssignment.SelectedCategory.Id);
        Assert.False(restoredAssignment.SelectedCategory.IsExpanded);
        restored.SelectedManagedCategory = restoredAssignment.SelectedCategory;
        restored.DeleteCategoryCommand.Execute(null);
        Assert.Equal("unclassified", restoredAssignment.SelectedCategory.Id);
        Assert.DoesNotContain(preferences.States["account-a"].Categories, item => item.Id == custom.Id);
        Assert.True(assignment.Conversation.IsSelected);
    }

    [Fact]
    public void SameAccountConfigureIsIdempotentAndDifferentAccountsDoNotShareAssignments()
    {
        var preferences = new Preferences();
        using var vm = Create();
        vm.ConfigureConversationGrouping("account-a", preferences);
        vm.GroupingAssignments[0].SelectedCategory = vm.ConversationCategories.Single(item => item.Id == "social");
        var rows = vm.SidebarRows;
        var saves = preferences.SaveCalls;
        vm.ConfigureConversationGrouping("account-a", preferences);
        Assert.Same(rows, vm.SidebarRows);
        Assert.Equal(saves, preferences.SaveCalls);
        vm.ConfigureConversationGrouping("account-b", preferences);
        Assert.Equal("academic", vm.GroupingAssignments[0].SelectedCategory.Id);
        Assert.Equal("social", preferences.States["account-a"].Assignments[vm.Groups[0].GroupId]);
    }

    [Fact]
    public void UnreadablePreferenceIsNeverOverwrittenByAutomaticOrManualChanges()
    {
        var session = new Session();
        var preferences = new Preferences { FailLoad = true };
        using var vm = Create(session);
        vm.ConfigureConversationGrouping("account-a", preferences);
        Assert.Contains("未能读取", vm.GroupingStatus);
        vm.GroupingAssignments[0].SelectedCategory = vm.ConversationCategories.Single(item => item.Id == "social");
        session.Emit(session.Catalog.Append(Group(99, "课程小组")).ToArray());
        Assert.Equal(0, preferences.SaveCalls);
        Assert.Contains("临时", vm.GroupingStatus);
        Assert.Equal(7, vm.GroupingAssignments.Count);
    }

    [Fact]
    public void EmptyDuplicateAndControlCharacterNamesCannotBeCreatedAndBuiltInCannotBeDeleted()
    {
        using var vm = Create();
        foreach (var name in new[] { "  ", "通知与学业", "好友私聊", "组\n名" })
        {
            vm.NewCategoryName = name;
            Assert.False(vm.CreateCategoryCommand.CanExecute(null));
        }
        vm.SelectedManagedCategory = vm.ConversationCategories[0];
        Assert.False(vm.DeleteCategoryCommand.CanExecute(null));
    }

    [Fact]
    public void SearchAndClearSelectAcrossCollapsedCategoriesWithoutChangingMembership()
    {
        using var vm = Create();
        foreach (var category in vm.ConversationCategories) category.IsExpanded = false;
        Assert.Equal(1, vm.SidebarRows.Count(item => item.IsConversation));
        vm.ConversationFilter = "群聊";
        vm.SelectAllConversationsCommand.Execute(null);
        Assert.Equal(5, vm.SelectedCount);
        Assert.Equal(0, vm.SidebarRows.Count(item => item.IsConversation));
        Assert.All(vm.ConversationCategories, item => Assert.Equal(item.Count, item.SelectedCount));
        vm.ClearConversationSelectionCommand.Execute(null);
        Assert.Equal(0, vm.SelectedCount);
        Assert.All(vm.ConversationCategories, item => Assert.Equal(0, item.SelectedCount));
    }

    [Fact]
    public void UpgradeBaselinesExistingGroupsAndPrivateContactsWithoutPrompt()
    {
        var preferences = new Preferences(); using var vm = Create();
        vm.ConfigureConversationGrouping("account-a", preferences);
        Assert.False(vm.HasNewConversationGroupingPrompt); Assert.Equal(0, vm.PendingConversationGroupingCount);
        Assert.Equal(vm.Groups.Count, preferences.States["account-a"].Discovery!.KnownScopeKeys.Count);
        Assert.Equal("friends", Assert.Single(vm.GroupingAssignments, item => item.Conversation.Kind == ConversationKind.Private).SelectedCategory.Id);
    }

    [Fact]
    public void NewGroupAndPrivateConversationWaitForClassificationAndDeferSurvivesRestart()
    {
        var session = new Session(); var preferences = new Preferences();
        var group = Group(90, "课程通知新群"); var contact = Group(91, "新私聊", ConversationKind.Private);
        using (var vm = Create(session))
        {
            vm.ConfigureConversationGrouping("account-a", preferences);
            session.Emit(session.Catalog.Append(group).Append(contact).ToArray());
            Assert.True(vm.HasNewConversationGroupingPrompt); Assert.Equal(2, vm.PendingConversationGroupingCount);
            Assert.All(vm.GroupingAssignments.Where(item => item.Conversation.GroupId == group.GroupId || item.Conversation.GroupId == contact.GroupId),
                item => Assert.Equal("unclassified", item.SelectedCategory.Id));
            vm.DeferConversationGroupingCommand.Execute(null);
            Assert.False(vm.HasNewConversationGroupingPrompt); Assert.Equal(2, vm.PendingConversationGroupingCount);
            session.Emit(session.Catalog.Append(group with { DisplayName = "改名课程群", ArchivedMessages = 30 }).Append(contact).ToArray());
            Assert.False(vm.HasNewConversationGroupingPrompt);
        }
        var restarted = new Session { Catalog = session.Catalog.Append(group).Append(contact).ToArray() };
        using var restored = Create(restarted); restored.ConfigureConversationGrouping("account-a", preferences);
        Assert.False(restored.HasNewConversationGroupingPrompt); Assert.Equal(2, restored.PendingConversationGroupingCount);
        restored.OpenPendingConversationGroupingCommand.Execute(null);
        Assert.True(restored.ShowOnlyPendingConversationGrouping); Assert.Equal(2, restored.VisibleGroupingAssignments.Count);
    }

    [Fact]
    public void ClassifyingNewPrivateConversationPreservesScopeAndDoesNotPromptWhenItReturns()
    {
        var session = new Session(); var preferences = new Preferences(); using var vm = Create(session, true);
        vm.ConfigureConversationGrouping("account-a", preferences);
        vm.Groups[0].IsSelected = true; var generation = session.ScopeManager.GetCurrent()!.Generation;
        var contact = Group(92, "新私聊", ConversationKind.Private);
        session.Emit(session.Catalog.Append(contact).ToArray());
        var assignment = vm.GroupingAssignments.Single(item => item.Conversation.GroupId == contact.GroupId);
        assignment.SelectedCategory = vm.ConversationCategories.Single(item => item.Id == "academic");
        Assert.Equal(0, vm.PendingConversationGroupingCount); Assert.False(vm.HasNewConversationGroupingPrompt);
        Assert.Equal(generation, session.ScopeManager.GetCurrent()!.Generation); Assert.True(vm.Groups[0].IsSelected); Assert.Equal(0, session.StopCalls);
        session.Emit(session.Catalog); session.Emit(session.Catalog.Append(contact).ToArray());
        Assert.False(vm.HasNewConversationGroupingPrompt);
        Assert.Equal("academic", vm.GroupingAssignments.Single(item => item.Conversation.GroupId == contact.GroupId).SelectedCategory.Id);
    }

    [Fact]
    public void ExplicitCompletionCanKeepUnclassifiedAndAccountsDoNotSharePendingState()
    {
        var session = new Session(); var preferences = new Preferences(); using var vm = Create(session);
        vm.ConfigureConversationGrouping("account-a", preferences); var added = Group(93, "新会话");
        session.Emit(session.Catalog.Append(added).ToArray());
        var assignment = vm.GroupingAssignments.Single(item => item.Conversation.GroupId == added.GroupId);
        assignment.CompleteClassificationCommand.Execute(null);
        Assert.Equal("unclassified", assignment.SelectedCategory.Id); Assert.Equal(0, vm.PendingConversationGroupingCount);
        vm.ConfigureConversationGrouping("account-b", preferences);
        Assert.False(vm.HasNewConversationGroupingPrompt); Assert.Equal(0, vm.PendingConversationGroupingCount);
    }

    private static MainWindowViewModel Create(Session? session = null, bool authorize = false)
    {
        session ??= new Session();
        return new(new LocalMessageQueryService(new Store()), session.Catalog.Select(item => new GroupOptionViewModel(item)),
            new TimeRangeViewModel(Start, Start.AddDays(2), TimeZoneInfo.Utc, allowSampleFallback: false),
            liveSession: session, autoAuthorizeSelectedScope: authorize);
    }

    private static DesktopGroup Group(int id, string name, ConversationKind kind = ConversationKind.Group)
    {
        var identity = new ConversationRef("55555", kind, (20000 + id).ToString());
        return new(identity.ScopeKey, name, new ConversationDescriptor(identity, name));
    }
    private sealed class Store : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => [];
    }
    private sealed class Preferences : IConversationGroupingPreferences
    {
        public Dictionary<string, ConversationGroupingState> States { get; } = new(StringComparer.Ordinal);
        public int SaveCalls { get; private set; }
        public bool FailLoad { get; init; }
        public ConversationGroupingState Load(string accountKey) => FailLoad ? throw new InvalidDataException() : States.GetValueOrDefault(accountKey, ConversationGroupingDefaults.CreateState());
        public void Save(string accountKey, ConversationGroupingState state) { SaveCalls++; States[accountKey] = state; }
    }
    private sealed class Session : IConversationDesktopSession
    {
        public IReadOnlyList<DesktopGroup> Catalog { get; init; } = [Group(1, "2026级通知群"), Group(2, "迎新民间群"), Group(3, "南大摄协"), Group(4, "二舍楼栋群"), Group(5, "未知用途"), Group(6, "老师", ConversationKind.Private)];
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged;
        public event Action<IReadOnlyList<DesktopGroup>>? CatalogChanged;
        public int StopCalls { get; private set; }
        public void Emit(IReadOnlyList<DesktopGroup> catalog) => CatalogChanged?.Invoke(catalog);
        public IReadOnlyList<DesktopGroup> GetCachedConversations() => Catalog;
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken)
        {
            StatusChanged?.Invoke(new(true, "连接已验证", "未开始收件"));
            return Task.FromResult(Catalog);
        }
        public Task StartAllCollectionAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<DesktopInboxPage> ReadInboxPageAsync(string scopeKey, string? olderCursor, CancellationToken cancellationToken) => Task.FromResult(new DesktopInboxPage([], null));
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) => Task.CompletedTask;
        public void StopCollection() => StopCalls++;
    }
}
