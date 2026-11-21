using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

/// <summary>
/// 群组规则: a chat dragged out of a rule card to the trash (or sent there from its context menu) goes to the hidden
/// 不再总结 rule. WPF drag and drop cannot be driven here, so the drop is exercised through the same draft operation.
/// </summary>
public sealed class AcademicReadingRulesDragTests
{
    private const string Muted = "synthetic-muted";

    [Fact]
    public void An_excluded_chat_matches_the_exclusion_list_before_its_category_and_the_fallback()
    {
        var rules = RulesWithExclusion();
        Assert.Equal(AcademicReadingRule.ExclusionListId, AcademicReadingRule.For(rules, Muted, "academic").Id);
        Assert.Equal("official", AcademicReadingRule.For(rules, "synthetic-notice", "academic").Id);
        Assert.Equal("other", AcademicReadingRule.For(rules, "synthetic-club", "clubs").Id);
        var matched = AcademicReadingRule.Match(rules,
            [Candidate(Muted, "academic"), Candidate("synthetic-notice", "academic"), Candidate("synthetic-club", "clubs")]);
        Assert.Equal(AcademicReadingMode.Excluded, matched[Muted].Mode);
        Assert.Equal(AcademicReadingMode.Official, matched["synthetic-notice"].Mode);
        Assert.True(matched["synthetic-club"].IsFallback);
    }

    [Fact]
    public void The_store_accepts_the_exclusion_list_before_the_fallback_but_not_a_chat_in_two_rules()
    {
        var normalized = AcademicWorkflowStore.NormalizeReadingRules(RulesWithExclusion());
        Assert.True(normalized[^1].IsFallback);
        var exclusions = Assert.Single(normalized, rule => rule.IsExclusionList);
        Assert.Equal(AcademicReadingMode.Excluded, exclusions.Mode);
        Assert.Equal(Muted, Assert.Single(exclusions.GroupIds));
        // An excluded chat never gets the review pass by default either.
        Assert.False(exclusions.ReviewsAnswers);
        Assert.Throws<ArgumentException>(() => AcademicWorkflowStore.NormalizeReadingRules(
        [
            new("official", "官方通知", AcademicReadingMode.Official, "", ["academic"], [Muted]),
            AcademicReadingRule.ExclusionList([Muted]),
            new("other", "其他群聊", AcademicReadingMode.Community, "", [], [], IsFallback: true)
        ]));
    }

    [Fact]
    public void Only_the_reserved_rule_that_is_not_the_fallback_is_the_exclusion_list()
    {
        Assert.True(AcademicReadingRule.ExclusionList([]).IsExclusionList);
        Assert.DoesNotContain(AcademicReadingRule.Defaults(), rule => rule.IsExclusionList);
        Assert.False((AcademicReadingRule.ExclusionList([]) with { IsFallback = true }).IsExclusionList);
        Assert.False((AcademicReadingRule.ExclusionList([]) with { Id = "other-id" }).IsExclusionList);
    }

    // Run from GroupMemoryManagementRenderTests, which owns the one WPF Application and its resources.
    internal static void AssertTrashAndContextMenuReplaceTheMovePicker()
    {
        const string group = "synthetic-group";
        const string context = "synthetic-trash-context";
        var now = DateTimeOffset.UtcNow;
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()),
            [new(group, "合成兴趣社团")],
            new(now.AddDays(-2), now, now.AddDays(-1), now, TimeZoneInfo.Utc, allowSampleFallback: false));
        AcademicReadingRule[] rules =
        [
            new("official", "官方通知", AcademicReadingMode.Official, "", ["academic"], [group]),
            new("other", "其他群聊", AcademicReadingMode.Community, "", [], [], IsFallback: true)
        ];
        var snapshot = new AcademicDrawerSnapshot(null, [], string.Empty, true)
        {
            ReadingRules = rules, ReadingRulesContext = context,
            ReadingScopesByRule = new Dictionary<string, AcademicReadingRuleScope>()
        };
        IReadOnlyList<AcademicReadingRule>? saved = null;
        var view = new AcademicReadingRulesView { Background = Brushes.White, Foreground = Brushes.Black };
        view.SaveRequested = (next, savedContext) =>
        {
            Assert.Equal(context, savedContext);
            saved = next;
            return Task.CompletedTask;
        };
        view.ApplySnapshot(snapshot, viewModel);
        Layout(view);
        var cards = Assert.IsType<Grid>(view.FindName("RuleCardsRegion"));
        var save = Assert.IsType<Button>(view.FindName("SaveRulesButton"));
        var status = Assert.IsType<TextBlock>(view.FindName("RuleStatus"));

        // The trash waits collapsed until a chat drag starts; only its drop zone takes hits and drops.
        var overlay = Assert.IsType<Grid>(view.FindName("TrashOverlay"));
        Assert.Equal(Visibility.Collapsed, overlay.Visibility);
        Assert.True(Assert.IsType<Border>(view.FindName("TrashDropZone")).AllowDrop);
        Assert.False(Assert.IsType<Border>(view.FindName("TrashGlow")).IsHitTestVisible);
        Assert.False(Assert.IsType<Border>(view.FindName("TrashPill")).IsHitTestVisible);
        Assert.Equal("\uE74D", Assert.IsType<TextBlock>(view.FindName("TrashIcon")).Text); // Segoe Fluent Icons: Delete
        // Shown, it overlays the view instead of pushing the rule cards around.
        var board = Assert.IsType<StackPanel>(view.FindName("RuleBoard"));
        view.Measure(new Size(600, double.PositiveInfinity));
        var height = view.DesiredSize.Height;
        overlay.Visibility = Visibility.Visible;
        Layout(view);
        view.Measure(new Size(600, double.PositiveInfinity));
        Assert.Equal(height, view.DesiredSize.Height, 1);
        Assert.Equal(0d, board.TranslatePoint(default, view).Y, 1);
        overlay.Visibility = Visibility.Collapsed;

        // A chat row has no destination picker or move button any more, only the context menu.
        foreach (var card in RuleCards(cards)) card.IsExpanded = true;
        Layout(view);
        var list = Assert.Single(Descendants(cards).OfType<ListBox>(), control => control.Name == "RuleSourceList" && control.Items.Count > 0);
        list.SelectedItem = Assert.Single(list.Items.Cast<object>(), item => (string?)item.GetType().GetProperty("Label")?.GetValue(item) == "合成兴趣社团");
        Layout(view);
        Assert.DoesNotContain(Descendants(view).OfType<FrameworkElement>(), element => element.Name is "DestinationPicker" or "MoveEntryButton");
        Assert.IsType<ContextMenu>(list.ContextMenu);
        Assert.Equal(["移到“其他群聊”", "不再总结"], MenuNames(view, group));

        // 不再总结: the chat leaves every card, the hidden rule holds it, and the change is a draft until saved.
        Assert.IsType<RelayCommand>(Assert.Single(view.EntryMenuItems(group), item => AutomationProperties.GetName(item) == "不再总结").Command)
            .Execute(null);
        Layout(view);
        Assert.True(view.HasUnsavedChanges);
        Assert.True(save.IsEnabled);
        Assert.Contains("「合成兴趣社团」将不再总结", status.Text);
        Assert.Equal(["official", "other"], view.RuleCardIds);
        Assert.Equal(2, Descendants(cards).OfType<Border>().Count(border => border.Name == "RuleDropTarget"));
        Assert.DoesNotContain(Descendants(cards).OfType<TextBlock>(), text => text.Text == "合成兴趣社团");
        Assert.Empty(view.EntryMenuItems(group));
        var draft = view.DraftRules;
        Assert.True(draft[^1].IsFallback);
        var exclusions = Assert.Single(draft, rule => rule.IsExclusionList);
        Assert.Equal(AcademicReadingMode.Excluded, exclusions.Mode);
        Assert.Equal(group, Assert.Single(exclusions.GroupIds));
        Assert.DoesNotContain(draft.Where(rule => !rule.IsExclusionList), rule => rule.GroupIds.Contains(group));
        Assert.Equal(AcademicReadingRule.ExclusionListId, AcademicReadingRule.For(draft, group, "academic").Id);
        // The hidden rule is never a target by name, and a chat is excluded once.
        var token = AcademicReadingRulesView.ExternalGroupToken(group);
        Assert.False(view.AddExternal(token, "不再总结"));
        Assert.False(view.ExcludeGroup(group));

        // Dragged back from the grouping cards it is read under that rule again; here that undoes the draft.
        Assert.True(view.AddExternal(token, "官方通知"));
        Assert.DoesNotContain(view.DraftRules, rule => rule.IsExclusionList);
        Assert.False(view.HasUnsavedChanges);

        // Saved, 不再总结 sits just before the fallback and the store accepts it.
        Assert.True(view.ExcludeGroup(group));
        save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, save));
        Assert.NotNull(saved);
        var stored = saved!;
        Assert.True(stored[^1].IsFallback);
        Assert.Equal(AcademicReadingRule.ExclusionListId, stored[^2].Id);
        Assert.Equal(stored.Count, AcademicWorkflowStore.NormalizeReadingRules(stored).Length);
        Assert.False(view.HasUnsavedChanges);
        Assert.Equal(["official", "other"], view.RuleCardIds);

        // Stored at another position it is still the same rule set, and still hidden.
        view.ApplySnapshot(snapshot with { ReadingRules = [stored[^2], stored[0], stored[^1]], ReadingRulesContext = context + "-reloaded" },
            viewModel);
        Assert.False(view.HasUnsavedChanges);
        Assert.Equal(["official", "other"], view.RuleCardIds);
        Assert.Empty(view.EntryMenuItems(group));
        // Any card takes it back, the fallback included; 撤销 restores the exclusion.
        Assert.True(view.AddExternal(token, "其他群聊"));
        Assert.DoesNotContain(view.DraftRules, rule => rule.IsExclusionList);
        Assert.True(view.HasUnsavedChanges);
        Assert.Equal(["移到“官方通知”", "不再总结"], MenuNames(view, group));
        var reset = Assert.IsType<Button>(view.FindName("ResetRulesButton"));
        reset.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, reset));
        Assert.False(view.HasUnsavedChanges);
        Assert.Single(view.DraftRules, rule => rule.IsExclusionList);

        AssertOneRuleSlotStaysFreeForTheTrash(viewModel, snapshot, group);
    }

    // The store holds at most 24 rules; with 23 cards no new card can be added, yet the trash still works.
    private static void AssertOneRuleSlotStaysFreeForTheTrash(MainWindowViewModel viewModel, AcademicDrawerSnapshot snapshot, string group)
    {
        AcademicReadingRule[] Rules(int extra) =>
        [
            new("official", "官方通知", AcademicReadingMode.Official, "", ["academic"], [group]),
            .. Enumerable.Range(1, extra).Select(index =>
                new AcademicReadingRule($"synthetic-rule-{index}", $"合成规则 {index}", AcademicReadingMode.Community, "", [], [])),
            new("other", "其他群聊", AcademicReadingMode.Community, "", [], [], IsFallback: true)
        ];
        var view = new AcademicReadingRulesView { Background = Brushes.White, Foreground = Brushes.Black };
        view.ApplySnapshot(snapshot with { ReadingRules = Rules(21), ReadingRulesContext = "synthetic-limit-23" }, viewModel);
        Layout(view);
        var add = Assert.Single(Descendants(Assert.IsType<Grid>(view.FindName("RuleCardsRegion"))).OfType<Button>(),
            button => button.Name == "AddRuleButton");
        Assert.False(add.IsEnabled);
        Assert.True(view.ExcludeGroup(group));
        Assert.Equal(24, AcademicWorkflowStore.NormalizeReadingRules(view.DraftRules).Length);

        // Rule sets saved before the trash existed may already use all 24 slots; then the trash is not offered.
        view.ApplySnapshot(snapshot with { ReadingRules = Rules(22), ReadingRulesContext = "synthetic-limit-24" }, viewModel);
        Assert.False(view.ExcludeGroup(group));
        var names = MenuNames(view, group);
        Assert.Contains("移到“其他群聊”", names);
        Assert.DoesNotContain("不再总结", names);
    }

    private static AcademicReadingRule[] RulesWithExclusion() =>
    [
        new("official", "官方通知", AcademicReadingMode.Official, "", ["academic"], []),
        AcademicReadingRule.ExclusionList([Muted]),
        new("other", "其他群聊", AcademicReadingMode.Community, "", [], [], IsFallback: true)
    ];

    private static AcademicReadingCandidate Candidate(string id, string categoryId) => new(new(id, id), categoryId, true, true);

    private static IReadOnlyList<string> MenuNames(AcademicReadingRulesView view, string groupId) =>
        view.EntryMenuItems(groupId).Select(item => AutomationProperties.GetName(item)).ToList();

    private static IEnumerable<Expander> RuleCards(DependencyObject root) =>
        Descendants(root).OfType<Expander>().Where(expander => expander.Name == "RuleDisclosure").ToArray();

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static void Layout(FrameworkElement frame, double width = 600, double height = 620)
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        for (var pass = 0; pass < 2; pass++)
        {
            frame.Measure(new(width, height));
            frame.Arrange(new Rect(0, 0, width, height));
            frame.UpdateLayout();
        }
    }
}
