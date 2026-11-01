using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Xml.Linq;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class FileLibraryPageLayoutTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData(520)]
    [InlineData(900)]
    [InlineData(1240)]
    public void DiskCountsFailureAndDeleteActionsRemainInsideThePage(double width) => InSta(() =>
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var tab = document.Descendants(Ui + "TabItem").Single(element => (string?)element.Attribute("Header") == "文件库");
        var markup = new XElement(tab.Element(Ui + "Grid")!);
        markup.SetAttributeValue(XNamespace.Xmlns + "x", Xaml);
        foreach (var button in markup.Descendants(Ui + "Button")) button.Attribute("Click")?.Remove();
        var application = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        markup.AddFirst(new XElement(Ui + "Grid.Resources", new XElement(Ui + "ResourceDictionary",
            application.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)),
            document.Root!.Element(Ui + "Window.Resources")!.Elements(Ui + "Style").Select(style => new XElement(style)))));
        var page = (Grid)XamlReader.Parse(markup.ToString());
        TextElement.SetFontFamily(page, new FontFamily("Microsoft YaHei UI, Segoe UI"));
        TextElement.SetFontSize(page, 13);
        page.DataContext = new LibraryPageState();
        page.Measure(new Size(width, 550));
        page.Arrange(new Rect(0, 0, width, 550));
        page.UpdateLayout();
        var status = Descendants(page).OfType<TextBlock>().Single(text => text.Text.StartsWith("文件读取未完成", StringComparison.Ordinal));
        Assert.True(status.ActualHeight > 0);
        AssertInside(status, page);
        foreach (var caption in Descendants(page).OfType<TextBlock>().Where(text =>
                     text.Text.Contains("逻辑量", StringComparison.Ordinal) || text.Text.Contains("实际占用", StringComparison.Ordinal)))
            AssertInside(caption, page);
        var actions = Descendants(page).OfType<Button>().Where(button => button.Visibility == Visibility.Visible &&
            button.Content is "加入对话" or "清除解析缓存" or "删除助手副本").ToArray();
        Assert.Equal(3, actions.Length);
        foreach (var action in actions) AssertInside(action, page);
        var delete = actions.Single(button => Equals(button.Content, "删除助手副本"));
        Assert.False(delete.IsEnabled);
        Assert.Equal("文件读取未完成；请重试或从来源重新添加。", status.Text);
    });

    private sealed class LibraryPageState
    {
        public string FileLibraryDiskSummary => "D 盘可用 17 GiB · 启动保留 5 GiB · 工作保留 128 MiB";
        public string FileLibraryCacheSummary => "缓存上限 512 MiB · 当前还能缓存 490 MiB";
        public string FileLibraryUsageSummary => "原件 20 MiB · 预览 2 MiB · 解析文字（逻辑量）4 MiB\n数据库文件（实际占用）64 MiB · 会话引擎文件 4 MiB";
        public string FileLibraryCountText => "0 / 0 个文件";
        public string FileLibraryStatus => "文件读取未完成；请重试或从来源重新添加。";
        public string FileLibrarySearchText { get; set; } = string.Empty;
        public string FileLibraryQuotaMbText { get; set; } = "512";
        public object? SelectedFileLibraryItem { get; set; }
        public object[] FileLibraryItems => [];
        public bool CanChangeFileLibrary => false;
        public bool CanDeleteFileLibraryItem => false;
        public bool CanCancelFileLibraryRead => false;
        public bool FileLibraryStatusIsError => true;
    }

    private static void AssertInside(FrameworkElement element, FrameworkElement page)
    {
        var bounds = element.TransformToAncestor(page).TransformBounds(new Rect(element.RenderSize));
        Assert.True(bounds.Left >= -.1 && bounds.Top >= -.1 && bounds.Right <= page.ActualWidth + .1 &&
            bounds.Bottom <= page.ActualHeight + .1, "File-library status and controls must remain inside the available page.");
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, index))) yield return child;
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic file-library layout check timed out.");
        failure?.Throw();
    }
}
