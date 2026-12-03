using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

public partial class FullReadProgressTimeline : UserControl
{
    public static readonly DependencyProperty FollowLatestBatchProperty =
        DependencyProperty.Register(nameof(FollowLatestBatch), typeof(bool), typeof(FullReadProgressTimeline));

    public FullReadProgressTimeline() => InitializeComponent();

    public bool FollowLatestBatch
    {
        get => (bool)GetValue(FollowLatestBatchProperty);
        set => SetValue(FollowLatestBatchProperty, value);
    }

    private void BatchScroll_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!FollowLatestBatch || e.ExtentHeightChange <= 0 || sender is not ScrollViewer viewer) return;

        var previousBottom = e.ExtentHeight - e.ExtentHeightChange - e.ViewportHeight + e.ViewportHeightChange;
        var previousOffset = e.VerticalOffset - e.VerticalChange;
        if (previousOffset >= previousBottom - 1)
            viewer.ScrollToBottom();
    }

    private void BatchScroll_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer viewer) return;
        if (e.Delta > 0 ? viewer.VerticalOffset > 0 : viewer.VerticalOffset < viewer.ScrollableHeight) return;

        // At either edge, continue scrolling the conversation that contains this list.
        for (DependencyObject? parent = VisualTreeHelper.GetParent(viewer); parent is not null;
             parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not ScrollViewer outer) continue;
            e.Handled = true;
            outer.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = Mouse.MouseWheelEvent,
                Source = outer
            });
            break;
        }
    }
}

public sealed class FullReadStageIconConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        AiLoadingStepViewModel.ResolveIcon(value?.ToString());

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
