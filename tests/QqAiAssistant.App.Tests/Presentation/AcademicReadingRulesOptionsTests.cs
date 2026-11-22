using System.Windows;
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

/// <summary>规则组设置里的“整理时读取”和“上下文窗口”：保存前都是草稿，跳过的规则不显示这些选项。</summary>
internal static class AcademicReadingRulesOptionsTests
{
    // Run from GroupMemoryManagementRenderTests, which owns the one WPF Application and its resources.
    internal static void AssertReadingOptionsAreDraftsAndHiddenWhenSkipped()
    {
        const string group = "synthetic-options-group";
        var now = DateTimeOffset.UtcNow;
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()),
            [new(group, "合成课程群")],
            new(now.AddDays(-2), now, now.AddDays(-1), now, TimeZoneInfo.Utc, allowSampleFallback: false));
        AcademicReadingRule[] rules =
        [
            new("official", "官方通知", AcademicReadingMode.Official, "", ["academic"], []),
            AcademicReadingRule.ExclusionList([group]),
            new("other", "其他群聊", AcademicReadingMode.Community, "", [], [], IsFallback: true)
        ];
        var snapshot = new AcademicDrawerSnapshot(null, [], string.Empty, true)
        {
            ReadingRules = rules, ReadingRulesContext = "synthetic-options",
            ReadingScopesByRule = new Dictionary<string, AcademicReadingRuleScope>()
        };
        IReadOnlyList<AcademicReadingRule>? saved = null;
        var view = new AcademicReadingRulesView { Background = Brushes.White, Foreground = Brushes.Black };
        view.SaveRequested = (next, _) =>
        {
            saved = next;
            return Task.CompletedTask;
        };
        view.ApplySnapshot(snapshot, viewModel);
        Layout(view);
        // The hidden 不再总结 rule is never a card, so its options can never be shown or edited.
        Assert.Equal(["official", "other"], view.RuleCardIds);
        Assert.Contains("模型调用", Assert.IsType<TextBlock>(view.FindName("LookupLimitCaption")).Text, StringComparison.Ordinal);
        var options = Assert.IsType<Grid>(view.FindName("RuleReadingOptions"));
        var save = Assert.IsType<Button>(view.FindName("SaveRulesButton"));

        OpenEditor(view, 0);
        Assert.Equal(Visibility.Visible, options.Visibility);
        var images = Assert.IsType<CheckBox>(view.FindName("RuleReadImages"));
        var files = Assert.IsType<CheckBox>(view.FindName("RuleReadFiles"));
        var links = Assert.IsType<CheckBox>(view.FindName("RuleReadWebLinks"));
        var verifyProgram = Assert.IsType<CheckBox>(view.FindName("RuleVerifyWithProgram"));
        var verifyAi = Assert.IsType<CheckBox>(view.FindName("RuleVerifyWithAi"));
        var reviewAnswers = Assert.IsType<CheckBox>(view.FindName("RuleReviewAnswers"));
        var officialContext = Assert.IsType<StackPanel>(view.FindName("RuleOfficialContextWindow"));
        var communityContext = Assert.IsType<StackPanel>(view.FindName("RuleCommunityContextWindow"));
        Assert.Equal("图片", images.Content);
        Assert.Equal("聊天提问时复核回答", reviewAnswers.Content);
        Assert.Equal(Visibility.Visible, officialContext.Visibility);
        Assert.Equal(Visibility.Collapsed, communityContext.Visibility);
        Assert.True(images.IsChecked);
        Assert.True(files.IsChecked);
        Assert.True(links.IsChecked);
        Assert.True(verifyProgram.IsChecked);
        Assert.True(verifyAi.IsChecked);
        Assert.False(view.HasUnsavedChanges);

        verifyProgram.IsChecked = false;
        Layout(view);
        Assert.True(view.HasUnsavedChanges);
        Assert.False(view.DraftRules[0].VerifiesExtractionWithProgram);
        verifyProgram.IsChecked = true;
        Layout(view);
        Assert.False(view.HasUnsavedChanges);

        var maxMessages = Assert.IsType<ComboBox>(view.FindName("RuleMaxMessages"));
        var maxTotalMessages = Assert.IsType<ComboBox>(view.FindName("RuleMaxTotalMessages"));
        var rounds = Assert.IsType<ComboBox>(view.FindName("RuleLookupRounds"));
        maxMessages.SelectedValue = AcademicReadingOptions.Unlimited;
        rounds.SelectedValue = AcademicReadingOptions.Unlimited;
        Layout(view);
        Assert.Equal(AcademicReadingOptions.Unlimited, maxTotalMessages.SelectedValue);
        Assert.Equal(AcademicReadingOptions.Unlimited, view.DraftRules[0].Options.MaxMessages);
        Assert.Equal(AcademicReadingOptions.Unlimited, view.DraftRules[0].Options.MaxTotalMessages);
        Assert.Equal(AcademicReadingOptions.Unlimited, view.DraftRules[0].Options.LookupRounds);
        Assert.True(view.DraftRules[0].Options.IsValid);
        maxMessages.SelectedValue = 8;
        maxTotalMessages.SelectedValue = 24;
        rounds.SelectedValue = 2;
        Layout(view);

        images.IsChecked = false;
        Layout(view);
        Assert.True(view.HasUnsavedChanges);
        Assert.True(save.IsEnabled);
        Assert.False(view.DraftRules[0].Options.ReadImages);
        images.IsChecked = true;
        Layout(view);
        Assert.False(view.HasUnsavedChanges);

        // A lookup limit is never below the default window: raising the window raises the limit.
        var maxBefore = Assert.IsType<ComboBox>(view.FindName("RuleMaxMinutesBefore"));
        var before = Assert.IsType<ComboBox>(view.FindName("RuleMinutesBefore"));
        maxBefore.SelectedValue = 15;
        before.SelectedValue = 30;
        rounds.SelectedValue = 3;
        images.IsChecked = false;
        Layout(view);
        var draft = view.DraftRules[0].Options;
        Assert.Equal(30, draft.MinutesBefore);
        Assert.Equal(60, draft.MaxMinutesBefore);
        Assert.Equal(60, maxBefore.SelectedValue);
        Assert.Equal(3, draft.LookupRounds);
        Assert.True(draft.IsValid);

        save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, save));
        Assert.NotNull(saved);
        var stored = AcademicWorkflowStore.NormalizeReadingRules(saved!);
        Assert.Equal(draft, stored[0].Reading);
        Assert.Null(Assert.Single(stored, rule => rule.IsExclusionList).Reading);
        Assert.Null(stored[^1].Reading);
        Assert.False(view.HasUnsavedChanges);
        view.ApplySnapshot(snapshot with { ReadingRules = stored, ReadingRulesContext = "synthetic-options-saved" }, viewModel);
        Layout(view);
        Assert.False(view.HasUnsavedChanges);

        // Untouched options follow the mode; a rule switched to 跳过 hides them and stores none.
        OpenEditor(view, 1);
        Assert.False(images.IsChecked);
        Assert.Equal(Visibility.Collapsed, officialContext.Visibility);
        Assert.Equal(Visibility.Visible, communityContext.Visibility);
        var overlap = Assert.IsType<ComboBox>(view.FindName("RuleCommunityOverlapMessages"));
        Assert.Equal(AcademicReadingOptions.DefaultCommunityOverlapMessages, overlap.SelectedValue);
        var mode = Assert.IsType<ComboBox>(view.FindName("RuleMode"));
        mode.SelectedValue = AcademicReadingMode.Official;
        Layout(view);
        Assert.Equal(Visibility.Visible, officialContext.Visibility);
        Assert.Equal(Visibility.Collapsed, communityContext.Visibility);
        Assert.True(images.IsChecked);
        Assert.Null(view.DraftRules[^1].Reading);
        Assert.Equal(AcademicReadingOptions.OfficialDefaults, view.DraftRules[^1].Options);
        mode.SelectedValue = AcademicReadingMode.Excluded;
        Layout(view);
        Assert.Equal(Visibility.Collapsed, options.Visibility);
        Assert.Null(view.DraftRules[^1].Reading);
    }

    private static void OpenEditor(AcademicReadingRulesView view, int index)
    {
        var back = Assert.IsType<Button>(view.FindName("BackToRulesButton"));
        back.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, back));
        Layout(view);
        var cards = Assert.IsType<Grid>(view.FindName("RuleCardsRegion"));
        var gear = Descendants(cards).OfType<Button>().Where(button => button.ToolTip as string == "设置规则").ElementAt(index);
        gear.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, gear));
        Layout(view);
        Assert.Equal(Visibility.Visible, Assert.IsType<Border>(view.FindName("RuleEditor")).Visibility);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static void Layout(FrameworkElement frame, double width = 760, double height = 900)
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
