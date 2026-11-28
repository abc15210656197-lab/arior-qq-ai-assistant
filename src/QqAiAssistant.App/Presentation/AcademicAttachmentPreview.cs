using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Presentation;

/// <summary>Previews only the archived element selected on the card.</summary>
internal sealed class AcademicAttachmentPreview : Window
{
    internal AcademicAttachmentPreview(Window owner, string title, Func<CancellationToken, Task<AcademicEvidenceImages>> read)
    {
        Owner = owner;
        Title = title;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = Math.Min(650, SystemParameters.WorkArea.Width);
        Height = Math.Min(520, SystemParameters.WorkArea.Height);
        ShowInTaskbar = false;
        var layout = new DockPanel { Margin = new Thickness(18) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        var original = new Button { Content = "打开 QQ 原消息", Padding = new Thickness(12, 5, 12, 5) };
        var close = new Button { Content = "关闭", IsCancel = true, Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(8, 0, 0, 0) };
        original.Click += (_, _) => DialogResult = true;
        actions.Children.Add(original);
        actions.Children.Add(close);
        DockPanel.SetDock(actions, Dock.Bottom);
        layout.Children.Add(actions);
        var stage = new Grid();
        var image = new Image { Stretch = Stretch.Uniform };
        var status = new TextBlock { Text = "正在读取原图…", TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        stage.Children.Add(image);
        stage.Children.Add(status);
        layout.Children.Add(stage);
        Content = layout;
        var lifetime = new CancellationTokenSource();
        Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
        Loaded += async (_, _) =>
        {
            close.Focus();
            var token = lifetime.Token;
            try
            {
                var result = await read(token);
                if (token.IsCancellationRequested) return;
                image.Source = result.Jpegs.FirstOrDefault() is { } jpeg ? AcademicEvidencePictures.Decode(jpeg) : null;
                status.Text = image.Source is null ? result.Notice ?? "本机暂时无法预览这张图片。" : "";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception) { if (!token.IsCancellationRequested) status.Text = "原图暂时无法读取。"; }
        };
    }
}
