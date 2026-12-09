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
        var automationCard = Assert.IsType<Border>(view.FindName("RuleAutomationCard"));
        var officialCadence = Assert.IsType<Border>(view.FindName("RuleOfficialCadence"));
        var communityCadence = Assert.IsType<Border>(view.FindName("RuleCommunityCadence"));
        var cadenceAdvanced = Assert.IsType<Expander>(view.FindName("RuleCadenceAdvancedExpander"));
        var cadenceSummary = Assert.IsType<TextBlock>(view.FindName("OfficialCadenceRuleSummaryText"));
        Assert.Equal(Visibility.Visible, automationCard.Visibility);
        Assert.Equal(Visibility.Visible, officialCadence.Visibility);
        Assert.Equal(Visibility.Collapsed, communityCadence.Visibility);
        Assert.False(cadenceAdvanced.IsExpanded);

        var officialTexts = Descendants(officialCadence).OfType<TextBlock>().Select(tb => tb.Text).ToArray();
        Assert.Contains("等群安静再整理", officialTexts);
        Assert.Contains("所有官方群共用缓冲", officialTexts);
        Assert.DoesNotContain(officialTexts, text => text.Contains("整理间隔", StringComparison.Ordinal));
        Assert.Equal("第一条通知到达后至少等 10 分钟；到点时若距最后一条已过 1 分钟（可与冷静期重叠）就立即打包，否则继续等安静满 1 分钟，最多 20 分钟。", cadenceSummary.Text);

        cadenceAdvanced.IsExpanded = true;
        Layout(view);
        var cooldownCombo = Assert.IsType<ComboBox>(view.FindName("OfficialCooldownCombo"));
        var settleCombo = Assert.IsType<ComboBox>(view.FindName("OfficialQuietSettleCombo"));
        var maxSpanCombo = Assert.IsType<ComboBox>(view.FindName("OfficialMaxSpanCombo"));
        Assert.Contains("最后一条", Assert.IsType<string>(settleCombo.ToolTip), StringComparison.Ordinal);
        Assert.Contains("重叠", Assert.IsType<string>(settleCombo.ToolTip), StringComparison.Ordinal);
        Assert.Contains("启动首次补查", Assert.IsType<string>(maxSpanCombo.ToolTip), StringComparison.Ordinal);
        Assert.Equal([5, 10, 15, 20, 30], viewModel.OfficialQuietWindowIntervals.Select(o => o.Minutes).ToArray());
        Assert.Equal([30, 60, 120, 180, 300], viewModel.OfficialQuietSettleIntervals.Select(o => o.Seconds).ToArray());
        cooldownCombo.SelectedValue = 15;
        settleCombo.SelectedValue = 30;
        Layout(view);
        Assert.All(viewModel.OfficialQuietMaxAgeIntervals, o => Assert.True(o.Minutes >= 15));
        maxSpanCombo.SelectedValue = 30;
        Layout(view);
        Assert.Equal("第一条通知到达后至少等 15 分钟；到点时若距最后一条已过 30 秒（可与冷静期重叠）就立即打包，否则继续等安静满 30 秒，最多 30 分钟。", cadenceSummary.Text);

        // Restore defaults and collapse the cadence expander so downstream checks observe the default state.
        viewModel.OfficialGroupQuietWindowMinutes = 10;
        viewModel.OfficialQuietSettleSeconds = 60;
        viewModel.OfficialGroupMaxAgeMinutes = 20;
        cadenceAdvanced.IsExpanded = false;
        Layout(view);
        Assert.Equal("第一条通知到达后至少等 10 分钟；到点时若距最后一条已过 1 分钟（可与冷静期重叠）就立即打包，否则继续等安静满 1 分钟，最多 20 分钟。", cadenceSummary.Text);

        var readingSubmenu = Assert.IsType<Expander>(view.FindName("RuleReadingOptionsSubmenu"));
        var checkDetails = Assert.IsType<Expander>(view.FindName("RuleCheckDetails"));
        // Both advanced sections start collapsed for beginners; expand when adjusting window options.
        Assert.False(readingSubmenu.IsExpanded);
        Assert.False(checkDetails.IsExpanded);
        readingSubmenu.IsExpanded = true;
        checkDetails.IsExpanded = true;
        Layout(view);
        Assert.Equal(Visibility.Visible, options.Visibility);
        var images = Assert.IsType<CheckBox>(view.FindName("RuleReadImages"));
        var files = Assert.IsType<CheckBox>(view.FindName("RuleReadFiles"));
        var links = Assert.IsType<CheckBox>(view.FindName("RuleReadWebLinks"));
        var strictButton = Assert.IsType<Button>(view.FindName("RuleVerificationStrictButton"));
        var directButton = Assert.IsType<Button>(view.FindName("RuleVerificationDirectButton"));
        var customNotice = Assert.IsType<Border>(view.FindName("RuleCustomVerificationNotice"));
        var verifyProgram = Assert.IsType<CheckBox>(view.FindName("RuleVerifyWithProgram"));
        var verifyAi = Assert.IsType<CheckBox>(view.FindName("RuleVerifyWithAi"));
        Assert.Null(view.FindName("RuleReviewAnswers"));
        var officialContext = Assert.IsType<StackPanel>(view.FindName("RuleOfficialContextWindow"));
        var communityContext = Assert.IsType<StackPanel>(view.FindName("RuleCommunityContextWindow"));
        Assert.Equal("图片", images.Content);
        Assert.Equal(Visibility.Visible, officialContext.Visibility);
        Assert.Equal(Visibility.Collapsed, communityContext.Visibility);
        Assert.True(images.IsChecked);
        Assert.True(files.IsChecked);
        Assert.True(links.IsChecked);
        Assert.Equal(true, strictButton.Tag);
        Assert.Equal(false, directButton.Tag);
        Assert.Equal(Visibility.Collapsed, customNotice.Visibility);
        Assert.True(verifyProgram.IsChecked);
        Assert.True(verifyAi.IsChecked);
        Assert.False(view.HasUnsavedChanges);

        // Two-option verification selector switches both underlying flags cleanly and tracks dirty state.
        directButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, directButton));
        Layout(view);
        Assert.True(view.HasUnsavedChanges);
        Assert.Equal(false, strictButton.Tag);
        Assert.Equal(true, directButton.Tag);
        Assert.Equal(Visibility.Collapsed, customNotice.Visibility);
        Assert.False(verifyProgram.IsChecked);
        Assert.False(verifyAi.IsChecked);
        Assert.False(view.DraftRules[0].VerifiesExtractionWithProgram);
        Assert.False(view.DraftRules[0].VerifiesExtractionWithAi);

        strictButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, strictButton));
        Layout(view);
        Assert.False(view.HasUnsavedChanges);
        Assert.Equal(true, strictButton.Tag);
        Assert.Equal(false, directButton.Tag);
        Assert.True(verifyProgram.IsChecked);
        Assert.True(verifyAi.IsChecked);

        // Fine-tuning one underlying switch shows the custom-combination notice until snapped back.
        verifyProgram.IsChecked = false;
        Layout(view);
        Assert.True(view.HasUnsavedChanges);
        Assert.Equal(false, strictButton.Tag);
        Assert.Equal(false, directButton.Tag);
        Assert.Equal(Visibility.Visible, customNotice.Visibility);
        Assert.False(view.DraftRules[0].VerifiesExtractionWithProgram);
        verifyProgram.IsChecked = true;
        Layout(view);
        Assert.False(view.HasUnsavedChanges);
        Assert.Equal(Visibility.Collapsed, customNotice.Visibility);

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
        Assert.Equal(Visibility.Visible, automationCard.Visibility);
        Assert.Equal(Visibility.Collapsed, officialCadence.Visibility);
        Assert.Equal(Visibility.Visible, communityCadence.Visibility);
        Assert.False(readingSubmenu.IsExpanded);
        readingSubmenu.IsExpanded = true;
        Layout(view);
        Assert.False(images.IsChecked);
        Assert.Equal(false, strictButton.Tag);
        Assert.Equal(true, directButton.Tag);
        Assert.Equal(Visibility.Collapsed, officialContext.Visibility);
        Assert.Equal(Visibility.Visible, communityContext.Visibility);
        var overlap = Assert.IsType<ComboBox>(view.FindName("RuleCommunityOverlapMessages"));
        Assert.Equal(AcademicReadingOptions.DefaultCommunityOverlapMessages, overlap.SelectedValue);
        var mode = Assert.IsType<ComboBox>(view.FindName("RuleMode"));
        mode.SelectedValue = AcademicReadingMode.Official;
        Layout(view);
        Assert.Equal(Visibility.Visible, officialCadence.Visibility);
        Assert.Equal(Visibility.Collapsed, communityCadence.Visibility);
        Assert.Equal(Visibility.Visible, officialContext.Visibility);
        Assert.Equal(Visibility.Collapsed, communityContext.Visibility);
        Assert.True(images.IsChecked);
        Assert.Equal(true, strictButton.Tag);
        Assert.Null(view.DraftRules[^1].Reading);
        Assert.Equal(AcademicReadingOptions.OfficialDefaults, view.DraftRules[^1].Options);
        mode.SelectedValue = AcademicReadingMode.Excluded;
        Layout(view);
        Assert.Equal(Visibility.Collapsed, automationCard.Visibility);
        Assert.Equal(Visibility.Collapsed, options.Visibility);
        Assert.Null(view.DraftRules[^1].Reading);

        AssertCheckDetailsArePerRuleGroupDrafts();
    }

    private const string TentativeRow = "复核规则：核对影响行动的不确定性";
    private const string VerifiedDateRow = "程序已核实的日期，要不要再复核";
    private const string EveningRow = "“晚7点”这类写法";
    private const string NoonRow = "只写了“中午前”这类说法、没有具体时刻时";
    private const string QuoteRow = "模型引用的原文对不上时";
    private const string ReviewModelRow = "AI 复核用哪个模型";

    // 核对细节: progressive disclosure separates active core checks, expert micro-rules, and inactive checks;
    // a rule group without checks of its own shows the account-wide ones; a pick is an unsaved reading option;
    // saved checks come back with the snapshot.
    private static void AssertCheckDetailsArePerRuleGroupDrafts()
    {
        var now = DateTimeOffset.UtcNow;
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()),
            [new("synthetic-checks-group", "合成课程群")],
            new(now.AddDays(-2), now, now.AddDays(-1), now, TimeZoneInfo.Utc, allowSampleFallback: false));
        var ownChecks = AcademicRuleChecks.Default with { NoonWording = AcademicNoonWording.Noon };
        AcademicReadingRule[] rules =
        [
            new("official", "官方通知", AcademicReadingMode.Official, "", ["academic"], []),
            new("other", "其他群聊", AcademicReadingMode.Community, "", [], [], IsFallback: true,
                Reading: AcademicReadingOptions.CommunityDefaults with { Checks = ownChecks })
        ];
        var snapshot = new AcademicDrawerSnapshot(null, [], string.Empty, true)
        {
            ReadingRules = rules, ReadingRulesContext = "synthetic-checks",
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
        OpenEditor(view, 0);
        var details = Assert.IsType<Expander>(view.FindName("RuleCheckDetails"));
        var expertExpander = Assert.IsType<Expander>(view.FindName("RuleExpertCheckDetails"));
        var inactiveExpander = Assert.IsType<Expander>(view.FindName("RuleInactiveCheckDetails"));
        Assert.Equal("核对细节", AutomationProperties.GetName(details));
        Assert.False(details.IsExpanded);
        Assert.False(expertExpander.IsExpanded);
        Assert.False(inactiveExpander.IsExpanded);
        details.IsExpanded = true;
        Layout(view);
        // Strict mode shows the 3 core rows directly; expert micro-rules and inactive rows stay tucked in collapsed expanders.
        Assert.Contains(CoreComboBoxes(view), box => AutomationProperties.GetName(box) == ReviewModelRow);
        Assert.Contains(CoreComboBoxes(view), box => AutomationProperties.GetName(box) == VerifiedDateRow);
        Assert.DoesNotContain(CoreComboBoxes(view), box => AutomationProperties.GetName(box) == QuoteRow);
        Assert.Equal(Visibility.Visible, expertExpander.Visibility);
        Assert.Equal(Visibility.Visible, inactiveExpander.Visibility);

        ExpandAllCheckGroups(view);
        Assert.Equal("开启（默认）", Selected(view, TentativeRow));

        // (a) Account-wide checks loaded after the view was filled reach the rows of a group without checks of its own.
        var accountWide = AcademicAdvancedOptions.Default with
        {
            ReviewTentativeDates = false, EveningClock = AcademicEveningClock.Review
        };
        viewModel.ApplyLearningSnapshot(Learning(accountWide));
        Layout(view);
        Assert.Equal("关闭", Selected(view, TentativeRow));
        Assert.Equal("交给 AI 复核", Selected(view, EveningRow));
        Assert.Equal("显示模型的引用（默认）", Selected(view, QuoteRow));
        Assert.True(Row(view, TentativeRow).IsChanged);
        Assert.Contains(Check(view, ReviewModelRow).Items.Cast<AdvancedOptionChoice>(),
            choice => choice.Label == "改用 gpt-6-astra");
        Assert.Contains(TextBlocks(view), text => text.Text == "开着“AI 复核”时才起作用");
        Assert.False(view.HasUnsavedChanges);
        Assert.Null(view.DraftRules[0].Reading);

        // (c) Switching verification updates applicability & group placement; inactive checks stay editable and faded.
        var verifyProgram = Assert.IsType<CheckBox>(view.FindName("RuleVerifyWithProgram"));
        var verifyAi = Assert.IsType<CheckBox>(view.FindName("RuleVerifyWithAi"));
        AssertApplicable(view, TentativeRow, true);
        AssertApplicable(view, VerifiedDateRow, true);
        AssertApplicable(view, QuoteRow, false);
        Assert.True(Check(view, QuoteRow).IsEnabled);
        verifyAi.IsChecked = false;
        Layout(view);
        AssertApplicable(view, TentativeRow, false);
        AssertApplicable(view, VerifiedDateRow, false);
        AssertApplicable(view, EveningRow, true);
        verifyProgram.IsChecked = false;
        Layout(view);
        AssertApplicable(view, EveningRow, false);
        AssertApplicable(view, QuoteRow, true);
        Assert.Contains(CoreComboBoxes(view), box => AutomationProperties.GetName(box) == QuoteRow);
        Assert.Equal(Visibility.Collapsed, expertExpander.Visibility);
        verifyProgram.IsChecked = true;
        verifyAi.IsChecked = true;
        Layout(view);
        AssertApplicable(view, TentativeRow, true);
        AssertApplicable(view, QuoteRow, false);
        Assert.False(view.HasUnsavedChanges);

        // (b) A pick is an unsaved change of this group only; the other reading options stay as they were.
        Pick(view, QuoteRow, "显示整条原消息");
        Layout(view);
        Assert.True(view.HasUnsavedChanges);
        Assert.True(Assert.IsType<Button>(view.FindName("SaveRulesButton")).IsEnabled);
        Assert.True(Row(view, QuoteRow).IsChanged);
        var picked = AcademicRuleChecks.From(accountWide) with { UnverifiedQuoteDisplay = AcademicUnverifiedQuoteDisplay.WholeMessage };
        var reading = Assert.IsType<AcademicReadingOptions>(view.DraftRules[0].Reading);
        Assert.Equal(picked, reading.Checks);
        Assert.Equal(AcademicReadingOptions.OfficialDefaults, reading with { Checks = null });
        Assert.Equal(ownChecks, view.DraftRules[1].Options.Checks);
        // Picking the account-wide value again leaves the group without checks of its own: nothing to save.
        Pick(view, QuoteRow, "显示模型的引用（默认）");
        Layout(view);
        Assert.False(view.HasUnsavedChanges);
        Assert.Null(view.DraftRules[0].Options.Checks);
        Pick(view, QuoteRow, "显示整条原消息");
        Layout(view);
        Assert.Equal(picked, view.DraftRules[0].Options.Checks);

        // A group with checks of its own shows them, not the account-wide ones; its mode moves the switches and placement.
        OpenEditor(view, 1);
        ExpandAllCheckGroups(view);
        Assert.Equal("记成 12:00", Selected(view, NoonRow));
        Assert.Equal("开启（默认）", Selected(view, TentativeRow));
        Assert.Equal("程序直接读成 19:00（默认）", Selected(view, EveningRow));
        AssertApplicable(view, TentativeRow, false);
        AssertApplicable(view, QuoteRow, true);
        var mode = Assert.IsType<ComboBox>(view.FindName("RuleMode"));
        mode.SelectedValue = AcademicReadingMode.Official;
        Layout(view);
        AssertApplicable(view, TentativeRow, true);
        AssertApplicable(view, QuoteRow, false);
        mode.SelectedValue = AcademicReadingMode.Community;
        Layout(view);
        AssertApplicable(view, TentativeRow, false);

        var save = Assert.IsType<Button>(view.FindName("SaveRulesButton"));
        save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, save));
        Assert.NotNull(saved);
        var stored = AcademicWorkflowStore.NormalizeReadingRules(saved!);
        Assert.Equal(picked, stored[0].Reading?.Checks);
        Assert.Equal(ownChecks, stored[^1].Reading?.Checks);
        Assert.False(view.HasUnsavedChanges);

        // Discarding a pick rebuilds the rows from the saved rule.
        OpenEditor(view, 0);
        ExpandAllCheckGroups(view);
        Pick(view, QuoteRow, "显示引用并标“未核对”");
        Layout(view);
        Assert.True(view.HasUnsavedChanges);
        var reset = Assert.IsType<Button>(view.FindName("ResetRulesButton"));
        reset.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, reset));
        Layout(view);
        Assert.False(view.HasUnsavedChanges);
        ExpandAllCheckGroups(view);
        Assert.Equal("显示整条原消息", Selected(view, QuoteRow));

        // (d) Saved checks come back with the snapshot and no longer follow the account-wide checks.
        viewModel.ApplyLearningSnapshot(Learning(AcademicAdvancedOptions.Default));
        view.ApplySnapshot(snapshot with { ReadingRules = stored, ReadingRulesContext = "synthetic-checks-saved" }, viewModel);
        Layout(view);
        OpenEditor(view, 0);
        ExpandAllCheckGroups(view);
        Assert.Equal("显示整条原消息", Selected(view, QuoteRow));
        Assert.Equal("关闭", Selected(view, TentativeRow));
        Assert.Equal("交给 AI 复核", Selected(view, EveningRow));
        OpenEditor(view, 1);
        ExpandAllCheckGroups(view);
        Assert.Equal("记成 12:00", Selected(view, NoonRow));
        Assert.False(view.HasUnsavedChanges);
    }

    private static AcademicLearningSnapshot Learning(AcademicAdvancedOptions advanced) =>
        new(new AcademicLearningSettings { Advanced = advanced }, [], [], 0, null, null) { AccountKey = "synthetic-checks" };

    private static void ExpandAllCheckGroups(AcademicReadingRulesView view)
    {
        Assert.IsType<Expander>(view.FindName("RuleCheckDetails")).IsExpanded = true;
        Assert.IsType<Expander>(view.FindName("RuleExpertCheckDetails")).IsExpanded = true;
        Assert.IsType<Expander>(view.FindName("RuleInactiveCheckDetails")).IsExpanded = true;
        Layout(view);
    }

    private static IEnumerable<ComboBox> CoreComboBoxes(AcademicReadingRulesView view) =>
        Descendants(Assert.IsType<ItemsControl>(view.FindName("RuleCheckSections"))).OfType<ComboBox>();

    private static IEnumerable<ItemsControl> AllCheckLists(AcademicReadingRulesView view) =>
    [
        Assert.IsType<ItemsControl>(view.FindName("RuleCheckSections")),
        Assert.IsType<ItemsControl>(view.FindName("RuleExpertCheckSections")),
        Assert.IsType<ItemsControl>(view.FindName("RuleInactiveCheckSections"))
    ];

    private static ComboBox Check(AcademicReadingRulesView view, string title) =>
        AllCheckLists(view).SelectMany(list => Descendants(list).OfType<ComboBox>())
            .Single(box => AutomationProperties.GetName(box) == title);

    private static AdvancedOptionRow Row(AcademicReadingRulesView view, string title) =>
        Assert.IsType<AdvancedOptionRow>(Check(view, title).DataContext);

    private static string Selected(AcademicReadingRulesView view, string title) =>
        Assert.IsType<AdvancedOptionChoice>(Check(view, title).SelectedItem).Label;

    private static void Pick(AcademicReadingRulesView view, string title, string label)
    {
        var box = Check(view, title);
        box.SelectedItem = box.Items.Cast<AdvancedOptionChoice>().Single(choice => choice.Label == label);
    }

    private static void AssertApplicable(AcademicReadingRulesView view, string title, bool applicable)
    {
        var box = Check(view, title);
        Assert.Equal(applicable, Row(view, title).IsApplicable);
        Assert.Equal(applicable ? 1 : 0.62, Assert.IsAssignableFrom<FrameworkElement>(VisualTreeHelper.GetParent(box)).Opacity, 3);
    }

    private static IEnumerable<TextBlock> TextBlocks(AcademicReadingRulesView view) =>
        AllCheckLists(view).SelectMany(list => Descendants(list).OfType<TextBlock>());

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
