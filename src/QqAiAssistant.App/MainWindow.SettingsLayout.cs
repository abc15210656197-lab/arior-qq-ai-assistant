using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private bool _settingsSidebarOpen;
    private DispatcherOperation? _settingsSidebarUpdate;
    private SidebarSweep? _settingsSidebarSweep;
    private int _settingsSidebarSweepLaunch;
    private bool _settingsLayoutHooked;
    private DispatcherOperation? _settingsSelectionSync;
    private int _lastRevealedSettingsTab = -1;

    private void HookSettingsLayout()
    {
        if (_settingsLayoutHooked) return;
        _settingsLayoutHooked = true;
        SettingsTabs.SelectionChanged += SettingsTabs_OnSelectionChanged;
        // The workspace is shown by bindings, the settings rail by this code. Whenever the workspace appears or
        // disappears, re-check the rail so a missed or stalled update cannot leave it beside the workspace.
        WorkspaceBody.IsVisibleChanged += (_, _) => QueueSettingsSidebarUpdate();
    }

    private void SettingsTabs_OnSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        // Lists inside a settings page raise SelectionChanged through the tab control as well.
        if (!ReferenceEquals(args.OriginalSource, SettingsTabs) ||
            _settingsSelectionSync is { Status: DispatcherOperationStatus.Pending }) return;
        // After the TwoWay binding has written the page: the view model may redirect a retired page number.
        _settingsSelectionSync = Dispatcher.InvokeAsync(() =>
        {
            _settingsSelectionSync = null;
            if (_closed) return;
            SettingsTabSelection.Synchronize(SettingsTabs);
            if (_settingsSidebarOpen && SettingsTabs.SelectedIndex != _lastRevealedSettingsTab)
            {
                _lastRevealedSettingsTab = SettingsTabs.SelectedIndex;
                RevealSettingsSelectedContent();
            }
        }, DispatcherPriority.DataBind);
    }

    private void RevealSettingsSelectedContent()
    {
        if (_closed || !_shellEntranceFinished || !_settingsSidebarOpen || SettingsHost.Visibility != Visibility.Visible) return;
        SettingsTabs.ApplyTemplate();
        if (SettingsTabs.Template?.FindName("PART_SelectedContentHost", SettingsTabs) is FrameworkElement host)
            MotionReveal.Play(host, offsetY: 6, durationMs: 195);
    }

    private void QueueSettingsSidebarUpdate()
    {
        if (_settingsSidebarUpdate is { Status: DispatcherOperationStatus.Pending }) return;
        _settingsSidebarUpdate = Dispatcher.InvokeAsync(() =>
        {
            _settingsSidebarUpdate = null;
            UpdateSettingsSidebar(animate: true);
        }, DispatcherPriority.DataBind);
    }

    private void UpdateSettingsSidebar(bool animate)
    {
        if (_closed) return;
        HookSettingsLayout();
        SettingsTabs.ApplyTemplate();
        if (SettingsTabs.Template?.FindName("SettingsNavigationRail", SettingsTabs) is not FrameworkElement navigation) return;
        var history = _chatViewModel?.IsHistoryVisible == true;
        var open = !history && _chatViewModel?.IsSettingsVisible == true;
        var wasOpen = _settingsSidebarOpen;
        _settingsSidebarOpen = open;
        // Closed numeric context for a UI stall right after leaving settings (no content is recorded).
        if (wasOpen && !open) QqAiAssistant.App.Services.UiStallMonitor.NoteSettingsClosed();

        try
        {
            if (open)
            {
                if (!wasOpen)
                {
                    SettingsTabSelection.Synchronize(SettingsTabs);
                    _lastRevealedSettingsTab = SettingsTabs.SelectedIndex;
                }
                SettingsHost.Visibility = Visibility.Visible;
            }
            else _lastRevealedSettingsTab = -1;
            var canAnimate = animate && !history && _shellEntranceFinished && SystemParameters.ClientAreaAnimation &&
                WorkspaceEntranceViewport.IsVisible && WorkspaceEntranceViewport.ActualHeight >= 1;
            if (!canAnimate || wasOpen == open && _settingsSidebarSweep is null)
            {
                SettleSettingsSidebar(navigation, open, showWorkspace: !history);
                if (open && !wasOpen) RevealSettingsSelectedContent();
                return;
            }
            if (wasOpen == open) return;

            var target = open ? navigation : WorkspaceSidebarSurface;
            var fresh = _settingsSidebarSweep is null;
            if (fresh)
            {
                var shown = open ? WorkspaceSidebarSurface : navigation;
                if (!shown.IsVisible)
                {
                    SettleSettingsSidebar(navigation, open, showWorkspace: true);
                    if (open) RevealSettingsSelectedContent();
                    return;
                }
                if (shown.IsKeyboardFocusWithin) Keyboard.ClearFocus();
                if (open) CloseSidebarSearch(animate: false);
                SetAcademicSidebarInteraction(WorkspaceSidebarSurface, false);
                SetAcademicSidebarInteraction(navigation, false);
                _settingsSidebarSweep = new SidebarSweep(shown, target, WorkspaceEntranceViewport.ActualHeight,
                    sweepOutgoing: true, fullDurationMs: 540);
            }

            var sweep = _settingsSidebarSweep!;
            var launch = ++_settingsSidebarSweepLaunch;
            if (!fresh)
            {
                if (open) RevealSettingsSelectedContent();
                sweep.AnimateTo(target, () => SettleSettingsSidebar(navigation, open, showWorkspace: true));
                return;
            }
            // Start the sweep clock after SettingsHost finishes its synchronous layout pass so heavy settings pages
            // (e.g. 群组规则) do not consume the fade-out/fade-in animation duration.
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (_closed || launch != _settingsSidebarSweepLaunch || !ReferenceEquals(_settingsSidebarSweep, sweep)) return;
                if (open) RevealSettingsSelectedContent();
                sweep.SetHeight(WorkspaceEntranceViewport.ActualHeight);
                sweep.AnimateTo(target, () => SettleSettingsSidebar(navigation, open, showWorkspace: true));
            }, DispatcherPriority.Loaded);
        }
        catch
        {
            // A handler that fails on the way (focus, visibility) must not leave the rail and the overlay
            // half switched, with the settings rail standing beside the workspace.
            SettleSettingsSidebar(navigation, open, showWorkspace: !history);
            throw;
        }
    }

    private void SettingsHost_OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.HeightChanged) _settingsSidebarSweep?.SetHeight(args.NewSize.Height);
    }

    private void SettleSettingsSidebar(FrameworkElement navigation, bool open, bool showWorkspace)
    {
        _settingsSidebarSweepLaunch++;
        _settingsSidebarSweep?.Detach();
        _settingsSidebarSweep = null;
        // The overlay first: a visibility handler that fails further down must not leave the rail over the workspace.
        SettingsHost.Visibility = open ? Visibility.Visible : Visibility.Hidden;
        SetAcademicSidebarSurface(navigation, open);
        SetAcademicSidebarSurface(WorkspaceSidebarSurface, showWorkspace && !open);
        if (!open || SettingsTabs.Template.FindName("SettingsBackButton", SettingsTabs) is not Button back) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (IsActive && _settingsSidebarOpen && back.IsVisible && !SettingsHost.IsKeyboardFocusWithin) back.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void SettingsColumns_OnLoaded(object sender, RoutedEventArgs args)
    { if (sender is Grid host) InstallSettingsColumns(host); }

    internal static SettingsColumnsPanel InstallSettingsColumns(Grid host)
    {
        if (host.Children.Count == 1 && host.Children[0] is SettingsColumnsPanel ready) return ready;
        var sections = host.Children.Cast<UIElement>().ToArray();
        host.Children.Clear();
        var panel = new SettingsColumnsPanel();
        foreach (var section in sections) panel.Children.Add(section);
        host.Children.Add(panel);
        return panel;
    }
}

/// <summary>
/// Settings sections are stacked in one column, top to bottom, at a readable width; on a wide page the
/// column stays left-aligned instead of stretching lines across the whole window.
/// </summary>
public sealed class SettingsColumnsPanel : Panel
{
    private const double Gap = 32;
    internal const double MaximumColumnWidth = 760;
    private static int Columns(double width) => 1;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? Math.Max(0, availableSize.Width) : MaximumColumnWidth;
        var columns = Columns(width);
        var cellWidth = Math.Min(MaximumColumnWidth, Math.Max(0, (width - Gap * (columns - 1)) / columns));
        var height = 0d;
        for (var start = 0; start < InternalChildren.Count; start += columns)
        {
            var rowHeight = 0d;
            for (var column = 0; column < columns && start + column < InternalChildren.Count; column++)
            {
                var child = InternalChildren[start + column];
                child.Measure(new(cellWidth, double.PositiveInfinity));
                rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            }
            height += rowHeight + (start + columns < InternalChildren.Count ? Gap : 0);
        }
        return new(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var columns = Columns(finalSize.Width);
        var cellWidth = Math.Min(MaximumColumnWidth, Math.Max(0, (finalSize.Width - Gap * (columns - 1)) / columns));
        var top = 0d;
        for (var start = 0; start < InternalChildren.Count; start += columns)
        {
            var rowHeight = 0d;
            for (var column = 0; column < columns && start + column < InternalChildren.Count; column++)
                rowHeight = Math.Max(rowHeight, InternalChildren[start + column].DesiredSize.Height);
            for (var column = 0; column < columns && start + column < InternalChildren.Count; column++)
                InternalChildren[start + column].Arrange(new Rect(column * (cellWidth + Gap), top, cellWidth, rowHeight));
            top += rowHeight + Gap;
        }
        return finalSize;
    }
}
