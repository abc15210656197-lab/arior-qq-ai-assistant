namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private QuestionPlacementSetting _questionPlacement = new();
    public QuestionPlacementSetting QuestionPlacement
    {
        get => _questionPlacement;
        internal set => SetProperty(ref _questionPlacement, value);
    }
    internal bool QuestionAfterMaterials => QuestionPlacement.SelectedIndex == 1;

    /// <summary>Raised when the set of conversations whose QQ images and files are saved in the background may have changed.</summary>
    internal event Action? AutomaticAttachmentScopesChanged;

    /// <summary>
    /// Conversations whose QQ images and files are downloaded and kept locally in the background: every conversation
    /// (the user chose this on 11-15) except hidden (eye-off) ones, which are left out like other automatic work and
    /// stay queued. Copies outside <see cref="GetProtectedAttachmentScopes"/> are kept within the rolling limit.
    /// </summary>
    internal IReadOnlySet<string> GetAutomaticAttachmentScopes() => Groups
        .Where(group => !group.IsBulkSelectionIgnored)
        .Select(group => group.GroupId).ToHashSet(StringComparer.Ordinal);

    /// <summary>Official ("通知与学业") groups: their saved images and files are never removed by the rolling limit.</summary>
    /// Null until the user's saved grouping has loaded (and after it failed to load): name guesses must never decide
    /// which saved originals the rolling limit may delete.
    internal IReadOnlySet<string>? GetProtectedAttachmentScopes() => !_groupingPersistenceAvailable ? null : Groups
        .Where(group => group.IsGroup && CategoryId(group) == "academic")
        .Select(group => group.GroupId).ToHashSet(StringComparer.Ordinal);
}

/// <summary>The workspace and its chat windows share one immediately saved question placement.</summary>
public sealed class QuestionPlacementSetting(bool afterMaterials = false, Action<bool>? save = null) : ObservableObject
{
    private int _selectedIndex = afterMaterials ? 1 : 0;
    private string _saveError = string.Empty;

    public string SaveError { get => _saveError; private set => SetProperty(ref _saveError, value); }
    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if (value is not (0 or 1) || value == _selectedIndex) return;
            try
            {
                save?.Invoke(value == 1);
                _selectedIndex = value;
                SaveError = string.Empty;
            }
            catch (Exception)
            {
                SaveError = "提示词顺序未能保存，请重试。";
            }
            OnPropertyChanged();
        }
    }
}
