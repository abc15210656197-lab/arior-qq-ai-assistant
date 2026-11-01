using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App;

/// <summary>Human-only credential entry. No clipboard reading, browser scraping or credential telemetry.</summary>
public sealed class QwenKeyWindow : Window
{
    public QwenKeyWindow(QwenProtectedCredentialStore store)
    {
        Title = "千问专用 Key · 仅在本机加密保存";
        Width = 540; Height = 430; MaxHeight = SystemParameters.WorkArea.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "配置阿里云 Qwen3.8-Max", FontSize = 20, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = "请你本人从阿里云复制“QQ学业助手”的专用 Key，粘贴在下面。不要发到聊天中。\nKey 只以当前 Windows 用户可解密的形式保存在 D 盘；不写入源码或日志。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 12) });
        var input = new PasswordBox { MinHeight = 34, MaxLength = 512 };
        System.Windows.Automation.AutomationProperties.SetName(input, "千问 API Key 密码输入框，由用户本人填写");
        panel.Children.Add(input);
        panel.Children.Add(new TextBlock { Text = "请保持阿里云控制台“免费额度用完即停”开启。助手不充值、不自动切换服务，也不能替代云端计费开关。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 8) });
        var allow = new CheckBox { Content = new TextBlock { Text = "允许按我选定的会话和时间，将已归档文本发送给阿里云千问。", TextWrapping = TextWrapping.Wrap, MaxWidth = 445 }, IsChecked = false };
        panel.Children.Add(allow);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 4) };
        panel.Children.Add(status);
        var save = new Button { Content = "加密保存并使用", HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(14, 7, 14, 7) };
        save.Click += (_, _) =>
        {
            if (allow.IsChecked != true) { status.Text = "请先确认接收方和范围；取消不会改变已有 Key。"; return; }
            try
            {
                store.SaveApiKey(input.Password);
                input.Clear();
                DialogResult = true;
            }
            catch (Exception) { input.Clear(); status.Text = "未能安全保存，请检查 Key 格式及 D 盘。凭据不会显示在错误中。"; }
        };
        panel.Children.Add(save);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Closed += (_, _) => input.Clear();
    }
}
