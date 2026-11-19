using QqAiAssistant.App.Models;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class GroupOptionViewModelTests
{
    [Fact]
    public void NewGroup_DefaultsToNotProcessedAndNotSelected()
    {
        var group = new GroupOptionViewModel(
            "group-math",
            "高等数学课程群",
            "12345678");

        Assert.Equal(GroupCollectionMode.None, group.CollectionMode);
        Assert.False(group.IsSelected);
        Assert.Equal("不处理", group.ModeLabel);
        Assert.Equal("群号末四位：5678", group.MaskedNumber);
        Assert.Contains("高等数学课程群", group.EnableAutomationName, StringComparison.Ordinal);
        Assert.Contains("高等数学课程群", group.ModeAutomationName, StringComparison.Ordinal);
        Assert.Contains("全部会话收件不受", group.ModeHint, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectionAndModeUseOneUnderlyingState()
    {
        var group = new GroupOptionViewModel("group-math", "高等数学课程群");

        group.IsSelected = true;

        Assert.Equal(GroupCollectionMode.BackfillOnOpen, group.CollectionMode);
        Assert.True(group.IsSelected);
        Assert.Contains("可能不完整", group.ModeHint, StringComparison.Ordinal);

        group.SelectedModeChoice = group.AvailableModes.Single(
            choice => choice.Mode == GroupCollectionMode.Continuous);

        Assert.True(group.IsSelected);
        Assert.Equal(GroupCollectionMode.Continuous, group.CollectionMode);
        Assert.Contains("NapCat", group.ModeHint, StringComparison.Ordinal);
        Assert.Contains("保持运行", group.ModeHint, StringComparison.Ordinal);

        group.IsSelected = false;

        Assert.Equal(GroupCollectionMode.None, group.CollectionMode);
        Assert.False(group.IsSelected);
    }

    [Fact]
    public void AvailableModes_HaveAllThreeChineseChoices()
    {
        var group = new GroupOptionViewModel("group-math", "高等数学课程群");

        Assert.Equal(
            ["不处理", "打开后补查（实验性）", "持续采集"],
            group.AvailableModes.Select(choice => choice.Label));
    }

    [Fact]
    public void MissingNumericGroupNumber_IsNotPresentedAsARealSuffix()
    {
        var group = new GroupOptionViewModel(
            "group-campus-service",
            "校园生活服务群（完全虚构）");

        Assert.Equal("群号：未提供（脱敏样例）", group.MaskedNumber);
    }

    [Fact]
    public void IdenticalCatalogSnapshotDoesNotRaiseAnyPropertyNotifications()
    {
        var descriptor = new ConversationDescriptor(new("55555", ConversationKind.Group, "20001"), "课程群");
        var snapshot = new DesktopGroup(descriptor.Identity.ScopeKey, descriptor.DisplayName, descriptor, 3, 50);
        var group = new GroupOptionViewModel(snapshot);
        var changed = new List<string?>();
        group.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        for (var iteration = 0; iteration < 100; iteration++) group.Update(snapshot with { });

        Assert.Empty(changed);
    }

    [Fact]
    public void CountOnlyUpdateNotifiesOnlyChangedCountAndItsDetail()
    {
        var descriptor = new ConversationDescriptor(new("55555", ConversationKind.Group, "20001"), "课程群");
        var snapshot = new DesktopGroup(descriptor.Identity.ScopeKey, descriptor.DisplayName, descriptor, 3, 50);
        var group = new GroupOptionViewModel(snapshot) { IsSelected = true };
        var changed = new List<string?>();
        group.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        group.Update(snapshot with { ArchivedMessages = 51 });

        Assert.Equal([nameof(GroupOptionViewModel.ArchivedMessages), nameof(GroupOptionViewModel.ConversationDetail)], changed);
        Assert.True(group.IsSelected);
        Assert.Equal(3, group.UnreadMessages);
    }

    [Fact]
    public void SidebarShowsUnsummarizedForGroupsAndNoSummaryCountWhereNothingSummarizes()
    {
        var groupDescriptor = new ConversationDescriptor(new("55555", ConversationKind.Group, "20001"), "课程群");
        var group = new GroupOptionViewModel(new DesktopGroup(groupDescriptor.Identity.ScopeKey, groupDescriptor.DisplayName,
            groupDescriptor, UnreadMessages: 9, ArchivedMessages: 50) { UnsummarizedMessages = 4 });
        Assert.Equal("群聊 · 未总结 4 · 已存 50", group.ConversationDetail);
        Assert.DoesNotContain("未读", group.ConversationDetail);

        var changed = new List<string?>();
        group.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        group.IsBulkSelectionIgnored = true;
        Assert.Equal("群聊 · 已隐藏，不总结 · 已存 50", group.ConversationDetail);
        Assert.Contains(nameof(GroupOptionViewModel.ConversationDetail), changed);

        var friendDescriptor = new ConversationDescriptor(new("55555", ConversationKind.Private, "10002"), "同学");
        var friend = new GroupOptionViewModel(new DesktopGroup(friendDescriptor.Identity.ScopeKey, friendDescriptor.DisplayName,
            friendDescriptor, ArchivedMessages: 12) { UnsummarizedMessages = 12 });
        Assert.Equal("好友 / 私聊 · 已存 12", friend.ConversationDetail);
    }

    [Fact]
    public void RemarkAndCurrentStateUpdateNotifyTheirActualDependenciesAndKeepSelection()
    {
        var identity = new ConversationRef("55555", ConversationKind.Private, "10002");
        var descriptor = new ConversationDescriptor(identity, "同学");
        var group = new GroupOptionViewModel(new(identity.ScopeKey, descriptor.DisplayName, descriptor)) { IsSelected = true };
        var changed = new List<string?>();
        group.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        group.Update(new(identity.ScopeKey, descriptor.DisplayName,
            new ConversationDescriptor(identity, descriptor.DisplayName, "室友", isCurrent: false)));

        Assert.Equal([nameof(GroupOptionViewModel.Remark), nameof(GroupOptionViewModel.NameAndRemark),
            nameof(GroupOptionViewModel.IsCurrent), nameof(GroupOptionViewModel.ConversationDetail)], changed);
        Assert.Equal("室友（同学）", group.NameAndRemark);
        Assert.True(group.IsSelected);
        Assert.False(group.IsCurrent);
    }
}
