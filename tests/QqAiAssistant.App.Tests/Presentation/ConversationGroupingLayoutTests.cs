using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Xml.Linq;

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
        Assert.Equal("True", (string?)list.Attribute("VirtualizingPanel.IsVirtualizing"));
        Assert.Equal("Recycling", (string?)list.Attribute("VirtualizingPanel.VirtualizationMode"));
        Assert.Equal("Pixel", (string?)list.Attribute("VirtualizingPanel.ScrollUnit"));
        Assert.Empty(list.Descendants(Presentation + "ListBox"));
        var conversation = list.Descendants(Presentation + "Border")
            .Single(item => (string?)item.Attribute("DataContext") == "{Binding Conversation}");
        Assert.Contains(conversation.Descendants(Presentation + "Button"), button =>
            (string?)button.Attribute("Click") == "ConversationOpen_OnClick");
        Assert.Contains(conversation.Descendants(Presentation + "MenuItem"), item =>
            (string?)item.Attribute("Click") == "ConversationGrouping_OnClick");
    }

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
        var hostMarkup = new XElement(Presentation + "Grid", new XAttribute(XNamespace.Xmlns + "x", Xaml.NamespaceName),
            new XElement(Presentation + "Grid.Resources",
                new XElement(Presentation + "BooleanToVisibilityConverter", new XAttribute(Xaml + "Key", "BooleanVisibility")),
                new XElement(Presentation + "Style", new XAttribute(Xaml + "Key", "QuietButton"), new XAttribute("TargetType", "Button")),
                new XElement(toggleStyle)), header);
        var host = (Grid)XamlReader.Parse(hostMarkup.ToString());
        var grid = (Grid)host.Children[0];
        var category = new HeaderCategory();
        host.DataContext = new HeaderRow { Category = category };
        host.Measure(new Size(width, 120));
        host.Arrange(new Rect(0, 0, width, host.DesiredSize.Height));
        host.UpdateLayout();
        Assert.Equal(Visibility.Visible, grid.Visibility);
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
    });

    [Fact]
    public void Group_manager_keeps_its_settings_index_and_reassigns_each_conversation_with_two_way_binding()
    {
        var tabs = Layout().Descendants(Presentation + "TabControl")
            .Single(item => (string?)item.Attribute("Style") == "{StaticResource SettingsNavigation}");
        var pages = tabs.Elements(Presentation + "TabItem").ToArray();
        Assert.Equal("会话分组", (string?)pages[5].Attribute("Header"));
        Assert.Equal("文件库", (string?)pages[6].Attribute("Header"));
        var assignments = tabs.Descendants(Presentation + "ListBox")
            .Single(item => (string?)item.Attribute(Xaml + "Name") == "GroupingAssignmentList");
        Assert.Equal("{Binding VisibleGroupingAssignments}", (string?)assignments.Attribute("ItemsSource"));
        var choice = assignments.Descendants(Presentation + "ComboBox").Single();
        Assert.Contains("SelectedCategory, Mode=TwoWay", (string?)choice.Attribute("SelectedItem"));
        Assert.Contains("DataContext.ConversationCategoryChoices", (string?)choice.Attribute("ItemsSource"));
        foreach (var command in new[] { "CreateCategoryCommand", "RenameCategoryCommand", "DeleteCategoryCommand" })
            Assert.Contains(tabs.Descendants(Presentation + "Button"), button =>
                (string?)button.Attribute("Command") == "{Binding " + command + "}");
    }

    [Fact]
    public void NewConversationPromptIsSeparateFromErrorsAndHasPersistentPendingEntry()
    {
        var layout = Layout();
        var prompt = layout.Descendants(Presentation + "Border").Single(item => (string?)item.Attribute(Xaml + "Name") == "NewConversationGroupingOverlay");
        Assert.Contains("HasNewConversationGroupingPrompt", (string?)prompt.Attribute("Visibility"));
        Assert.DoesNotContain(prompt.Descendants(Presentation + "TextBlock"), item => (string?)item.Attribute("Text") == "{Binding WorkspaceNoticeMessage}");
        Assert.Contains(prompt.Descendants(Presentation + "Button"), item => (string?)item.Attribute("Command") == "{Binding OpenPendingConversationGroupingCommand}");
        Assert.Contains(prompt.Descendants(Presentation + "Button"), item => (string?)item.Attribute("Command") == "{Binding DeferConversationGroupingCommand}");
        Assert.Contains(layout.Descendants(Presentation + "Button"), item => (string?)item.Attribute("Content") == "{Binding PendingConversationGroupingBadge}");
        Assert.Contains(layout.Descendants(Presentation + "Button"), item => (string?)item.Attribute("Command") == "{Binding CompleteClassificationCommand}");
    }

    public sealed class HeaderRow
    {
        public bool IsHeader => true;
        public HeaderCategory Category { get; init; } = new();
    }

    public sealed class HeaderCategory
    {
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
