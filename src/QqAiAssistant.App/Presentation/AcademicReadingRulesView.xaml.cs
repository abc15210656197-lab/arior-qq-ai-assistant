using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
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
    // The rule cards. The built-in 不再总结 list is kept apart in _exclusions: it is never a card or a move target.
    private readonly ObservableCollection<RuleDraft> _drafts = [];
    private RuleDraft? _exclusions;
    private IReadOnlyList<AcademicReadingRule> _saved = [];
    private ReadingSource[] _sources = [];
    private (ReadingSource Member, FrameworkElement Element, Point Start)? _dragCandidate;
    private RuleDraft? _editingRule;
    private ReadingSource? _dragging;
    private string? _context;
    private IReadOnlyDictionary<string, AcademicReadingRuleScope> _scopes = new Dictionary<string, AcademicReadingRuleScope>();
    private SourceCategory[] _categories = [];
    private bool _saving;
    private TrashAdorner? _trashAdorner;
    private bool _trashHot;
    private int _trashGeneration;
    // What the 核对细节 rows are built from: the models the review may use, and the account-wide checks a rule group
    // without checks of its own still follows.
    private MainWindowViewModel? _viewModel;
    private IReadOnlyList<string> _checkModels = [];
    private AcademicRuleChecks _checkFallback = AcademicRuleChecks.From(AcademicAdvancedOptions.Default);

    public AcademicReadingRulesView()
    {
        InitializeComponent();
        RuleMode.ItemsSource = Modes;
        LookupLimitCaption.Text = LookupCaption(null);
        NoReadingSources.Visibility = Visibility.Visible;
        UpdateActions();
    }

    internal Func<IReadOnlyList<AcademicReadingRule>, string, Task>? SaveRequested { get; set; }
    internal Func<string, IReadOnlyList<string>, string, Task>? AuthorizeRequested { get; set; }
    internal bool HasUnsavedChanges => !SameRules(_saved, CurrentRules());
    internal AcademicReadingMode? EditingMode => _editingRule?.Mode;
    internal event Action? EditingModeChanged;
    /// <summary>The rules 保存规则组 would save now: the cards in order, then 不再总结 when it holds chats, then the fallback.</summary>
    internal IReadOnlyList<AcademicReadingRule> DraftRules => CurrentRules();
    internal IReadOnlyList<string> RuleCardIds => _drafts.Select(draft => draft.Id).ToArray();

    /// <summary>What dropping a chat on the trash does: it leaves every rule card and is no longer read.</summary>
    internal bool ExcludeGroup(string groupId) =>
        _sources.FirstOrDefault(source => !source.IsCategory && source.Id == groupId) is { } member && Exclude(member);

    /// <summary>The context menu of a chat row on a rule card; empty when no card lists the chat.</summary>
    internal IReadOnlyList<MenuItem> EntryMenuItems(string groupId)
    {
        foreach (var draft in _drafts)
            if (draft.Entries.FirstOrDefault(entry => entry is { CanMoveSource: true, IsCategory: false } && entry.Source.Id == groupId) is { } entry)
                return EntryMenu(draft, entry.Source);
        return [];
    }

    public static readonly DependencyProperty LearningSettingsProperty = DependencyProperty.Register(
        nameof(LearningSettings), typeof(MainWindowViewModel), typeof(AcademicReadingRulesView));

    public MainWindowViewModel? LearningSettings
    {
        get => (MainWindowViewModel?)GetValue(LearningSettingsProperty);
        private set => SetValue(LearningSettingsProperty, value);
    }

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
        ObserveViewModel(viewModel);
        LookupLimitCaption.Text = LookupCaption(snapshot?.Workflow?.EnabledAtUtc);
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
            _exclusions?.RefreshMembers(_sources);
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

    private void ObserveViewModel(MainWindowViewModel? viewModel)
    {
        if (!ReferenceEquals(_viewModel, viewModel))
        {
            if (_viewModel is not null) _viewModel.PropertyChanged -= ViewModel_OnPropertyChanged;
            _viewModel = viewModel;
            LearningSettings = viewModel;
            if (viewModel is not null) viewModel.PropertyChanged += ViewModel_OnPropertyChanged;
        }
        UpdateCheckSources();
    }

    // Loading the learning settings replaces the advanced options and then raises LearningModels; every other change of
    // the advanced options raises HasChangedAdvancedOptions.
    private void ViewModel_OnPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, _viewModel) || args.PropertyName is not (nameof(MainWindowViewModel.LearningModels) or
                nameof(MainWindowViewModel.HasChangedAdvancedOptions))) return;
        if (Dispatcher.CheckAccess()) UpdateCheckSources();
        else Dispatcher.BeginInvoke(new Action(UpdateCheckSources));
    }

    // Drafts with unsaved changes keep the rows they were built with; the drafts made when they are saved or discarded
    // read the new models and account-wide checks.
    private void UpdateCheckSources()
    {
        _checkModels = _viewModel?.LearningModels.Select(model => model.Id).ToArray() ?? [];
        _checkFallback = AcademicRuleChecks.From(_viewModel?.CurrentAdvancedOptions ?? AcademicAdvancedOptions.Default);
        if (_saving || HasUnsavedChanges) return;
        foreach (var draft in _drafts) draft.RefreshChecks(_checkModels, _checkFallback);
        _exclusions?.RefreshChecks(_checkModels, _checkFallback);
    }

    // Lookups never reach before the authorized reading start (7 days before reading was first enabled).
    internal static string LookupCaption(DateTimeOffset? enabledAtUtc) =>
        (enabledAtUtc is { } enabled
            ? $"往前补查最早只到 {enabled.AddDays(-7).ToLocalTime():yyyy年M月d日 HH:mm}，受读取授权限制，设置更长也不会更早。"
            : "往前补查最早只到读取授权开始前 7 天，设置更长也不会更早。") +
        "补查轮数越多，模型调用越多。";

    private void ResetDrafts(string? selection)
    {
        var expanded = _drafts.Where(draft => draft.IsExpanded).Select(draft => draft.Id).ToHashSet(StringComparer.Ordinal);
        _drafts.Clear();
        _exclusions = null;
        foreach (var rule in _saved)
        {
            var draft = NewDraft(rule);
            if (rule.IsExclusionList)
            {
                _exclusions = draft;
                continue;
            }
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
        }
        foreach (var category in _categories)
            category.UpdateDestinations(enabled, listedRules.Where(target => CanAdd(target, category.SelectedSource)).ToArray());
        var cells = listedRules.Select(rule => new RuleCell(rule)).Append(new(null, enabled && CanAddRule)).ToArray();
        if (RuleCards.ItemsSource is not RuleCell[] previous || !previous.SequenceEqual(cells)) RuleCards.ItemsSource = cells;
        SaveRulesButton.IsEnabled = enabled && dirty && _drafts.All(rule => !string.IsNullOrWhiteSpace(rule.Name));
        ResetRulesButton.IsEnabled = enabled && dirty;
        RuleEditor.IsEnabled = enabled;
    }

    // 不再总结 goes just before the fallback, which must stay last; an empty list is not saved at all.
    private AcademicReadingRule[] CurrentRules()
    {
        var rules = _drafts.Select(rule => rule.ToRule()).ToList();
        if (_exclusions is { Members.Count: > 0 } exclusions) rules.Insert(Math.Max(0, rules.Count - 1), exclusions.ToRule());
        return rules.ToArray();
    }

    // One slot of the rule limit is kept for 不再总结, so a chat can always be dragged to the trash.
    private bool CanAddRule => _drafts.Count < RuleLimit - 1;

    private RuleDraft NewDraft(AcademicReadingRule rule) =>
        new(rule, _sources, _checkModels, _checkFallback, DraftsChanged, () => EditingModeChanged?.Invoke());

    // The cards compare in order. 不再总结 compares wherever it was stored, and an empty one is the same as none.
    private static bool SameRules(IReadOnlyList<AcademicReadingRule> first, IReadOnlyList<AcademicReadingRule> second)
    {
        var left = Comparable(first);
        var right = Comparable(second);
        return left.Length == right.Length && left.Zip(right, AcademicReadingRule.Same).All(equal => equal);

        static AcademicReadingRule[] Comparable(IReadOnlyList<AcademicReadingRule> rules) => rules
            .Where(rule => !rule.IsExclusionList || rule.GroupIds.Length + rule.CategoryIds.Length > 0)
            .OrderBy(rule => rule.IsExclusionList).ToArray();
    }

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
        var switched = !ReferenceEquals(_editingRule, rule);
        _editingRule = rule;
        RuleEditor.DataContext = rule;
        RuleEditor.Visibility = rule is null ? Visibility.Collapsed : Visibility.Visible;
        RuleBoard.Visibility = rule is null ? Visibility.Visible : Visibility.Collapsed;
        if (switched)
        {
            RuleCadenceAdvancedExpander.IsExpanded = false;
            RuleReadingOptionsSubmenu.IsExpanded = false;
            RuleCheckDetails.IsExpanded = false;
            RuleExpertCheckDetails.IsExpanded = false;
            RuleInactiveCheckDetails.IsExpanded = false;
        }
        EditingModeChanged?.Invoke();
    }

    private void BackToRules_OnClick(object sender, RoutedEventArgs args) => ShowEditor(null);

    private void SelectStrictVerification_OnClick(object sender, RoutedEventArgs args)
    {
        if (_saving || _editingRule is not { } rule) return;
        rule.SetVerificationPreset(strict: true);
    }

    private void SelectDirectVerification_OnClick(object sender, RoutedEventArgs args)
    {
        if (_saving || _editingRule is not { } rule) return;
        rule.SetVerificationPreset(strict: false);
    }

    private void OpenRuleEditor_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: RuleDraft { CanEdit: true } rule }) return;
        ShowEditor(rule);
        BackToRulesButton.Focus();
    }

    private void AddRule_OnClick(object sender, RoutedEventArgs args)
    {
        if (_context is null || _saving || !CanAddRule) return;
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
        // Only a chat dragged out of a rule card can go to the trash; category rows and the grouping cards cannot.
        var trash = candidate.Element is ListBox { DataContext: RuleDraft } && CanExclude(candidate.Member);
        if (trash) ShowTrash();
        try { DragDrop.DoDragDrop(candidate.Element, new DataObject(DragFormat, true), DragDropEffects.Move); }
        finally
        {
            _dragging = null;
            // DoDragDrop returns on drop, cancel (Esc) and release outside the window alike.
            if (trash) HideTrash();
        }
    }

    private void Trash_OnDragOver(object sender, DragEventArgs args)
    {
        var allowed = TrashMember(args.Data) is not null;
        args.Effects = allowed ? DragDropEffects.Move : DragDropEffects.None;
        SetTrashHot(allowed);
        args.Handled = true;
    }

    private void Trash_OnDragLeave(object sender, DragEventArgs args) => SetTrashHot(false);

    private void Trash_OnDrop(object sender, DragEventArgs args)
    {
        SetTrashHot(false);
        args.Effects = TrashMember(args.Data) is { } member && Exclude(member) ? DragDropEffects.Move : DragDropEffects.None;
        args.Handled = true;
    }

    private ReadingSource? TrashMember(IDataObject data) =>
        _dragging is { } member && data.GetDataPresent(DragFormat, autoConvert: false) && CanExclude(member) ? member : null;

    private void ShowTrash()
    {
        _trashGeneration++;
        SetTrashHot(false, force: true);
        MountTrash();
        TrashOverlay.Visibility = Visibility.Visible;
        Animate(TrashOverlay, OpacityProperty, 1, 150);
    }

    private void HideTrash()
    {
        var generation = ++_trashGeneration;
        SetTrashHot(false);
        Animate(TrashOverlay, OpacityProperty, 0, 150, () =>
        {
            if (generation != _trashGeneration) return; // A new drag started while this one faded out.
            TrashOverlay.Visibility = Visibility.Collapsed;
            UnmountTrash();
        });
    }

    private void SetTrashHot(bool hot, bool force = false)
    {
        if (_trashHot == hot && !force) return;
        _trashHot = hot;
        TrashLabel.Text = hot ? "松开即不再总结" : "拖到这里，不再总结";
        Animate(TrashScale, ScaleTransform.ScaleXProperty, hot ? 1.15 : 1, 120);
        Animate(TrashScale, ScaleTransform.ScaleYProperty, hot ? 1.15 : 1, 120);
        Animate(TrashGlow, OpacityProperty, hot ? 1 : .7, 120);
        Animate(TrashBloom, OpacityProperty, hot ? .6 : .3, 120);
    }

    // Without client-area animation every change is immediate.
    private static void Animate<T>(T target, DependencyProperty property, double to, int milliseconds, Action? completed = null)
        where T : DependencyObject, IAnimatable
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            target.BeginAnimation(property, null);
            target.SetValue(property, to);
            completed?.Invoke();
            return;
        }
        var animation = new DoubleAnimation(to, new Duration(TimeSpan.FromMilliseconds(milliseconds)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        if (completed is not null) animation.Completed += (_, _) => completed();
        target.BeginAnimation(property, animation);
    }

    // The trash sits flush on the bottom edge of the visible page panel: the overlay moves into the adorner layer
    // above SettingsContentPanel (or the enclosing ScrollViewer when hosted standalone), so no white padding remains.
    private void MountTrash()
    {
        if (_trashAdorner is not null) return;
        UIElement? host = null;
        ScrollViewer? scroll = null;
        DependencyObject? parent = VisualTreeHelper.GetParent(this);
        while (parent is not null)
        {
            if (scroll is null && parent is ScrollViewer foundScroll) scroll = foundScroll;
            if (parent is Border { Name: "SettingsContentPanel" } panel) { host = panel; break; }
            parent = VisualTreeHelper.GetParent(parent);
        }
        host ??= scroll;
        if (host is null || System.Windows.Documents.AdornerLayer.GetAdornerLayer(host) is not { } layer) return;
        TrashHost.Child = null;
        _trashAdorner = new TrashAdorner(host, TrashOverlay);
        layer.Add(_trashAdorner);
    }

    private void UnmountTrash()
    {
        if (_trashAdorner is not { } adorner) return;
        _trashAdorner = null;
        System.Windows.Documents.AdornerLayer.GetAdornerLayer(adorner.AdornedElement)?.Remove(adorner);
        adorner.Release();
        TrashHost.Child = TrashOverlay;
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

    // Also takes the chat off 不再总结: dropping an excluded chat on a card makes it read under that rule again.
    private void AssignMember(RuleDraft rule, ReadingSource source)
    {
        if (!CanAdd(rule, source)) return;
        foreach (var draft in _drafts) draft.Remove(source);
        _exclusions?.Remove(source);
        rule.Members.Add(source);
        rule.IsExpanded = true;
        DraftsChanged();
    }

    // Single chats only. Adding 不再总结 as a new rule must still fit the store's rule limit.
    private bool CanExclude(ReadingSource member) => !_saving && _context is not null && !member.IsCategory &&
        _sources.Contains(member) && _exclusions?.Contains(member) != true && (_exclusions is { Members.Count: > 0 } exclusions
            ? exclusions.CountOf(isCategory: false) < MemberLimit : CurrentRules().Length < RuleLimit);

    private bool Exclude(ReadingSource member)
    {
        if (!CanExclude(member)) return false;
        _exclusions ??= NewDraft(AcademicReadingRule.ExclusionList([]));
        foreach (var draft in _drafts) draft.Remove(member);
        _exclusions.Members.Add(member);
        DraftsChanged();
        RuleStatus.Text = $"「{member.Label}」将不再总结；保存后生效，可从下方会话卡片拖回。";
        return true;
    }

    private void RuleEntries_OnContextMenuOpening(object sender, ContextMenuEventArgs args)
    {
        if (sender is not ListBox { DataContext: RuleDraft rule, ContextMenu: { } menu } list) return;
        // Right-click names the row under the pointer; Menu / Shift+F10 opens on the focused row.
        var entry = args.OriginalSource is DependencyObject element &&
            ItemsControl.ContainerFromElement(list, element) is ListBoxItem { DataContext: ReadingEntry hit } ? hit : rule.SelectedEntry;
        var items = entry is { CanMoveSource: true, IsCategory: false } ? EntryMenu(rule, entry.Source) : [];
        menu.Items.Clear();
        if (items.Length == 0)
        {
            args.Handled = true;
            return;
        }
        rule.SelectedEntry = entry;
        foreach (var item in items)
        {
            if (item.Tag is ExcludeMenuTag && menu.Items.Count > 0) menu.Items.Add(new Separator());
            menu.Items.Add(item);
        }
    }

    // "移到“规则”" for every other card that can take the chat, then 不再总结.
    private MenuItem[] EntryMenu(RuleDraft current, ReadingSource source)
    {
        if (_saving || _context is null || source.IsCategory || !_sources.Contains(source)) return [];
        var items = _drafts.Where(target => target != current && CanAdd(target, source))
            .Select(target => MenuEntry($"移到“{target.DisplayName}”", () => AssignMember(target, source))).ToList();
        if (CanExclude(source))
        {
            var exclude = MenuEntry("不再总结", () => Exclude(source));
            exclude.Tag = ExcludeMenuTag;
            items.Add(exclude);
        }
        return items.ToArray();
    }

    private const string ExcludeMenuTag = "exclude";

    private static MenuItem MenuEntry(string label, Action action)
    {
        // A TextBlock header keeps an underscore in a rule name from turning into an access key.
        var item = new MenuItem { Header = new TextBlock { Text = label }, Command = new RelayCommand(action) };
        AutomationProperties.SetName(item, label);
        return item;
    }

    private void MoveSource_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: SourceCategory { CanMove: true } category } &&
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

    /// <summary>One value of a reading option picker.</summary>
    internal sealed record OptionChoice(int Value, string Label)
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<int[], OptionChoice[]> Shared = new();

        // The presets plus any saved value they lack, so a stored choice always shows. Drafts whose values are all
        // presets share one list, so switching the edited rule never swaps the pickers' items.
        internal static OptionChoice[] With(int[] presets, int current, int? other, Func<int, string> label)
        {
            var values = new List<int>(presets) { current };
            if (other is { } second) values.Add(second);
            if (values.All(value => Array.IndexOf(presets, value) >= 0))
                return Shared.GetValue(presets, key => key.Select(item => new OptionChoice(item, label(item))).ToArray());
            return values.Distinct().Order().Select(item => new OptionChoice(item, label(item))).ToArray();
        }

        internal static string Duration(int minutes) => minutes switch
        {
            0 => "0 分钟",
            _ when minutes % 1440 == 0 => $"{minutes / 1440} 天",
            _ when minutes % 60 == 0 => $"{minutes / 60} 小时",
            _ => $"{minutes} 分钟"
        };

        internal static string Count(int messages) =>
            messages == AcademicReadingOptions.Unlimited ? "不限" : $"{messages} 条";
        internal static string OverlapCount(int messages) =>
            messages == 0 ? "不重复纳入" : messages == AcademicReadingOptions.Unlimited ? "不限" : $"{messages} 条";
        internal static string Rounds(int rounds) =>
            rounds == 0 ? "不补查" : rounds == AcademicReadingOptions.Unlimited ? "不限" : $"{rounds} 轮";
    }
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

        internal RuleDraft(AcademicReadingRule rule, ReadingSource[] sources, IReadOnlyList<string> checkModels,
            AcademicRuleChecks checkFallback, Action changed, Action modeChanged)
        {
            _rule = rule;
            _changed = changed;
            _modeChanged = modeChanged;
            _name = rule.Name;
            _mode = rule.Mode;
            _instructions = rule.Instructions;
            _reviewAnswers = rule.ReviewsAnswers;
            // Unset options follow the mode until one is edited here.
            _customReading = rule.Reading is not null;
            _reading = rule.Options;
            _savedChecks = _reading.Checks;
            _checkModels = checkModels;
            _checkFallback = checkFallback;
            _checks = _savedChecks ?? checkFallback;
            WindowChoices = OptionChoice.With(WindowPresets, _reading.MinutesBefore, _reading.MinutesAfter, OptionChoice.Duration);
            MessageChoices = OptionChoice.With(MessagePresets, _reading.MaxMessages, null, OptionChoice.Count);
            LookupBeforeChoices = OptionChoice.With(LookupBeforePresets, _reading.MaxMinutesBefore, null, OptionChoice.Duration);
            LookupAfterChoices = OptionChoice.With(LookupAfterPresets, _reading.MaxMinutesAfter, null, OptionChoice.Duration);
            TotalMessageChoices = OptionChoice.With(TotalMessagePresets, _reading.MaxTotalMessages, null, OptionChoice.Count);
            RoundChoices = OptionChoice.With(RoundPresets, _reading.LookupRounds, null, OptionChoice.Rounds);
            CommunityOverlapChoices = OptionChoice.With(CommunityOverlapPresets, _reading.CommunityOverlapMessages, null, OptionChoice.OverlapCount);
            foreach (var id in rule.CategoryIds) Members.Add(Describe(sources, id, isCategory: true));
            foreach (var id in rule.GroupIds) Members.Add(Describe(sources, id, isCategory: false));
        }

        private static readonly int[] WindowPresets = [0, 5, 10, 15, 30, 60, 120, 360, 720, 1440];
        private static readonly int[] MessagePresets = [2, 4, 6, 8, 12, 16, 24, AcademicReadingOptions.Unlimited];
        private static readonly int[] LookupBeforePresets = [15, 60, 360, 720, 1440, 3 * 1440, 7 * 1440, 14 * 1440, 30 * 1440];
        private static readonly int[] LookupAfterPresets = [0, 15, 60, 360, 720, 1440, 2 * 1440, 3 * 1440, 7 * 1440];
        private static readonly int[] TotalMessagePresets = [4, 8, 12, 16, 20, 24, AcademicReadingOptions.Unlimited];
        private static readonly int[] RoundPresets = [0, 1, 2, 3, AcademicReadingOptions.Unlimited];
        private static readonly int[] CommunityOverlapPresets = [0, 10, 20, 30, 50, 100, AcademicReadingOptions.Unlimited];
        private AcademicReadingOptions _reading;
        private bool _customReading;
        // The checks as saved (null: the group follows the account-wide checks), the account-wide checks, and the
        // checks in effect for this draft. _reading.Checks holds what saving writes.
        private readonly AcademicRuleChecks? _savedChecks;
        private IReadOnlyList<string> _checkModels;
        private AcademicRuleChecks _checkFallback;
        private AcademicRuleChecks _checks;
        private IReadOnlyList<AdvancedOptionSection>? _allCheckSections;
        private IReadOnlyList<AdvancedOptionSection> _coreCheckSections = [];
        private IReadOnlyList<AdvancedOptionSection> _expertCheckSections = [];
        private IReadOnlyList<AdvancedOptionSection> _inactiveCheckSections = [];

        public IReadOnlyList<OptionChoice> WindowChoices { get; }
        public IReadOnlyList<OptionChoice> MessageChoices { get; }
        public IReadOnlyList<OptionChoice> LookupBeforeChoices { get; }
        public IReadOnlyList<OptionChoice> LookupAfterChoices { get; }
        public IReadOnlyList<OptionChoice> TotalMessageChoices { get; }
        public IReadOnlyList<OptionChoice> RoundChoices { get; }
        public IReadOnlyList<OptionChoice> CommunityOverlapChoices { get; }

        public bool ReadWebLinks { get => _reading.ReadWebLinks; set => SetReading(_reading with { ReadWebLinks = value }); }
        public bool ReadImages { get => _reading.ReadImages; set => SetReading(_reading with { ReadImages = value }); }
        public bool ReadFiles { get => _reading.ReadFiles; set => SetReading(_reading with { ReadFiles = value }); }
        public bool VerifyWithProgram
        {
            get => _reading.EffectiveVerifyWithProgram(_mode);
            set => SetReading(_reading with
            {
                VerifyWithProgram = value == (_mode == AcademicReadingMode.Official) ? null : value
            });
        }
        public bool VerifyWithAi
        {
            get => _reading.EffectiveVerifyWithAi(_mode);
            set => SetReading(_reading with
            {
                VerifyWithAi = value == (_mode == AcademicReadingMode.Official) ? null : value
            });
        }
        public bool IsStrictVerification => VerifyWithProgram && VerifyWithAi;
        public bool IsDirectVerification => !VerifyWithProgram && !VerifyWithAi;
        public bool IsCustomVerificationMode => VerifyWithProgram != VerifyWithAi;
        public bool IsOfficialMode => _mode == AcademicReadingMode.Official;
        public bool IsCommunityMode => _mode == AcademicReadingMode.Community;
        public string VerificationSummary => !ReadsMessages ? ""
            : IsStrictVerification ? "严谨核对"
            : IsDirectVerification ? "直接采信"
            : VerifyWithProgram ? "仅程序核对"
            : "仅 AI 复核";
        public string EditorModePill => ReadsMessages ? $"{ModeLabel} · {VerificationSummary}" : ModeLabel;
        public string ContextWindowSummary => UsesOfficialContextWindow
            ? $"前 {OptionChoice.Duration(MinutesBefore)} · 后 {OptionChoice.Duration(MinutesAfter)} · 补查 {OptionChoice.Rounds(LookupRounds)}"
            : UsesCommunityOverlapWindow
                ? (CommunityOverlapMessages == 0 ? "不重复纳入" : $"衔接 {OptionChoice.OverlapCount(CommunityOverlapMessages)}")
                : "";
        public bool HasCustomCheckDetails => IsCustomVerificationMode || _checks != AcademicRuleChecks.Default;

        internal void SetVerificationPreset(bool strict)
        {
            var isOfficial = _mode == AcademicReadingMode.Official;
            bool? stored = strict == isOfficial ? null : strict;
            SetReading(_reading with { VerifyWithProgram = stored, VerifyWithAi = stored });
        }

        // Each lookup limit stays at least the default window: raising the window raises its limit, and the reverse.
        public int MinutesBefore
        {
            get => _reading.MinutesBefore;
            set => SetReading(_reading with
            {
                MinutesBefore = value,
                MaxMinutesBefore = Math.Max(_reading.MaxMinutesBefore, AtLeast(LookupBeforeChoices, value))
            });
        }
        public int MinutesAfter
        {
            get => _reading.MinutesAfter;
            set => SetReading(_reading with
            {
                MinutesAfter = value,
                MaxMinutesAfter = Math.Max(_reading.MaxMinutesAfter, AtLeast(LookupAfterChoices, value))
            });
        }
        public int MaxMessages
        {
            get => _reading.MaxMessages;
            set => SetReading(_reading with
            {
                MaxMessages = value,
                MaxTotalMessages = Math.Max(_reading.MaxTotalMessages, AtLeast(TotalMessageChoices, value))
            });
        }
        public int MaxMinutesBefore
        {
            get => _reading.MaxMinutesBefore;
            set => SetReading(_reading with
            {
                MaxMinutesBefore = value,
                MinutesBefore = Math.Min(_reading.MinutesBefore, AtMost(WindowChoices, value))
            });
        }
        public int MaxMinutesAfter
        {
            get => _reading.MaxMinutesAfter;
            set => SetReading(_reading with
            {
                MaxMinutesAfter = value,
                MinutesAfter = Math.Min(_reading.MinutesAfter, AtMost(WindowChoices, value))
            });
        }
        public int MaxTotalMessages
        {
            get => _reading.MaxTotalMessages;
            set => SetReading(_reading with
            {
                MaxTotalMessages = value,
                MaxMessages = Math.Min(_reading.MaxMessages, AtMost(MessageChoices, value))
            });
        }
        public int LookupRounds { get => _reading.LookupRounds; set => SetReading(_reading with { LookupRounds = value }); }
        public int CommunityOverlapMessages
        {
            get => _reading.CommunityOverlapMessages;
            set => SetReading(_reading with { CommunityOverlapMessages = value });
        }

        private static int AtLeast(IReadOnlyList<OptionChoice> choices, int value) =>
            choices.Select(choice => choice.Value).Where(choice => choice >= value).DefaultIfEmpty(value).Min();

        private static int AtMost(IReadOnlyList<OptionChoice> choices, int value) =>
            choices.Select(choice => choice.Value).Where(choice => choice <= value).DefaultIfEmpty(value).Max();

        private void SetReading(AcademicReadingOptions value)
        {
            if (value == _reading) return;
            _reading = value;
            _customReading = true;
            RaiseReadingChanged();
            _changed();
        }

        private void RaiseReadingChanged()
        {
            foreach (var name in new[] { nameof(ReadWebLinks), nameof(ReadImages), nameof(ReadFiles),
                         nameof(VerifyWithProgram), nameof(VerifyWithAi),
                         nameof(IsStrictVerification), nameof(IsDirectVerification), nameof(IsCustomVerificationMode),
                         nameof(VerificationSummary), nameof(EditorModePill), nameof(ContextWindowSummary),
                         nameof(HasCustomCheckDetails),
                         nameof(MinutesBefore), nameof(MinutesAfter), nameof(MaxMessages), nameof(MaxMinutesBefore),
                         nameof(MaxMinutesAfter), nameof(MaxTotalMessages), nameof(LookupRounds), nameof(CommunityOverlapMessages) })
                OnPropertyChanged(name);
            UpdateCheckSwitches();
        }

        /// <summary>Applicable core checks shown immediately inside 核对细节.</summary>
        public IReadOnlyList<AdvancedOptionSection> CheckSections
        {
            get
            {
                EnsureCheckSections();
                return _coreCheckSections;
            }
        }

        /// <summary>Applicable expert micro-rules tucked inside a nested expander.</summary>
        public IReadOnlyList<AdvancedOptionSection> ExpertCheckSections
        {
            get
            {
                EnsureCheckSections();
                return _expertCheckSections;
            }
        }

        /// <summary>Checks inactive under the current verification switches, kept editable in a subtle foldout.</summary>
        public IReadOnlyList<AdvancedOptionSection> InactiveCheckSections
        {
            get
            {
                EnsureCheckSections();
                return _inactiveCheckSections;
            }
        }

        public bool HasCoreCheckSections => CheckSections.Count > 0;
        public bool HasExpertCheckSections => ExpertCheckSections.Count > 0;
        public bool HasInactiveCheckSections => InactiveCheckSections.Count > 0;
        public string ExpertCheckHeader => $"判定细则与口语时刻（进阶 · {ExpertCheckSections.Sum(section => section.Rows.Count)} 项）";
        public string InactiveCheckHeader => $"当前核对方式下未生效的项（{InactiveCheckSections.Sum(section => section.Rows.Count)} 项）";

        private void EnsureCheckSections()
        {
            if (_allCheckSections is not null) return;
            var sections = AdvancedOptionRows.RuleChecks(_checkModels, _checks);
            foreach (var row in sections.SelectMany(section => section.Rows))
            {
                row.SetSwitches(VerifyWithProgram, VerifyWithAi);
                row.OnPicked(CheckPicked);
            }
            _allCheckSections = sections;
            RebuildFilteredCheckSections();
        }

        private void RebuildFilteredCheckSections()
        {
            if (_allCheckSections is null) return;
            _coreCheckSections = FilterSections(_allCheckSections, row => row.IsApplicable && row.IsCoreCheck);
            _expertCheckSections = FilterSections(_allCheckSections, row => row.IsApplicable && !row.IsCoreCheck);
            _inactiveCheckSections = FilterSections(_allCheckSections, row => !row.IsApplicable);
        }

        private static IReadOnlyList<AdvancedOptionSection> FilterSections(IReadOnlyList<AdvancedOptionSection> sections,
            Func<AdvancedOptionRow, bool> predicate) =>
            sections.Select(section =>
            {
                var rows = section.Rows.Where(predicate).ToArray();
                return rows.Length == 0 ? null : section with { Rows = rows };
            }).OfType<AdvancedOptionSection>().ToArray();

        private void NotifyCheckSectionsChanged()
        {
            foreach (var name in new[] { nameof(CheckSections), nameof(ExpertCheckSections), nameof(InactiveCheckSections),
                         nameof(HasCoreCheckSections), nameof(HasExpertCheckSections), nameof(HasInactiveCheckSections),
                         nameof(ExpertCheckHeader), nameof(InactiveCheckHeader), nameof(HasCustomCheckDetails) })
                OnPropertyChanged(name);
        }

        // A pick is a reading option like the others: the rule becomes custom and the change is unsaved. Picking the saved
        // checks again restores their saved form, so a group that followed the account-wide checks keeps none of its own.
        private void CheckPicked(AdvancedOptionRow row)
        {
            var picked = AcademicRuleChecks.From(row.Apply(AcademicAdvancedOptions.Default.WithChecks(_checks)));
            _checks = picked;
            SetReading(_reading with { Checks = picked == (_savedChecks ?? _checkFallback) ? _savedChecks : picked });
            OnPropertyChanged(nameof(HasCustomCheckDetails));
        }

        private void UpdateCheckSwitches()
        {
            if (_allCheckSections is null) return;
            foreach (var row in _allCheckSections.SelectMany(section => section.Rows)) row.SetSwitches(VerifyWithProgram, VerifyWithAi);
            RebuildFilteredCheckSections();
            NotifyCheckSectionsChanged();
        }

        /// <summary>Rebuilds the 核对细节 rows from new models and account-wide checks; only for a draft without unsaved changes.</summary>
        internal void RefreshChecks(IReadOnlyList<string> models, AcademicRuleChecks fallback)
        {
            if (fallback == _checkFallback && models.SequenceEqual(_checkModels, StringComparer.Ordinal)) return;
            _checkModels = models;
            _checkFallback = fallback;
            _checks = _reading.Checks ?? fallback;
            OnPropertyChanged(nameof(HasCustomCheckDetails));
            if (_allCheckSections is null) return;
            _allCheckSections = null;
            _coreCheckSections = [];
            _expertCheckSections = [];
            _inactiveCheckSections = [];
            NotifyCheckSectionsChanged();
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
                OnPropertyChanged(nameof(ModeLabel));
                OnPropertyChanged(nameof(Subtitle));
                OnPropertyChanged(nameof(ModeDescription));
                OnPropertyChanged(nameof(ReadsMessages));
                OnPropertyChanged(nameof(UsesOfficialContextWindow));
                OnPropertyChanged(nameof(UsesCommunityOverlapWindow));
                OnPropertyChanged(nameof(IsOfficialMode));
                OnPropertyChanged(nameof(IsCommunityMode));
                OnPropertyChanged(nameof(ContextWindowSummary));
                if (!_customReading)
                {
                    // An uncustomized draft has no checks of its own (a pick makes it custom), so the mode defaults
                    // carry none and _checks stays the account-wide checks.
                    _reading = AcademicReadingOptions.For(value);
                    RaiseReadingChanged();
                }
                else
                {
                    OnPropertyChanged(nameof(VerifyWithProgram));
                    OnPropertyChanged(nameof(VerifyWithAi));
                    OnPropertyChanged(nameof(IsStrictVerification));
                    OnPropertyChanged(nameof(IsDirectVerification));
                    OnPropertyChanged(nameof(IsCustomVerificationMode));
                    OnPropertyChanged(nameof(VerificationSummary));
                    OnPropertyChanged(nameof(EditorModePill));
                    OnPropertyChanged(nameof(HasCustomCheckDetails));
                    UpdateCheckSwitches();
                }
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
        public string ModeLabel => Modes.First(mode => mode.Mode == Mode).Label;
        public string Subtitle => $"{ModeLabel} · {_groupCount:N0} 个群";
        public string ModeDescription => Modes.First(mode => mode.Mode == Mode).Description;
        public bool ReadsMessages => Mode != AcademicReadingMode.Excluded;
        public bool UsesOfficialContextWindow => Mode == AcademicReadingMode.Official;
        public bool UsesCommunityOverlapWindow => Mode == AcademicReadingMode.Community;
        public bool CanDelete => !_rule.IsFallback;
        public string MembersLabel => CanDelete ? "明确指定的群聊与分类" : "还适用于没有匹配其他规则的群聊";
        public ObservableCollection<ReadingSource> Members { get; } = [];
        public IReadOnlyList<ReadingEntry> Entries => _entries;
        public bool HasEntries => _entries.Length > 0;
        public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }
        public bool CanEdit { get => _canEdit; set => SetProperty(ref _canEdit, value); }
        public string ScopeStatus => _scopeStatus;
        public IReadOnlyList<string> EligibleGroupIds { get; private set; } = [];
        public bool NeedsAuthorization => EligibleGroupIds.Count > 0;
        public bool CanAuthorize { get => _canAuthorize; set => SetProperty(ref _canAuthorize, value); }
        public ReadingEntry? SelectedEntry { get => _selectedEntry; set => SetProperty(ref _selectedEntry, value); }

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
            Reading = _customReading && Mode != AcademicReadingMode.Excluded ? _reading : null,
            CategoryIds = Members.Where(item => item.IsCategory).Select(item => item.Id).ToArray(),
            GroupIds = Members.Where(item => !item.IsCategory).Select(item => item.Id).ToArray()
        };

        private static bool SameSource(ReadingSource first, ReadingSource second) => first.IsCategory == second.IsCategory && first.Id == second.Id;

        private static ReadingSource Describe(ReadingSource[] sources, string id, bool isCategory) =>
            sources.FirstOrDefault(member => member.IsCategory == isCategory && member.Id == id) ??
            new(id, isCategory ? "已移除的分类" : "当前不可用的群聊", id, null, isCategory);
    }

    /// <summary>Hosts the trash overlay flush across the full bottom edge of the visible page panel.</summary>
    private sealed class TrashAdorner : System.Windows.Documents.Adorner
    {
        private readonly FrameworkElement _overlay;

        internal TrashAdorner(UIElement page, FrameworkElement overlay) : base(page)
        {
            _overlay = overlay;
            AddVisualChild(overlay);
        }

        internal void Release() => RemoveVisualChild(_overlay);

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int index) =>
            index == 0 ? _overlay : throw new ArgumentOutOfRangeException(nameof(index));

        protected override Size MeasureOverride(Size constraint)
        {
            var size = AdornedElement.RenderSize;
            _overlay.Measure(new Size(size.Width, double.PositiveInfinity));
            return size;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var size = AdornedElement.RenderSize;
            var height = Math.Min(size.Height, _overlay.DesiredSize.Height);
            _overlay.Arrange(new Rect(0, size.Height - height, size.Width, height));
            return finalSize;
        }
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

/// <summary>Hosts an overlay at the bottom edge of its parent without contributing to desired size.</summary>
public sealed class OverlayDecorator : Decorator
{
    protected override Size MeasureOverride(Size constraint)
    {
        Child?.Measure(new Size(constraint.Width, double.PositiveInfinity));
        return default;
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child is { } child)
        {
            var height = Math.Min(arrangeSize.Height, child.DesiredSize.Height);
            child.Arrange(new Rect(0, arrangeSize.Height - height, arrangeSize.Width, height));
        }
        return arrangeSize;
    }
}
