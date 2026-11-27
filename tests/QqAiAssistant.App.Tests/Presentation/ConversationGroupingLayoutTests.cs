using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class ConversationGroupingLayoutTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void Sidebar_uses_one_virtualized_flat_list_and_keeps_conversation_identity_for_actions()
    {
        var list = Sidebar();
        Assert.Equal("{Binding SidebarRows}", (string?)list.Attribute("ItemsSource"));
        Assert.Equal("Visible", (string?)list.Attribute("ScrollViewer.VerticalScrollBarVisibility"));
        Assert.Null(list.Attribute("ScrollViewer.ScrollChanged"));
        Assert.Equal("True", (string?)list.Attribute("VirtualizingPanel.IsVirtualizing"));
        Assert.Equal("Recycling", (string?)list.Attribute("VirtualizingPanel.VirtualizationMode"));
        Assert.Equal("Pixel", (string?)list.Attribute("VirtualizingPanel.ScrollUnit"));
        Assert.Empty(list.Descendants(Presentation + "ListBox"));
        var conversation = list.Descendants(Presentation + "Border")
            .Single(item => (string?)item.Attribute("DataContext") == "{Binding Conversation}");
        Assert.Contains(conversation.Descendants(Presentation + "Button"), button =>
            (string?)button.Attribute("Click") == "ConversationOpen_OnClick");
        var toggles = conversation.Descendants(Presentation + "ToggleButton").ToArray();
        var ignore = Assert.Single(toggles, item => (string?)item.Attribute("Style") == "{StaticResource SidebarBulkIgnoreToggle}");
        Assert.Equal("{Binding IsBulkSelectionIgnored, Mode=TwoWay}", (string?)ignore.Attribute("IsChecked"));
        Assert.Equal("{Binding IsGroup, Converter={StaticResource BooleanVisibility}}", (string?)ignore.Attribute("Visibility"));
        // The paperclip sits next to the name, before the eye, and also applies to private chats.
        var media = Assert.Single(conversation.Descendants(Presentation + "Button"), item => (string?)item.Attribute("Style") == "{StaticResource SidebarMediaToggle}");
        Assert.Equal("{Binding CycleMediaModeCommand}", (string?)media.Attribute("Command"));
        Assert.Equal("{Binding MediaMode}", (string?)media.Attribute("Tag"));
        Assert.Null(media.Attribute("Visibility"));
        Assert.Equal("2", (string?)media.Attribute("Grid.Column"));
        Assert.Equal("3", (string?)ignore.Attribute("Grid.Column"));
        Assert.Contains(conversation.Descendants(Presentation + "MenuItem"), item =>
            (string?)item.Attribute("Click") == "ConversationGrouping_OnClick");
    }

    [Fact]
    public void Sidebar_keeps_search_and_bulk_actions_without_a_conversation_type_dropdown()
    {
        var sidebar = Layout().Descendants(Presentation + "Grid")
            .Single(grid => (string?)grid.Attribute(Xaml + "Name") == "SidebarContents");
        var row = sidebar.Descendants(Presentation + "Grid")
            .Single(grid => (string?)grid.Attribute(Xaml + "Name") == "SidebarConversationFilterRow");
        var button = row.Elements(Presentation + "Button")
            .Single(control => (string?)control.Attribute(Xaml + "Name") == "SidebarSearchButton");
        var selectAll = row.Elements(Presentation + "Button")
            .Single(control => (string?)control.Attribute("Command") == "{Binding SelectAllConversationsCommand}");
        var clear = row.Elements(Presentation + "Button")
            .Single(control => (string?)control.Attribute("Command") == "{Binding ClearConversationSelectionCommand}");
        Assert.Empty(row.Descendants(Presentation + "ComboBox"));
        Assert.Equal("0", (string?)button.Attribute("Grid.Column"));
        Assert.Equal("2", (string?)selectAll.Attribute("Grid.Column"));
        Assert.Equal("3", (string?)clear.Attribute("Grid.Column"));

        var input = Assert.Single(sidebar.Descendants(Presentation + "TextBox"));
        Assert.Contains("ConversationSearch, Mode=TwoWay", (string?)input.Attribute("Text"));
        Assert.Equal("White", (string?)input.Attribute("Foreground"));
        Assert.Equal("Transparent", (string?)input.Attribute("Background"));
        Assert.Equal("0", (string?)button.Attribute("BorderThickness"));
        Assert.Empty(row.Descendants(Presentation + "Popup"));
        var field = row.Elements(Presentation + "Border").Single(control =>
            (string?)control.Attribute(Xaml + "Name") == "SidebarSearchField");
        // The field shares row 0 with the magnifier, in the star column between it and 全选/清除:
        // no second row, no column span, so it never pushes the list down or covers a button.
        Assert.Null(field.Attribute("Grid.Row"));
        Assert.Equal("1", (string?)field.Attribute("Grid.Column"));
        Assert.Null(field.Attribute("Grid.ColumnSpan"));
        Assert.Null(row.Element(Presentation + "Grid.RowDefinitions"));
        Assert.Equal("Collapsed", (string?)field.Attribute("Visibility"));
        Assert.Contains(input, field.Descendants(Presentation + "TextBox"));
        Assert.Equal("*", (string?)row.Element(Presentation + "Grid.ColumnDefinitions")!.Elements().ElementAt(1).Attribute("Width"));
    }

    [Fact]
    public void Sidebar_search_input_is_readable_on_the_dark_sidebar_and_the_cross_closes_it()
    {
        var row = Layout().Descendants(Presentation + "Grid")
            .Single(grid => (string?)grid.Attribute(Xaml + "Name") == "SidebarConversationFilterRow");
        var field = row.Elements(Presentation + "Border")
            .Single(control => (string?)control.Attribute(Xaml + "Name") == "SidebarSearchField");
        var input = Assert.Single(field.Descendants(Presentation + "TextBox"));
        // Explicit light brushes: the global TextBox style uses dark-on-white values.
        Assert.Equal("White", (string?)input.Attribute("Foreground"));
        Assert.Equal("White", (string?)input.Attribute("CaretBrush"));
        Assert.Equal("White", (string?)input.Attribute("SelectionTextBrush"));
        Assert.NotNull(input.Attribute("SelectionBrush"));
        // The field must fit inside the 32px row of the magnifier: fixed height below 32. The editor fills the field.
        // The app's TextBox template pads the editor twice (measured: a 28px editor with 5px vertical padding had an
        // 8px viewport), so 3/2 here means 6px above and 4px below the 13px line: an 18px viewport, line centred.
        Assert.Equal("Stretch", (string?)input.Attribute("VerticalAlignment"));
        Assert.Equal("Center", (string?)input.Attribute("VerticalContentAlignment"));
        Assert.Equal("4,3,2,2", (string?)input.Attribute("Padding"));
        Assert.Equal("13", (string?)input.Attribute("FontSize"));
        Assert.Equal("Center", (string?)field.Attribute("VerticalAlignment"));
        Assert.InRange(double.Parse(field.Attribute("Height")!.Value,System.Globalization.CultureInfo.InvariantCulture), 24, 32);
        Assert.Null(field.Attribute("MinHeight"));
        Assert.NotEqual("True", (string?)field.Attribute("ClipToBounds"));

        var cross = Assert.Single(field.Descendants(Presentation + "Button"));
        Assert.Equal("SidebarSearchClear_OnClick", (string?)cross.Attribute("Click"));
        Assert.Equal("Right", (string?)cross.Attribute("DockPanel.Dock"));
        Assert.Contains("Esc", (string?)cross.Attribute("ToolTip"));
        Assert.Equal("SidebarSearchField_OnPreviewKeyDown", (string?)field.Attribute("PreviewKeyDown"));
    }

    [Theory]
    [InlineData(390, "合成群聊名称")]
    [InlineData(360, "合成群聊名称")]
    [InlineData(236, "合成群聊")]
    [InlineData(200, "合成群")]
    public void Sidebar_search_text_fits_its_field_without_clipping(double width, string typed) => InSta(() =>
    {
        var markup = new XElement(Layout().Descendants(Presentation + "Grid")
            .Single(grid => (string?)grid.Attribute(Xaml + "Name") == "SidebarConversationFilterRow"));
        markup.SetAttributeValue(XNamespace.Xmlns + "x", Xaml.NamespaceName);
        // The loose fixture has no MainWindow instance to attach handlers to.
        var events = new HashSet<string> { "Click", "IsVisibleChanged", "IsKeyboardFocusWithinChanged", "PreviewKeyDown" };
        foreach (var attribute in markup.DescendantsAndSelf().Attributes().Where(attribute => events.Contains(attribute.Name.LocalName)).ToArray())
            attribute.Remove();
        var styles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        markup.AddFirst(new XElement(Presentation + "Grid.Resources",
            styles.Root!.Element(Presentation + "Application.Resources")!.Elements().Select(element => new XElement(element))));
        var row = Assert.IsType<Grid>(XamlReader.Parse(markup.ToString()));
        System.Windows.Documents.TextElement.SetFontFamily(row, new FontFamily("Microsoft YaHei UI, Segoe UI"));
        System.Windows.Documents.TextElement.SetFontSize(row, 12);
        row.DataContext = new SearchState { ConversationSearch = typed };
        var field = Assert.IsType<Border>(row.FindName("SidebarSearchField"));
        var input = Assert.IsType<TextBox>(row.FindName("SidebarSearchInput"));

        // Collapsed first: the row height without the field is the reference.
        Assert.Equal(Visibility.Collapsed, field.Visibility);
        LayoutRow(row, width);
        var collapsedHeight = row.ActualHeight;
        Assert.True(collapsedHeight > 0);

        field.Visibility = Visibility.Visible;
        LayoutRow(row, width);
        // Opening the search must not add a single pixel vertically.
        Assert.Equal(collapsedHeight, row.ActualHeight);
        Assert.Equal(1, Grid.GetColumn(field));
        Assert.Equal(0, Grid.GetRow(field));
        Assert.Equal(1, Grid.GetColumnSpan(field));
        Assert.True(field.ActualHeight <= collapsedHeight, $"Field is {field.ActualHeight:F1}px high in a {collapsedHeight:F1}px row.");

        var magnifier = row.Children.OfType<Button>().Single(button => button.Name == "SidebarSearchButton");
        var buttons = row.Children.OfType<Button>().Where(button => Grid.GetColumn(button) >= 2).ToArray();
        Assert.Equal(2, buttons.Length);
        var fieldBounds = field.TransformToAncestor(row).TransformBounds(new Rect(field.RenderSize));
        var magnifierBounds = magnifier.TransformToAncestor(row).TransformBounds(new Rect(magnifier.RenderSize));
        // Right of the magnifier with a gap, left of both buttons with a gap, never overlapping them.
        Assert.True(fieldBounds.Left >= magnifierBounds.Right + 1, "Field touches the magnifier.");
        foreach (var button in buttons)
        {
            Assert.True(button.ActualWidth > 0 && button.ActualHeight > 0, "A bulk-action button was squeezed out.");
            var buttonBounds = button.TransformToAncestor(row).TransformBounds(new Rect(button.RenderSize));
            Assert.True(fieldBounds.Right <= buttonBounds.Left - 1, "Field touches a bulk-action button.");
            Assert.False(fieldBounds.IntersectsWith(buttonBounds));
            Assert.True(buttonBounds.Right <= width + 0.1);
        }
        Assert.True(fieldBounds.Top >= -0.1 && fieldBounds.Bottom <= collapsedHeight + 0.1);
        Assert.True(field.ActualWidth >= 90, $"Search field is only {field.ActualWidth:F1}px wide.");

        Assert.Equal(typed, input.Text);
        Assert.Equal(Colors.White, Assert.IsType<SolidColorBrush>(input.Foreground).Color);
        Assert.True(input.ActualWidth >= 55, $"Search editor is only {input.ActualWidth:F1}px wide.");
        Assert.True(input.ActualHeight <= field.ActualHeight, "Editor is taller than its field.");
        // The typed line fits the editor's viewport in both directions.
        Assert.True(input.ExtentHeight <= input.ViewportHeight + 0.5, $"Extent {input.ExtentHeight:F1} > viewport {input.ViewportHeight:F1} (editor {input.ActualHeight:F1}px in a {field.ActualHeight:F1}px field).");
        Assert.True(input.ViewportHeight >= input.ExtentHeight, "The typed line is clipped vertically.");
        Assert.True(input.ExtentWidth <= input.ViewportWidth + 0.5, $"Extent {input.ExtentWidth:F1} > viewport {input.ViewportWidth:F1}.");
        var bounds = input.TransformToAncestor(field).TransformBounds(new Rect(input.RenderSize));
        Assert.InRange(bounds.Top, 0, field.ActualHeight);
        Assert.True(bounds.Bottom <= field.ActualHeight + 0.1);
        Assert.True(bounds.Right <= field.ActualWidth + 0.1);
    });

    [Theory]
    [InlineData(236)]
    [InlineData(200)]
    public void Category_header_binds_to_row_visibility_and_category_actions_without_clipping(double width) => InSta(() =>
    {
        var document = Layout();
        var header = new XElement(Sidebar().Descendants(Presentation + "Grid")
            .Single(grid => ((string?)grid.Attribute("Visibility"))?.StartsWith("{Binding IsHeader,", StringComparison.Ordinal) == true));
        var toggleStyle = document.Descendants(Presentation + "Style")
            .Single(style => (string?)style.Attribute(Xaml + "Key") == "SidebarCategoryToggle");
        var dividerBrush = document.Descendants(Presentation + "SolidColorBrush")
            .Single(brush => (string?)brush.Attribute(Xaml + "Key") == "SidebarDividerBrush");
        var focusStyle = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"))
            .Descendants(Presentation + "Style").Single(style => (string?)style.Attribute(Xaml + "Key") == "DisclosureKeyboardFocus");
        var appStyles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var outlineStyle = appStyles.Descendants(Presentation + "Style").Single(style => (string?)style.Attribute(Xaml + "Key") == "KeyboardFocusOutline");
        var mediaStyle = document.Descendants(Presentation + "Style").Single(style => (string?)style.Attribute(Xaml + "Key") == "SidebarMediaToggle");
        var hostMarkup = new XElement(Presentation + "Grid", new XAttribute(XNamespace.Xmlns + "x", Xaml.NamespaceName),
            new XElement(Presentation + "Grid.Resources",
                new XElement(Presentation + "BooleanToVisibilityConverter", new XAttribute(Xaml + "Key", "BooleanVisibility")),
                new XElement(Presentation + "Style", new XAttribute(Xaml + "Key", "QuietButton"), new XAttribute("TargetType", "Button")),
                new XElement(Presentation + "SolidColorBrush", new XAttribute(Xaml + "Key", "BrandGoldBrush"), new XAttribute("Color", "#E3C28C")),
                new XElement(Presentation + "SolidColorBrush", new XAttribute(Xaml + "Key", "AccentBrush"), new XAttribute("Color", "#6A005E")),
                new XElement(focusStyle), new XElement(outlineStyle), new XElement(mediaStyle), new XElement(toggleStyle), new XElement(dividerBrush)), header);
        var host = (Grid)XamlReader.Parse(hostMarkup.ToString());
        var grid = (Grid)host.Children[0];
        var category = new HeaderCategory();
        host.DataContext = new HeaderRow { Category = category };
        host.Measure(new Size(width, 120));
        host.Arrange(new Rect(0, 0, width, host.DesiredSize.Height));
        host.UpdateLayout();
        Assert.Equal(Visibility.Visible, grid.Visibility);
        var divider = Assert.Single(grid.Children.OfType<Border>());
        Assert.Equal(Visibility.Visible, divider.Visibility);
        Assert.Equal(new Thickness(0, 1, 0, 0), divider.BorderThickness);
        var toggle = Descendants(grid).OfType<ToggleButton>().Single();
        Assert.Same(category, toggle.DataContext);
        Assert.True(toggle.IsChecked);
        Assert.True(toggle.ActualWidth > 80);
        foreach (var button in Descendants(grid).OfType<Button>())
        {
            var bounds = button.TransformToAncestor(grid).TransformBounds(new Rect(button.RenderSize));
            Assert.True(bounds.Left >= 0);
            Assert.True(bounds.Right <= width + 0.1);
            Assert.InRange(bounds.Width, 24.9, 25.1);
        }
        host.DataContext = new HeaderRow { Category = new HeaderCategory { Id = "social" } };
        Assert.Equal(Visibility.Collapsed, divider.Visibility);
    });

    [Fact]
    public void Sidebar_viewport_keeps_its_width_as_overflow_appears_and_disappears() => InSta(() =>
    {
        var styles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var scrollbarStyles = styles.Root!.Element(Presentation + "Application.Resources")!.Elements(Presentation + "Style")
            .Where(style => (string?)style.Attribute("TargetType") == "ScrollBar" ||
                (string?)style.Attribute(Xaml + "Key") == "QuietScrollPage");
        var list = Sidebar();
        var markup = new XElement(Presentation + "Grid", new XAttribute(XNamespace.Xmlns + "x", Xaml.NamespaceName),
            new XElement(Presentation + "Grid.Resources", scrollbarStyles),
            new XElement(Presentation + "ScrollViewer",
                new XAttribute("VerticalScrollBarVisibility", (string)list.Attribute("ScrollViewer.VerticalScrollBarVisibility")!),
                new XAttribute("HorizontalScrollBarVisibility", "Disabled"),
                new XElement(Presentation + "Border", new XAttribute("Height", "40"))));
        var host = Assert.IsType<Grid>(XamlReader.Parse(markup.ToString()));
        var viewer = Assert.IsType<ScrollViewer>(host.Children[0]);
        var content = Assert.IsType<Border>(viewer.Content);
        LayoutHost();
        var bar = Assert.IsType<ScrollBar>(viewer.Template.FindName("PART_VerticalScrollBar", viewer));
        var originalWidth = viewer.ViewportWidth;
        AssertEmptyScrollbar();

        content.Height = 460;
        LayoutHost();
        Assert.True(viewer.ScrollableHeight > 0);
        Assert.Equal(originalWidth, viewer.ViewportWidth);
        Assert.Equal(1, bar.Opacity);
        Assert.True(bar.IsHitTestVisible);

        content.Height = 40;
        LayoutHost();
        Assert.Equal(originalWidth, viewer.ViewportWidth);
        AssertEmptyScrollbar();

        void AssertEmptyScrollbar()
        {
            Assert.Equal(0, viewer.ScrollableHeight);
            Assert.Equal(0, bar.Opacity);
            Assert.False(bar.IsHitTestVisible);
            Assert.True(bar.ActualWidth > 0);
        }

        void LayoutHost()
        {
            host.Measure(new Size(236, 140));
            host.Arrange(new Rect(0, 0, 236, 140));
            host.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            host.UpdateLayout();
        }
    });

    [Fact]
    public void Group_manager_precedes_file_library_and_keeps_actions_in_expandable_drop_cards()
    {
        var tabs = Layout().Descendants(Presentation + "TabControl")
            .Single(item => (string?)item.Attribute("Style") == "{StaticResource SettingsNavigation}");
        var pages = tabs.Elements(Presentation + "TabItem").ToArray();
        // 会话分组 lives inside 群组规则 now; its hidden page keeps the later indices.
        Assert.Equal("模型用量", (string?)pages[3].Attribute("Header"));
        Assert.Equal("会话分组", (string?)pages[6].Attribute("Header"));
        Assert.Equal("Collapsed", (string?)pages[6].Attribute("Visibility"));
        Assert.Equal("文件库", (string?)pages[7].Attribute("Header"));
        var rules = pages[4];
        Assert.Equal("群组规则", (string?)rules.Attribute("Header"));
        Assert.Single(rules.Descendants(Presentation + "StackPanel"), item => (string?)item.Attribute(Xaml + "Name") == "GroupingSection");
        var assignments = rules.Descendants(Presentation + "ListBox")
            .Single(item => (string?)item.Attribute(Xaml + "Name") == "GroupingAssignmentList");
        Assert.Equal("{Binding SettingsGroupingRows}", (string?)assignments.Attribute("ItemsSource"));
        var target = Assert.Single(assignments.Descendants(Presentation + "Border"), item =>
            (string?)item.Attribute("AllowDrop") == "True");
        Assert.Equal("GroupingCategory_OnPreviewDrop", (string?)target.Attribute("PreviewDrop"));
        var expander = Assert.Single(target.Elements(Presentation + "Expander"));
        Assert.Equal("{Binding IsExpanded, Mode=TwoWay}", (string?)expander.Attribute("IsExpanded"));
        var members = Assert.Single(expander.Descendants(Presentation + "ItemsControl"));
        Assert.Equal("{Binding Members}", (string?)members.Attribute("ItemsSource"));
        Assert.Contains(members.Descendants(Presentation + "DockPanel"), item =>
            (string?)item.Attribute("PreviewMouseLeftButtonDown") == "GroupingAssignment_OnPreviewMouseLeftButtonDown");
        Assert.Contains(members.Descendants(Presentation + "ContextMenu"), item =>
            (string?)item.Attribute("Opened") == "GroupingMoveMenu_OnOpened");
        Assert.Contains(members.Descendants(Presentation + "CheckBox"), item =>
            (string?)item.Attribute("IsChecked") == "{Binding Conversation.IsBulkSelectionIgnored, Mode=TwoWay}");
        Assert.Contains(members.Descendants(Presentation + "TextBlock"), item =>
            (string?)item.Attribute("Text") == "{Binding Conversation.NameAndRemark}");
        // A card's title also drags the whole category onto a rule group.
        Assert.Contains(expander.Descendants(Presentation + "DockPanel"), item =>
            (string?)item.Attribute("PreviewMouseMove") == "GroupingCategoryHeader_OnPreviewMouseMove");
        Assert.Contains(rules.Descendants(Presentation + "Button"), button => (string?)button.Attribute("Click") == "GroupingCreateToggle_OnClick");
        Assert.Contains(rules.Descendants(Presentation + "Button"), button =>
            (string?)button.Attribute("Command") == "{Binding CreateCategoryCommand}");
        foreach (var command in new[] { "RenameCommand", "DeleteCommand" })
            Assert.Contains(expander.Descendants(Presentation + "Button"), button =>
                (string?)button.Attribute("Command") == "{Binding " + command + "}");
    }

    [Fact]
    public void Group_cards_fit_a_narrow_scroll_view_and_ignore_is_editable() => InSta(() =>
    {
        var layout = Layout();
        var markup = new XElement(layout.Descendants(Presentation + "StackPanel")
            .Single(panel => (string?)panel.Attribute(Xaml + "Name") == "GroupingSection"));
        // XamlReader needs the assembly of the card panel spelled out.
        XNamespace local = "clr-namespace:QqAiAssistant.App.Presentation";
        XNamespace qualified = "clr-namespace:QqAiAssistant.App.Presentation;assembly=QqAiAssistant.App";
        foreach (var element in markup.DescendantsAndSelf().Where(element => element.Name.Namespace == local).ToArray())
            element.Name = qualified + element.Name.LocalName;
        markup.SetAttributeValue(XNamespace.Xmlns + "x", Xaml.NamespaceName);
        var events = new HashSet<string> { "Click", "Opened", "PreviewMouseMove", "PreviewMouseLeftButtonUp",
            "PreviewMouseLeftButtonDown", "PreviewDragOver", "DragLeave", "PreviewDrop" };
        foreach (var attribute in markup.DescendantsAndSelf().Attributes().Where(attribute => events.Contains(attribute.Name.LocalName)).ToArray())
            attribute.Remove();
        var styles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var applicationResources = styles.Root!.Element(Presentation + "Application.Resources")!;
        var heading = layout.Descendants(Presentation + "Style")
            .Single(style => (string?)style.Attribute(Xaml + "Key") == "SettingsHeading");
        markup.AddFirst(new XElement(Presentation + "StackPanel.Resources", applicationResources.Elements(), heading));
        var host = new Grid();
        host.Children.Add((UIElement)XamlReader.Parse(markup.ToString()));
        var now = DateTimeOffset.UtcNow;
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()),
            [new("synthetic-group", "合成长群聊名称用于验证布局和操作栏不会冲突")],
            new(now.AddDays(-1), now, TimeZoneInfo.Utc, allowSampleFallback: false));
        var group = Assert.Single(viewModel.GroupingAssignments);
        group.SelectedCategory = viewModel.ConversationCategories.First();
        viewModel.SettingsGroupingRows.First().IsExpanded = true;
        host.DataContext = viewModel;
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        host.Measure(new Size(330, 240));
        host.Arrange(new Rect(0, 0, 330, 240));
        host.UpdateLayout();
        var list = Assert.Single(Descendants(host).OfType<ListBox>(), item => item.Name == "GroupingAssignmentList");
        var scroll = Assert.Single(Descendants(list).OfType<ScrollViewer>(), viewer => ReferenceEquals(viewer.TemplatedParent, list));
        Assert.Equal(ScrollBarVisibility.Disabled, scroll.HorizontalScrollBarVisibility);
        // The cards scroll with the 群组规则 page instead of inside their own box.
        Assert.Equal(ScrollBarVisibility.Disabled, scroll.VerticalScrollBarVisibility);
        var ignore = Assert.Single(Descendants(list).OfType<CheckBox>(), control => (string?)control.Content == "忽略");
        var save = Assert.Single(Descendants(list).OfType<Button>(), control => (string?)control.Content == "保存名称" && control.ActualWidth > 0);
        foreach (var control in new Control[] { ignore, save })
        {
            var bounds = control.TransformToAncestor(host).TransformBounds(new Rect(control.RenderSize));
            Assert.InRange(bounds.Left, 0, host.ActualWidth);
            Assert.InRange(bounds.Right, bounds.Left + 1, host.ActualWidth);
        }
        var slash = Assert.IsType<System.Windows.Shapes.Path>(ignore.Template.FindName("IgnoreEyeSlash", ignore));
        Assert.Equal(Visibility.Collapsed, slash.Visibility);
        Assert.DoesNotContain(Descendants(ignore).OfType<TextBlock>(), text => text.Text == "✓");
        ignore.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        host.UpdateLayout();
        Assert.True(group.Conversation.IsBulkSelectionIgnored);
        Assert.Equal(Visibility.Visible, slash.Visibility);
        Assert.DoesNotContain(Descendants(ignore).OfType<TextBlock>(), text => text.Text == "✓");
    });

    [Fact]
    public void NewConversationPromptIsSeparateFromErrorsAndHasPersistentPendingEntry()
    {
        var layout = Layout();
        var prompt = layout.Descendants(Presentation + "Border").Single(item => (string?)item.Attribute(Xaml + "Name") == "NewConversationGroupingOverlay");
        Assert.Equal("Collapsed", (string?)prompt.Attribute("Visibility"));
        Assert.Contains(prompt.Attributes(), attribute => attribute.Name.LocalName == "RightSlideVisibility.IsOpen" &&
            attribute.Value == "{Binding HasNewConversationGroupingPrompt}");
        Assert.DoesNotContain(prompt.Descendants(Presentation + "TextBlock"), item => (string?)item.Attribute("Text") == "{Binding WorkspaceNoticeMessage}");
        Assert.Contains(prompt.Descendants(Presentation + "Button"), item => (string?)item.Attribute("Command") == "{Binding OpenPendingConversationGroupingCommand}");
        Assert.Contains(prompt.Descendants(Presentation + "Button"), item => (string?)item.Attribute("Command") == "{Binding DeferConversationGroupingCommand}");
        Assert.Contains(layout.Descendants(Presentation + "Button"), item => (string?)item.Attribute("Content") == "{Binding PendingConversationGroupingBadge}");
        Assert.Contains(layout.Descendants(Presentation + "Button"), item => (string?)item.Attribute("Command") == "{Binding CompleteClassificationCommand}");
    }

    public sealed class SearchState
    {
        public string ConversationSearch { get; set; } = "合成群聊名称";
    }

    public sealed class HeaderRow
    {
        public bool IsHeader => true;
        public HeaderCategory Category { get; init; } = new();
    }

    public sealed class HeaderCategory
    {
        public string Id { get; init; } = "academic";
        public string Name => "通知与学业";
        public int Count => 35;
        public string SelectionSummary => "已选 2 个";
        public bool IsExpanded { get; set; } = true;
        public object? SelectAllCommand => null;
        public object? ClearSelectionCommand => null;
    }

    private static XElement Sidebar() => Layout().Descendants(Presentation + "ListBox")
        .Single(item => (string?)item.Attribute(Xaml + "Name") == "GroupedConversationList");
    private static XDocument Layout() => XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));

    private static void LayoutRow(FrameworkElement row, double width)
    {
        row.Measure(new Size(width, 120));
        row.Arrange(new Rect(0, 0, width, row.DesiredSize.Height));
        row.UpdateLayout();
    }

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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Grouping layout check timed out.");
        failure?.Throw();
    }
}
