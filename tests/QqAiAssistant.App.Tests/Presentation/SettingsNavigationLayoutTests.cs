using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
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
    private static readonly string[] Headers = ["连接与收件", "时间与同步", "模型与授权", "搜索原文", "帮助与说明", "会话分组", "文件库", "存储管理"];

    [Fact]
    public void Settings_keeps_existing_page_order_and_appends_storage_management_with_left_navigation()
    {
        var document = ReadLayout();
        var tabs = document.Descendants(Presentation + "TabControl")
            .Single(element => (string?)element.Attribute("Style") == "{StaticResource SettingsNavigation}");
        Assert.Equal("Left", (string?)tabs.Attribute("TabStripPlacement"));
        Assert.Equal("{Binding SettingsPageIndex, Mode=TwoWay}", (string?)tabs.Attribute("SelectedIndex"));
        Assert.Equal(Headers, tabs.Elements(Presentation + "TabItem").Select(item => (string?)item.Attribute("Header")));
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
            Assert.InRange(contentBounds.Left - navigationBounds.Right, 23.9, 24.1);
            foreach (TabItem item in tabs.Items)
            {
                var chrome = (Border)item.Template.FindName("NavigationChrome", item);
                var bounds = BoundsIn(chrome, tabs);
                Assert.Equal(new CornerRadius(9), chrome.CornerRadius);
                Assert.Equal(new Thickness(0, 0, 0, 8), item.Margin);
                Assert.True(item.Focusable);
                Assert.True(bounds.Left >= navigationBounds.Left - 0.1);
                Assert.True(bounds.Right <= navigationBounds.Right + 0.1,
                    "The complete right border must remain inside the navigation viewport.");
                Assert.True(bounds.Right <= contentBounds.Left - 23.9);
                Assert.InRange(bounds.Width, 175.9, 176.1);
            }
            var chosen = (TabItem)tabs.Items[selected];
            var chosenChrome = (Border)chosen.Template.FindName("NavigationChrome", chosen);
            Assert.Equal(Color.FromRgb(0x6A, 0x00, 0x5E), ((SolidColorBrush)chosenChrome.Background).Color);
            Assert.Single(tabs.Items.Cast<TabItem>(), item => item.IsSelected);
        }
    });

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

    private static TabControl CreateNavigation(double fontSize)
    {
        var windowResources = ReadLayout().Root!.Element(Presentation + "Window.Resources")!;
        var appResources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"))
            .Root!.Element(Presentation + "Application.Resources")!;
        var resources = new XElement(Presentation + "ResourceDictionary", new XAttribute(XNamespace.Xmlns + "x", Xaml),
            new XElement(appResources.Elements().Single(element => (string?)element.Attribute(Xaml + "Key") == "InkBrush")),
            Brush("MutedInkBrush", "#6E6670"), Brush("LineBrush", "#E7DFE5"), Brush("AccentBrush", "#6A005E"),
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
