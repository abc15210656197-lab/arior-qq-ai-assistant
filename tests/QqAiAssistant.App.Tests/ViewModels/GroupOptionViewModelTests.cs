using QqAiAssistant.App.Models;
using QqAiAssistant.App.ViewModels;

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
        Assert.Contains("不会", group.ModeHint, StringComparison.Ordinal);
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
}
