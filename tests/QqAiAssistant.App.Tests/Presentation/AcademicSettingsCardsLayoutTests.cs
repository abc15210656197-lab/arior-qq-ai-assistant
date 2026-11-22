using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;

namespace QqAiAssistant.App.Tests.Presentation;

/// <summary>群组规则: four section cards in two rows of two; each opens its section as a full-window page.</summary>
[Collection(WpfLayoutCollection.Name)]
public sealed class AcademicSettingsCardsLayoutTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly (string Name, string Tag, string AutomationId, string? Row, string? Column)[] Cards =
    [
        ("AcademicFeedbackCard", "AcademicFeedbackSection", "AcademicSettingsCard.Feedback", null, null),
        ("AcademicLearnedRulesCard", "AcademicLearnedRulesSection", "AcademicSettingsCard.LearnedRules", null, "2"),
        ("AcademicMaintenanceCard", "AcademicMaintenanceSection", "AcademicSettingsCard.Maintenance", "2", null),
        ("AcademicAdvancedOptionsCard", "AcademicAdvancedOptionsSection", "AcademicSettingsCard.AdvancedOptions", "2", "2")
    ];

    [Fact]
    public void The_cards_follow_the_learning_section_and_their_sections_live_in_one_window_level_page()
    {
        var layout = ReadLayout();
        var tab = layout.Descendants(Ui + "TabItem").Single(element => (string?)element.Attribute("Header") == "群组规则");
        var scroll = Assert.Single(tab.Descendants(Ui + "ScrollViewer"), element => Named(element, "AcademicSettingsScroll"));
        var order = scroll.Elements(Ui + "StackPanel").Single().Elements().Select(element => (string?)element.Attribute(Xaml + "Name")).ToList();
        var cardsIndex = order.IndexOf("AcademicSettingsCards");
        Assert.Equal(order.IndexOf("AcademicLearningReview") + 1, cardsIndex);
        Assert.Equal(cardsIndex + 1, order.IndexOf("AcademicSettingsError"));

        // 新规则生效方式 and its save status stay in the learning section.
        var review = Assert.Single(tab.Descendants(Ui + "Border"), element => Named(element, "AcademicLearningReview"));
        Assert.Single(review.Descendants(Ui + "ComboBox"), element => Named(element, "LearningApplicationPicker"));
        Assert.Single(review.Descendants(Ui + "TextBlock"), element => (string?)element.Attribute("Text") == "{Binding LearningApplicationSaveStatus}");

        var cards = Assert.Single(tab.Descendants(Ui + "Grid"), element => Named(element, "AcademicSettingsCards"));
        Assert.Equal(["*", "10", "*"], cards.Element(Ui + "Grid.ColumnDefinitions")!.Elements().Select(column => (string?)column.Attribute("Width")));
        Assert.Equal(["Auto", "10", "Auto"], cards.Element(Ui + "Grid.RowDefinitions")!.Elements().Select(row => (string?)row.Attribute("Height")));
        var buttons = cards.Elements(Ui + "Button").ToArray();
        Assert.Equal(Cards.Length, buttons.Length);
        for (var index = 0; index < Cards.Length; index++)
        {
            var (name, tag, automationId, row, column) = Cards[index];
            Assert.True(Named(buttons[index], name));
            Assert.Equal(tag, (string?)buttons[index].Attribute("Tag"));
            Assert.Equal(automationId, (string?)buttons[index].Attribute("AutomationProperties.AutomationId"));
            Assert.NotNull(buttons[index].Attribute("AutomationProperties.Name"));
            Assert.Equal(row, (string?)buttons[index].Attribute("Grid.Row"));
            Assert.Equal(column, (string?)buttons[index].Attribute("Grid.Column"));
            Assert.Equal("{StaticResource AcademicSettingsCard}", (string?)buttons[index].Attribute("Style"));
        }
        foreach (var header in new[] { "最近反馈", "{Binding LearnedMemoryCount}", "手动补查与课表导入", "高级选项" })
            Assert.DoesNotContain(layout.Descendants(Ui + "Expander"), element => (string?)element.Attribute("Header") == header);

        // The page covers the sidebar and the settings page (and history), below the floating notices.
        var page = Assert.Single(layout.Descendants(Ui + "Grid"), element => Named(element, "AcademicSettingsSectionPage"));
        Assert.True(Named(page.Parent!, "WorkspaceEntranceViewport"));
        Assert.Equal("2", (string?)page.Attribute("Grid.ColumnSpan"));
        Assert.Equal("2", (string?)page.Attribute("Grid.RowSpan"));
        Assert.Equal("Collapsed", (string?)page.Attribute("Visibility"));
        Assert.Equal("Cycle", (string?)page.Attribute("KeyboardNavigation.TabNavigation"));
        var settings = layout.Descendants(Ui + "Grid").Single(element => Named(element, "SettingsHost"));
        var history = page.Parent!.Elements(Ui + "Grid").Single(element => element.Attributes().Any(attribute =>
            attribute.Name.LocalName == "RightSlideVisibility.IsOpen" && attribute.Value == "{Binding IsHistoryVisible}"));
        var zIndex = int.Parse((string)page.Attribute("Panel.ZIndex")!);
        Assert.True(zIndex > int.Parse((string)settings.Attribute("Panel.ZIndex")!));
        Assert.True(zIndex > int.Parse((string)history.Attribute("Panel.ZIndex")!));
        var sections = Assert.Single(page.Descendants(Ui + "Grid"), element => Named(element, "AcademicSettingsSections"));
        Assert.Equal("880", (string?)sections.Attribute("MaxWidth"));
        Assert.Equal(Cards.Select(card => card.Tag), sections.Elements().Select(element => (string?)element.Attribute(Xaml + "Name")));
        Assert.Equal(["最近反馈", "{Binding LearnedMemoryCount}", "手动补查与课表导入", "高级选项"],
            sections.Elements().Select(element => (string?)element.Attribute("Tag")));

        // Code-behind still finds the moved controls by name: they are in the window's own namescope.
        foreach (var name in new[] { "AcademicRefreshButton", "AcademicRetryButton", "AcademicSettingsImportTimetableButton", "AcademicCommunitySettingsStatus" })
        {
            var element = Assert.Single(layout.Descendants(), item => Named(item, name));
            Assert.Contains(element.Ancestors(), ancestor => Named(ancestor, "AcademicMaintenanceSection"));
            Assert.DoesNotContain(element.Ancestors(), ancestor => ancestor.Name.LocalName is "DataTemplate" or "ControlTemplate");
        }
        Assert.DoesNotContain("AncestorType=Expander", page.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Cards_sit_two_by_two_and_each_opens_its_own_full_window_section_until_escape_or_back() => InSta(() =>
    {
        var frame = CreateFrame();
        var state = new SectionState();
        frame.DataContext = state;
        Layout(frame);
        var cardsGrid = (Grid)frame.FindName("AcademicSettingsCards");
        var page = (Grid)frame.FindName("AcademicSettingsSectionPage");
        var sections = (Grid)frame.FindName("AcademicSettingsSections");
        var title = (TextBlock)frame.FindName("AcademicSettingsSectionTitle");
        var back = (Button)frame.FindName("AcademicSettingsSectionBackButton");
        var cards = Cards.Select(card => (Button)frame.FindName(card.Name)).ToArray();

        // Two equal columns, two rows, a 10 px gap both ways.
        var bounds = cards.Select(card => card.TransformToAncestor(cardsGrid).TransformBounds(new Rect(card.RenderSize))).ToArray();
        Assert.All(bounds, rect => Assert.InRange(rect.Width, bounds[0].Width - 0.5, bounds[0].Width + 0.5));
        Assert.InRange(bounds[0].Width, 300, 450);
        Assert.Equal(0, bounds[0].Left, 1); Assert.Equal(0, bounds[2].Left, 1);
        Assert.Equal(bounds[1].Left, bounds[3].Left, 1);
        Assert.Equal(10, bounds[1].Left - bounds[0].Right, 1);
        Assert.Equal(bounds[0].Top, bounds[1].Top, 1); Assert.Equal(bounds[2].Top, bounds[3].Top, 1);
        Assert.Equal(10, bounds[2].Top - Math.Max(bounds[0].Bottom, bounds[1].Bottom), 1);
        foreach (var card in cards)
        {
            var chrome = (Border)card.Template.FindName("CardChrome", card);
            Assert.Equal(new CornerRadius(10), chrome.CornerRadius);
            Assert.Equal(Colors.White, ((SolidColorBrush)chrome.Background).Color);
            Assert.Equal(new Thickness(1), chrome.BorderThickness);
            Assert.Contains(Descendants(card).OfType<TextBlock>(), text => text.Text == "›");
            Assert.True(card.Focusable);
        }
        Assert.Equal("已学规则 · 2 条", AutomationProperties.GetName(cards[1]));
        Assert.Contains(Descendants(cards[1]).OfType<TextBlock>(), text => text.Text == "已学规则 · 2 条");
        var summary = (TextBlock)frame.FindName("AcademicAdvancedOptionsCardSummary");
        Assert.Equal("对齐核对时的各项选择，默认就是你的选择", summary.Text);
        state.HasChangedAdvancedOptions = true;
        Assert.Equal("对齐核对时的各项选择，默认就是你的选择 · 有改动", summary.Text);
        Assert.Equal(summary.Text, AutomationProperties.GetHelpText(cards[3]));

        var focused = new List<IInputElement>();
        var pages = new AcademicSettingsSectionPages(cardsGrid, page, sections, title,
            (ScrollViewer)frame.FindName("AcademicSettingsSectionScroll"), back, focused.Add);
        Assert.Equal(Visibility.Collapsed, page.Visibility);

        cards[0].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, cards[0]));
        Pump();
        Assert.True(pages.IsOpen);
        Assert.Equal(Visibility.Visible, page.Visibility);
        Assert.Equal("AcademicFeedbackSection", pages.Section?.Name);
        Assert.Single(sections.Children.Cast<UIElement>(), child => child.Visibility == Visibility.Visible);
        Assert.Equal("最近反馈", title.Text);
        Assert.Same(back, focused[^1]);

        var escape = KeyArgs(Key.Escape);
        back.RaiseEvent(escape);
        Assert.True(escape.Handled);
        Assert.False(pages.IsOpen);
        Assert.Equal(Visibility.Collapsed, page.Visibility);
        Assert.Null(pages.Section);
        Assert.Same(cards[0], focused[^1]);
        var ignored = KeyArgs(Key.Escape);
        pages.HandleKeyDown(ignored);
        Assert.False(ignored.Handled);

        // The 已学规则 title follows the count; only one section is shown at a time.
        cards[1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, cards[1]));
        Assert.Equal("已学规则 · 2 条", title.Text);
        state.LearnedMemoryCount = "尚无已学规则";
        Assert.Equal("尚无已学规则", title.Text);
        Assert.Equal("尚无已学规则", AutomationProperties.GetName(page));
        Assert.Equal(Visibility.Visible, ((FrameworkElement)frame.FindName("AcademicLearnedRulesSection")).Visibility);
        Assert.Equal(Visibility.Collapsed, ((FrameworkElement)frame.FindName("AcademicFeedbackSection")).Visibility);
        back.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, back));
        Assert.False(pages.IsOpen);
        Assert.Same(cards[1], focused[^1]);

        // 高级选项 no longer sits in an Expander; its choices still follow CanEditLearning.
        cards[3].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, cards[3]));
        Layout(frame);
        Assert.Equal("高级选项", title.Text);
        var choice = Assert.Single(Descendants(page).OfType<ComboBox>());
        Assert.False(choice.IsEnabled);
        state.CanEditLearning = true;
        Assert.True(choice.IsEnabled);
        cards[2].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, cards[2]));
        Assert.Equal("手动补查与课表导入", title.Text);
        Assert.Equal("AcademicMaintenanceSection", pages.Section?.Name);
        Assert.Single(sections.Children.Cast<UIElement>(), child => child.Visibility == Visibility.Visible);
        // Leaving the 群组规则 page closes the section page without moving focus anywhere.
        var requests = focused.Count;
        pages.Close(restoreFocus: false);
        Pump();
        Assert.False(pages.IsOpen);
        Assert.Equal(requests, focused.Count);
    });

    private static Border CreateFrame()
    {
        var layout = ReadLayout();
        var cards = new XElement(layout.Descendants(Ui + "Grid").Single(element => Named(element, "AcademicSettingsCards")));
        var page = new XElement(layout.Descendants(Ui + "Grid").Single(element => Named(element, "AcademicSettingsSectionPage")));
        cards.SetAttributeValue("VerticalAlignment", "Top");
        foreach (var element in cards.DescendantsAndSelf().Concat(page.DescendantsAndSelf())) element.Attribute("Click")?.Remove();
        var styles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var wrapper = new XElement(Ui + "Border", new XAttribute("Background", "White"),
            new XElement(Ui + "Border.Resources", new XElement(Ui + "ResourceDictionary",
                styles.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)),
                layout.Root!.Element(Ui + "Window.Resources")!.Elements(Ui + "Style").Select(element => new XElement(element)))),
            new XElement(Ui + "Grid", cards, page));
        wrapper.SetAttributeValue(XNamespace.Xmlns + "x", Xaml);
        WpfFixtureMarkup.LinkApplicationControls(wrapper);
        var frame = (Border)XamlReader.Parse(wrapper.ToString());
        TextElement.SetFontFamily(frame, new FontFamily("Microsoft YaHei UI, Segoe UI"));
        TextElement.SetFontSize(frame, 13);
        return frame;
    }

    private static bool Named(XElement element, string name) => (string?)element.Attribute(Xaml + "Name") == name;

    private static XDocument ReadLayout() => XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));

    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(820, 640));
        element.Arrange(new Rect(0, 0, 820, 640));
        element.UpdateLayout();
        Pump();
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

    private static KeyEventArgs KeyArgs(Key key) =>
        new(Keyboard.PrimaryDevice, new SyntheticPresentationSource(), 0, key) { RoutedEvent = Keyboard.KeyDownEvent };

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic section card check timed out.");
        failure?.Throw();
    }

    private sealed class SyntheticPresentationSource : PresentationSource
    {
        public override Visual RootVisual { get; set; } = new DrawingVisual();
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => null!;
    }

    public sealed record Choice(string Label, string Description);

    public sealed record Row(string Title, string Description, IReadOnlyList<Choice> Choices)
    {
        public Choice Selected { get; set; } = Choices[0];
        public bool IsChanged => false;
    }

    public sealed record OptionSection(string Title, string Description, IReadOnlyList<Row> Rows);

    /// <summary>The page's view-model surface these sections bind to.</summary>
    public sealed class SectionState : INotifyPropertyChanged
    {
        private string _learnedMemoryCount = "已学规则 · 2 条";
        private bool _hasChangedAdvancedOptions;
        private bool _canEditLearning;

        public string LearnedMemoryCount { get => _learnedMemoryCount; set => Set(ref _learnedMemoryCount, value); }
        public bool HasChangedAdvancedOptions { get => _hasChangedAdvancedOptions; set => Set(ref _hasChangedAdvancedOptions, value); }
        public bool CanEditLearning { get => _canEditLearning; set => Set(ref _canEditLearning, value); }
        public string AcademicFeedbackText => "合成反馈记录";
        public IReadOnlyList<object> LearnedMemories { get; } = [];
        public IReadOnlyList<OptionSection> AdvancedOptionSections { get; } =
        [
            new("核对与复核", "合成说明", [new Row("合成选项", "合成说明", [new Choice("甲（默认）", "合成甲"), new Choice("乙", "合成乙")])])
        ];

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
