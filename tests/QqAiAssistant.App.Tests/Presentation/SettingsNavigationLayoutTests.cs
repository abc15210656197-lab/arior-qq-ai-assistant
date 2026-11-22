using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Xml.Linq;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class SettingsNavigationLayoutTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly string[] Headers = ["QQ 与收件", "时间与补查", "模型与授权", "群组规则", "搜索原文", "会话分组", "文件库", "存储管理", "个性化", "帮助"];

    [Fact]
    public void Settings_groups_operational_pages_before_help_and_keeps_left_navigation()
    {
        var document = ReadLayout();
        var tabs = document.Descendants(Presentation + "TabControl")
            .Single(element => (string?)element.Attribute("Style") == "{StaticResource SettingsNavigation}");
        Assert.Equal("Left", (string?)tabs.Attribute("TabStripPlacement"));
        Assert.Equal("{Binding SettingsPageIndex, Mode=TwoWay}", (string?)tabs.Attribute("SelectedIndex"));
        Assert.Equal(Headers, tabs.Elements(Presentation + "TabItem").Select(item => (string?)item.Attribute("Header")));
        var railWidth = document.Descendants(Presentation + "ColumnDefinition")
            .Where(column => (string?)column.Attribute("Width") == "{StaticResource WorkspaceRailWidth}");
        Assert.Equal(2, railWidth.Count());
        Assert.Contains(tabs.Descendants(Presentation + "Button"), button =>
            (string?)button.Attribute("Command") == "{Binding SynchronizeCommand}");
    }

    [Theory]
    [InlineData(640, 13)]
    [InlineData(932, 13)]
    [InlineData(1232, 13)]
    [InlineData(640, 20)]
    public void Every_selected_header_has_four_complete_corners_and_an_independent_content_column(
        double width, double fontSize) => InSta(() =>
    {
        var tabs = CreateNavigation(fontSize);
        for (var selected = 0; selected < Headers.Length; selected++)
        {
            tabs.SelectedIndex = selected;
            Layout(tabs, width, 500);
            var scroll = (ScrollViewer)tabs.Template.FindName("SettingsNavigationScroll", tabs);
            var content = (Border)tabs.Template.FindName("SettingsContentPanel", tabs);
            var presenter = (ContentPresenter)tabs.Template.FindName("PART_SelectedContentHost", tabs);
            var panel = (StackPanel)tabs.Template.FindName("SettingsNavigationItems", tabs);
            Assert.True(panel.IsItemsHost);
            Assert.Equal(Orientation.Vertical, panel.Orientation);
            Assert.Equal(KeyboardNavigationMode.Once, KeyboardNavigation.GetTabNavigation(panel));
            Assert.Equal(KeyboardNavigationMode.Cycle, KeyboardNavigation.GetDirectionalNavigation(panel));
            Assert.Same(((TabItem)tabs.Items[selected]).Content, presenter.Content);
            var contentBounds = BoundsIn(content, tabs);
            var navigationBounds = BoundsIn(scroll, tabs);
            Assert.InRange(contentBounds.Left, 279.9, 280.1);
            Assert.InRange(contentBounds.Left - navigationBounds.Right, 17.9, 18.1);
            foreach (TabItem item in tabs.Items)
            {
                var chrome = (Border)item.Template.FindName("NavigationChrome", item);
                var bounds = BoundsIn(chrome, tabs);
                Assert.Equal(new CornerRadius(9), chrome.CornerRadius);
                Assert.Equal(new Thickness(0, 0, 0, 6), item.Margin);
                Assert.True(item.Focusable);
                Assert.True(bounds.Left >= navigationBounds.Left - 0.1);
                Assert.True(bounds.Right <= navigationBounds.Left + scroll.ViewportWidth + 0.1,
                    "The complete right border must remain inside the navigation viewport.");
                Assert.True(bounds.Right <= contentBounds.Left - 17.9);
                Assert.InRange(bounds.Width, scroll.ViewportWidth - 0.1, scroll.ViewportWidth + 0.1);
            }
            var chosen = (TabItem)tabs.Items[selected];
            var chosenChrome = (Border)chosen.Template.FindName("NavigationChrome", chosen);
            Assert.Equal(Color.FromRgb(0xFF, 0xF6, 0xFD), ((SolidColorBrush)chosenChrome.Background).Color);
            Assert.Single(tabs.Items.Cast<TabItem>(), item => item.IsSelected);
        }
    });

    [Fact]
    public void Academic_engine_and_filtering_sections_open_from_group_rules_cards()
    {
        var layout = ReadLayout();
        var tab = layout.Descendants(Presentation + "TabItem")
            .Single(element => (string?)element.Attribute("Header") == "群组规则");
        var operatorPanel = Assert.Single(tab.Descendants(Presentation + "StackPanel"), panel =>
            (string?)panel.Attribute(Xaml + "Name") == "AcademicSettingsPanel");
        var readingRulesNamespace = XNamespace.Get("clr-namespace:QqAiAssistant.App.Presentation");
        Assert.Single(operatorPanel.Descendants(readingRulesNamespace + "AcademicReadingRulesView"));
        // The grouping cards sit in the same panel now; the pause button is still the only operator action.
        Assert.Single(operatorPanel.Descendants(Presentation + "Button"), button => (string?)button.Attribute("Click") == "AcademicPause_OnClick");
        Assert.DoesNotContain(layout.Descendants(), element => (string?)element.Attribute(Xaml + "Name") == "AcademicRuleAutomationStaging");

        // Shared engine model & cadence live in AcademicEngineSection (opened from AcademicEngineCard).
        var engine = Assert.Single(layout.Descendants(Presentation + "StackPanel"), panel =>
            (string?)panel.Attribute(Xaml + "Name") == "AcademicEngineSection");
        Assert.Equal("整理引擎与节奏", (string?)engine.Attribute("Tag"));
        Assert.Contains(engine.Descendants(Presentation + "TextBlock"), title => (string?)title.Attribute("Text") == "通知整理");
        Assert.DoesNotContain(engine.Descendants(Presentation + "TextBlock"), title => (string?)title.Attribute("Text") == "事项规则学习");
        Assert.Contains(engine.Descendants(Presentation + "TextBlock"), title => ((string?)title.Attribute("ToolTip"))?.StartsWith("所有规则组共用", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(tab.Descendants(Presentation + "Button"), button =>
            (string?)button.Attribute("Content") is "整理与学习设置" or "查看读取范围");

        // Filtering & learning live together in AcademicFilteringSection (opened from AcademicFilteringCard).
        var filtering = Assert.Single(layout.Descendants(Presentation + "StackPanel"), panel =>
            (string?)panel.Attribute(Xaml + "Name") == "AcademicFilteringSection");
        Assert.Equal("屏蔽与学习规则", (string?)filtering.Attribute("Tag"));
        Assert.Contains(filtering.Descendants(Presentation + "TextBlock"), title => (string?)title.Attribute("Text") == "事项规则学习");

        // 手动补查与课表导入 opens from its card as a full-window page.
        var maintenance = Assert.Single(layout.Descendants(Presentation + "StackPanel"), panel =>
            (string?)panel.Attribute(Xaml + "Name") == "AcademicMaintenanceSection");
        Assert.Equal("手动补查与课表导入", (string?)maintenance.Attribute("Tag"));
        foreach (var handler in new[] { "AcademicRefresh_OnClick", "AcademicRetry_OnClick", "AcademicSettingsImportTimetable_OnClick" })
            Assert.Single(maintenance.Descendants(Presentation + "Button"), item => (string?)item.Attribute("Click") == handler);
    }

    [Fact]
    public void Background_learning_settings_do_not_bind_to_the_active_chat_model()
    {
        var layout = ReadLayout();
        // Background summarizing and rule learning live in dedicated 群组规则 full-window sections, apart from QQ connection.
        var tab = layout.Descendants(Presentation + "TabItem")
            .Single(element => (string?)element.Attribute("Header") == "群组规则");
        var sectionPage = Assert.Single(layout.Descendants(Presentation + "Grid"), element =>
            (string?)element.Attribute(Xaml + "Name") == "AcademicSettingsSectionPage");
        var engine = Assert.Single(sectionPage.Descendants(Presentation + "StackPanel"), panel =>
            (string?)panel.Attribute(Xaml + "Name") == "AcademicEngineSection");
        var filtering = Assert.Single(sectionPage.Descendants(Presentation + "StackPanel"), panel =>
            (string?)panel.Attribute(Xaml + "Name") == "AcademicFilteringSection");
        var qq = layout.Descendants(Presentation + "TabItem")
            .Single(element => (string?)element.Attribute("Header") == "QQ 与收件");
        Assert.DoesNotContain(qq.Descendants(Presentation + "ComboBox"), combo =>
            (string?)combo.Attribute("SelectedValue") == "{Binding SummaryModelId, Mode=TwoWay}");
        Assert.Equal("True", (string?)qq.Descendants(Presentation + "Expander")
            .Single(element => (string?)element.Attribute("Header") == "高级设置").Attribute("IsExpanded"));
        var comboBindings = sectionPage.Descendants(Presentation + "ComboBox")
            .Select(element => (string?)element.Attribute("SelectedValue")).ToArray();
        Assert.Contains("{Binding SummaryModelId, Mode=TwoWay}", comboBindings);
        Assert.Contains("{Binding LearningModelId, Mode=TwoWay}", comboBindings);
        Assert.Contains("{Binding OfficialSummaryDelayMinutes, Mode=TwoWay}", comboBindings);
        Assert.Contains("{Binding CommunitySummaryIntervalMinutes, Mode=TwoWay}", comboBindings);
        Assert.Contains("{Binding LearningIntervalMinutes, Mode=TwoWay}", comboBindings);
        Assert.DoesNotContain("SelectedAiModel", tab.ToString());
        Assert.DoesNotContain("SelectedAiModel", sectionPage.ToString());

        // The learned rules and feedback diagnostics live inside AcademicFilteringSection (opened from its card).
        var rules = Assert.Single(layout.Descendants(Presentation + "ItemsControl"), list =>
            (string?)list.Attribute("ItemsSource") == "{Binding LearnedMemories}");
        Assert.DoesNotContain(tab.Descendants(Presentation + "ItemsControl"), list =>
            (string?)list.Attribute("ItemsSource") == "{Binding LearnedMemories}");
        Assert.Single(tab.Descendants(Presentation + "Button"), card => (string?)card.Attribute("Tag") == "AcademicEngineSection");
        Assert.Single(tab.Descendants(Presentation + "Button"), card => (string?)card.Attribute("Tag") == "AcademicFilteringSection");
        Assert.Contains(rules.Ancestors(), element => (string?)element.Attribute(Xaml + "Name") == "AcademicFilteringSection");
        Assert.Contains(filtering.Descendants(Presentation + "TextBlock"), text =>
            (string?)text.Attribute("Text") == "事项规则学习");
        Assert.Single(filtering.Descendants(Presentation + "TextBlock"), text =>
            ((string?)text.Attribute("ToolTip"))?.Contains("移到与我无关」才算学习反馈", StringComparison.Ordinal) == true);
        var toggles = filtering.Descendants(Presentation + "CheckBox").ToArray();
        Assert.DoesNotContain(toggles, toggle => (string?)toggle.Attribute("IsChecked") is
            "{Binding LearnFromSummaries}" or "{Binding LearnFromFeedback}");
        Assert.Single(toggles, toggle => (string?)toggle.Attribute("Content") == "应用已学规则" &&
            (string?)toggle.Attribute("IsChecked") == "{Binding UseLearnedMemory}");
        Assert.Single(rules.Descendants(Presentation + "TextBlock"), text =>
            (string?)text.Attribute("Text") == "{Binding Summary}" && (string?)text.Attribute("MaxHeight") == "44");
        var details = Assert.Single(rules.Descendants(Presentation + "Expander"), expander =>
            (string?)expander.Attribute("Header") == "详情与依据");
        Assert.Equal("False", (string?)details.Attribute("IsExpanded"));
        Assert.Single(details.Descendants(Presentation + "TextBlock"), text =>
            (string?)text.Attribute("Text") == "{Binding Summary}" && text.Attribute("MaxHeight") is null);
        Assert.Single(engine.Descendants(Presentation + "Expander"), expander =>
            (string?)expander.Attribute(Xaml + "Name") == "AcademicCadenceAdvancedExpander");
    }

    [Fact]
    public void Pending_learning_rules_have_individual_actions_and_a_compact_shared_toolbar_entry()
    {
        var layout = ReadLayout();
        var filteringSection = Assert.Single(layout.Descendants(Presentation + "StackPanel"), panel =>
            (string?)panel.Attribute(Xaml + "Name") == "AcademicFilteringSection");
        var review = Assert.Single(filteringSection.Descendants(Presentation + "Border"), border =>
            (string?)border.Attribute(Xaml + "Name") == "AcademicLearningReview");
        // Confirmed rules live in their own card inside AcademicFilteringSection, separate from AcademicLearningReview.
        var confirmed = Assert.Single(filteringSection.Descendants(Presentation + "ItemsControl"), list =>
            (string?)list.Attribute("ItemsSource") == "{Binding LearnedMemories}");
        Assert.Equal("{Binding LearnedMemories}", (string?)confirmed.Attribute("ItemsSource"));
        Assert.Empty(review.Descendants(Presentation + "ItemsControl"));
        var open = Assert.Single(review.Descendants(Presentation + "Button"), button =>
            (string?)button.Attribute(Xaml + "Name") == "OpenLearningReviewButton");
        Assert.Equal("AcademicLearningReview_OnClick", (string?)open.Attribute("Click"));
        Assert.Null(open.Attribute("Visibility"));
        Assert.Contains(review.Descendants(Presentation + "TextBlock"), text =>
            (string?)text.Attribute("Text") == "{Binding PendingLearningProposalCountLabel}");
        var mode = Assert.Single(review.Descendants(Presentation + "ComboBox"), control =>
            (string?)control.Attribute(Xaml + "Name") == "LearningApplicationPicker");
        Assert.Equal("{Binding AutoApplyLearnedRules, Mode=TwoWay}", (string?)mode.Attribute("SelectedValue"));
        var gear = Assert.Single(layout.Descendants(Presentation + "Button"), button =>
            (string?)button.Attribute(Xaml + "Name") == "WorkspaceSettingsButton");
        Assert.Equal("40", (string?)gear.Attribute("Width"));
        Assert.Equal("WorkspaceSettings_OnClick", (string?)gear.Attribute("Click"));
        Assert.Contains(gear.Descendants(Presentation + "TextBlock"), text =>
            (string?)text.Attribute("Text") == "{Binding LearningReviewOwner.PendingLearningProposalBadge}");
    }

    [Fact]
    public void Short_navigation_scrolls_instead_of_cropping_header_width() => InSta(() =>
    {
        var tabs = CreateNavigation(13);
        Layout(tabs, 640, 100);
        var scroll = (ScrollViewer)tabs.Template.FindName("SettingsNavigationScroll", tabs);
        Assert.Equal(Visibility.Visible, scroll.ComputedVerticalScrollBarVisibility);
        Assert.Equal(ScrollBarVisibility.Disabled, scroll.HorizontalScrollBarVisibility);
        var first = (TabItem)tabs.Items[0];
        var chrome = (Border)first.Template.FindName("NavigationChrome", first);
        var bounds = BoundsIn(chrome, scroll);
        Assert.True(bounds.Left >= -0.1);
        Assert.True(bounds.Right <= scroll.ViewportWidth + 0.1);
        Assert.Equal(new CornerRadius(9), chrome.CornerRadius);
    });

    [Fact]
    public void Settings_content_visibility_switches_without_collapsing_navigation_rail() => InSta(() =>
    {
        var tabs = CreateNavigation(13);
        tabs.DataContext = new { IsSettingsVisible = true };
        Layout(tabs, 960, 520);
        var rail = Assert.IsType<Grid>(tabs.Template.FindName("SettingsNavigationRail", tabs));
        var back = Assert.IsType<Button>(tabs.Template.FindName("SettingsBackButton", tabs));
        var content = Assert.IsType<Border>(tabs.Template.FindName("SettingsContentPanel", tabs));
        Assert.True(rail.ClipToBounds);
        Assert.Equal(Visibility.Visible, content.Visibility);
        Assert.True(rail.IsAncestorOf(back));
        var bounds = BoundsIn(rail, tabs);

        tabs.DataContext = new { IsSettingsVisible = false };
        Layout(tabs, 960, 520);
        Assert.Equal(Visibility.Hidden, content.Visibility);
        Assert.Equal(Visibility.Visible, rail.Visibility);
        Assert.Equal(bounds, BoundsIn(rail, tabs));
    });

    [Fact]
    public void Retired_pages_are_hidden_placeholders_and_an_open_page_is_opaque()
    {
        var document = ReadLayout();
        var tabs = document.Descendants(Presentation + "TabControl")
            .Single(element => (string?)element.Attribute("Style") == "{StaticResource SettingsNavigation}");
        foreach (var header in new[] { "搜索原文", "会话分组", "文件库" })
        {
            var item = tabs.Elements(Presentation + "TabItem").Single(element => (string?)element.Attribute("Header") == header);
            Assert.Equal("Collapsed", (string?)item.Attribute("Visibility"));
        }
        // The page area covers the workspace while settings is open, so it must never be transparent.
        var style = document.Root!.Element(Presentation + "Window.Resources")!.Elements(Presentation + "Style")
            .Single(element => (string?)element.Attribute(Xaml + "Key") == "SettingsNavigation");
        Assert.Contains(style.Elements(Presentation + "Setter"), setter =>
            (string?)setter.Attribute("Property") == "Background" && (string?)setter.Attribute("Value") == "White");
    }

    [Fact]
    public void A_retired_page_written_by_the_tab_control_follows_the_page_the_source_keeps() => InSta(() =>
    {
        var tabs = CreateNavigation(13);
        foreach (var hidden in new[] { 4, 5, 6 }) ((TabItem)tabs.Items[hidden]).Visibility = Visibility.Collapsed;
        var source = new PageSource(coerce: true) { Page = 7 };
        tabs.DataContext = source;
        tabs.SetBinding(Selector.SelectedIndexProperty, new Binding(nameof(PageSource.Page)) { Mode = BindingMode.TwoWay });
        Layout(tabs, 960, 520);
        var presenter = (ContentPresenter)tabs.Template.FindName("PART_SelectedContentHost", tabs);
        Assert.Equal(7, tabs.SelectedIndex);

        // The source maps 文件库 to 存储管理, which it already holds, so it raises no change for the binding.
        tabs.SetCurrentValue(Selector.SelectedIndexProperty, 6);
        Assert.Equal(7, global::QqAiAssistant.App.Presentation.SettingsTabSelection.Synchronize(tabs));
        Layout(tabs, 960, 520);
        Assert.Equal(7, source.Page);
        Assert.Same(((TabItem)tabs.Items[7]).Content, presenter.Content);

        // 会话分组 lives in 群组规则 now.
        tabs.SetCurrentValue(Selector.SelectedIndexProperty, 5);
        Assert.Equal(3, global::QqAiAssistant.App.Presentation.SettingsTabSelection.Synchronize(tabs));
        Layout(tabs, 960, 520);
        Assert.Equal(3, source.Page);
        Assert.Same(((TabItem)tabs.Items[3]).Content, presenter.Content);
        Assert.Single(tabs.Items.Cast<TabItem>(), item => item.IsSelected);
    });

    [Fact]
    public void A_hidden_selected_page_moves_to_the_first_shown_page_and_writes_it_back() => InSta(() =>
    {
        var tabs = CreateNavigation(13);
        // A chat window without workspace management hides QQ 与收件.
        ((TabItem)tabs.Items[0]).Visibility = Visibility.Collapsed;
        var source = new PageSource(coerce: false);
        tabs.DataContext = source;
        tabs.SetBinding(Selector.SelectedIndexProperty, new Binding(nameof(PageSource.Page)) { Mode = BindingMode.TwoWay });
        Layout(tabs, 960, 520);

        Assert.Equal(1, global::QqAiAssistant.App.Presentation.SettingsTabSelection.Synchronize(tabs));
        Layout(tabs, 960, 520);
        Assert.Equal(1, source.Page);
        var presenter = (ContentPresenter)tabs.Template.FindName("PART_SelectedContentHost", tabs);
        Assert.Same(((TabItem)tabs.Items[1]).Content, presenter.Content);
        Assert.Equal(1, global::QqAiAssistant.App.Presentation.SettingsTabSelection.ShownIndex(tabs, 1));
    });

    /// <summary>Behaves like the view model's page number: equal values raise no change notification.</summary>
    private sealed class PageSource(bool coerce) : INotifyPropertyChanged
    {
        private int _page;
        public bool IsSettingsVisible => true;
        public int Page
        {
            get => _page;
            set
            {
                var page = value;
                if (coerce && (value == 4 || value == 6)) page = 7;
                else if (coerce && value == 5) page = 3;
                if (page == _page) return;
                _page = page;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Page)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private static TabControl CreateNavigation(double fontSize)
    {
        var windowResources = ReadLayout().Root!.Element(Presentation + "Window.Resources")!;
        var appResources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"))
            .Root!.Element(Presentation + "Application.Resources")!;
        var resources = new XElement(Presentation + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", Xaml),
            appResources.Elements()
                .Where(element => (string?)element.Attribute(Xaml + "Key") is "InkBrush" or "KeyboardFocusOutline")
                .Select(element => new XElement(element)),
            Brush("MutedInkBrush", "#6E6670"), Brush("LineBrush", "#E7DFE5"), Brush("AccentBrush", "#6A005E"),
            new XElement(Presentation + "Style", new XAttribute(Xaml + "Key", "QuietButton"), new XAttribute("TargetType", "Button")),
            new XElement(windowResources.Elements().Single(element =>
                (string?)element.Attribute(Xaml + "Key") == "WorkspaceRailWidth")),
            windowResources.Elements(Presentation + "Style")
                .Where(style => (string?)style.Attribute(Xaml + "Key") is "SettingsNavigationItem" or "SettingsNavigation")
                .Select(style => new XElement(style)));
        var dictionary = (ResourceDictionary)XamlReader.Parse(resources.ToString());
        var tabs = new TabControl
        {
            Style = (Style)dictionary["SettingsNavigation"],
            TabStripPlacement = Dock.Left,
            FontSize = fontSize,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            UseLayoutRounding = true
        };
        foreach (var header in Headers)
            tabs.Items.Add(new TabItem { Header = header, Content = new TextBlock { Text = "合成测试页 " + header } });
        return tabs;
    }

    private static XElement Brush(string key, string color) => new(Presentation + "SolidColorBrush",
        new XAttribute(Xaml + "Key", key), new XAttribute("Color", color));

    private static XDocument ReadLayout() => XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));

    private static Rect BoundsIn(FrameworkElement element, Visual ancestor) =>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

    private static void Layout(FrameworkElement element, double width, double height)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic settings layout check timed out.");
        failure?.Throw();
    }
}
