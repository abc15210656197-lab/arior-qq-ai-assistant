using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Platform.Windows.Storage;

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
    public void StorageNamesAndSizesRemainReadableWithWhiteNavigationForeground(double width) => InSta(() =>
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var markup = new XElement(document.Descendants(Ui + "ScrollViewer").Single(element => (string?)element.Attribute(Xaml + "Name") == "StorageManagementPage"));
        WpfFixtureMarkup.LinkApplicationControls(markup);
        foreach (var element in markup.DescendantsAndSelf()) { element.Attribute("Loaded")?.Remove(); element.Attribute("Click")?.Remove(); }
        var styles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var wrapper = new XElement(Ui + "Border", new XAttribute("Background", "White"),
            new XElement(Ui + "Border.Resources", new XElement(Ui + "ResourceDictionary",
                styles.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)),
                document.Root!.Element(Ui + "Window.Resources")!.Elements(Ui + "Style").Select(element => new XElement(element)))), markup);
        wrapper.SetAttributeValue(XNamespace.Xmlns + "x", Xaml);
        var frame = (Border)XamlReader.Parse(wrapper.ToString()); var page = Assert.IsType<ScrollViewer>(frame.Child);
        var content = Assert.IsType<StackPanel>(page.Content);
        // Each expander sits on its own gray card.
        var expanders = content.Children.OfType<Border>().Select(item => item.Child).OfType<Expander>().ToArray();
        Assert.Equal(2, expanders.Length);
        Assert.All(expanders, item => Assert.False(item.IsExpanded));
        var backupCard = Assert.Single(Descendants(content).OfType<Border>(), item => item.Name == "StorageBackupCard");
        Assert.Equal(CardGray, Assert.IsType<SolidColorBrush>(backupCard.Background).Color);
        var backupButtons = Descendants(backupCard).OfType<Button>().Select(item => item.Content as string ?? string.Empty).ToArray();
        Assert.Equal(["导出密钥恢复文件…", "校验密钥恢复文件…", "导出归档（明文）…"], backupButtons);
        var cleanup = Assert.IsType<StackPanel>(expanders[1].Content);
        var panel = MainWindow.InstallSettingsColumns(Assert.Single(cleanup.Children.OfType<Grid>()));
        TextElement.SetFontFamily(frame, new FontFamily("Microsoft YaHei UI, Segoe UI")); TextElement.SetFontSize(frame, 13);
        TextElement.SetForeground(frame, Brushes.White);
        frame.DataContext = new PageState(); frame.Measure(new(width, 660)); frame.Arrange(new Rect(0, 0, width, 660)); frame.UpdateLayout();
        Assert.Equal(ScrollBarVisibility.Disabled, page.HorizontalScrollBarVisibility);
        var bar = MainWindow.InstallStorageUsageBar(Descendants(content).OfType<Border>()
            .Single(item => item.Name == "StorageUsageBarHost"));
        frame.UpdateLayout();
        Assert.Equal([75d, 25d], bar.Rows!.Select(item => item.SharePercent));
        foreach (var value in new[] { "加密数据库", "3 MiB", "附件原件与预览", "1 MiB", "4 MiB" })
        {
            var label = Assert.Single(Descendants(content).OfType<TextBlock>(), item => item.Text == value);
            Assert.NotEqual(Colors.White, Assert.IsType<SolidColorBrush>(label.Foreground).Color);
            Assert.True(label.ActualWidth > 0);
        }
        CaptureWhenRequested(frame, $"storage-management-{width:0}.png");
        foreach (var expander in expanders) expander.IsExpanded = true;
        frame.UpdateLayout();
        Assert.Equal(2, panel.Children.Count);
        var second = Assert.IsAssignableFrom<FrameworkElement>(panel.Children[1]);
        // Settings sections are stacked in one column at every width.
        Assert.Equal(0, second.TranslatePoint(new(), panel).X);
        var actions = Descendants(content).OfType<Button>().Where(item => item.Content is "确认清理此计划…" or "允许补查已清理区段…").ToArray();
        Assert.Equal(2, actions.Length); Assert.All(actions, item => Assert.False(item.IsEnabled));
        foreach (var element in Descendants(content).OfType<FrameworkElement>().Where(item => item is Button or TextBox or TextBlock))
        {
            var rect = element.TransformToAncestor(content).TransformBounds(new Rect(element.RenderSize));
            Assert.True(rect.Left >= -.1 && rect.Right <= content.ActualWidth + .1, "Storage controls must remain within the scrollable content width.");
        }
        Assert.Contains(Descendants(content).OfType<TextBlock>(), item => item.Text == "消息正文");

        // White page, light gray cards.
        Assert.Equal(Colors.White, Assert.IsType<SolidColorBrush>(page.Background).Color);
        var quick = Descendants(content).OfType<UniformGrid>().Single(item => item.Name == "StorageQuickCleanup");
        var cards = quick.Children.OfType<Border>().Concat(expanders.Select(item => (Border)item.Parent!)).ToArray();
        Assert.Equal(4, cards.Length);
        Assert.All(cards, card => Assert.Equal(CardGray, Assert.IsType<SolidColorBrush>(card.Background).Color));

        // Old versions: kept ones show their role and have no tick box; nothing is ticked at first.
        var releases = Descendants(content).OfType<ItemsControl>().Single(item => AutomationProperties.GetName(item) == "已安装的程序版本");
        var releaseBoxes = Descendants(releases).OfType<CheckBox>().ToArray();
        Assert.Equal(2, releaseBoxes.Length);
        Assert.Equal(Visibility.Hidden, releaseBoxes[0].Visibility); Assert.False(releaseBoxes[0].IsEnabled);
        Assert.Equal(Visibility.Visible, releaseBoxes[1].Visibility); Assert.True(releaseBoxes[1].IsEnabled);
        Assert.All(releaseBoxes, item => Assert.False(item.IsChecked));
        Assert.Contains(Descendants(releases).OfType<TextBlock>(), item => item.Text == "正在运行");

        // 缓存文件: one row per kind with its own size (a placeholder while unknown); the three regenerable caches are ticked,
        // the local copies are not and carry a warning; one button shows the ticked total. No separate 计算大小 step.
        var cacheCard = Descendants(content).OfType<Border>().Single(item => item.Name == "StorageCacheCard");
        var kinds = Descendants(cacheCard).OfType<ItemsControl>().Single(item => AutomationProperties.GetName(item) == "可清理的缓存");
        Assert.Equal([true, true, true, false], Descendants(kinds).OfType<CheckBox>().Select(item => item.IsChecked == true));
        foreach (var size in new[] { "2 MiB", "6 MiB", "计算中…", "12 MiB" })
            Assert.True(Assert.Single(Descendants(kinds).OfType<TextBlock>(), item => item.Text == size).ActualWidth > 0);
        var warning = Assert.Single(Descendants(kinds).OfType<TextBlock>(), item => item.Text == "QQ 上已过期的原件可能无法再次下载。");
        Assert.Equal(Visibility.Visible, warning.Visibility);
        var cacheButton = Descendants(cacheCard).OfType<Button>().Single(item => item.Name == "StorageCacheCleanupButton");
        Assert.Equal("清理所选 · 8 MiB", cacheButton.Content); Assert.True(cacheButton.IsEnabled);
        Assert.DoesNotContain(Descendants(content).OfType<Button>(), item => item.Content is "计算大小");
        // Compact: no empty band between the rows and the button.
        var hint = Descendants(cacheCard).OfType<TextBlock>().Single(item => item.Text == "清理前会列出确切内容；消息、问答历史和设置不受影响。");
        Assert.InRange(hint.TranslatePoint(new(), cacheCard).Y - kinds.TranslatePoint(new(0, kinds.ActualHeight), cacheCard).Y, 0, 24);
        // The status line sits in reserved space of a fixed height, whatever it shows.
        Assert.Equal(32d, Descendants(content).OfType<Grid>().Single(item => item.Name == "StorageStatusRow").ActualHeight);

        // Each conversation row offers both actions.
        var usage = Descendants(content).OfType<ItemsControl>().Single(item => AutomationProperties.GetName(item) == "各会话占用");
        var rowActions = Descendants(usage).OfType<Button>().ToArray();
        Assert.Equal(["删除缓存文件", "全部删除"], rowActions.Select(item => item.Content as string));
        Assert.All(rowActions, item => Assert.True(item.IsEnabled));

        // With "全部会话" on, the list still scrolls; only its tick boxes are disabled.
        var choices = Descendants(content).OfType<ItemsControl>().Single(item => AutomationProperties.GetName(item) == "独立选择清理会话");
        DependencyObject current = choices;
        while (current is not ScrollViewer) current = VisualTreeHelper.GetParent(current)!;
        Assert.True(((ScrollViewer)current).IsEnabled);
        Assert.True(choices.IsEnabled);
        Assert.False(Assert.Single(Descendants(choices).OfType<CheckBox>()).IsEnabled);
    });

    private static readonly Color CardGray = Color.FromRgb(0xF5, 0xF4, 0xF7);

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
        // Old versions, both per-conversation actions, restoring backfill and the file library deletion also open the
        // confirmation from code-behind only; none of them binds a command that could run directly.
        foreach (var (content, handler) in new[] { ("删除所选…", "CleanOldReleases_OnClick"),
                     ("删除缓存文件", "ConversationCacheCleanup_OnClick"), ("全部删除", "ConversationFullCleanup_OnClick"),
                     ("允许补查已清理区段…", "RestoreStorageRanges_OnClick"), ("删除助手副本", "DeleteFileLibraryCopy_OnClick") })
        {
            var button = tab.Descendants(Ui + "Button").Single(element => (string?)element.Attribute("Content") == content);
            Assert.Equal(handler, (string?)button.Attribute("Click")); Assert.Null(button.Attribute("Command"));
        }
        // The cache card has one button, which opens the confirmation; there is no separate 计算大小 step.
        var cache = tab.Descendants(Ui + "Button").Single(element => (string?)element.Attribute(Xaml + "Name") == "StorageCacheCleanupButton");
        Assert.Equal("CleanCache_OnClick", (string?)cache.Attribute("Click")); Assert.Null(cache.Attribute("Command"));
        Assert.Equal("{Binding CanStartCacheCleanup}", (string?)cache.Attribute("IsEnabled"));
        Assert.DoesNotContain(tab.Descendants(Ui + "Button"), element => (string?)element.Attribute("Content") == "计算大小");
        // Every confirmation is shown in the app, over all storage sub-pages.
        XNamespace presentation = "clr-namespace:QqAiAssistant.App.Presentation";
        var overlay = Assert.Single(tab.Descendants(presentation + "StorageConfirmationOverlay"));
        Assert.Equal("{Binding StorageConfirmation}", (string?)overlay.Attribute("Confirmation"));
        Assert.Equal("2", (string?)overlay.Attribute("Grid.RowSpan"));
        // The conversation list is never disabled as a whole, so the wheel keeps scrolling it.
        var choices = tab.Descendants(Ui + "ItemsControl").Single(element => (string?)element.Attribute("AutomationProperties.Name") == "独立选择清理会话");
        Assert.All(choices.Ancestors().TakeWhile(element => element.Name != Ui + "Expander"), element => Assert.Null(element.Attribute("IsEnabled")));
    }

    [Theory]
    [InlineData("MainWindow.StorageManagement.source.txt")]
    [InlineData("LowSpaceCleanupWindow.source.txt")]
    public void StorageActionsConfirmInTheAppInsteadOfASystemDialog(string file)
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file));
        Assert.DoesNotContain("MessageBox", source, StringComparison.Ordinal);
        Assert.Contains("StorageConfirmation", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(560, true)]
    [InlineData(560, false)]
    [InlineData(1240, true)]
    [InlineData(1240, false)]
    public void TheConfirmationCardFitsOverThePageWithoutMovingIt(double width, bool computing) => InSta(() =>
    {
        var styles = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.styles.xaml"));
        var wrapper = new XElement(Ui + "Border", new XAttribute("Background", "White"),
            new XElement(Ui + "Border.Resources", new XElement(Ui + "ResourceDictionary",
                styles.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)))));
        wrapper.SetAttributeValue(XNamespace.Xmlns + "x", Xaml);
        var frame = (Border)XamlReader.Parse(wrapper.ToString());
        var beneath = new StackPanel();
        for (var index = 0; index < 12; index++) beneath.Children.Add(new TextBlock { Text = $"会话 {index}", Margin = new Thickness(0, 0, 0, 24) });
        var overlay = new StorageConfirmationOverlay();
        var host = new Grid(); host.Children.Add(beneath); host.Children.Add(overlay);
        frame.Child = host;
        TextElement.SetFontFamily(frame, new FontFamily("Microsoft YaHei UI, Segoe UI")); TextElement.SetFontSize(frame, 13);
        frame.Measure(new(width, 660)); frame.Arrange(new Rect(0, 0, width, 660)); frame.UpdateLayout();
        var origin = beneath.TranslatePoint(new(), frame); var size = beneath.RenderSize;
        Assert.Equal(Visibility.Collapsed, overlay.Visibility);

        var confirmation = new StorageConfirmation("全部删除", "全部删除", true, "正在计算“2026 级合成通知群”可删除的内容…", _ => { }, _ => { });
        if (!computing)
            confirmation.SetReady(string.Join("\n", Enumerable.Repeat("全部删除“2026 级合成通知群”在本机的记录：消息 1,024 条 · 文件 12 个；只删除本机记录，QQ 中的消息不受影响。", 8)),
                () => null, () => Task.CompletedTask);
        overlay.Confirmation = confirmation;
        frame.UpdateLayout();

        Assert.Equal(Visibility.Visible, overlay.Visibility);
        // The page beneath keeps its place and size.
        Assert.Equal(origin, beneath.TranslatePoint(new(), frame)); Assert.Equal(size, beneath.RenderSize);
        var card = overlay.Card;
        var bounds = card.TransformToAncestor(frame).TransformBounds(new Rect(card.RenderSize));
        Assert.True(bounds.Left >= -.1 && bounds.Right <= width + .1 && bounds.Top >= -.1 && bounds.Bottom <= 660.1, "The card must fit over the page.");
        Assert.True(card.ActualWidth <= 460.1);
        Assert.Equal(Colors.White, Assert.IsType<SolidColorBrush>(card.Background).Color);
        // 取消 is always available while computing or ready; the destructive confirm is red, waits for the plan, and ignores Enter.
        Assert.True(overlay.CancelButton.IsEnabled); Assert.Equal("取消", overlay.CancelButton.Content);
        Assert.Equal(computing, !overlay.ConfirmButton.IsEnabled);
        Assert.Equal(Color.FromRgb(0xB1, 0x3C, 0x42), Assert.IsType<SolidColorBrush>(overlay.ConfirmButton.Background).Color);
        Assert.False(KeyboardNavigation.GetAcceptsReturn(overlay.ConfirmButton));
        // While computing the card shows its progress line; once ready, what will be deleted.
        var progress = Assert.Single(Descendants(card).OfType<TextBlock>(), item => item.Text.StartsWith("正在计算", StringComparison.Ordinal));
        Assert.Equal(computing ? Visibility.Visible : Visibility.Collapsed, Assert.IsAssignableFrom<FrameworkElement>(progress.Parent).Visibility);
        if (!computing)
            Assert.True(Assert.Single(Descendants(card).OfType<TextBlock>(), item => item.Text.StartsWith("全部删除“", StringComparison.Ordinal)).ActualWidth > 0);
        foreach (var element in Descendants(card).OfType<FrameworkElement>().Where(item => item is Button or TextBlock))
        {
            var rect = element.TransformToAncestor(frame).TransformBounds(new Rect(element.RenderSize));
            Assert.True(rect.Left >= -.1 && rect.Right <= width + .1, "Confirmation content must stay within the page width.");
        }
        CaptureWhenRequested(frame, $"storage-confirmation-{width:0}-{(computing ? "computing" : "ready")}.png");

        overlay.Confirmation = null; frame.UpdateLayout();
        Assert.Equal(Visibility.Collapsed, overlay.Visibility);
        Assert.Equal(origin, beneath.TranslatePoint(new(), frame));
    });

    private sealed class PageState
    {
        public string StorageCapturedAt => "统计于 2026-10-28 12:00:00";
        public string StorageDiskSummary => "助手文件实际占用 4 MiB · D 盘可用 17 GiB";
        public bool HasStorageSnapshot => true;
        public string StorageUsedCaption => "Arior 文件占用";
        public string StorageUsedSize => "4 MiB";
        public string StorageDriveFree => "D 盘可用 17 GiB";
        public string StorageDatabaseSummary => "数据库内部可复用页 2 MiB。逻辑数据量单独统计，不能与文件占用相加。";
        public string StorageSnapshotNotices => "部分缓存将在闲置后统计。";
        public StorageUsageRow[] StoragePhysicalRows => [new(new("database", "加密数据库", 3 * 1024 * 1024), 4 * 1024 * 1024), new(new("files", "附件原件与预览", 1024 * 1024, 3), 4 * 1024 * 1024)];
        public StorageUsageRow[] StorageLogicalRows => [new(new("messages", "消息正文", 1024 * 1024, 20), 0)];
        public string StorageCutoffLocalText { get; set; } = "2026-07-01 00:00";
        public bool StorageAllConversations { get; set; } = true;
        public bool CanChangeStorageFilters => true;
        public bool CanSelectStorageConversations => false;
        public bool HasStorageConversations => true;
        public bool CanStartConversationCleanup => true;
        public bool HasStorageReleaseOptions => true;
        public string StorageReleaseSummary => "已安装 2 个版本，其中 1 个旧版本共 220 MiB 可删除。";
        public string StorageReleaseSelectionText => "勾选要删除的旧版本。正在运行的、最新的和上一版不能删除。";
        public bool CanCleanOldReleases => false;
        public StorageReleaseOption[] StorageReleaseOptions { get; } =
        [
            new(new("release-b", DateTimeOffset.Parse("2026-11-18T00:00:00Z"), 240L * 1024 * 1024, true, AppReleaseRole.Running), TimeZoneInfo.Utc, false, () => { }),
            new(new("release-a", DateTimeOffset.Parse("2026-11-10T00:00:00Z"), 220L * 1024 * 1024, true, AppReleaseRole.Removable), TimeZoneInfo.Utc, false, () => { })
        ];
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
        public bool IsStorageManagementBusy => false;
        public bool CanExecuteStorageCleanup => false;
        public bool CanRestoreStorageRanges => false;
        public bool CanReadStorageManagement => true;
        public StorageCacheOption[] StorageCacheOptions { get; } = CacheOptions();
        public string CacheCleanupButtonText => "清理所选 · 8 MiB";
        public bool CanStartCacheCleanup => true;
        public string CacheCleanupHint => "清理前会列出确切内容；消息、问答历史和设置不受影响。";
        public bool CanRunArchiveBackup => true;
        public string ArchiveBackupStatus => "归档密钥绑定当前 Windows 账户；重装系统或换机前建议导出恢复文件，也可随时离线导出明文归档。";
        public bool ArchiveBackupStatusIsError => false;

        private static StorageCacheOption[] CacheOptions()
        {
            const long MiB = 1024 * 1024;
            StorageCacheOption[] options =
            [
                new("临时文件", "引擎临时目录和打开附件时的副本；正在使用的会跳过。", "", true, () => { }),
                new("文件解析缓存", "从文件中解析出的文字（存于数据库），可重新解析。", "", true, () => { }),
                new("引擎续接缓存", "旧任务的断点；清除后旧任务可能无法从原处继续。", "", true, () => { }),
                new("QQ 图片和文件的本机副本", "需要时再从 QQ 获取；同时清除这些文件的解析缓存。", "QQ 上已过期的原件可能无法再次下载。", false, () => { })
            ];
            options[0].SetSize(2 * MiB, false); options[1].SetSize(6 * MiB, false); options[2].SetSize(null, true); options[3].SetSize(12 * MiB, false);
            return options;
        }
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
