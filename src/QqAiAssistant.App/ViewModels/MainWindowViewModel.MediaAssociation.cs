using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

// How each conversation gives its QQ images and files to the model is set with the sidebar icon, which cycles
// 不给 → 按需读取 → 全部附上. Official ("通知与学业") groups start at 全部附上 and everything else at 不给;
// only choices that differ from that are saved, so a conversation without one follows its category.
// A question reads images and files only from conversations that are selected and not set to 不给.
public sealed partial class MainWindowViewModel
{
    private readonly Dictionary<string, ConversationMediaMode> _mediaAssociations = new(StringComparer.Ordinal);
    private bool _applyingMediaAssociation;
    // Set on an additional chat window: the workspace owner saves the choice and shares it with every window.
    private Action<IReadOnlyDictionary<string, ConversationMediaMode>>? _shareMediaAssociations;

    /// <summary>Raised after a paperclip choice changed, so the other chat windows show the same choice.</summary>
    internal event Action? MediaAssociationsChanged;

    internal void ConfigureMediaAssociationOwner(MainWindowViewModel owner) =>
        _shareMediaAssociations = ReferenceEquals(owner, this) ? null : owner.ApplySharedMediaAssociations;

    // Called on the workspace owner with the choices made in another window.
    private void ApplySharedMediaAssociations(IReadOnlyDictionary<string, ConversationMediaMode> choices)
    {
        if (_disposed) return;
        _applyingMediaAssociation = true;
        try
        {
            foreach (var (groupId, mode) in choices)
                if (Groups.FirstOrDefault(group => group.GroupId == groupId) is { } group)
                {
                    group.MediaMode = mode;
                    RememberMediaAssociation(group);
                }
        }
        finally { _applyingMediaAssociation = false; }
        MediaAssociationsSaved();
    }

    private void MediaAssociationsSaved()
    {
        SaveConversationGrouping();
        RefreshMediaAssociationCounts();
        OnPropertyChanged(nameof(SelectionHasMediaAssociation));
        MediaAssociationsChanged?.Invoke();
    }

    /// <summary>Selected conversations whose QQ images and files the next question may read, in either mode.</summary>
    internal IReadOnlySet<string> SelectedMediaGroupIds => Groups
        .Where(group => group.IsSelected && group.IsMediaAssociated)
        .Select(group => group.GroupId).ToHashSet(StringComparer.Ordinal);

    /// <summary>The selected conversations set to 全部附上, a subset of <see cref="SelectedMediaGroupIds"/>.</summary>
    internal IReadOnlySet<string> SelectedAttachAllGroupIds => Groups
        .Where(group => group.IsSelected && group.MediaMode == ConversationMediaMode.All)
        .Select(group => group.GroupId).ToHashSet(StringComparer.Ordinal);

    /// <summary>True when at least one selected conversation gives its images and files to the model.</summary>
    public bool SelectionHasMediaAssociation => Groups.Any(group => group.IsSelected && group.IsMediaAssociated);

    private ConversationMediaMode DefaultMediaAssociation(GroupOptionViewModel conversation) =>
        conversation.IsGroup && CategoryId(conversation) == "academic" ? ConversationMediaMode.All : ConversationMediaMode.None;

    private void LoadMediaAssociations(IReadOnlyDictionary<string, ConversationMediaMode> saved)
    {
        _mediaAssociations.Clear();
        foreach (var item in saved) _mediaAssociations[item.Key] = item.Value;
    }

    // After any change of category or catalog: a conversation without an explicit choice follows its category.
    private void ApplyMediaAssociations()
    {
        _applyingMediaAssociation = true;
        try
        {
            foreach (var group in Groups)
                group.MediaMode = _mediaAssociations.TryGetValue(group.GroupId, out var mode)
                    ? mode : DefaultMediaAssociation(group);
        }
        finally { _applyingMediaAssociation = false; }
    }

    private void UpdateMediaAssociation(GroupOptionViewModel group)
    {
        if (_applyingMediaAssociation || _disposed) return;
        RememberMediaAssociation(group);
        if (_shareMediaAssociations is { } share)
        {
            share(new Dictionary<string, ConversationMediaMode> { [group.GroupId] = group.MediaMode });
            RefreshMediaAssociationCounts();
            OnPropertyChanged(nameof(SelectionHasMediaAssociation));
        }
        else MediaAssociationsSaved();
    }

    private void RememberMediaAssociation(GroupOptionViewModel group)
    {
        if (group.MediaMode == DefaultMediaAssociation(group)) _mediaAssociations.Remove(group.GroupId);
        else _mediaAssociations[group.GroupId] = group.MediaMode;
    }

    private void SetCategoryMediaAssociation(string categoryId, ConversationMediaMode mode)
    {
        if (_disposed) return;
        var changed = new Dictionary<string, ConversationMediaMode>(StringComparer.Ordinal);
        _applyingMediaAssociation = true;
        try
        {
            foreach (var conversation in FilteredConversations.Where(item => CategoryId(item) == categoryId))
            {
                conversation.MediaMode = mode;
                RememberMediaAssociation(conversation);
                changed[conversation.GroupId] = mode;
            }
        }
        finally { _applyingMediaAssociation = false; }
        if (_shareMediaAssociations is { } share)
        {
            share(changed);
            RefreshMediaAssociationCounts();
            OnPropertyChanged(nameof(SelectionHasMediaAssociation));
        }
        else MediaAssociationsSaved();
    }

    private void RefreshMediaAssociationCounts()
    {
        if (!_groupingInitialized) return;
        foreach (var category in _conversationCategories.Append(_friendsCategory!))
        {
            var members = FilteredConversations.Where(item => CategoryId(item) == category.Id).ToArray();
            var modes = members.Select(item => item.MediaMode).Distinct().ToArray();
            category.UpdateMediaModes(members.Count(item => item.IsMediaAssociated),
                modes.Length switch { 0 => ConversationMediaMode.None, 1 => modes[0], _ => null });
        }
    }
}
