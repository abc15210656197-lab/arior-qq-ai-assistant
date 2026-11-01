using System.Collections.ObjectModel;
using QqAiAssistant.App.Models;
using QqAiAssistant.App.Services;
using QqAiAssistant.Contracts.Messages;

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
    private string _displayName;
    private string? _remark;
    private long _unreadMessages;
    private long _archivedMessages;
    private bool _isCurrent = true;
    public bool HasVerifiedConversation { get; private set; }

    public GroupOptionViewModel(
        string groupId,
        string displayName,
        string? groupNumber = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);

        GroupId = groupId.Trim();
        _displayName = displayName.Trim();
        MaskedNumber = CreateMaskedNumber(groupNumber);
    }

    public GroupOptionViewModel(DesktopGroup conversation)
        : this(conversation.GroupId, conversation.DisplayName, conversation.Conversation?.Identity.PeerId ?? conversation.GroupId)
    {
        Update(conversation);
    }

    public string GroupId { get; }

    public string DisplayName => _displayName;
    public ConversationKind Kind { get; private set; } = ConversationKind.Group;
    public string? Remark => _remark;
    public string NameAndRemark => string.IsNullOrWhiteSpace(Remark) || Remark == DisplayName
        ? DisplayName : $"{Remark}（{DisplayName}）";
    public long UnreadMessages => _unreadMessages;
    public long ArchivedMessages => _archivedMessages;
    public bool IsCurrent => _isCurrent;
    public string ConversationDetail => $"{(Kind == ConversationKind.Private ? "好友 / 私聊" : "群聊")} · 本地未读 {UnreadMessages} · 已存 {ArchivedMessages}" +
        (IsCurrent ? string.Empty : " · 历史会话");

    public void Update(DesktopGroup conversation)
    {
        if (!string.Equals(GroupId, conversation.GroupId, StringComparison.Ordinal))
            throw new ArgumentException("Cannot replace a conversation identity.", nameof(conversation));
        var remark = conversation.Conversation?.Remark;
        var verified = conversation.Conversation is not null;
        var kind = conversation.Conversation?.Identity.Kind ?? ConversationKind.Group;
        var current = conversation.Conversation?.IsCurrent ?? true;
        if (_displayName == conversation.DisplayName && _remark == remark && HasVerifiedConversation == verified &&
            Kind == kind && _unreadMessages == conversation.UnreadMessages &&
            _archivedMessages == conversation.ArchivedMessages && _isCurrent == current) return;

        var previousName = NameAndRemark;
        var previousDetail = ConversationDetail;
        var nameChanged = _displayName != conversation.DisplayName;
        var remarkChanged = _remark != remark;
        var verifiedChanged = HasVerifiedConversation != verified;
        var kindChanged = Kind != kind;
        var unreadChanged = _unreadMessages != conversation.UnreadMessages;
        var archivedChanged = _archivedMessages != conversation.ArchivedMessages;
        var currentChanged = _isCurrent != current;
        _displayName = conversation.DisplayName;
        _remark = remark;
        HasVerifiedConversation = verified;
        Kind = kind;
        _unreadMessages = conversation.UnreadMessages;
        _archivedMessages = conversation.ArchivedMessages;
        _isCurrent = current;
        if (nameChanged)
        {
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(EnableAutomationName));
            OnPropertyChanged(nameof(ModeAutomationName));
        }
        if (remarkChanged) OnPropertyChanged(nameof(Remark));
        if (previousName != NameAndRemark) OnPropertyChanged(nameof(NameAndRemark));
        if (verifiedChanged) OnPropertyChanged(nameof(HasVerifiedConversation));
        if (kindChanged) OnPropertyChanged(nameof(Kind));
        if (unreadChanged) OnPropertyChanged(nameof(UnreadMessages));
        if (archivedChanged) OnPropertyChanged(nameof(ArchivedMessages));
        if (currentChanged) OnPropertyChanged(nameof(IsCurrent));
        if (previousDetail != ConversationDetail) OnPropertyChanged(nameof(ConversationDetail));
    }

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
            "不处理：不作为本次补查 / AI 参考范围；独立的全部会话收件不受此选择影响。",
        GroupCollectionMode.BackfillOnOpen =>
            "打开后补查（实验性）：仅在客户端打开且 QQ/NapCat 可提供历史时尽力翻找，历史可能不完整。",
        GroupCollectionMode.Continuous =>
            "持续采集：请使用“连接并自动收件”或“继续全部收件”；只有电脑、QQ、NapCat 与客户端保持运行时，才会记录新消息。",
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
