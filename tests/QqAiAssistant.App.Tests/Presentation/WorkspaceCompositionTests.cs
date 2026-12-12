using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void Compiled_workspace_owns_its_pages_and_keeps_their_local_name_scopes() => host.Run(() =>
    {
        var window = new MainWindow();
        try
        {
            var inbox = Assert.IsType<InboxView>(window.FindName("InboxPanel"));
            Assert.Same(inbox.InboxMessagesList, inbox.FindName("InboxMessagesList"));
            Assert.Equal(2, Grid.GetRowSpan(inbox));
            var tabs = Assert.IsType<TabControl>(window.FindName("SettingsTabs"));
            object Page(string title) => tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, title)).Content;
            var coverage = Assert.IsType<CoverageBoardView>(Page("时间与补查"));
            Assert.Same(coverage.CoverageBoardScroll, coverage.FindName("CoverageBoardScroll"));
            var models = Assert.IsType<ModelSettingsView>(Page("模型与授权"));
            Assert.IsType<SettingsColumnsPanel>(models.Content);
            Assert.Same(models.ChatRoleModelsPanel, models.FindName("ChatRoleModelsPanel"));
            Assert.Same(window.FindName("ModelUsagePage"), Assert.IsType<ModelUsageView>(Page("模型用量")));
            var storage = Assert.IsType<StorageView>(Page("存储管理"));
            Assert.Same(storage, window.FindName("StoragePageHost"));
            Assert.Same(storage.StorageConfirmationLayer, storage.FindName("StorageConfirmationLayer"));
            foreach (var page in new FrameworkElement[] { storage, models, coverage })
                Assert.IsType<Style>(page.FindResource("SettingsHeading"));
        }
        finally { window.Close(); }
    });
}
