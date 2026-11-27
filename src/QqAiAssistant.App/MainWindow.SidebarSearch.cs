using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private const double SidebarSearchCollapsedScale = 0.90;
    private ScaleTransform? _sidebarSearchScale;
    private bool _sidebarSearchOpen;
    private int _sidebarSearchMotionVersion;

    private void SidebarSearch_OnClick(object sender, RoutedEventArgs args)
    {
        OpenSidebarSearch(animate: true);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_sidebarSearchOpen || !SidebarSearchField.IsVisible) return;
            SidebarSearchInput.Focus();
            SidebarSearchInput.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void SidebarSearchField_OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        args.Handled = true;
        ClearAndCloseSidebarSearch();
    }

    private void SidebarSearchClear_OnClick(object sender, RoutedEventArgs args) => ClearAndCloseSidebarSearch();

    // Clears the filter, collapses the search field and returns focus to the magnifier button.
    private void ClearAndCloseSidebarSearch()
    {
        if (DataContext is MainWindowViewModel viewModel) viewModel.ConversationSearch = string.Empty;
        CloseSidebarSearch();
        SidebarSearchButton.Focus();
    }

    private void OpenSidebarSearch(bool animate)
    {
        if (SidebarSearchField is null) return;
        var version = ++_sidebarSearchMotionVersion;
        var wasVisible = SidebarSearchField.Visibility == Visibility.Visible;
        _sidebarSearchOpen = true;
        var scale = EnsureSidebarSearchScale();
        var startScale = wasVisible ? scale.ScaleX : SidebarSearchCollapsedScale;
        var startOpacity = wasVisible ? SidebarSearchField.Opacity : 0d;
        StopSidebarSearchMotion(scale);
        SidebarSearchField.IsHitTestVisible = true;
        SidebarSearchField.Visibility = Visibility.Visible;
        scale.ScaleX = 1;
        SidebarSearchField.Opacity = 1;
        if (!animate || !IsLoaded || !SidebarConversationFilterRow.IsVisible || !SystemParameters.ClientAreaAnimation)
            return;

        var duration = TimeSpan.FromMilliseconds(165);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(startOpacity, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        fade.Completed += (_, _) =>
        {
            if (version != _sidebarSearchMotionVersion) return;
            StopSidebarSearchMotion(scale);
            scale.ScaleX = 1;
            SidebarSearchField.Opacity = 1;
        };
        SidebarSearchField.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(startScale, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop },
            HandoffBehavior.SnapshotAndReplace);
    }

    private void CloseSidebarSearch(bool animate = true)
    {
        if (SidebarSearchField is null) return;
        if (!_sidebarSearchOpen && SidebarSearchField.Visibility != Visibility.Visible) return;
        _sidebarSearchOpen = false;
        var version = ++_sidebarSearchMotionVersion;
        if (DataContext is MainWindowViewModel viewModel && string.IsNullOrWhiteSpace(viewModel.ConversationSearch))
            viewModel.ConversationSearch = string.Empty;
        var scale = EnsureSidebarSearchScale();
        var shouldAnimate = animate && IsLoaded && SidebarConversationFilterRow.IsVisible &&
            SystemParameters.ClientAreaAnimation && SidebarSearchField.Visibility == Visibility.Visible;
        var startScale = scale.ScaleX;
        var startOpacity = SidebarSearchField.Opacity;
        StopSidebarSearchMotion(scale);
        if (!shouldAnimate)
        {
            scale.ScaleX = 1;
            SidebarSearchField.Opacity = 1;
            SidebarSearchField.IsHitTestVisible = true;
            SidebarSearchField.Visibility = Visibility.Collapsed;
            return;
        }

        SidebarSearchField.IsHitTestVisible = false;
        scale.ScaleX = startScale;
        SidebarSearchField.Opacity = startOpacity;
        var duration = TimeSpan.FromMilliseconds(125);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(startOpacity, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        fade.Completed += (_, _) =>
        {
            if (version != _sidebarSearchMotionVersion) return;
            StopSidebarSearchMotion(scale);
            scale.ScaleX = 1;
            SidebarSearchField.Opacity = 1;
            SidebarSearchField.IsHitTestVisible = true;
            SidebarSearchField.Visibility = Visibility.Collapsed;
        };
        SidebarSearchField.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(startScale, SidebarSearchCollapsedScale, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd },
            HandoffBehavior.SnapshotAndReplace);
    }

    private ScaleTransform EnsureSidebarSearchScale()
    {
        if (_sidebarSearchScale is null)
        {
            _sidebarSearchScale = new ScaleTransform(1, 1);
            SidebarSearchField.RenderTransformOrigin = new Point(0, 0.5);
            SidebarSearchField.RenderTransform = _sidebarSearchScale;
        }
        return _sidebarSearchScale;
    }

    private void StopSidebarSearchMotion(ScaleTransform scale)
    {
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        SidebarSearchField.BeginAnimation(OpacityProperty, null);
    }

    private void SidebarSearchField_OnIsKeyboardFocusWithinChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        // Keep an active filter visible; only an empty field collapses when focus leaves.
        if (args.NewValue is not false || !_sidebarSearchOpen) return;
        if (DataContext is MainWindowViewModel viewModel && !string.IsNullOrWhiteSpace(viewModel.ConversationSearch)) return;
        CloseSidebarSearch();
    }

    private void SidebarSearchRow_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is false) CloseSidebarSearch(animate: false);
        // Coming back to the list with an active filter shows the field again, so the filter is never hidden.
        else if (DataContext is MainWindowViewModel viewModel && !string.IsNullOrWhiteSpace(viewModel.ConversationSearch))
            OpenSidebarSearch(animate: false);
    }
}
