using System.Collections.ObjectModel;
using QqAiAssistant.App.Models;

namespace QqAiAssistant.App.ViewModels;

public sealed class GroupOptionViewModel : ObservableObject
{
    private static readonly IReadOnlyList<GroupCollectionModeChoice> Modes =
        new ReadOnlyCollection<GroupCollectionModeChoice>(
        [
            new(GroupCollectionMode.None, "不处理"),
            new(GroupCollectionMode.BackfillOnOpen, "打开后补查（实验性）"),
            new(GroupCollectionMode.Continuous, "持续采集")
        ]);

    private GroupCollectionMode _collectionMode;

    public GroupOptionViewModel(
        string groupId,
        string displayName,
        string? groupNumber = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);

        GroupId = groupId.Trim();
        DisplayName = displayName.Trim();
        MaskedNumber = CreateMaskedNumber(groupNumber);
    }

    public string GroupId { get; }

    public string DisplayName { get; }

    public string MaskedNumber { get; }

    public string EnableAutomationName => $"启用 {DisplayName}";

    public string ModeAutomationName => $"选择 {DisplayName} 的处理模式";

    public IReadOnlyList<GroupCollectionModeChoice> AvailableModes => Modes;

    public GroupCollectionMode CollectionMode
    {
        get => _collectionMode;
        set
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            var wasSelected = IsSelected;
            if (!SetProperty(ref _collectionMode, value))
            {
                return;
            }

            OnPropertyChanged(nameof(SelectedModeChoice));
            OnPropertyChanged(nameof(ModeLabel));
            OnPropertyChanged(nameof(ModeHint));
            if (wasSelected != IsSelected)
            {
                OnPropertyChanged(nameof(IsSelected));
            }
        }
    }

    public GroupCollectionModeChoice SelectedModeChoice
    {
        get => Modes.Single(choice => choice.Mode == CollectionMode);
        set
        {
            if (value is not null)
            {
                CollectionMode = value.Mode;
            }
        }
    }

    public bool IsSelected
    {
        get => CollectionMode != GroupCollectionMode.None;
        set
        {
            if (value == IsSelected)
            {
                return;
            }

            CollectionMode = value
                ? GroupCollectionMode.BackfillOnOpen
                : GroupCollectionMode.None;
        }
    }

    public string ModeLabel => SelectedModeChoice.Label;

    public string ModeHint => CollectionMode switch
    {
        GroupCollectionMode.None =>
            "不处理：不会补查或持续收录这个群的新数据。",
        GroupCollectionMode.BackfillOnOpen =>
            "打开后补查（实验性）：仅在客户端打开且 QQ/NapCat 可提供历史时尽力翻找，历史可能不完整。",
        GroupCollectionMode.Continuous =>
            "持续采集：只有电脑、QQ、NapCat 与采集程序保持运行时，才会记录新消息。",
        _ => throw new InvalidOperationException("Unknown group collection mode.")
    };

    private static string CreateMaskedNumber(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "群号：未提供（脱敏样例）";
        }

        var digits = new string(value.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length < 4)
        {
            return "群号：未提供（脱敏样例）";
        }

        var suffix = digits[^4..];
        return $"群号末四位：{suffix}";
    }
}
