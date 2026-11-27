using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private async Task RefreshVisibleInboxImagesAsync()
    {
        if (_closed || _chatViewModel is not { IsInboxMode: true, IsInboxForeground: true } model) return;
        try
        {
            await model.InboxRefreshTask;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            if (_closed || !model.IsInboxMode || !model.IsInboxForeground) return;
            var seen = new HashSet<InboxAttachmentOption>();
            foreach (var element in VisibleElements(InboxMessagesList))
                if (element.DataContext is InboxAttachmentOption { IsImage: true } option && seen.Add(option))
                    _ = model.LoadInboxImagePreviewAsync(option);
        }
        catch { /* Per-image errors and retry remain inline; reactivation must not break page navigation. */ }

        static IEnumerable<FrameworkElement> VisibleElements(DependencyObject parent)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is FrameworkElement { IsVisible: false }) continue;
                if (child is FrameworkElement element) yield return element;
                foreach (var descendant in VisibleElements(child)) yield return descendant;
            }
        }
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
            if (option.PreviewSource is not { } source || _closed) return;
            var viewer = new Window
            {
                Owner = this, Title = "图片 · 本机预览", Width = 900, Height = 700,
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
