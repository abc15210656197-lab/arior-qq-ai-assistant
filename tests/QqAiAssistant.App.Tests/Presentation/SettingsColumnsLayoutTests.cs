using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class SettingsColumnsLayoutTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData(560)]
    [InlineData(900)]
    [InlineData(1240)]
    public void SettingsStackInOneReadableColumnAtEveryWidth(double width) => InSta(() =>
    {
        var panel = new SettingsColumnsPanel();
        var first = new Border { Height = 180 }; var second = new Border { Height = 260 };
        panel.Children.Add(first); panel.Children.Add(second);
        panel.Measure(new(width, double.PositiveInfinity));
        panel.Arrange(new Rect(0, 0, width, panel.DesiredSize.Height));
        var point = second.TranslatePoint(new Point(), panel);
        Assert.Equal(0, point.X);
        Assert.True(point.Y >= first.ActualHeight);
        var expected = Math.Min(width, SettingsColumnsPanel.MaximumColumnWidth);
        Assert.InRange(second.ActualWidth, expected - .1, expected + .1);
    });

    [Theory]
    [InlineData(560)]
    [InlineData(900)]
    [InlineData(1240)]
    public void ActualTimeBoardKeepsItsLegendAndAxisOutsideTheScrollingCategories(double width) => InSta(() =>
    {
        var doc = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var tab = doc.Descendants(Ui + "TabItem").Single(item => (string?)item.Attribute("Header") == "时间与补查");
        var markup = new XElement(tab.Element(Ui + "Border")!);
        QualifyLocalControls(markup);
        foreach (var attribute in markup.DescendantsAndSelf().Attributes()
                     .Where(attribute => attribute.Name.LocalName is "Loaded" or "IsVisibleChanged" or "SizeChanged" or "ScrollChanged").ToArray())
            attribute.Remove();
        markup.SetAttributeValue(XNamespace.Xmlns + "x", Xaml);
        var styles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var wrapper = new XElement(Ui + "Border", new XAttribute("Background", "White"),
            new XElement(Ui + "Border.Resources", new XElement(Ui + "ResourceDictionary",
            styles.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)),
            doc.Root!.Element(Ui + "Window.Resources")!.Elements(Ui + "Style").Select(element => new XElement(element)))), markup);
        wrapper.SetAttributeValue(XNamespace.Xmlns + "x", Xaml);
        var frame = (Border)XamlReader.Parse(wrapper.ToString());
        var page = Assert.IsType<Grid>(Assert.IsType<Border>(frame.Child).Child);
        frame.Measure(new(width, 660)); frame.Arrange(new Rect(0, 0, width, 660)); frame.UpdateLayout();
        var legend = Assert.IsType<CoverageLegend>(page.FindName("CoverageBoardLegend"));
        var axis = Assert.IsType<ContentControl>(page.FindName("CoverageBoardTimelineHost"));
        var scroll = Assert.IsType<ScrollViewer>(page.FindName("CoverageBoardScroll"));
        // The legend and the axis do not scroll with the categories, and every legend state is present.
        Assert.DoesNotContain(scroll, Ancestors(legend));
        Assert.DoesNotContain(scroll, Ancestors(axis));
        Assert.Equal(CoverageTimelinePalette.LegendItems.Count, legend.Children.Count);
        Assert.True(legend.TranslatePoint(new Point(), page).Y < scroll.TranslatePoint(new Point(), page).Y);
        Assert.True(axis.TranslatePoint(new Point(), page).Y < scroll.TranslatePoint(new Point(), page).Y);
        Assert.True(scroll.ActualHeight > 120, "The category list keeps most of the page.");
        Assert.Equal(ScrollBarVisibility.Disabled, scroll.HorizontalScrollBarVisibility);
        // The backfill buttons stay on screen below the list.
        var synchronize = Descendants(page).OfType<Button>().Single(button =>
            button.GetBindingExpression(Button.CommandProperty)?.ParentBinding.Path.Path ==
            nameof(QqAiAssistant.App.ViewModels.MainWindowViewModel.RefreshMessagesCommand));
        var bottom = synchronize.TranslatePoint(new Point(0, synchronize.ActualHeight), frame).Y;
        Assert.InRange(bottom, scroll.TranslatePoint(new Point(), frame).Y + scroll.ActualHeight, 660);
        if (Environment.GetEnvironmentVariable("QQAI_LAYOUT_CAPTURE_DIR") is { Length: > 0 } folder)
        {
            if (!Path.GetFullPath(folder).StartsWith(@"D:\QQ-AI-Assistant\Temp\", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
            Directory.CreateDirectory(folder);
            var bitmap = new RenderTargetBitmap((int)width, 660, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(frame);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(folder, $"settings-time-{width:0}.png")); encoder.Save(file);
        }
    });

    private static void QualifyLocalControls(XElement markup)
    {
        XNamespace local = "clr-namespace:QqAiAssistant.App.Presentation";
        XNamespace qualified = "clr-namespace:QqAiAssistant.App.Presentation;assembly=QqAiAssistant.App";
        foreach (var element in markup.DescendantsAndSelf().Where(element => element.Name.Namespace == local).ToArray())
            element.Name = qualified + element.Name.LocalName;
        // Declare the prefix, or serialization makes it the default namespace and markup extensions stop resolving.
        markup.SetAttributeValue(XNamespace.Xmlns + "p", qualified.NamespaceName);
    }

    private static IEnumerable<DependencyObject> Ancestors(DependencyObject element)
    {
        for (var current = VisualTreeHelper.GetParent(element); current is not null; current = VisualTreeHelper.GetParent(current))
            yield return current;
    }

    [Theory]
    [InlineData(560)]
    [InlineData(900)]
    [InlineData(1240)]
    public void SelectingActualNavigationPagesKeepsTheirContentTopAlignedAndTheirHeadingsReadable(double contentWidth) => InSta(() =>
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var markup = new XElement(document.Descendants(Ui + "TabControl").Single(element =>
            (string?)element.Attribute("Style") == "{StaticResource SettingsNavigation}"));
        markup.Attribute("SelectedIndex")!.Remove();
        foreach (var tab in markup.Elements(Ui + "TabItem").Skip(3).ToArray()) tab.Remove();
        foreach (var attribute in markup.Descendants().Attributes()
                     .Where(attribute => attribute.Name.LocalName is "Loaded" or "IsVisibleChanged" or "SizeChanged" or "ScrollChanged").ToArray())
            attribute.Remove();
        QualifyLocalControls(markup);
        var styles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var wrapper = new XElement(Ui + "Border", new XAttribute("Background", "White"),
            new XElement(Ui + "Border.Resources", new XElement(Ui + "ResourceDictionary",
                styles.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)),
                document.Root!.Element(Ui + "Window.Resources")!.Elements()
                    .Where(element => element.Name == Ui + "Style" || (string?)element.Attribute(Xaml + "Key") == "WorkspaceRailWidth")
                    .Select(element => new XElement(element)))), markup);
        wrapper.SetAttributeValue(XNamespace.Xmlns + "x", Xaml);
        // The detached template has no MainWindow code-behind. This layout test does not click its back button.
        var backButton = wrapper.Descendants(Ui + "Button").Single(button =>
            (string?)button.Attribute(Xaml + "Name") == "SettingsBackButton");
        backButton.Attribute("Click")?.Remove();
        var frame = (Border)XamlReader.Parse(wrapper.ToString());
        var navigation = Assert.IsType<TabControl>(frame.Child);
        var totalWidth = contentWidth + 280;
        var ink = Assert.IsType<SolidColorBrush>(frame.Resources["InkBrush"]).Color;
        var headings = new[] { "QQ 连接", "参考时间与补查", "模型连接" };
        // 时间与补查 is a board (legend, axis, scrolling categories) rather than two setting columns.
        foreach (TabItem item in navigation.Items)
            if (item.Content is ScrollViewer { Content: Grid host }) host.Loaded += (_, _) => MainWindow.InstallSettingsColumns(host);

        foreach (var selected in new[] { 0, 1, 2, 1, 0 })
        {
            navigation.SelectedIndex = selected;
            LayoutNavigation(frame, totalWidth);
            var tab = Assert.IsType<TabItem>(navigation.SelectedItem);
            var page = Assert.IsAssignableFrom<FrameworkElement>(tab.Content);
            var host = Assert.IsType<Grid>(page is Border board ? board.Child : Assert.IsType<ScrollViewer>(page).Content);
            host.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            LayoutNavigation(frame, totalWidth);
            var contentArea = Assert.IsType<Border>(navigation.Template.FindName("SettingsContentPanel", navigation));
            var presenter = Assert.IsType<ContentPresenter>(navigation.Template.FindName("PART_SelectedContentHost", navigation));
            Assert.Equal(HorizontalAlignment.Stretch, presenter.HorizontalAlignment);
            Assert.Equal(VerticalAlignment.Stretch, presenter.VerticalAlignment);
            Assert.InRange(page.TranslatePoint(new(), contentArea).Y, presenter.Margin.Top - .1, presenter.Margin.Top + .1);
            var contentHeight = contentArea.ActualHeight - presenter.Margin.Top - presenter.Margin.Bottom;
            var contentWidthAfterPadding = contentArea.ActualWidth - presenter.Margin.Left - presenter.Margin.Right;
            Assert.InRange(page.ActualHeight, contentHeight - .1, contentHeight + .1);
            Assert.InRange(page.ActualWidth, contentWidthAfterPadding - .1, contentWidthAfterPadding + .1);
            var first = Descendants(host).OfType<TextBlock>().First(block => block.Text == headings[selected]);
            Assert.InRange(first.TranslatePoint(new(), contentArea).Y, 0, 70);
            Assert.Equal(ink, Assert.IsType<SolidColorBrush>(first.Foreground).Color);
            foreach (var heading in Descendants(host).OfType<TextBlock>().Where(block => block.FontSize == 17))
                Assert.Equal(ink, Assert.IsType<SolidColorBrush>(heading.Foreground).Color);
            Assert.Equal(Colors.White, Assert.IsType<SolidColorBrush>(tab.Foreground).Color);
            var header = Assert.IsType<ContentPresenter>(tab.Template.FindName("NavigationHeader", tab));
            Assert.Equal(Color.FromRgb(0x6A, 0, 0x5E), Assert.IsType<SolidColorBrush>(System.Windows.Documents.TextElement.GetForeground(header)).Color);
            if (page is not ScrollViewer scroller)
            {
                CaptureWhenRequested(frame, $"settings-navigation-{selected}-{contentWidth:0}.png");
                continue;
            }
            var columns = Assert.IsType<SettingsColumnsPanel>(Assert.Single(host.Children.Cast<UIElement>()));
            var right = (FrameworkElement)columns.Children[1];
            Assert.Equal(0, right.TranslatePoint(new(), columns).X);
            Assert.InRange(columns.TranslatePoint(new(), contentArea).X, presenter.Margin.Left + 21.9, presenter.Margin.Left + 22.1);
            Assert.InRange(columns.ActualWidth, scroller.ViewportWidth - 44.1, scroller.ViewportWidth - 43.9);
            CaptureWhenRequested(frame, $"settings-navigation-{selected}-{contentWidth:0}.png");
        }
    });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static void LayoutNavigation(FrameworkElement frame, double width)
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        for (var pass = 0; pass < 2; pass++)
        {
            frame.Measure(new(width, 660)); frame.Arrange(new Rect(0, 0, width, 660)); frame.UpdateLayout();
        }
    }

    private static void CaptureWhenRequested(FrameworkElement frame, string name)
    {
        if (Environment.GetEnvironmentVariable("QQAI_LAYOUT_CAPTURE_DIR") is not { Length: > 0 } folder) return;
        if (!Path.GetFullPath(folder).StartsWith(@"D:\QQ-AI-Assistant\Temp\", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
        Directory.CreateDirectory(folder);
        var bitmap = new RenderTargetBitmap((int)frame.ActualWidth, (int)frame.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(frame);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name)); encoder.Save(file);
    }

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception failure) { error = ExceptionDispatchInfo.Capture(failure); } });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30))); error?.Throw();
    }
}
