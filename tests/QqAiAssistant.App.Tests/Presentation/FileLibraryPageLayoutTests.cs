using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;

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
        // 文件库 is a sub-page of 存储管理.
        var markup = new XElement(document.Descendants(Ui + "Grid").Single(element => (string?)element.Attribute(Xaml + "Name") == "FileLibraryPage"));
        markup.Attribute("Visibility")!.Remove(); // Sub-page switching; resolved by the storage page, not by this page.
        markup.SetAttributeValue(XNamespace.Xmlns + "x", Xaml);
        WpfFixtureMarkup.LinkApplicationControls(markup);
        foreach (var button in markup.Descendants(Ui + "Button")) button.Attribute("Click")?.Remove();
        var galleryMarkup = Assert.Single(markup.Descendants(Ui + "ListBox"));
        galleryMarkup.Attribute("SizeChanged")!.Remove();
        Assert.Equal("True", (string?)galleryMarkup.Attribute("VirtualizingPanel.IsVirtualizing"));
        var thumbnail = Assert.Single(markup.Descendants(Ui + "Image"));
        foreach (var name in new[] { "Loaded", "Unloaded", "IsVisibleChanged", "DataContextChanged" })
        {
            Assert.NotNull(thumbnail.Attribute(name));
            thumbnail.Attribute(name)!.Remove(); // The loose fixture has no MainWindow instance.
        }
        var application = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var resources = markup.Element(Ui + "Grid.Resources")!;
        var localStyles = resources.Elements().Select(element => new XElement(element)).ToArray();
        resources.ReplaceNodes(new XElement(Ui + "ResourceDictionary",
            application.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)),
            document.Root!.Element(Ui + "Window.Resources")!.Elements(Ui + "Style").Select(style => new XElement(style)), localStyles));
        var page = (Grid)XamlReader.Parse(markup.ToString());
        TextElement.SetFontFamily(page, new FontFamily("Microsoft YaHei UI, Segoe UI"));
        TextElement.SetFontSize(page, 13);
        page.DataContext = new LibraryPageState();
        page.Measure(new Size(width, 550));
        page.Arrange(new Rect(0, 0, width, 550));
        page.UpdateLayout();
        var status = Assert.IsType<TextBlock>(page.FindName("FileLibraryStatusLabel"));
        Assert.True(status.ActualHeight > 0);
        AssertInside(status, page);
        var actions = Descendants(page).OfType<Button>().Where(button => button.Visibility == Visibility.Visible &&
            button.Content is "加入对话" or "清除解析缓存" or "删除助手副本").ToArray();
        Assert.Equal(3, actions.Length);
        foreach (var action in actions) AssertInside(action, page);
        var delete = actions.Single(button => Equals(button.Content, "删除助手副本"));
        Assert.False(delete.IsEnabled);
        Assert.Equal("文件读取未完成；请重试或从来源重新添加。", status.Text);
        var previews = Descendants(page).OfType<Image>().ToArray();
        Assert.Equal(2, previews.Length);
        var preview = previews[0];
        Assert.Equal(preview.TranslatePoint(new Point(), page).Y, previews[1].TranslatePoint(new Point(), page).Y, 1);
        Assert.True(preview.TranslatePoint(new Point(), page).X < previews[1].TranslatePoint(new Point(), page).X);
        var fileName = Descendants(page).OfType<TextBlock>().Single(text => text.Text == "合成课件.pdf");
        Assert.Contains(Descendants(page).OfType<TextBlock>(), text => text.Text == "合成群聊");
        Assert.DoesNotContain(Descendants(page).OfType<TextBlock>(), text => text.Text.Contains("无缓存", StringComparison.Ordinal));
        var previewFrame = Assert.IsType<Border>(VisualTreeHelper.GetParent(VisualTreeHelper.GetParent(preview)));
        AssertInside(previewFrame, page);
        Assert.Equal(64, previewFrame.ActualWidth);
        Assert.Equal(56, previewFrame.ActualHeight);
        Assert.True(previewFrame.TranslatePoint(new Point(previewFrame.ActualWidth, 0), page).X <
            fileName.TranslatePoint(new Point(), page).X);
        var typeBadge = Descendants(page).OfType<TextBlock>().Single(text => text.Text == "PDF");
        Assert.Equal(Visibility.Visible, typeBadge.Visibility);
        preview.Source = BitmapSource.Create(40, 48, 96, 96, PixelFormats.Bgra32, null, new byte[40 * 48 * 4], 40 * 4);
        page.UpdateLayout();
        AssertInside(preview, page);
        Assert.True(preview.ActualWidth > 20 && preview.ActualHeight > 20);
        Assert.Equal(Visibility.Collapsed, typeBadge.Visibility);
        Assert.Single(Descendants(page).OfType<Expander>()).IsExpanded = true;
        page.UpdateLayout();
        var caption = Assert.Single(Descendants(page).OfType<TextBlock>(), text => text.Text.Contains("实际占用", StringComparison.Ordinal));
        Assert.True(caption.ActualHeight > 0);
        AssertInside(caption, page);

        var loading = Assert.IsType<Border>(page.FindName("FileLibraryLoading"));
        Assert.Equal(Visibility.Collapsed, loading.Visibility);
        page.DataContext = new LibraryPageState { IsFileLibraryBusy = true };
        page.UpdateLayout();
        Assert.Equal(Visibility.Visible, loading.Visibility);
        var center = loading.TranslatePoint(new Point(loading.ActualWidth / 2, loading.ActualHeight / 2), page);
        Assert.Equal(page.ActualWidth / 2, center.X, 1);
        Assert.Equal(page.ActualHeight / 2, center.Y, 1);
        var label = Assert.IsType<TextBlock>(page.FindName("FileLibraryLoadingLabel"));
        var loadingLogo = Assert.Single(Descendants(loading).OfType<BrandLoadingView>());
        Assert.Equal("正在读取文件库…", label.Text);
        Assert.True(label.TranslatePoint(new Point(), loading).Y < loadingLogo.TranslatePoint(new Point(), loading).Y);
        Assert.Equal(Visibility.Hidden, status.Visibility);
    });

    private sealed class LibraryPageState
    {
        public string FileLibraryDiskSummary => "D 盘可用 17 GiB · 启动保留 5 GiB · 工作保留 128 MiB";
        public string FileLibraryCacheSummary => "缓存上限 512 MiB · 当前还能缓存 490 MiB";
        public string FileLibraryUsageSummary => "原件 20 MiB · 预览 2 MiB · 解析文字（逻辑量）4 MiB\n数据库文件（实际占用）64 MiB · 会话引擎文件 4 MiB";
        public string FileLibraryCountText => "2 / 2 个文件";
        public string FileLibraryStatus => IsFileLibraryBusy ? "正在读取文件库…" : "文件读取未完成；请重试或从来源重新添加。";
        public string FileLibrarySearchText { get; set; } = string.Empty;
        public string FileLibraryQuotaMbText { get; set; } = "512";
        public object? SelectedFileLibraryItem { get; set; }
        public bool FileLibraryGroupByDate { get; set; } = true;
        public bool FileLibraryGroupByConversation { get; set; }
        public object[] FileLibraryGalleryRows => [new { IsHeading = true, Heading = "2026-11-14", GroupCount = 2, Columns = 2,
            Cards = Array.Empty<object>() }, new { IsHeading = false, Heading = "", GroupCount = 0, Columns = 2, Cards = new object[]
            {
                new { DisplayName = "合成课件.pdf", ThumbnailFormat = "PDF", SourceConversation = "合成群聊", CardMetadata = "PDF · 2 MiB" },
                new { DisplayName = "另一份课件.jpg", ThumbnailFormat = "JPG", SourceConversation = "另一个群", CardMetadata = "JPG · 1 MiB" }
            } }];
        public bool CanChangeFileLibrary => false;
        public bool CanDeleteFileLibraryItem => false;
        public bool CanCancelFileLibraryRead => false;
        public bool IsFileLibraryBusy { get; init; }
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
