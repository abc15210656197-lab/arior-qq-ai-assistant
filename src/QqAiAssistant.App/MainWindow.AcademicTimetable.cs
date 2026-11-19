using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private void OpenNjuTimetableImport(AcademicWorkflowController controller)
    {
        var window = new Window
        {
            Owner = this, Title = "导入南大课表", Width = 660, Height = 520,
            MinWidth = 420, MinHeight = 380, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        var body = new DockPanel { Margin = new Thickness(22), LastChildFill = true };
        window.Content = body;
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);
        header.Children.Add(new TextBlock
        {
            Text = "在 Chrome 打开南大「我的课表」，切到学期课表，复制完整页面后粘贴。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        });
        var weekRow = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(weekRow);
        weekRow.Children.Add(new TextBlock { Text = "教学第 1 周周一", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        var weekOne = new DatePicker { SelectedDate = NjuTimetableImport.KnownFirstMonday.ToDateTime(TimeOnly.MinValue), Width = 156 };
        weekRow.Children.Add(weekOne);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        body.Children.Add(footer);
        var commit = new Button { Content = "预览课表", MinWidth = 98, Padding = new Thickness(9, 5, 9, 5) };
        DockPanel.SetDock(commit, Dock.Right);
        footer.Children.Add(commit);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        footer.Children.Add(status);
        var content = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        System.Windows.Automation.AutomationProperties.SetName(content, "从教务网页复制的学期课表");
        body.Children.Add(content);

        NjuTimetableImport? preview = null;
        void ResetPreview()
        {
            preview = null;
            status.Text = string.Empty;
            commit.Content = "预览课表";
        }
        content.TextChanged += (_, _) => ResetPreview();
        weekOne.SelectedDateChanged += (_, _) => ResetPreview();
        commit.Click += async (_, _) =>
        {
            try
            {
                if (preview is null)
                {
                    if (weekOne.SelectedDate is not { } monday) throw new FormatException("请选择教学第 1 周的周一。");
                    preview = NjuTimetableImport.Parse(content.Text, DateOnly.FromDateTime(monday));
                    var dates = preview.Occurrences;
                    status.Text = $"{preview.TermName} · {dates.Length:N0} 次上课 · {dates[0].Date:M/d} 至 {dates[^1].Date:M/d}。确认后更新该学期课表。";
                    commit.Content = "确认导入";
                    return;
                }

                commit.IsEnabled = content.IsEnabled = weekOne.IsEnabled = false;
                await controller.ImportTimetableAsync(preview.TermId, preview.TermName, NjuTimetableImport.SourceUrl,
                    preview.Occurrences, DateTimeOffset.UtcNow);
                window.Close();
            }
            catch (FormatException error) { status.Text = error.Message; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                status.Text = "课表未能保存，请确认 QQ 归档已连接后重试。";
            }
            finally { commit.IsEnabled = content.IsEnabled = weekOne.IsEnabled = true; }
        };
        OwnedWindowMotion.Attach(window);
        window.ShowDialog();
    }
}
