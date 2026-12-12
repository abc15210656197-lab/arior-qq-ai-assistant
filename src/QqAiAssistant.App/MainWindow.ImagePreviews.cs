using System.Windows;
using System.Windows.Media;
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
            foreach (var element in VisibleElements(InboxPanel.InboxMessagesList))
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
}
