using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

public partial class CoverageBoardView : Border
{
    public CoverageBoardView() => InitializeComponent();

    private readonly CoverageBoardViewer _coverageBoardViewer = new();
    private bool _coverageBoardContextHooked;

    // The board reads coverage only while its page is on screen.
    private void CoverageBoardPage_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not FrameworkElement page) return;
        if (!_coverageBoardContextHooked)
        {
            _coverageBoardContextHooked = true;
            page.DataContextChanged += CoverageBoardPage_OnDataContextChanged;
        }
        if (args.NewValue is true) _coverageBoardViewer.Show(page.DataContext as MainWindowViewModel);
        else _coverageBoardViewer.Hide();
    }

    // Returning from settings to a chat thread switches the window to that chat's view model while the page is still
    // on screen; the page hides only afterwards. Release the view model the board was shown for at once, and tell the
    // new one only if the page is still shown once the switch has settled.
    private void CoverageBoardPage_OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not FrameworkElement { IsVisible: true } page) return;
        _coverageBoardViewer.Hide();
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (IsLoaded && page.IsVisible) _coverageBoardViewer.Show(page.DataContext as MainWindowViewModel);
        }, DispatcherPriority.Loaded);
    }

    private void CoverageBoardTimeline_OnLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not ContentControl host || host.Content is RangeTimeline) return;
        // Only the upper rail: the per-chat bars below already show the status of the chosen range.
        host.Content = new RangeTimeline { IsOverviewOnly = true };
    }

    private void CoverageBoardScroll_OnSizeChanged(object sender, SizeChangedEventArgs args) => AlignCoverageBoardAxis();

    private void CoverageBoardScroll_OnScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (args.ViewportWidthChange != 0 || args.ExtentHeightChange != 0) AlignCoverageBoardAxis();
    }

    // The axis rails end where the bars end: leave room for the list's scrollbar on the right.
    private void AlignCoverageBoardAxis()
    {
        var scrollbar = Math.Max(0, CoverageBoardScroll.ActualWidth - CoverageBoardScroll.ViewportWidth);
        var margin = new Thickness(0, 0, scrollbar, 6);
        if (CoverageBoardAxisRow.Margin != margin) CoverageBoardAxisRow.Margin = margin;
    }
}

/// <summary>
/// Tells one view model at a time that the 时间与补查 page is on screen, and hides exactly the one it told: the
/// window's current view model at the moment the page hides may be another chat's, which never saw the board.
/// </summary>
internal sealed class CoverageBoardViewer
{
    internal MainWindowViewModel? Current { get; private set; }

    internal void Show(MainWindowViewModel? viewModel)
    {
        if (ReferenceEquals(Current, viewModel)) return;
        var previous = Current;
        Current = viewModel;
        if (previous is not null) previous.IsCoverageBoardVisible = false;
        if (viewModel is not null) viewModel.IsCoverageBoardVisible = true;
    }

    internal void Hide() => Show(null);
}
