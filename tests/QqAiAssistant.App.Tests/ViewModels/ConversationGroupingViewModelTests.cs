using System.Collections.Specialized;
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
    public void AcademicGroupNatureOpensTheExistingGroupingEditor()
    {
        using var vm = Create();
        vm.ShowOnlyPendingConversationGrouping = true;
        vm.OpenAcademicGroupNatureSettingsCommand.Execute(null);

        Assert.True(vm.IsSettingsVisible);
        Assert.False(vm.ShowOnlyPendingConversationGrouping);
        Assert.Contains(vm.SettingsGroupingRows, row => row.Category.Id == "academic");
        var openedPage = vm.SettingsPageIndex;
        Assert.NotEqual(0, openedPage);
        vm.SettingsPageIndex = 0;
        vm.OpenConversationGrouping();
        Assert.Equal(openedPage, vm.SettingsPageIndex);
    }

    [Fact]
    public void AcademicCommunityScopeUsesAllCurrentOtherGroupsAndExcludesIgnoredAndHistoricalGroups()
    {
        var baseline = new Session().Catalog;
        var historical = Group(10, "历史群");
        var session = new Session
        {
            Catalog = [.. baseline, historical with
            {
                Conversation = new ConversationDescriptor(historical.Conversation!.Identity, historical.DisplayName, isCurrent: false)
            }]
        };
        using var vm = Create(session);
        vm.ConfigureConversationGrouping("account-a", new Preferences());
        vm.Groups.Single(item => item.GroupId == baseline[2].GroupId).IsBulkSelectionIgnored = true;

        Assert.Equal(new[] { baseline[1].GroupId, baseline[3].GroupId, baseline[4].GroupId }.Order(),
            vm.GetCommunityAcademicGroups().Select(group => group.Id).Order());
    }

    [Fact]
    public void EyeToggleImmediatelyRemovesBothKindsOfGroupsFromAutomaticSchedulesAndRestoresThem()
    {
        using var vm = Create();
        vm.ConfigureConversationGrouping("account-a", new Preferences());
        var officialId = Assert.Single(vm.GetAcademicGroups()).Id;
        var communityIds = vm.GetCommunityAcademicGroups().Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        var official = vm.Groups.Single(group => group.GroupId == officialId);
        var community = vm.Groups.First(group => communityIds.Contains(group.GroupId));
        var changes = 0;
        vm.AcademicGroupsChanged += () => changes++;

        official.IsBulkSelectionIgnored = true;
        Assert.Empty(vm.GetAcademicGroups());
        community.IsBulkSelectionIgnored = true;
        Assert.DoesNotContain(vm.GetCommunityAcademicGroups(), group => group.Id == community.GroupId);
        Assert.Equal(2, changes);
        official.IsSelected = true;
        community.IsSelected = true;
        Assert.Empty(vm.GetAcademicGroups());
        Assert.DoesNotContain(vm.GetCommunityAcademicGroups(), group => group.Id == community.GroupId);

        official.IsBulkSelectionIgnored = false;
        community.IsBulkSelectionIgnored = false;
        Assert.Equal(officialId, Assert.Single(vm.GetAcademicGroups()).Id);
        Assert.Equal(communityIds.Order(), vm.GetCommunityAcademicGroups().Select(group => group.Id).Order());
        Assert.Equal(4, changes);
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
    public async Task GroupMovesRemainInteractiveAndClosingDrainWritesTheLatestSnapshot()
    {
        var preferences = new DeferredPreferences();
        using var vm = Create();
        vm.ConfigureConversationGrouping("account-a", preferences);
        try
        {
            await preferences.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var assignment = vm.GroupingAssignments[0];
            assignment.SelectedCategory = vm.ConversationCategories.Single(category => category.Id == "clubs");
            var latest = vm.ConversationCategories.Single(category => category.Id == "social");
            assignment.SelectedCategory = latest;
            latest.IsExpanded = false;

            Assert.Same(latest, assignment.SelectedCategory);
            var closing = preferences.DrainAsync();
            Assert.False(closing.IsCompleted);

            preferences.AllowWrite.Set();
            await closing.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, preferences.Writes.Count);
            var saved = preferences.Writes[^1];
            Assert.Equal(latest.Id, saved.Assignments[assignment.Conversation.GroupId]);
            Assert.Contains(latest.Id, saved.CollapsedCategoryIds);
        }
        finally
        {
            preferences.AllowWrite.Set();
            await preferences.DrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
            preferences.AllowWrite.Dispose();
        }
    }

    [Fact]
    public void GroupingDragKeepsCardsOpenAndCancelOrSameGroupDoesNotSave()
    {
        var preferences = new Preferences();
        using var vm = Create();
        vm.ConfigureConversationGrouping("account-a", preferences);
        vm.NewCategoryName = "空分组";
        vm.CreateCategoryCommand.Execute(null);
        var assignment = vm.GroupingAssignments[0];
        var source = assignment.SelectedCategory;
        var sourceCard = vm.SettingsGroupingRows.Single(row => ReferenceEquals(row.Category, source));
        sourceCard.IsExpanded = true;
        vm.SettingsGroupingRows.Single(row => row.Category.Name == "空分组").IsExpanded = false;
        var before = vm.SettingsGroupingRows.ToArray();
        var saves = preferences.SaveCalls;

        Assert.True(vm.BeginGroupingDrag(assignment));
        Assert.Equal(vm.ConversationCategoryChoices.Count, vm.SettingsGroupingRows.Count);
        Assert.Same(sourceCard, Assert.Single(vm.SettingsGroupingRows, row => row.IsExpanded));
        Assert.Contains(vm.SettingsGroupingRows, row => row.Category.Name == "空分组" && row.MemberCount == 0);
        Assert.True(sourceCard.IsExpanded);
        Assert.False(vm.CanDropGroupingAssignment(assignment, source));
        vm.FinishGroupingDrag(assignment, source);
        Assert.Equal(before, vm.SettingsGroupingRows);
        Assert.Equal(saves, preferences.SaveCalls);

        Assert.True(vm.BeginGroupingDrag(assignment));
        vm.FinishGroupingDrag(assignment, null);
        Assert.Equal(before, vm.SettingsGroupingRows);
        Assert.Equal(saves, preferences.SaveCalls);
        Assert.Same(source, assignment.SelectedCategory);
    }

    [Fact]
    public void GroupingDropMovesIntoAnEmptyCardAndKeepsSidebarExpansionIndependent()
    {
        var preferences = new Preferences();
        using var vm = Create();
        vm.ConfigureConversationGrouping("account-a", preferences);
        vm.NewCategoryName = "空分组";
        vm.CreateCategoryCommand.Execute(null);
        var target = vm.SelectedManagedCategory!;
        target.IsExpanded = false;
        var unrelated = vm.ConversationCategories.Single(item => item.Id == "social");
        unrelated.IsExpanded = false;
        var assignment = vm.GroupingAssignments[0];
        var source = assignment.SelectedCategory;
        var sourceCard = vm.SettingsGroupingRows.Single(row => ReferenceEquals(row.Category, source));
        var targetCard = vm.SettingsGroupingRows.Single(row => ReferenceEquals(row.Category, target));
        var unrelatedCard = vm.SettingsGroupingRows.Single(row => ReferenceEquals(row.Category, unrelated));
        sourceCard.IsExpanded = true;
        targetCard.IsExpanded = false;

        Assert.True(vm.BeginGroupingDrag(assignment));
        Assert.True(vm.CanDropGroupingAssignment(assignment, target));
        vm.FinishGroupingDrag(assignment, target);

        Assert.Same(target, assignment.SelectedCategory);
        Assert.True(sourceCard.IsExpanded);
        Assert.True(targetCard.IsExpanded);
        Assert.False(unrelatedCard.IsExpanded);
        Assert.Contains(assignment, targetCard.Members);
        Assert.DoesNotContain(assignment, sourceCard.Members);
        var saved = preferences.States["account-a"];
        Assert.Equal(target.Id, saved.Assignments[assignment.Conversation.GroupId]);
        Assert.Contains(target.Id, saved.CollapsedCategoryIds);
        Assert.Contains(unrelated.Id, saved.CollapsedCategoryIds);
    }

    [Fact]
    public void GroupingCardsStartCollapsedAndPersistIndependentRenameAndIgnoreActions()
    {
        var preferences = new Preferences();
        using var vm = Create();
        vm.ConfigureConversationGrouping("account-a", preferences);
        Assert.All(vm.SettingsGroupingRows, row => Assert.False(row.IsExpanded));
        var academic = vm.SettingsGroupingRows.Single(row => row.Category.Id == "academic");
        var clubs = vm.SettingsGroupingRows.Single(row => row.Category.Id == "clubs");
        var group = academic.Members.Single().Conversation;
        clubs.NameDraft = academic.Category.Name;
        Assert.False(clubs.RenameCommand.CanExecute(null));
        academic.NameDraft = "课程通知";
        Assert.True(academic.RenameCommand.CanExecute(null));
        academic.RenameCommand.Execute(null);
        Assert.Equal("课程通知", academic.Category.Name);
        Assert.True(clubs.RenameCommand.CanExecute(null));

        group.IsBulkSelectionIgnored = true;
        Assert.Contains(group.GroupId, preferences.States["account-a"].BulkIgnoredGroupIds);
        Assert.Same(group, academic.Members.Single().Conversation);
        group.IsBulkSelectionIgnored = false;
        Assert.DoesNotContain(group.GroupId, preferences.States["account-a"].BulkIgnoredGroupIds);
        Assert.Equal("课程通知", preferences.States["account-a"].Categories.Single(item => item.Id == "academic").Name);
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
    public void BothBulkSelectPathsSkipIgnoredGroupsWhileManualSelectionAndClearingStillWork()
    {
        using var vm = Create();
        var ignored = vm.Groups[0];
        var friend = vm.Groups.Single(item => !item.IsGroup);
        ignored.IsSelected = true;
        ignored.IsBulkSelectionIgnored = true;
        Assert.False(ignored.IsSelected);
        Assert.Contains(vm.SidebarRows, row => ReferenceEquals(row.Conversation, ignored));
        friend.IsBulkSelectionIgnored = true;
        Assert.False(friend.IsBulkSelectionIgnored);

        var category = vm.ConversationCategories.Single(item => item.Id == "academic");
        category.SelectAllCommand.Execute(null);
        Assert.False(ignored.IsSelected);
        vm.SelectAllConversationsCommand.Execute(null);
        Assert.False(ignored.IsSelected);
        Assert.Equal(vm.Groups.Count - 1, vm.SelectedCount);

        ignored.IsSelected = true;
        vm.SelectAllConversationsCommand.Execute(null);
        Assert.True(ignored.IsSelected);
        category.ClearSelectionCommand.Execute(null);
        Assert.False(ignored.IsSelected);
        ignored.IsSelected = true;
        vm.ClearConversationSelectionCommand.Execute(null);
        Assert.Equal(0, vm.SelectedCount);

        ignored.IsBulkSelectionIgnored = false;
        category.SelectAllCommand.Execute(null);
        Assert.True(ignored.IsSelected);
    }

    [Fact]
    public void BulkIgnoreIsRestoredForTheSameAccountAfterTheGroupLeavesAndReturns()
    {
        var preferences = new Preferences();
        var session = new Session();
        var group = session.Catalog[0];
        using (var original = Create(session))
        {
            original.ConfigureConversationGrouping("account-a", preferences);
            original.Groups[0].IsBulkSelectionIgnored = true;
        }

        using var restored = Create(session);
        restored.ConfigureConversationGrouping("account-a", preferences);
        Assert.True(restored.Groups[0].IsBulkSelectionIgnored);
        session.Emit(session.Catalog.Skip(1).ToArray());
        session.Emit(session.Catalog);
        var returned = restored.Groups.Single(item => item.GroupId == group.GroupId);
        Assert.True(returned.IsBulkSelectionIgnored);
        restored.ConfigureConversationGrouping("account-b", preferences);
        Assert.False(returned.IsBulkSelectionIgnored);
        restored.ConfigureConversationGrouping("account-a", preferences);
        Assert.True(returned.IsBulkSelectionIgnored);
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
    public void FoldingSidebarCategoryOnlyRemovesItsMembersAndExpandingReusesTheirRows()
    {
        var catalog = new Session().Catalog;
        using var vm = Create(new Session { Catalog = [.. catalog, Group(7, "物理课程群")] });
        var category = vm.ConversationCategories.Single(item => item.Id == "academic");
        var source = vm.SidebarRows;
        var before = source.ToArray();
        var memberRows = before.Skip(1).Take(2).ToArray();
        var changes = new List<NotifyCollectionChangedEventArgs>();
        Assert.IsAssignableFrom<INotifyCollectionChanged>(source).CollectionChanged += (_, args) => changes.Add(args);
        var academicChanges = 0;
        vm.AcademicGroupsChanged += () => academicChanges++;

        category.IsExpanded = false;

        Assert.Same(source, vm.SidebarRows);
        Assert.Equal(before.Except(memberRows), source);
        Assert.Equal(memberRows.Reverse(), changes.Select(change =>
        {
            Assert.Equal(NotifyCollectionChangedAction.Remove, change.Action);
            return Assert.IsType<ConversationSidebarRowViewModel>(Assert.Single(change.OldItems!));
        }));
        changes.Clear();

        category.IsExpanded = true;

        Assert.Same(source, vm.SidebarRows);
        Assert.Equal(before, source);
        Assert.Equal(memberRows, changes.Select(change =>
        {
            Assert.Equal(NotifyCollectionChangedAction.Add, change.Action);
            return Assert.IsType<ConversationSidebarRowViewModel>(Assert.Single(change.NewItems!));
        }));
        Assert.Equal(0, academicChanges);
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

    [Fact]
    public void EachConversationDecidesWhetherItsImagesAndFilesGoToTheModelOfficialGroupsStartOn()
    {
        var session = new Session(); var preferences = new Preferences();
        using (var vm = Create(session))
        {
            vm.ConfigureConversationGrouping("account-a", preferences);
            var official = vm.Groups.Single(item => item.DisplayName == "2026级通知群");
            var water = vm.Groups.Single(item => item.DisplayName == "迎新民间群");
            var teacher = vm.Groups.Single(item => item.DisplayName == "老师");
            Assert.True(official.IsMediaAssociated);
            Assert.All(vm.Groups.Where(item => item != official), item => Assert.False(item.IsMediaAssociated));

            // Only selected conversations that are associated count for a question.
            Assert.False(vm.SelectionHasMediaAssociation);
            water.IsSelected = true;
            Assert.False(vm.SelectionHasMediaAssociation);
            official.IsSelected = true;
            Assert.True(vm.SelectionHasMediaAssociation);
            Assert.Equal(new[] { official.GroupId }, vm.SelectedMediaGroupIds);

            // The sidebar icon changes it; private chats can be associated too.
            water.IsMediaAssociated = true; teacher.IsMediaAssociated = true; official.IsMediaAssociated = false;
            Assert.Equal(new[] { water.GroupId }, vm.SelectedMediaGroupIds);
            var saved = preferences.States["account-a"].MediaAssociations;
            Assert.Equal(3, saved.Count);
            Assert.Equal(ConversationMediaMode.All, saved[water.GroupId]); Assert.Equal(ConversationMediaMode.All, saved[teacher.GroupId]);
            Assert.Equal(ConversationMediaMode.None, saved[official.GroupId]);

            // The icon cycles 不给 → 按需读取 → 全部附上 → 不给; only 全部附上 attaches with the question.
            official.CycleMediaModeCommand.Execute(null);
            Assert.Equal(ConversationMediaMode.OnDemand, official.MediaMode);
            Assert.Equal(new[] { water.GroupId, official.GroupId }.Order(), vm.SelectedMediaGroupIds.Order());
            Assert.Equal(new[] { water.GroupId }, vm.SelectedAttachAllGroupIds);
            Assert.Equal(ConversationMediaMode.OnDemand, preferences.States["account-a"].MediaAssociations[official.GroupId]);
            official.CycleMediaModeCommand.Execute(null);
            Assert.Equal(ConversationMediaMode.All, official.MediaMode);
            Assert.Equal("图片和文件 · 全部附上", official.MediaAssociationToolTip);

            // Choosing the default again drops the explicit choice, so the conversation follows its category.
            Assert.DoesNotContain(official.GroupId, preferences.States["account-a"].MediaAssociations.Keys);
        }

        using var restarted = Create(session);
        restarted.ConfigureConversationGrouping("account-a", preferences);
        Assert.True(restarted.Groups.Single(item => item.DisplayName == "迎新民间群").IsMediaAssociated);
        Assert.True(restarted.Groups.Single(item => item.DisplayName == "老师").IsMediaAssociated);
        Assert.True(restarted.Groups.Single(item => item.DisplayName == "2026级通知群").IsMediaAssociated);
        Assert.False(restarted.Groups.Single(item => item.DisplayName == "南大摄协").IsMediaAssociated);
    }

    [Fact]
    public void APaperclipChangedInAnotherChatWindowIsSavedByTheWorkspaceOwnerAndShared()
    {
        var session = new Session(); var preferences = new Preferences();
        using var primary = Create(session);
        primary.ConfigureConversationGrouping("account-a", preferences);
        using var child = Create(session);
        child.CopyChatGroupingFrom(primary);
        child.ConfigureMediaAssociationOwner(primary);
        var shared = 0;
        primary.MediaAssociationsChanged += () => shared++;

        var water = child.Groups.Single(item => item.DisplayName == "迎新民间群");
        water.IsMediaAssociated = true;

        Assert.True(primary.Groups.Single(item => item.GroupId == water.GroupId).IsMediaAssociated);
        Assert.Equal(ConversationMediaMode.All, preferences.States["account-a"].MediaAssociations[water.GroupId]);
        Assert.Equal(1, shared);
        // The shared state reaches the other windows; their own expanded categories are kept.
        child.CopyChatGroupingFrom(primary, preserveLocalChoices: true);
        Assert.True(water.IsMediaAssociated);
    }

    [Fact]
    public void ACategoryIconCyclesAllItsConversationsThroughTheThreeModesAndShowsAMixedState()
    {
        var preferences = new Preferences();
        using var vm = Create();
        vm.ConfigureConversationGrouping("account-a", preferences);
        var academic = vm.ConversationCategories.Single(item => item.Id == "academic");
        var social = vm.ConversationCategories.Single(item => item.Id == "social");
        Assert.Equal(ConversationMediaMode.All, academic.MediaMode);
        Assert.Equal(ConversationMediaMode.None, social.MediaMode);

        social.ToggleMediaAssociationCommand.Execute(null);
        Assert.Equal(ConversationMediaMode.OnDemand, social.MediaMode);
        Assert.Equal(ConversationMediaMode.OnDemand, vm.Groups.Single(item => item.DisplayName == "迎新民间群").MediaMode);

        // Moving an official group without an explicit choice to another category follows the new category.
        var official = vm.GroupingAssignments.Single(item => item.Conversation.DisplayName == "2026级通知群");
        var clubs = vm.ConversationCategories.Single(item => item.Id == "clubs");
        official.SelectedCategory = clubs;
        Assert.Equal(ConversationMediaMode.None, official.Conversation.MediaMode);
        Assert.Equal(2, clubs.Count);
        Assert.Equal(0, clubs.MediaAssociatedCount);

        vm.Groups.Single(item => item.DisplayName == "南大摄协").MediaMode = ConversationMediaMode.All;
        Assert.Null(clubs.MediaMode);
        Assert.Equal("图片和文件 · 本组设置不一", clubs.MediaAssociationToolTip);
        clubs.ToggleMediaAssociationCommand.Execute(null);
        Assert.Equal(ConversationMediaMode.OnDemand, clubs.MediaMode);
        clubs.ToggleMediaAssociationCommand.Execute(null);
        Assert.Equal(ConversationMediaMode.All, clubs.MediaMode);
        clubs.ToggleMediaAssociationCommand.Execute(null);
        Assert.Equal(ConversationMediaMode.None, clubs.MediaMode);
        Assert.False(preferences.States["account-a"].MediaAssociations.ContainsKey(official.Conversation.GroupId));
    }

    [Fact]
    public void BackgroundSavingCoversEveryVisibleConversationAndOnlyOfficialGroupsAreProtectedFromRolling()
    {
        using var vm = Create();
        var official = vm.Groups.Single(item => item.DisplayName == "2026级通知群").GroupId;

        Assert.Equal(vm.Groups.Count, vm.GetAutomaticAttachmentScopes().Count);
        // Name guesses never decide what the rolling limit may delete: nothing is protected (or removed) before the
        // saved grouping has loaded.
        Assert.Null(vm.GetProtectedAttachmentScopes());
        var preferences = new Preferences();
        var water = vm.Groups.Single(item => item.DisplayName == "迎新民间群").GroupId;
        var saved = ConversationGroupingDefaults.CreateState();
        preferences.States["account-a"] = saved with
        {
            Assignments = new Dictionary<string, string>(saved.Assignments) { [water] = "academic" }
        };
        vm.ConfigureConversationGrouping("account-a", preferences);
        Assert.Equal(new[] { official, water }.Order(), vm.GetProtectedAttachmentScopes()!.Order());
        // A hidden conversation is left out like other automatic work.
        var hidden = vm.Groups.First(item => item.IsGroup && item.GroupId != official);
        hidden.IsBulkSelectionIgnored = true;
        Assert.DoesNotContain(hidden.GroupId, vm.GetAutomaticAttachmentScopes());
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
    private sealed class DeferredPreferences : IConversationGroupingPreferences
    {
        private readonly PreferenceSaveQueue<ConversationGroupingState> _queue;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim AllowWrite { get; } = new();
        public List<ConversationGroupingState> Writes { get; } = [];

        public DeferredPreferences() => _queue = new(static (_, latest) => latest, (_, state) =>
        {
            if (Writes.Count == 0)
            {
                Started.SetResult();
                if (!AllowWrite.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            Writes.Add(state);
        });

        public ConversationGroupingState Load(string accountKey) => ConversationGroupingDefaults.CreateState();
        public void Save(string accountKey, ConversationGroupingState state) => throw new InvalidOperationException("Prefer the queued write.");
        public Task SaveAsync(string accountKey, ConversationGroupingState state) => _queue.Enqueue(accountKey, state);
        public Task DrainAsync() => _queue.DrainAsync();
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
