using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

// Whether a question gets the review pass follows the selection: on when any selected group chat's rule group (群组规则)
// has 提问时复核回答 on. Without rule groups (an additional window before they load, tests) the earlier official/other
// defaults apply. The "+" menu can still change it for the next question; a change of the default applies it again.
// Images and files are not decided here: they follow each conversation's sidebar icon (MediaAssociation).
public sealed partial class MainWindowViewModel
{
    private QuestionMaterialDefaults _questionDefaults = new();
    private Action<QuestionMaterialDefaults>? _saveQuestionDefaults;
    private bool _evidenceReviewEnabled = true;
    private bool? _defaultsAppliedForOfficial;
    private Func<IReadOnlyList<(string GroupId, string CategoryId)>, bool>? _reviewDefaultFor;
    private bool _questionDefaultsConfigured;
    private string _questionDefaultsStatus = string.Empty;
    private QuestionPlacementSetting _questionPlacement = new();
    public QuestionPlacementSetting QuestionPlacement
    {
        get => _questionPlacement;
        internal set => SetProperty(ref _questionPlacement, value);
    }
    internal bool QuestionAfterMaterials => QuestionPlacement.SelectedIndex == 1;

    /// <summary>Per question: check each segment's findings against the source once more. One more request per segment.</summary>
    public bool EvidenceReviewEnabled { get => _evidenceReviewEnabled; set => SetProperty(ref _evidenceReviewEnabled, value); }

    public bool OfficialReviewByDefault { get => _questionDefaults.OfficialReview; set => SaveQuestionDefaults(_questionDefaults with { OfficialReview = value }); }
    public bool OtherReviewByDefault { get => _questionDefaults.OtherReview; set => SaveQuestionDefaults(_questionDefaults with { OtherReview = value }); }
    public string QuestionDefaultsStatus { get => _questionDefaultsStatus; private set => SetProperty(ref _questionDefaultsStatus, value); }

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

    public void ConfigureQuestionDefaults(QuestionMaterialDefaults defaults, Action<QuestionMaterialDefaults>? save)
    {
        _questionDefaults = defaults ?? new();
        _saveQuestionDefaults = save;
        _questionDefaultsConfigured = true;
        _defaultsAppliedForOfficial = null;
        foreach (var name in DefaultPropertyNames) OnPropertyChanged(name);
        ApplyQuestionDefaults(force: true);
        AutomaticAttachmentScopesChanged?.Invoke();
    }

    /// <summary>Rule groups decide the default review: called with the selected group chats and their categories.</summary>
    internal void ConfigureReviewDefaults(Func<IReadOnlyList<(string GroupId, string CategoryId)>, bool> reviewDefaultFor)
    {
        _reviewDefaultFor = reviewDefaultFor ?? throw new ArgumentNullException(nameof(reviewDefaultFor));
        ApplyQuestionDefaults();
    }

    /// <summary>After a rule group changed: a different default for the current selection applies at once.</summary>
    internal void RefreshReviewDefaults() => ApplyQuestionDefaults();

    /// <summary>Default review follows the workflow's rule groups and is applied again whenever they change.</summary>
    internal void UseRuleGroupReviewDefaults(Services.AcademicWorkflow.AcademicWorkflowController workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var dispatcher = System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread);
        void Changed()
        {
            if (_disposed) return;
            if (dispatcher is null || dispatcher.CheckAccess()) RefreshReviewDefaults();
            else dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => { if (!_disposed) RefreshReviewDefaults(); }));
        }
        workflow.Changed += Changed;
        _lifetime.Token.Register(() => workflow.Changed -= Changed);
        ConfigureReviewDefaults(workflow.ReviewsAnswersFor);
    }

    internal bool SelectionIncludesOfficialGroup =>
        Groups.Any(group => group.IsSelected && group.IsGroup && CategoryId(group) == "academic");

    // Called whenever the selection changes. Only a change of kind (official present or not) resets the
    // checkboxes, so ticking one more group of the same kind keeps what the user just chose.
    private void ApplyQuestionDefaults(bool force = false)
    {
        // Until the saved defaults are loaded the checkboxes keep their initial values.
        if (!_questionDefaultsConfigured) return;
        var review = ReviewDefaultForSelection();
        if (!force && _defaultsAppliedForOfficial == review) return;
        _defaultsAppliedForOfficial = review;
        EvidenceReviewEnabled = review;
    }

    private bool ReviewDefaultForSelection()
    {
        if (_reviewDefaultFor is { } rules)
        {
            try
            {
                return rules(Groups.Where(group => group.IsSelected && group.IsGroup)
                    .Select(group => (group.GroupId, CategoryId(group))).ToArray());
            }
            catch (Exception) { /* Rule groups not readable: fall back to the earlier defaults. */ }
        }
        return _questionDefaults.For(SelectionIncludesOfficialGroup).Review;
    }

    private void SaveQuestionDefaults(QuestionMaterialDefaults next)
    {
        if (next == _questionDefaults) return;
        try
        {
            _saveQuestionDefaults?.Invoke(next);
            _questionDefaults = next;
            QuestionDefaultsStatus = string.Empty;
        }
        catch (Exception)
        {
            QuestionDefaultsStatus = "默认选项未能保存，本次运行仍按原设置。";
        }
        foreach (var name in DefaultPropertyNames) OnPropertyChanged(name);
        ApplyQuestionDefaults(force: true);
        AutomaticAttachmentScopesChanged?.Invoke();
    }

    private static readonly string[] DefaultPropertyNames = [nameof(OfficialReviewByDefault), nameof(OtherReviewByDefault)];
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
