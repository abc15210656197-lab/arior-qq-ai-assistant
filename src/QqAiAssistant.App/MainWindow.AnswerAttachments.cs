using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private readonly CancellationTokenSource _answerAttachmentLifetime = new();

    private Task<string?> OpenAnswerAttachmentAsync(PresentationAttachment attachment, PresentationCitation? citation) =>
        attachment.IsImage ? PreviewAnswerImageAsync(attachment, citation) : OpenLocalAnswerAttachmentAsync(attachment, selectInExplorer: false);

    private async Task<string?> OpenLocalAnswerAttachmentAsync(PresentationAttachment attachment, bool selectInExplorer)
    {
        if (_closed || DataContext is not MainWindowViewModel { AnswerAttachmentSession: { } session, ChatScopeManager: { } scopes } viewModel)
            return "当前无法读取本地附件。";

        var token = _answerAttachmentLifetime.Token;
        try
        {
            var active = scopes.GetCurrent() ?? throw LiveDesktopSession.OutsideAnswerAttachmentScope();
            var generation = active.Generation;
            var path = await session.MaterializeAnswerAttachmentAsync(generation, attachment, token);
            token.ThrowIfCancellationRequested();
            if (_closed || !ReferenceEquals(DataContext, viewModel)) return null;
            scopes.GetActive(generation);
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return "本地附件已不可用，请重试。";

            var launch = AnswerAttachmentStartInfo(path, selectInExplorer);
            try { using var process = Process.Start(launch); }
            catch (Win32Exception error) when (launch.UseShellExecute && error.NativeErrorCode is 31 or 1155)
            {
                using var process = Process.Start(AnswerAttachmentStartInfo(path, selectInExplorer: true));
                return "已在文件夹中选中，Windows 尚未为此格式设置默认应用。";
            }
            return launch.UseShellExecute || selectInExplorer ? null : "已在文件夹中选中附件。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception error) { return AnswerAttachmentFailure(error, attachment); }
    }

    internal static ProcessStartInfo AnswerAttachmentStartInfo(string path, bool selectInExplorer)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (!selectInExplorer && extension is ".pdf" or ".docx" or ".xlsx" or ".pptx" or ".txt" or ".md" or
            ".csv" or ".json" or ".rtf" or ".odt" or ".ods" or ".odp" or ".epub" or ".png" or ".jpg" or
            ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".webp" or ".mp3" or ".m4a" or ".wav" or
            ".flac" or ".mp4" or ".m4v" or ".mov" or ".mkv")
            return new(path) { UseShellExecute = true, Verb = "open" };

        // Explorer's /select, syntax quotes the path itself. The materializer
        // provides a Windows filename with embedded quote characters removed.
        return new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        {
            UseShellExecute = false,
            Arguments = $"/select,\"{path}\""
        };
    }

    private async Task<string?> PreviewAnswerImageAsync(PresentationAttachment attachment, PresentationCitation? citation)
    {
        if (_closed || DataContext is not MainWindowViewModel { AnswerAttachmentSession: { } session, ChatScopeManager: { } scopes })
            return "当前无法读取本地图片。";

        var imageLabel = attachment.DocumentId is null ? "QQ 图片" : "本地图片";
        var window = new Window
        {
            Owner = this, Title = imageLabel + " · Arior", Width = 740, Height = 540, MinWidth = 420, MinHeight = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var layout = new DockPanel { Margin = new Thickness(20) };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        header.Children.Add(new TextBlock { Text = imageLabel, FontSize = 20 });
        if (citation is not null)
            header.Children.Add(new TextBlock { Text = citation.Label, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        var actions = new WrapPanel { Margin = new Thickness(0, 9, 0, 4) };
        var retry = AddAction("重试预览");
        retry.Visibility = Visibility.Collapsed;
        header.Children.Add(actions);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        header.Children.Add(status);
        var viewer = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        layout.Children.Add(viewer);
        window.Content = layout;

        using var close = CancellationTokenSource.CreateLinkedTokenSource(_answerAttachmentLifetime.Token);
        window.Closed += (_, _) => close.Cancel();
        var showSource = false;
        if (attachment.DocumentId is null)
            AddAction("在收件查看原消息").Click += (_, _) => { showSource = true; window.Close(); };
        retry.Click += async (_, _) => await PreviewAsync();
        window.Loaded += async (_, _) => await PreviewAsync();
        OwnedWindowMotion.Attach(window);
        window.ShowDialog();
        if (showSource && !_closed)
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            await NavigateToInboxMessageAsync(citation?.GroupId, attachment.MessageId);
        }
        return null;

        Button AddAction(string label)
        {
            var button = new Button { Content = label, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 4) };
            actions.Children.Add(button);
            return button;
        }

        async Task PreviewAsync()
        {
            retry.Visibility = Visibility.Collapsed;
            status.Text = $"正在读取{imageLabel}…";
            var token = close.Token;
            try
            {
                var active = scopes.GetCurrent() ?? throw LiveDesktopSession.OutsideAnswerAttachmentScope();
                var generation = active.Generation;
                var bitmap = await Task.Run(async () =>
                {
                    using var stream = await session.ReadAnswerAttachmentCopyAsync(generation, attachment, token);
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.DecodePixelWidth = 1500;
                    image.StreamSource = stream;
                    image.EndInit();
                    image.Freeze();
                    return image;
                }, token);
                token.ThrowIfCancellationRequested();
                scopes.GetActive(generation);
                viewer.Content = new Image { Source = bitmap, Stretch = Stretch.Uniform };
                status.Text = string.Empty;
            }
            catch (Exception error)
            {
                if (token.IsCancellationRequested) return;
                status.Text = AnswerAttachmentFailure(error, attachment);
                retry.Visibility = Visibility.Visible;
            }
        }
    }

    private static string AnswerAttachmentFailure(Exception error, PresentationAttachment attachment) => error switch
    {
        NoActiveScopeException or StaleScopeException or AttachmentReadException { Code: "outside_scope" }
            when attachment.DocumentId is not null => "暂时无法读取附件，请核对当前授权。",
        AttachmentReadException readError => readError.Message,
        NoActiveScopeException or StaleScopeException => LiveDesktopSession.OutsideAnswerAttachmentScope().Message,
        _ when attachment.DocumentId is not null => "暂时无法打开附件。可在文件库查看原件。",
        _ => "暂时无法打开附件。请重试，或在收件查看原消息。"
    };
}
