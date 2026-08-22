using System.Windows;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            // This is deliberately the first application-controlled file-system
            // operation. The fixture-only prototype verifies the fixed D-drive
            // boundary without creating, moving, or deleting a probe file.
            _ = WindowsStorageProbe.ValidateReadOnlyManagedPath(
                AppContext.BaseDirectory);
            var session = await SanitizedDemoSession.LoadAsync();
            var groups = session.Groups.Select(group =>
                new GroupOptionViewModel(group.GroupId, group.DisplayName));
            var timeRange = new TimeRangeViewModel(
                session.AvailableStartUtcInclusive,
                session.AvailableEndUtcExclusive);
            var viewModel = new MainWindowViewModel(
                session.QueryService,
                groups,
                timeRange);

            var window = new MainWindow
            {
                DataContext = viewModel
            };
            MainWindow = window;
            window.Show();
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                "脱敏交互样机无法安全启动。\n\n" +
                exception.Message +
                "\n\n没有连接 QQ、NapCat 或读取真实聊天。",
                "QQ AI 学业助手",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(exitCode: 1);
        }
    }
}
