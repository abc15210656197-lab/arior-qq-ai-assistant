using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App;

/// <summary>
/// The API Key connection: an OpenAI-compatible address, the user's own key and whether its models see images.
/// Human-only credential entry: no clipboard reading, browser scraping or credential telemetry.
/// </summary>
public sealed class ApiKeyWindow : Window
{
    public ApiKeyWindow(QwenProtectedCredentialStore keyStore, bool keyConfigured)
    {
        ArgumentNullException.ThrowIfNull(keyStore);
        SetResourceReference(FontFamilyProperty, "AppReadingFont");
        SetResourceReference(BackgroundProperty, "CardBrush");
        Title = "API Key";
        Width = 470; SizeToContent = SizeToContent.Height; MaxHeight = SystemParameters.WorkArea.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var current = ApiConnection.Current;
        var panel = new StackPanel { Margin = new Thickness(28, 24, 28, 22) };
        panel.Children.Add(Text("API Key", 20, FontWeights.SemiBold, new Thickness(0, 0, 0, 18)));

        panel.Children.Add(Label("服务"));
        var presets = new ComboBox { ItemsSource = ApiConnection.Presets, MinHeight = 34, Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(presets);
        panel.Children.Add(Label("接口地址"));
        var address = new TextBox { MinHeight = 34, Padding = new Thickness(6, 6, 6, 6), MaxLength = 300,
            ToolTip = "OpenAI 兼容接口的地址，例如 https://api.deepseek.com/v1" };
        System.Windows.Automation.AutomationProperties.SetName(address, "接口地址");
        panel.Children.Add(address);
        panel.Children.Add(Label("API Key", new Thickness(0, 12, 0, 6)));
        var input = new PasswordBox { MinHeight = 36, MaxLength = 512, Padding = new Thickness(8, 6, 8, 6),
            ToolTip = keyConfigured ? "留空则保留已保存的 Key" : "只在本机加密保存" };
        System.Windows.Automation.AutomationProperties.SetName(input, "API Key 密码输入框，由用户本人填写");
        panel.Children.Add(input);
        var vision = new CheckBox { Content = "模型能看图", IsChecked = current?.SupportsImages ?? true, Margin = new Thickness(0, 14, 0, 0),
            ToolTip = "关闭后，按需读取和全部附上的会话只发送文字" };
        panel.Children.Add(vision);
        var allow = new CheckBox
        {
            Content = new TextBlock { Text = "同意把我选定的会话文本发送给这个服务", TextWrapping = TextWrapping.Wrap },
            IsChecked = false, Margin = new Thickness(0, 10, 0, 0)
        };
        panel.Children.Add(allow);
        var status = Text("", 12, FontWeights.Normal, new Thickness(0, 10, 0, 0));
        status.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
        panel.Children.Add(status);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = new Button { Content = "取消", MinWidth = 80, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        var save = new Button { Content = "保存", MinWidth = 80, IsDefault = true };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        panel.Children.Add(buttons);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        var currentUrl = current?.BaseUri.AbsoluteUri.TrimEnd('/');
        presets.SelectedItem = ApiConnection.Presets.FirstOrDefault(preset => preset.BaseUrl is not null && preset.BaseUrl == currentUrl)
            ?? (currentUrl is null ? ApiConnection.Presets[0] : ApiConnection.Presets[^1]);
        address.Text = currentUrl ?? ApiConnection.Presets[0].BaseUrl ?? string.Empty;
        presets.SelectionChanged += (_, _) =>
        {
            if (presets.SelectedItem is ApiConnectionPreset { BaseUrl: { } url }) address.Text = url;
            else if (presets.SelectedItem is ApiConnectionPreset { BaseUrl: null }) { address.Clear(); address.Focus(); }
            status.Text = "";
        };
        address.TextChanged += (_, _) =>
        {
            var typed = (address.Text ?? string.Empty).Trim().TrimEnd('/');
            var match = ApiConnection.Presets.FirstOrDefault(preset => preset.BaseUrl == typed) ?? ApiConnection.Presets[^1];
            if (!ReferenceEquals(presets.SelectedItem, match)) presets.SelectedItem = match;
        };

        var motion = OwnedWindowMotion.Attach(this);
        save.Click += (_, _) =>
        {
            if (!ApiConnection.TryParseBaseUrl(address.Text, out var uri))
            { status.Text = "接口地址需以 https:// 开头（本机服务可用 http://127.0.0.1）。"; return; }
            if (input.Password.Length == 0 && !keyConfigured) { status.Text = "请先粘贴 Key。"; return; }
            if (allow.IsChecked != true) { status.Text = "请先勾选同意发送；取消不会改变已有设置。"; return; }
            try
            {
                if (input.Password.Length > 0) keyStore.SaveApiKey(input.Password);
                input.Clear();
                var model = current is not null && current.BaseUri == uri ? current.Model : null;
                var settings = new ApiConnectionSettings(uri, vision.IsChecked == true, model);
                ApiConnection.Save(settings);
                ApiConnection.Set(settings);
                save.IsEnabled = false;
                motion.Dismiss(() => DialogResult = true);
            }
            catch (QwenCredentialException error)
            {
                input.Clear();
                status.Text = error.Code == "invalid_key" ? "这个 Key 的格式无效。" : "未能安全保存，请检查 D 盘权限。";
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
            {
                status.Text = "接口地址未能保存，请检查 D 盘权限。";
            }
        };
        Closed += (_, _) => input.Clear();
    }

    private static TextBlock Label(string text, Thickness? margin = null)
    {
        var label = Text(text, 12, FontWeights.Normal, margin ?? new Thickness(0, 0, 0, 6));
        label.SetResourceReference(TextBlock.ForegroundProperty, "MutedInkBrush");
        return label;
    }

    private static TextBlock Text(string text, double size, FontWeight weight, Thickness? margin = null) => new()
    {
        Text = text, FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap, Margin = margin ?? new Thickness(0)
    };
}
