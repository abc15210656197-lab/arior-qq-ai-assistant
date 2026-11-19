using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

public partial class AcademicReadingRulesView : UserControl
{
    private const string DragFormat = "Arior.AcademicReadingSource";
    private const int RuleLimit = 24;
    private const int MemberLimit = 256;
    private static readonly ReadingModeChoice[] Modes =
    [
        new(AcademicReadingMode.Official, "立即读取", "有新通知时按立即读取频率整理，可作为正式通知来源。"),
        new(AcademicReadingMode.Community, "定时整理", "按定时整理频率读取，单独来源会标为未获官方确认。"),
        new(AcademicReadingMode.Excluded, "跳过", "这个规则组的群聊不参与通知整理。")
    ];
    private readonly ObservableCollection<RuleDraft> _drafts = [];
    private IReadOnlyList<AcademicReadingRule> _saved = [];
    private ReadingSource[] _sources = [];
    private (ReadingSource Member, FrameworkElement Element, Point Start)? _dragCandidate;
    private RuleDraft? _editingRule;
    private ReadingSource? _dragging;
    private string? _context;
    private IReadOnlyDictionary<string, AcademicReadingRuleScope> _scopes = new Dictionary<string, AcademicReadingRuleScope>();
    private SourceCategory[] _categories = [];
    private bool _saving;

    public AcademicReadingRulesView()
    {
        InitializeComponent();
        RuleMode.ItemsSource = Modes;
        NoReadingSources.Visibility = Visibility.Visible;
        UpdateActions();
    }

    internal Func<IReadOnlyList<AcademicReadingRule>, string, Task>? SaveRequested { get; set; }
    internal Func<string, IReadOnlyList<string>, string, Task>? AuthorizeRequested { get; set; }
    internal bool HasUnsavedChanges => !SameRules(_saved, CurrentRules());
    internal AcademicReadingMode? EditingMode => _editingRule?.Mode;
    internal event Action? EditingModeChanged;

    public UIElement? AutomationSettings
    {
        get => AutomationSettingsHost.Content as UIElement;
        set => AutomationSettingsHost.Content = value;
    }

    internal void ApplySnapshot(AcademicDrawerSnapshot? snapshot, MainWindowViewModel? viewModel)
    {
        var groups = viewModel?.GroupingAssignments.Where(assignment => assignment.Conversation.IsGroup &&
            !assignment.Conversation.IsBulkSelectionIgnored).ToLookup(assignment => assignment.SelectedCategory.Id);
        ReadingSource[] sources = groups is null || viewModel is null ? [] : viewModel.ConversationCategories.SelectMany(category =>
            new[] { new ReadingSource(category.Id, category.Name, category.Id, null, IsCategory: true) }.Concat(groups[category.Id]
                .OrderBy(assignment => assignment.Conversation.NameAndRemark, StringComparer.CurrentCulture)
                .Select(assignment => new ReadingSource(assignment.Conversation.GroupId,
                    assignment.Conversation.NameAndRemark, category.Id, category.Name)))).ToArray();
        _scopes = snapshot?.ReadingScopesByRule ?? new Dictionary<string, AcademicReadingRuleScope>();
        if (!_sources.SequenceEqual(sources))
        {
            _sources = sources;
            var firstLoad = _categories.Length == 0;
            var expanded = _categories.Where(card => card.IsExpanded).Select(card => card.Source.Id).ToHashSet(StringComparer.Ordinal);
            _categories = sources.Where(source => source.IsCategory).Select(category => new SourceCategory(category,
                sources.Where(source => !source.IsCategory && source.CategoryId == category.Id).ToArray())
                { IsExpanded = expanded.Contains(category.Id) }).Where(card => card.Chats.Count != 0).ToArray();
            if (firstLoad && _categories.Length > 0) _categories[0].IsExpanded = true;
            ReadingSourceCategories.ItemsSource = _categories;
            NoReadingSources.Visibility = _categories.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            SourceCountLabel.Text = _categories.Length == 0 ? "" : $"{_categories.Length:N0} 个分类 · {_categories.Sum(card => card.Chats.Count):N0} 个群";
            foreach (var draft in _drafts) draft.RefreshMembers(_sources);
        }
        var context = snapshot?.ReadingRulesContext;
        if (context == _context)
        {
            DraftsChanged();
            return;
        }
        _context = context;
        _saved = snapshot?.ReadingRules ?? [];
        ResetDrafts(_editingRule?.Id);
        if (!_saving) RuleStatus.Text = string.Empty;
    }

    private void ResetDrafts(string? selection)
    {
        var expanded = _drafts.Where(draft => draft.IsExpanded).Select(draft => draft.Id).ToHashSet(StringComparer.Ordinal);
        _drafts.Clear();
        foreach (var rule in _saved)
        {
            var draft = NewDraft(rule);
            draft.IsExpanded = expanded.Contains(rule.Id);
            _drafts.Add(draft);
        }
        ShowEditor(_drafts.FirstOrDefault(rule => rule.Id == selection));
        DraftsChanged();
    }

    private void DraftsChanged()
    {
        RefreshSourceList();
        UpdateActions();
    }

    private void UpdateActions()
    {
        var enabled = _context is not null && !_saving;
        var dirty = HasUnsavedChanges;
        var listedRules = _drafts.ToArray();
        foreach (var rule in listedRules)
        {
            rule.CanEdit = enabled;
            rule.CanAuthorize = enabled && !dirty && rule.NeedsAuthorization && AuthorizeRequested is not null;
            var destinations = rule.SelectedEntry is { CanMoveSource: true } entry
                ? listedRules.Where(target => (entry.IsCategory || target != rule) && CanAdd(target, entry.Source)).ToArray() : [];
            if (!rule.Destinations.SequenceEqual(destinations))
            {
                var previouslySelected = rule.SelectedDestination;
                rule.Destinations = destinations;
                rule.SelectedDestination = destinations.FirstOrDefault(destination => destination == previouslySelected) ?? destinations.FirstOrDefault();
            }
        }
        foreach (var category in _categories)
            category.UpdateDestinations(enabled, listedRules.Where(target => CanAdd(target, category.SelectedSource)).ToArray());
        var cells = listedRules.Select(rule => new RuleCell(rule)).Append(new(null, enabled && _drafts.Count < RuleLimit)).ToArray();
        if (RuleCards.ItemsSource is not RuleCell[] previous || !previous.SequenceEqual(cells)) RuleCards.ItemsSource = cells;
        SaveRulesButton.IsEnabled = enabled && dirty && _drafts.All(rule => !string.IsNullOrWhiteSpace(rule.Name));
        ResetRulesButton.IsEnabled = enabled && dirty;
        RuleEditor.IsEnabled = enabled;
    }

    private AcademicReadingRule[] CurrentRules() => _drafts.Select(rule => rule.ToRule()).ToArray();

    private RuleDraft NewDraft(AcademicReadingRule rule) => new(rule, _sources, DraftsChanged, () => EditingModeChanged?.Invoke());

    private static bool SameRules(IReadOnlyList<AcademicReadingRule> first, IReadOnlyList<AcademicReadingRule> second) =>
        first.Count == second.Count && first.Zip(second, AcademicReadingRule.Same).All(equal => equal);

    private void RefreshSourceList()
    {
        var groups = _sources.Where(source => !source.IsCategory).ToArray();
        var categories = _sources.Where(source => source.IsCategory).ToArray();
        var rules = CurrentRules();
        if (rules.Length == 0) return;
        var changed = !SameRules(_saved, rules);
        var matches = AcademicReadingRule.Match(rules,
            groups.Select(source => new AcademicReadingCandidate(new(source.Id, source.Label), source.CategoryId, true, true)));
        var byRule = groups.ToLookup(source => matches[source.Id].Id, StringComparer.Ordinal);
        foreach (var rule in _drafts)
        {
            var members = byRule[rule.Id].ToArray();
            var scope = changed ? null : _scopes.GetValueOrDefault(rule.Id);
            var displayed = members.Select(member => member.Id).ToHashSet(StringComparer.Ordinal);
            var eligible = scope?.EligibleGroupIds.ToHashSet(StringComparer.Ordinal);
            var refreshingScope = eligible is not null && !eligible.IsSubsetOf(displayed);
            var entries = new List<ReadingEntry>();
            foreach (var category in categories)
            {
                var categoryMembers = members.Where(member => member.CategoryId == category.Id).ToArray();
                if (categoryMembers.Length > 0) entries.Add(new(category, "", CanMoveSource: false));
                entries.AddRange(categoryMembers.Select(member => new ReadingEntry(member, ReadStatus(member.Id))));
            }
            rule.SetEntries(entries, members.Length, scope is { NeedsAuthorization: true } && !refreshingScope
                ? scope.EligibleGroupIds : [], ScopeStatus());

            string ReadStatus(string id) => !rule.ReadsMessages ? "跳过" : changed ? "保存后核对" :
                refreshingScope ? "正在核对" :
                eligible?.Contains(id) != true ? "当前不可读" :
                scope!.AuthorizedGroupIds.Contains(id) ? "已授权" : "待授权";

            string ScopeStatus() => !rule.ReadsMessages ? "跳过" : changed ? "有未保存修改" :
                refreshingScope ? "正在更新读取范围" :
                eligible is null or { Count: 0 } ? "无可读群聊" : scope!.NeedsAuthorization
                    ? $"{eligible.Count - scope.AuthorizedGroupIds.Count:N0} 个待授权" : $"{eligible.Count:N0} 个已授权";
        }
    }

    private void Source_OnSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (sender is ListBox && ReferenceEquals(sender, args.OriginalSource)) UpdateActions();
    }

    private void ShowEditor(RuleDraft? rule)
    {
        _editingRule = rule;
        RuleEditor.DataContext = rule;
        RuleEditor.Visibility = rule is null ? Visibility.Collapsed : Visibility.Visible;
        RuleBoard.Visibility = rule is null ? Visibility.Visible : Visibility.Collapsed;
        EditingModeChanged?.Invoke();
    }

    private void BackToRules_OnClick(object sender, RoutedEventArgs args) => ShowEditor(null);

    private void OpenRuleEditor_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: RuleDraft { CanEdit: true } rule }) return;
        ShowEditor(rule);
        BackToRulesButton.Focus();
    }

    private void AddRule_OnClick(object sender, RoutedEventArgs args)
    {
        if (_context is null || _saving || _drafts.Count >= RuleLimit) return;
        var draft = NewDraft(new(Guid.NewGuid().ToString("N"), "新规则组", AcademicReadingMode.Community, "", [], []));
        draft.IsExpanded = true;
        var fallback = _drafts.FirstOrDefault(rule => !rule.CanDelete);
        _drafts.Insert(fallback is null ? _drafts.Count : _drafts.IndexOf(fallback), draft);
        ShowEditor(draft);
        RuleName.Focus();
        RuleName.SelectAll();
        DraftsChanged();
    }

    private void DeleteRule_OnClick(object sender, RoutedEventArgs args)
    {
        if (_saving || sender is not FrameworkElement { DataContext: RuleDraft { CanDelete: true } draft }) return;
        _drafts.Remove(draft);
        ShowEditor(null);
        DraftsChanged();
    }

    private async void SaveRules_OnClick(object sender, RoutedEventArgs args)
    {
        if (_context is not { } context || SaveRequested is not { } save || !SaveRulesButton.IsEnabled) return;
        var rules = CurrentRules();
        var selected = _editingRule?.Id;
        _saving = true;
        RuleStatus.Text = "正在保存规则组…";
        UpdateActions();
        try
        {
            await save(rules, context);
            if (context == _context)
            {
                _saved = rules;
                ResetDrafts(selected);
            }
            RuleStatus.Text = "规则组已保存。读取范围有变更时，展开相应规则组确认授权。";
        }
        catch (InvalidOperationException ex)
        {
            RuleStatus.Text = ex.Message;
        }
        catch (Exception)
        {
            RuleStatus.Text = "规则组未能保存，请重试。";
        }
        finally
        {
            _saving = false;
            DraftsChanged();
        }
    }

    private void ResetRules_OnClick(object sender, RoutedEventArgs args)
    {
        ResetDrafts(_editingRule?.Id);
        RuleStatus.Text = "已撤销未保存的修改。";
    }

    private async void AuthorizeRule_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: RuleDraft { CanAuthorize: true } rule } || _context is not { } context ||
            AuthorizeRequested is not { } authorize) return;
        _saving = true;
        UpdateActions();
        try
        {
            await authorize(rule.Id, rule.EligibleGroupIds, context);
            RuleStatus.Text = "规则组读取已授权。";
        }
        catch (InvalidOperationException error) { RuleStatus.Text = error.Message; }
        catch (Exception) { RuleStatus.Text = "规则组读取授权未完成，请重试。"; }
        finally
        {
            _saving = false;
            UpdateActions();
        }
    }

    private void Source_OnMouseDown(object sender, MouseButtonEventArgs args)
    {
        _dragCandidate = null;
        if (sender is not ListBox list || args.OriginalSource is not DependencyObject element ||
            ItemsControl.ContainerFromElement(list, element) is not ListBoxItem item) return;
        if (item.DataContext is ReadingEntry { CanMoveSource: true } entry)
            _dragCandidate = (entry.Source, list, args.GetPosition(list));
    }

    private void Category_OnMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: SourceCategory category } element)
            _dragCandidate = (category.Source, element, args.GetPosition(element));
    }

    private void Source_OnMouseMove(object sender, MouseEventArgs args)
    {
        if (args.LeftButton != MouseButtonState.Pressed)
        {
            _dragCandidate = null;
            return;
        }
        if (_saving || _context is null || _dragging is not null || _dragCandidate is not { } candidate) return;
        var point = args.GetPosition(candidate.Element);
        if (Math.Abs(point.X - candidate.Start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - candidate.Start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragCandidate = null;
        _dragging = candidate.Member;
        args.Handled = true;
        try { DragDrop.DoDragDrop(candidate.Element, new DataObject(DragFormat, true), DragDropEffects.Move); }
        finally { _dragging = null; }
    }

    private void Rule_OnDragOver(object sender, DragEventArgs args)
    {
        if (sender is not Border border) return;
        var allowed = FindDropTarget(border, args) is not null;
        args.Effects = allowed ? DragDropEffects.Move : DragDropEffects.None;
        SetDropHighlight(border, allowed);
        args.Handled = true;
    }

    private void Rule_OnDragLeave(object sender, DragEventArgs args)
    {
        if (sender is Border border) SetDropHighlight(border, false);
    }

    private void Rule_OnDrop(object sender, DragEventArgs args)
    {
        if (sender is not Border border) return;
        SetDropHighlight(border, false);
        if (FindDropTarget(border, args) is { } target && DraggedMember(args.Data) is { } member)
        {
            AssignMember(target, member);
            args.Effects = DragDropEffects.Move;
        }
        else args.Effects = DragDropEffects.None;
        args.Handled = true;
    }

    private RuleDraft? FindDropTarget(Border border, DragEventArgs args) => !_saving && _context is not null &&
        DraggedMember(args.Data) is { } member &&
        _sources.Contains(member) && border.DataContext is RuleDraft draft && CanAdd(draft, member) ? draft : null;

    /// <summary>Drag format of the grouping cards in 群组规则: "group:&lt;id&gt;" or "category:&lt;id&gt;".</summary>
    internal const string ExternalDragFormat = "Arior.ReadingSource";
    internal static string ExternalGroupToken(string groupId) => "group:" + groupId;
    internal static string ExternalCategoryToken(string categoryId) => "category:" + categoryId;

    // This board's own drag, or a chat or category dragged in from the grouping cards when a rule group knows it.
    private ReadingSource? DraggedMember(IDataObject data)
    {
        if (_dragging is { } own) return data.GetDataPresent(DragFormat, autoConvert: false) ? own : null;
        return data.GetDataPresent(ExternalDragFormat, autoConvert: false) &&
            data.GetData(ExternalDragFormat, autoConvert: false) is string token ? ExternalMember(token) : null;
    }

    private ReadingSource? ExternalMember(string token)
    {
        var isCategory = token.StartsWith("category:", StringComparison.Ordinal);
        if (!isCategory && !token.StartsWith("group:", StringComparison.Ordinal)) return null;
        var id = token[(token.IndexOf(':') + 1)..];
        return _sources.FirstOrDefault(source => source.IsCategory == isCategory && source.Id == id);
    }

    /// <summary>What a drop from the grouping cards does, by rule name: adds that chat or category to the rule.</summary>
    internal bool AddExternal(string token, string ruleName)
    {
        if (_saving || _context is null || ExternalMember(token) is not { } member ||
            _drafts.FirstOrDefault(draft => draft.Name == ruleName) is not { } target || !CanAdd(target, member)) return false;
        AssignMember(target, member);
        return true;
    }

    private void SetDropHighlight(Border border, bool enabled)
    {
        if (enabled) border.SetResourceReference(Border.BackgroundProperty, "AcademicGoldTint");
        else border.ClearValue(Border.BackgroundProperty);
    }

    private bool CanAdd(RuleDraft rule, ReadingSource member)
    {
        if (rule.Contains(member) || rule.CountOf(member.IsCategory) >= MemberLimit) return false;
        if (!member.IsCategory) return true;
        var assigned = _drafts.FirstOrDefault(draft => draft.Contains(member));
        return rule.Id != (assigned?.Id ?? _drafts.Last().Id);
    }

    private void AssignMember(RuleDraft rule, ReadingSource source)
    {
        if (!CanAdd(rule, source)) return;
        foreach (var draft in _drafts) draft.Remove(source);
        rule.Members.Add(source);
        rule.IsExpanded = true;
        DraftsChanged();
    }

    private void MoveSource_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: RuleDraft { CanMove: true } current } &&
            current.SelectedDestination is { } destination && current.SelectedEntry is { } entry)
            AssignMember(destination, entry.Source);
        else if (sender is FrameworkElement { DataContext: SourceCategory { CanMove: true } category } &&
                 category.SelectedDestination is { } rule)
            AssignMember(rule, category.SelectedSource);
    }

    private void RemoveMember_OnClick(object sender, RoutedEventArgs args)
    {
        if (_saving || _editingRule is not { } rule || sender is not FrameworkElement { DataContext: ReadingSource member }) return;
        rule.Remove(member);
        DraftsChanged();
    }

    private sealed record ReadingModeChoice(AcademicReadingMode Mode, string Label, string Description);
    private sealed record RuleCell(RuleDraft? Rule, bool CanAdd = false)
    {
        public bool IsNew => Rule is null;
    }

    private sealed record ReadingSource(string Id, string Label, string CategoryId, string? CategoryName, bool IsCategory = false)
    {
        public string ChipLabel => IsCategory ? $"分类 · {Label}" : Label;
        public string RemoveLabel => $"移除 {ChipLabel}";
    }

    private sealed record ReadingEntry(ReadingSource Source, string Status, bool CanMoveSource = true)
    {
        public string Label => Source.Label;
        public bool IsCategory => Source.IsCategory;
    }

    private sealed class SourceCategory(ReadingSource source, IReadOnlyList<ReadingSource> chats) : ObservableObject
    {
        private bool _isExpanded;
        private bool _canEdit;
        private ReadingEntry? _selectedEntry;
        private RuleDraft[] _destinations = [];
        private RuleDraft? _selectedDestination;

        public ReadingSource Source { get; } = source;
        public string Title => Source.Label;
        public IReadOnlyList<ReadingEntry> Chats { get; } = chats.Select(chat => new ReadingEntry(chat, "")).ToArray();
        public string CountLabel => $"{Chats.Count:N0} 个群";
        public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }
        public ReadingEntry? SelectedEntry { get => _selectedEntry; set => SetProperty(ref _selectedEntry, value); }
        public ReadingSource SelectedSource => SelectedEntry?.Source ?? Source;
        public RuleDraft[] Destinations => _destinations;
        public bool CanMove => _canEdit && SelectedDestination is not null;
        public RuleDraft? SelectedDestination
        {
            get => _selectedDestination;
            set { if (SetProperty(ref _selectedDestination, value)) OnPropertyChanged(nameof(CanMove)); }
        }

        internal void UpdateDestinations(bool enabled, RuleDraft[] destinations)
        {
            if (_canEdit != enabled)
            {
                _canEdit = enabled;
                OnPropertyChanged(nameof(CanMove));
            }
            if (_destinations.SequenceEqual(destinations)) return;
            var prior = SelectedDestination;
            SetProperty(ref _destinations, destinations, nameof(Destinations));
            SelectedDestination = destinations.FirstOrDefault(destination => destination == prior) ?? destinations.FirstOrDefault();
        }
    }

    private sealed class RuleDraft : ObservableObject
    {
        private readonly AcademicReadingRule _rule;
        private readonly Action _changed;
        private readonly Action _modeChanged;
        private string _name;
        private AcademicReadingMode _mode;
        private string _instructions;
        private bool _reviewAnswers;
        private string _scopeStatus = "";
        private int _groupCount;
        private bool _isExpanded;
        private bool _canEdit;
        private bool _canAuthorize;
        private ReadingEntry[] _entries = [];
        private ReadingEntry? _selectedEntry;
        private RuleDraft[] _destinations = [];
        private RuleDraft? _selectedDestination;

        internal RuleDraft(AcademicReadingRule rule, ReadingSource[] sources, Action changed, Action modeChanged)
        {
            _rule = rule;
            _changed = changed;
            _modeChanged = modeChanged;
            _name = rule.Name;
            _mode = rule.Mode;
            _instructions = rule.Instructions;
            _reviewAnswers = rule.ReviewsAnswers;
            foreach (var id in rule.CategoryIds) Members.Add(Describe(sources, id, isCategory: true));
            foreach (var id in rule.GroupIds) Members.Add(Describe(sources, id, isCategory: false));
        }

        public string Id => _rule.Id;
        public string Name
        {
            get => _name;
            set
            {
                if (!SetProperty(ref _name, value)) return;
                OnPropertyChanged(nameof(DisplayName));
                _changed();
            }
        }
        public AcademicReadingMode Mode
        {
            get => _mode;
            set
            {
                if (!SetProperty(ref _mode, value)) return;
                OnPropertyChanged(nameof(Subtitle));
                OnPropertyChanged(nameof(ModeDescription));
                OnPropertyChanged(nameof(ReadsMessages));
                _changed();
                _modeChanged();
            }
        }
        public string Instructions
        {
            get => _instructions;
            set { if (SetProperty(ref _instructions, value)) _changed(); }
        }
        /// <summary>Questions that include this group's chats get the review pass by default.</summary>
        public bool ReviewAnswers
        {
            get => _reviewAnswers;
            set { if (SetProperty(ref _reviewAnswers, value)) _changed(); }
        }
        public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "未命名规则组" : Name;
        public string Subtitle => $"{Modes.First(mode => mode.Mode == Mode).Label} · {_groupCount:N0} 个群";
        public string ModeDescription => Modes.First(mode => mode.Mode == Mode).Description;
        public bool ReadsMessages => Mode != AcademicReadingMode.Excluded;
        public bool CanDelete => !_rule.IsFallback;
        public string MembersLabel => CanDelete ? "明确指定的群聊与分类" : "还适用于没有匹配其他规则的群聊";
        public ObservableCollection<ReadingSource> Members { get; } = [];
        public IReadOnlyList<ReadingEntry> Entries => _entries;
        public bool HasEntries => _entries.Length > 0;
        public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }
        public bool CanEdit
        {
            get => _canEdit;
            set { if (SetProperty(ref _canEdit, value)) OnPropertyChanged(nameof(CanMove)); }
        }
        public string ScopeStatus => _scopeStatus;
        public IReadOnlyList<string> EligibleGroupIds { get; private set; } = [];
        public bool NeedsAuthorization => EligibleGroupIds.Count > 0;
        public bool CanAuthorize { get => _canAuthorize; set => SetProperty(ref _canAuthorize, value); }
        public ReadingEntry? SelectedEntry
        {
            get => _selectedEntry;
            set
            {
                if (!SetProperty(ref _selectedEntry, value)) return;
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(CanMove));
            }
        }
        public bool HasSelection => SelectedEntry is { CanMoveSource: true };
        public bool CanMove => CanEdit && HasSelection && SelectedDestination is not null;
        public RuleDraft[] Destinations { get => _destinations; set => SetProperty(ref _destinations, value); }
        public RuleDraft? SelectedDestination
        {
            get => _selectedDestination;
            set { if (SetProperty(ref _selectedDestination, value)) OnPropertyChanged(nameof(CanMove)); }
        }

        internal void SetEntries(List<ReadingEntry> entries, int groupCount, IReadOnlyList<string> eligibleGroupIds, string status)
        {
            SetProperty(ref _scopeStatus, status, nameof(ScopeStatus));
            SetProperty(ref _groupCount, groupCount, nameof(Subtitle));
            if (!EligibleGroupIds.SequenceEqual(eligibleGroupIds, StringComparer.Ordinal))
            {
                EligibleGroupIds = eligibleGroupIds.ToArray();
                OnPropertyChanged(nameof(NeedsAuthorization));
            }
            if (_entries.SequenceEqual(entries)) return;
            var selectedSource = SelectedEntry?.Source;
            _entries = entries.ToArray();
            OnPropertyChanged(nameof(Entries));
            OnPropertyChanged(nameof(HasEntries));
            SelectedEntry = entries.FirstOrDefault(entry => entry.Source == selectedSource);
        }

        internal bool Contains(ReadingSource source) => Members.Any(item => SameSource(item, source));
        internal int CountOf(bool isCategory) => Members.Count(item => item.IsCategory == isCategory);

        internal void Remove(ReadingSource source)
        {
            if (Members.FirstOrDefault(item => SameSource(item, source)) is { } existing) Members.Remove(existing);
        }

        internal void RefreshMembers(ReadingSource[] sources)
        {
            for (var index = 0; index < Members.Count; index++)
            {
                var existing = Members[index];
                var current = Describe(sources, existing.Id, existing.IsCategory);
                if (current != existing) Members[index] = current;
            }
        }

        internal AcademicReadingRule ToRule() => _rule with
        {
            Name = Name.Trim(), Mode = Mode, Instructions = Instructions.Trim(), ReviewAnswers = ReviewAnswers,
            CategoryIds = Members.Where(item => item.IsCategory).Select(item => item.Id).ToArray(),
            GroupIds = Members.Where(item => !item.IsCategory).Select(item => item.Id).ToArray()
        };

        private static bool SameSource(ReadingSource first, ReadingSource second) => first.IsCategory == second.IsCategory && first.Id == second.Id;

        private static ReadingSource Describe(ReadingSource[] sources, string id, bool isCategory) =>
            sources.FirstOrDefault(member => member.IsCategory == isCategory && member.Id == id) ??
            new(id, isCategory ? "已移除的分类" : "当前不可用的群聊", id, null, isCategory);
    }
}

/// <summary>Keeps each card top-aligned when its neighbor expands.</summary>
public sealed class RuleCardPanel : Panel
{
    private const double CardSpacing = 10;
    private const double MinimumCardWidth = 190;
    private int _columns = 1;

    public int MaximumColumns { get; set; } = 2;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width;
        _columns = Math.Clamp((int)((width + CardSpacing) / (MinimumCardWidth + CardSpacing)), 1, MaximumColumns);
        var cellWidth = (width - (_columns - 1) * CardSpacing) / _columns;
        double height = 0, rowHeight = 0;
        for (var index = 0; index < InternalChildren.Count; index++)
        {
            var child = InternalChildren[index];
            child.Measure(new Size(cellWidth, double.PositiveInfinity));
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            if ((index + 1) % _columns == 0 || index + 1 == InternalChildren.Count)
            {
                height += rowHeight;
                rowHeight = 0;
            }
        }
        var rows = (InternalChildren.Count + _columns - 1) / _columns;
        return new Size(width, height + Math.Max(0, rows - 1) * CardSpacing);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var cellWidth = Math.Max(0, (finalSize.Width - (_columns - 1) * CardSpacing) / _columns);
        double top = 0, rowHeight = 0;
        for (var index = 0; index < InternalChildren.Count; index++)
        {
            var child = InternalChildren[index];
            child.Arrange(new Rect(index % _columns * (cellWidth + CardSpacing), top, cellWidth, child.DesiredSize.Height));
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            if ((index + 1) % _columns == 0)
            {
                top += rowHeight + CardSpacing;
                rowHeight = 0;
            }
        }
        return finalSize;
    }
}
