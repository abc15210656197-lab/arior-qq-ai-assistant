using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class StorageManagementPageLayoutTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Theory]
    [InlineData(560)]
    [InlineData(900)]
    [InlineData(1240)]
    public void UsageAndCleanupUseAvailableWidthWithIndependentPhysicalAndLogicalSections(double width) => InSta(() =>
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var tab = document.Descendants(Ui + "TabItem").Single(element => (string?)element.Attribute("Header") == "存储管理");
        var markup = new XElement(tab.Element(Ui + "ScrollViewer")!);
        foreach (var element in markup.DescendantsAndSelf()) { element.Attribute("Loaded")?.Remove(); element.Attribute("Click")?.Remove(); }
        var styles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var wrapper = new XElement(Ui + "Border", new XAttribute("Background", "White"),
            new XElement(Ui + "Border.Resources", new XElement(Ui + "ResourceDictionary",
                styles.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)),
                document.Root!.Element(Ui + "Window.Resources")!.Elements(Ui + "Style").Select(element => new XElement(element)))), markup);
        wrapper.SetAttributeValue(XNamespace.Xmlns + "x", Xaml);
        var frame = (Border)XamlReader.Parse(wrapper.ToString()); var page = Assert.IsType<ScrollViewer>(frame.Child);
        var content = Assert.IsType<StackPanel>(page.Content);
        var hosts = content.Children.OfType<Grid>().ToArray(); Assert.Equal(2, hosts.Length);
        var panels = hosts.Select(MainWindow.InstallSettingsColumns).ToArray();
        TextElement.SetFontFamily(frame, new FontFamily("Microsoft YaHei UI, Segoe UI")); TextElement.SetFontSize(frame, 13);
        frame.DataContext = new PageState(); frame.Measure(new(width, 660)); frame.Arrange(new Rect(0, 0, width, 660)); frame.UpdateLayout();
        Assert.Equal(ScrollBarVisibility.Disabled, page.HorizontalScrollBarVisibility);
        foreach (var panel in panels)
        {
            Assert.Equal(2, panel.Children.Count); var second = Assert.IsAssignableFrom<FrameworkElement>(panel.Children[1]);
            Assert.Equal(width >= 900, second.TranslatePoint(new(), panel).X > 0);
        }
        var progress = Descendants(panels[0]).OfType<ProgressBar>().ToArray(); Assert.Equal(2, progress.Length);
        Assert.Equal([75d, 25d], progress.Select(item => item.Value));
        var physical = Assert.IsType<StackPanel>(panels[0].Children[0]); var logical = Assert.IsType<StackPanel>(panels[0].Children[1]);
        Assert.Equal(2, Descendants(physical).OfType<ProgressBar>().Count()); Assert.Empty(Descendants(logical).OfType<ProgressBar>());
        var actions = Descendants(content).OfType<Button>().Where(item => item.Content is "确认清理此计划…" or "允许补查已清理区段…").ToArray();
        Assert.Equal(2, actions.Length); Assert.All(actions, item => Assert.False(item.IsEnabled));
        foreach (var element in Descendants(content).OfType<FrameworkElement>().Where(item => item is Button or TextBox or TextBlock))
        {
            var rect = element.TransformToAncestor(content).TransformBounds(new Rect(element.RenderSize));
            Assert.True(rect.Left >= -.1 && rect.Right <= content.ActualWidth + .1, "Storage controls must remain within the scrollable content width.");
        }
        Assert.Contains(Descendants(content).OfType<TextBlock>(), item => item.Text.Contains("不会自动删除", StringComparison.Ordinal));
        Assert.Contains(Descendants(content).OfType<TextBlock>(), item => item.Text.Contains("数据库逻辑", StringComparison.Ordinal));
        CaptureWhenRequested(frame, $"storage-management-{width:0}.png");
    });

    [Fact]
    public void DeletionHasOnlyAnExplicitConfirmationHandlerAndNoDirectExecuteCommand()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var tab = document.Descendants(Ui + "TabItem").Single(element => (string?)element.Attribute("Header") == "存储管理");
        var delete = tab.Descendants(Ui + "Button").Single(element => (string?)element.Attribute("Content") == "确认清理此计划…");
        Assert.Equal("StorageCleanup_OnClick", (string?)delete.Attribute("Click")); Assert.Null(delete.Attribute("Command"));
        Assert.Equal("{Binding CanExecuteStorageCleanup}", (string?)delete.Attribute("IsEnabled"));
        var all = tab.Descendants(Ui + "CheckBox").Single(element => (string?)element.Attribute("Content") == "全部会话");
        Assert.Equal("{Binding StorageAllConversations, Mode=TwoWay}", (string?)all.Attribute("IsChecked"));
    }

    private sealed class PageState
    {
        public string StorageCapturedAt => "统计于 2026-10-28 12:00:00";
        public string StorageDiskSummary => "助手文件实际占用 4 MiB · D 盘可用 17 GiB";
        public string StorageDatabaseSummary => "数据库内部可复用页 2 MiB。逻辑数据量单独统计，不能与文件占用相加。";
        public string StorageSnapshotNotices => "部分缓存将在闲置后统计。";
        public StorageUsageRow[] StoragePhysicalRows => [new(new("database", "加密数据库", 3 * 1024 * 1024), 4 * 1024 * 1024), new(new("files", "附件原件与预览", 1024 * 1024, 3), 4 * 1024 * 1024)];
        public StorageUsageRow[] StorageLogicalRows => [new(new("messages", "消息正文", 1024 * 1024, 20), 0)];
        public string StorageCutoffLocalText { get; set; } = "2026-07-01 00:00";
        public bool StorageAllConversations { get; set; } = true;
        public bool CanChangeStorageFilters => true;
        public bool CanSelectStorageConversations => false;
        public string StorageConversationSelectionText => "全部会话";
        public StorageConversationOption[] StorageConversationOptions => [new(
            new StorageConversation("20001", "2026 级合成通知群", 20, null, DateTimeOffset.Parse("2026-10-28T00:00:00Z"), null),
            TimeZoneInfo.Utc, false, () => { })];
        public bool StorageCleanParsedCache { get; set; } = true;
        public bool StorageCleanManagedFiles { get; set; }
        public bool StorageCleanMessages { get; set; }
        public bool StorageCleanQuestionHistory { get; set; }
        public bool StorageCleanHarnessCache { get; set; }
        public bool StorageCleanLogs { get; set; }
        public string StorageFilterValidationText => "正在补查消息；可查看和预览，补查结束或暂停后才能确认清理。";
        public string StorageCleanupPreviewText => "截止 2026-07-01 00:00 之前（不含）\n全部会话 · 解析缓存\n消息 0 条 · 历史回答 0 条 · 文件 3 个\n受保护消息 10 条保留\n预计移除文件 0 B；数据库逻辑量 1 MiB\n数据库删除后通常产生可复用页，不表示文件立即缩小。";
        public string StorageStatus => "存储操作未完成，请刷新查看实际状态后重试。";
        public bool StorageStatusIsError => true;
        public bool CanCancelStorageManagementRead => false;
        public bool CanExecuteStorageCleanup => false;
        public bool CanRestoreStorageRanges => false;
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    { yield return root; for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++) foreach (var child in Descendants(VisualTreeHelper.GetChild(root, index))) yield return child; }
    private static void CaptureWhenRequested(FrameworkElement frame, string name)
    {
        if (Environment.GetEnvironmentVariable("QQAI_LAYOUT_CAPTURE_DIR") is not { Length: > 0 } folder) return;
        if (!Path.GetFullPath(folder).StartsWith(@"D:\QQ-AI-Assistant\Temp\", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
        Directory.CreateDirectory(folder); var bitmap = new RenderTargetBitmap((int)frame.ActualWidth, (int)frame.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(frame); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name)); encoder.Save(file);
    }
    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null; var thread = new Thread(() => { try { action(); } catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); } }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Synthetic storage layout timed out."); failure?.Throw();
    }
}
