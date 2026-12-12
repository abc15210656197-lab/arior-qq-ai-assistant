using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

public partial class InboxView : Grid
{
    public InboxView() => InitializeComponent();

    internal event RoutedEventHandler? MonitorReturnRequested;
    internal event Action<int>? BatchNavigationRequested;
    internal event Action? ViewportChanged;

    private void ReturnToModelMonitor_OnClick(object sender, RoutedEventArgs args) =>
        MonitorReturnRequested?.Invoke(this, args);

    private void InboxPreviousBatchMessage_OnClick(object sender, RoutedEventArgs args) => BatchNavigationRequested?.Invoke(-1);
    private void InboxNextBatchMessage_OnClick(object sender, RoutedEventArgs args) => BatchNavigationRequested?.Invoke(1);

    private void InboxMessagesList_OnScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (args.OriginalSource is ScrollViewer viewer)
        {
            UpdateInboxOlderBarVisibility(viewer);
            ViewportChanged?.Invoke();
        }
    }

    internal void UpdateInboxOlderBarVisibility(ScrollViewer scroll)
    {
        // Only show the floating "查看更早消息" pill when scrolled to the very top so it never blocks message reading
        // and the ScrollEdgeFade hugs the header border directly.
        var atTop = scroll.VerticalOffset <= 24;
        InboxOlderBar.Visibility = atTop ? Visibility.Visible : Visibility.Collapsed;
    }

    private void InboxReplyQuote_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: InboxMessageViewModel { ReplyQuote.ReferencedMessageId: { } targetId } } ||
            DataContext is not MainWindowViewModel viewModel) return;
        var quoted = viewModel.InboxTimelineMessages.FirstOrDefault(item => item.MessageId == targetId);
        if (quoted is null) return;
        InboxMessagesList.ScrollIntoView(quoted);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (IsLoaded && InboxMessagesList.ItemContainerGenerator.ContainerFromItem(quoted) is FrameworkElement container)
                MotionReveal.Play(container, offsetY: 0, offsetX: 0, durationMs: 240);
        }, DispatcherPriority.Loaded);
    }

    private void InboxLinkCard_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: InboxLinkCardViewModel card })
            LinkDisplayFormatter.OpenSafeWebUri(card.Uri);
    }

    private void QqAttachment_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: InboxAttachmentOption option } &&
            DataContext is MainWindowViewModel viewModel)
            _ = PrepareInboxAttachmentAsync(viewModel, option);
    }

    private void InboxFileUseForAi_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: InboxFileCardViewModel file } ||
            DataContext is not MainWindowViewModel viewModel) return;
        _ = PrepareInboxAttachmentAsync(viewModel, file.Option);
    }

    private static async Task PrepareInboxAttachmentAsync(MainWindowViewModel viewModel, InboxAttachmentOption option)
    {
        try
        {
            var before = viewModel.AttachedDocuments.Count;
            await viewModel.PrepareQqAttachmentAsync(option);
            if (viewModel.AttachedDocuments.Count > before) viewModel.ShowAiCommand.Execute(null);
        }
        catch { /* AttachmentStatus surfaces errors inline without crashing WPF. */ }
    }

    private void InboxCopyMessage_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: InboxMessageViewModel row } ||
            string.IsNullOrEmpty(row.CopyableText)) return;
        try { Clipboard.SetText(row.CopyableText); }
        catch (ExternalException) { }
    }

    private async void InboxImage_Loaded(object sender, RoutedEventArgs args)
    {
        try
        {
            if (sender is FrameworkElement { IsVisible: true, DataContext: InboxAttachmentOption option } &&
                DataContext is MainWindowViewModel model)
                await model.LoadInboxImagePreviewAsync(option);
        }
        catch { /* Per-image preview errors must never crash the UI dispatcher. */ }
    }

    private void InboxImage_Unloaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: InboxAttachmentOption option } && DataContext is MainWindowViewModel model)
            model.ReleaseInboxImagePreview(option);
    }

    private async void InboxImage_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        try
        {
            if (sender is not FrameworkElement { DataContext: InboxAttachmentOption option } || DataContext is not MainWindowViewModel model) return;
            if (args.NewValue is true) await model.LoadInboxImagePreviewAsync(option);
            else model.ReleaseInboxImagePreview(option);
        }
        catch { /* Visibility transitions must not surface unhandled async void exceptions. */ }
    }

    private async void InboxImage_Open(object sender, RoutedEventArgs args)
    {
        try
        {
            if (sender is not FrameworkElement { DataContext: InboxAttachmentOption option } || DataContext is not MainWindowViewModel model) return;
            if (!option.HasPreview) await model.LoadInboxImagePreviewAsync(option);
            if (option.PreviewSource is not { } source || Window.GetWindow(this) is not { IsLoaded: true } owner) return;
            var viewer = new Window
            {
                Owner = owner, Title = "图片 · 本机预览", Width = 900, Height = 700,
                MinWidth = 420, MinHeight = 320, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = Brushes.White
            };
            var content = new Grid { Margin = new Thickness(18) };
            content.RowDefinitions.Add(new RowDefinition());
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var image = new Image { Source = source, Stretch = Stretch.Uniform };
            var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            var use = new Button { Content = "用于提问", Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(12, 0, 0, 0) };
            var notice = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            notice.SetBinding(TextBlock.TextProperty, new Binding(nameof(model.AttachmentStatus)) { Source = model });
            DockPanel.SetDock(use, Dock.Right); footer.Children.Add(use); footer.Children.Add(notice);
            Grid.SetRow(footer, 1); content.Children.Add(image); content.Children.Add(footer);
            use.Click += async (_, _) =>
            {
                use.IsEnabled = false;
                try
                {
                    var before = model.AttachedDocuments.Count;
                    await model.PrepareQqAttachmentAsync(option);
                    if (model.AttachedDocuments.Count > before)
                    { viewer.Close(); model.ShowAiCommand.Execute(null); }
                }
                catch { /* AttachmentStatus already reports failures inline. */ }
                finally { use.IsEnabled = true; }
            };
            viewer.Content = content;
            OwnedWindowMotion.Attach(viewer);
            viewer.Show();
        }
        catch { /* Preview window failures must never crash the main window. */ }
    }
}
