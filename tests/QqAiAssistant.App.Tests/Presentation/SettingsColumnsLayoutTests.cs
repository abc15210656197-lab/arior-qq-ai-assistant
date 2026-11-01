using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class SettingsColumnsLayoutTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData(560, false)]
    [InlineData(900, true)]
    [InlineData(1240, true)]
    public void SettingsUseBothColumnsOnWidePagesAndStackOnCompactPages(double width, bool twoColumns) => InSta(() =>
    {
        var panel = new SettingsColumnsPanel();
        var first = new Border { Height = 180 }; var second = new Border { Height = 260 };
        panel.Children.Add(first); panel.Children.Add(second);
        panel.Measure(new(width, double.PositiveInfinity));
        panel.Arrange(new Rect(0, 0, width, panel.DesiredSize.Height));
        var point = second.TranslatePoint(new Point(), panel);
        Assert.Equal(twoColumns, point.X > 0);
        Assert.Equal(!twoColumns, point.Y > 0);
        Assert.InRange(second.ActualWidth + point.X, width - .1, width + .1);
    });

    [Theory]
    [InlineData(560)]
    [InlineData(900)]
    [InlineData(1240)]
    public void ActualTimeSettingsPlaceSynchronizationAtTheRightOnWidePages(double width) => InSta(() =>
    {
        var doc = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var tab = doc.Descendants(Ui + "TabItem").Single(item => (string?)item.Attribute("Header") == "时间与同步");
        var markup = new XElement(tab.Element(Ui + "ScrollViewer")!);
        foreach (var element in markup.Descendants()) element.Attribute("Loaded")?.Remove();
        markup.SetAttributeValue(XNamespace.Xmlns + "x", Xaml);
        markup.SetAttributeValue(XNamespace.Xmlns + "composer", "clr-namespace:QqAiAssistant.App;assembly=QqAiAssistant.App");
        var styles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var wrapper = new XElement(Ui + "Border", new XAttribute("Background", "White"),
            new XElement(Ui + "Border.Resources", new XElement(Ui + "ResourceDictionary",
            styles.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)),
            doc.Root!.Element(Ui + "Window.Resources")!.Elements(Ui + "Style").Select(element => new XElement(element)))), markup);
        wrapper.SetAttributeValue(XNamespace.Xmlns + "x", Xaml);
        var frame = (Border)XamlReader.Parse(wrapper.ToString());
        var page = Assert.IsType<ScrollViewer>(frame.Child);
        var panel = MainWindow.InstallSettingsColumns(Assert.IsType<Grid>(page.Content));
        frame.Measure(new(width, 660)); frame.Arrange(new Rect(0, 0, width, 660)); frame.UpdateLayout();
        Assert.Equal(2, panel.Children.Count);
        var right = (FrameworkElement)panel.Children[1];
        var position = right.TranslatePoint(new Point(), panel);
        Assert.Equal(width >= 900, position.X > 0);
        Assert.True(right.ActualWidth >= 250);
        Assert.Equal(ScrollBarVisibility.Disabled, page.HorizontalScrollBarVisibility);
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
        foreach (var element in markup.Descendants()) element.Attribute("Loaded")?.Remove();
        var styles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var wrapper = new XElement(Ui + "Border", new XAttribute("Background", "White"),
            new XElement(Ui + "Border.Resources", new XElement(Ui + "ResourceDictionary",
                styles.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)),
                document.Root!.Element(Ui + "Window.Resources")!.Elements(Ui + "Style").Select(element => new XElement(element)))), markup);
        wrapper.SetAttributeValue(XNamespace.Xmlns + "x", Xaml);
        var frame = (Border)XamlReader.Parse(wrapper.ToString());
        var navigation = Assert.IsType<TabControl>(frame.Child);
        var totalWidth = contentWidth + 248; // Actual navigation rail, gap, and production margins.
        var ink = Assert.IsType<SolidColorBrush>(frame.Resources["InkBrush"]).Color;
        var headings = new[] { "QQ 连接", "参考时间", "思考深度" };
        foreach (TabItem item in navigation.Items)
        {
            var host = Assert.IsType<Grid>(Assert.IsType<ScrollViewer>(item.Content).Content);
            host.Loaded += (_, _) => MainWindow.InstallSettingsColumns(host);
        }

        foreach (var selected in new[] { 0, 1, 2, 1, 0 })
        {
            navigation.SelectedIndex = selected;
            LayoutNavigation(frame, totalWidth);
            var tab = Assert.IsType<TabItem>(navigation.SelectedItem);
            var page = Assert.IsType<ScrollViewer>(tab.Content);
            var host = Assert.IsType<Grid>(page.Content);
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
            Assert.Equal(ink, Assert.IsType<SolidColorBrush>(tab.Foreground).Color);
            var header = Assert.IsType<ContentPresenter>(tab.Template.FindName("NavigationHeader", tab));
            Assert.Equal(Colors.White, Assert.IsType<SolidColorBrush>(System.Windows.Documents.TextElement.GetForeground(header)).Color);
            var columns = Assert.IsType<SettingsColumnsPanel>(Assert.Single(host.Children.Cast<UIElement>()));
            var right = (FrameworkElement)columns.Children[1];
            Assert.Equal(contentWidth >= 900, right.TranslatePoint(new(), columns).X > 0);
            Assert.InRange(columns.TranslatePoint(new(), contentArea).X, presenter.Margin.Left + 21.9, presenter.Margin.Left + 22.1);
            Assert.InRange(columns.ActualWidth, page.ViewportWidth - 44.1, page.ViewportWidth - 43.9);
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
