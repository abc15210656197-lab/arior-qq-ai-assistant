using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private static readonly SolidColorBrush MonitorCapsuleIdleBg = FreezeMonitorBrush(0xFA, 0xF6, 0xF0);
    private static readonly SolidColorBrush MonitorCapsuleIdleBorder = FreezeMonitorBrush(0xDC, 0xCD, 0xB5);
    private static readonly SolidColorBrush MonitorCapsuleIdleInk = FreezeMonitorBrush(0x5B, 0x4E, 0x3C);
    private static readonly SolidColorBrush MonitorCapsuleIdleDot = FreezeMonitorBrush(0xA5, 0x97, 0x86);

    private static readonly SolidColorBrush MonitorCapsuleActiveBg = FreezeMonitorBrush(0xF6, 0xED, 0xDB);
    private static readonly SolidColorBrush MonitorCapsuleActiveBorder = FreezeMonitorBrush(0xA8, 0x83, 0x4A);
    private static readonly SolidColorBrush MonitorCapsuleActiveInk = FreezeMonitorBrush(0x5B, 0x44, 0x20);
    private static readonly SolidColorBrush MonitorCapsuleActiveDot = FreezeMonitorBrush(0xA8, 0x83, 0x4A);

    private static readonly SolidColorBrush MonitorCapsuleAlertBg = FreezeMonitorBrush(0xF8, 0xEB, 0xE8);
    private static readonly SolidColorBrush MonitorCapsuleAlertBorder = FreezeMonitorBrush(0xD4, 0x9A, 0x94);
    private static readonly SolidColorBrush MonitorCapsuleAlertInk = FreezeMonitorBrush(0x96, 0x3F, 0x3A);
    private static readonly SolidColorBrush MonitorCapsuleAlertDot = FreezeMonitorBrush(0xB4, 0x52, 0x4C);

    private ModelActivityHub? _modelActivityHub;
    private bool _modelMonitorLifecycleHooked;
    private int _monitorCapsuleRefreshQueued;
    private bool _monitorDotBreathing;
    private bool _monitorClosing;
    private int _monitorTransitionRevision;
    private MonitorReturnRoute? _monitorReturnRoute;
    private IInputElement? _demoInboxReturnFocus;

    private enum MonitorDestination { Inbox, Chat, Settings }
    private sealed record MonitorReturnRoute(MainWindowViewModel Workspace, MonitorDestination Destination,
        string? GroupId, int SettingsPage);

    private static readonly DependencyPropertyKey CanReturnToModelMonitorPropertyKey =
        DependencyProperty.RegisterReadOnly(nameof(CanReturnToModelMonitor), typeof(bool), typeof(MainWindow),
            new PropertyMetadata(false));

    public static readonly DependencyProperty CanReturnToModelMonitorProperty = CanReturnToModelMonitorPropertyKey.DependencyProperty;
    public bool CanReturnToModelMonitor => (bool)GetValue(CanReturnToModelMonitorProperty);

    internal bool IsModelMonitorOpen => ModelMonitorHost?.Visibility == Visibility.Visible && !_monitorClosing;
    internal bool IsModelMonitorDemoInboxOpen => IsModelMonitorOpen &&
        ModelMonitorDemoInboxPanel?.Visibility == Visibility.Visible;

    internal void ConfigureModelMonitor(ModelActivityHub hub)
    {
        ArgumentNullException.ThrowIfNull(hub);
        if (ReferenceEquals(_modelActivityHub, hub))
        {
            ConfigureEmbeddedMonitorPanel(hub);
            RefreshModelMonitorCapsule();
            return;
        }
        if (_modelActivityHub is not null) _modelActivityHub.Changed -= QueueModelMonitorCapsuleRefresh;
        _modelActivityHub = hub;
        _modelActivityHub.Changed += QueueModelMonitorCapsuleRefresh;
        if (!_modelMonitorLifecycleHooked)
        {
            _modelMonitorLifecycleHooked = true;
            PreviewKeyDown += MainWindow_OnModelMonitorPreviewKeyDown;
            DataContextChanged += (_, _) => ClearMonitorReturnRoute();
            Closed += (_, _) =>
            {
                PreviewKeyDown -= MainWindow_OnModelMonitorPreviewKeyDown;
                ClearMonitorReturnRoute();
                if (_modelActivityHub is not null) _modelActivityHub.Changed -= QueueModelMonitorCapsuleRefresh;
                _modelActivityHub = null;
                SetMonitorCapsuleDotBreathing(false);
                ModelMonitorPanel?.Detach();
            };
        }
        ConfigureEmbeddedMonitorPanel(hub);
        RefreshModelMonitorCapsule();
    }

    private void ConfigureEmbeddedMonitorPanel(ModelActivityHub hub)
    {
        if (ModelMonitorPanel is null) return;
        ModelMonitorPanel.Configure(
            hub,
            _academicDrawerSource,
            DataContext as MainWindowViewModel,
            openModelUsage: () => OpenMonitorDestination(MonitorDestination.Settings,
                vm => vm.OpenModelUsageCommand.Execute(null)),
            focusMainChat: () => OpenMonitorDestination(MonitorDestination.Chat, vm =>
            {
                PrepareInboxNavigation(vm);
                vm.ShowAiCommand.Execute(null);
            }),
            closeRequested: CloseModelMonitor,
            openAcademicSettings: () => OpenMonitorDestination(MonitorDestination.Settings, vm => vm.OpenAcademicSettings()),
            openInboxBatch: (groupId, messageIds) => _ = OpenMonitorInboxBatchAsync(groupId, messageIds),
            openDemoInboxBatch: OpenDemoMonitorInbox);
    }

    private void OpenMonitorDestination(MonitorDestination destination, Action<MainWindowViewModel> open)
    {
        if (_closed || !IsModelMonitorOpen || DataContext is not MainWindowViewModel viewModel) return;
        CloseModelMonitor(animate: false);
        CloseAcademicDrawer(animate: false, restoreFocus: false);
        open(viewModel);
        TrackMonitorReturnRoute(viewModel, destination);
    }

    internal async Task OpenMonitorInboxBatchAsync(string groupId, IReadOnlyList<string> messageIds)
    {
        if (_closed || !IsModelMonitorOpen || DataContext is not MainWindowViewModel viewModel ||
            ModelMonitorPanel?.IsDemoMode != false || string.IsNullOrWhiteSpace(groupId) || messageIds.Count == 0) return;
        CloseModelMonitor(animate: false);
        PrepareInboxNavigation(viewModel);
        var navigation = viewModel.NavigateToInboxBatchAsync(groupId, messageIds);
        TrackMonitorReturnRoute(viewModel, MonitorDestination.Inbox, groupId);
        await ScrollAfterInboxNavigationAsync(viewModel, navigation);
    }

    private void OpenDemoMonitorInbox(ModelActivityQqMessageGroup group)
    {
        if (_closed || !IsModelMonitorOpen || IsModelMonitorDemoInboxOpen || ModelMonitorPanel?.IsDemoMode != true ||
            group.MessageIds.Count == 0) return;

        _demoInboxReturnFocus = ModelMonitorPanel.IsKeyboardFocusWithin ? Keyboard.FocusedElement : null;
        ModelMonitorDemoInboxPanel.ShowBatch(group);
        ModelMonitorPanel.Visibility = Visibility.Hidden;
        ModelMonitorDemoInboxPanel.Visibility = Visibility.Visible;
        AcademicDrawer.Reveal(ModelMonitorDemoInboxPanel, offset: 5);
        ModelMonitorDemoInboxPanel.FocusReturnButton();
    }

    private bool ReturnFromDemoMonitorInbox()
    {
        if (!IsModelMonitorDemoInboxOpen) return false;

        ModelMonitorDemoInboxPanel.Visibility = Visibility.Collapsed;
        ModelMonitorDemoInboxPanel.ClearBatch();
        ModelMonitorPanel.Visibility = Visibility.Visible;
        if (_demoInboxReturnFocus is UIElement { IsVisible: true, IsEnabled: true, Focusable: true } previous)
            previous.Focus();
        else
            ModelMonitorPanel.Focus();
        _demoInboxReturnFocus = null;
        return true;
    }

    private void TrackMonitorReturnRoute(MainWindowViewModel viewModel, MonitorDestination destination, string? groupId = null)
    {
        ClearMonitorReturnRoute();
        var route = new MonitorReturnRoute(viewModel, destination, groupId, viewModel.SettingsPageIndex);
        if (!IsMonitorDestinationCurrent(route)) return;
        _monitorReturnRoute = route;
        viewModel.PropertyChanged += OnMonitorDestinationChanged;
        SetValue(CanReturnToModelMonitorPropertyKey, true);
    }

    private bool IsMonitorDestinationCurrent(MonitorReturnRoute route) =>
        !_closed && ReferenceEquals(route.Workspace, DataContext) && (route.Destination switch
        {
            MonitorDestination.Inbox => route.Workspace.IsWorkspaceVisible && route.Workspace.IsInboxMode &&
                (route.Workspace.ActiveConversation is null || route.Workspace.ActiveConversation.GroupId == route.GroupId),
            MonitorDestination.Chat => route.Workspace.IsWorkspaceVisible && route.Workspace.IsAiMode,
            MonitorDestination.Settings => route.Workspace.IsSettingsVisible && route.Workspace.SettingsPageIndex == route.SettingsPage,
            _ => false
        });

    private void OnMonitorDestinationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is MainWindowViewModel viewModel && args.PropertyName is nameof(MainWindowViewModel.IsInboxMode)
            or nameof(MainWindowViewModel.IsAiMode) or nameof(MainWindowViewModel.IsSettingsVisible)
            or nameof(MainWindowViewModel.IsHistoryVisible) or nameof(MainWindowViewModel.SettingsPageIndex)
            or nameof(MainWindowViewModel.ActiveConversation))
        {
            ForActiveChat(viewModel, () =>
            {
                if (_monitorReturnRoute is { } route && !IsMonitorDestinationCurrent(route)) ClearMonitorReturnRoute();
            });
        }
    }

    private void ClearMonitorReturnRoute()
    {
        if (_monitorReturnRoute is not { } route) return;
        _monitorReturnRoute = null;
        route.Workspace.PropertyChanged -= OnMonitorDestinationChanged;
        SetValue(CanReturnToModelMonitorPropertyKey, false);
        if (route.Destination == MonitorDestination.Inbox)
        {
            _inboxNavigationVersion++;
            route.Workspace.ClearInboxMonitorNavigation();
        }
    }

    internal bool ReturnToModelMonitor()
    {
        if (ReturnFromDemoMonitorInbox()) return true;
        if (_monitorReturnRoute is not { } route || !IsMonitorDestinationCurrent(route)) return false;
        ClearMonitorReturnRoute();
        if (route.Destination == MonitorDestination.Settings) route.Workspace.IsSettingsVisible = false;
        OpenModelMonitor();
        return true;
    }

    private void ReturnToModelMonitor_OnClick(object sender, RoutedEventArgs e) => ReturnToModelMonitor();

    private void MonitorAwareSettingsBack_OnClick(object sender, RoutedEventArgs e)
    {
        if (!ReturnToModelMonitor() && DataContext is MainWindowViewModel viewModel)
            viewModel.CloseSettingsCommand.Execute(null);
    }

    internal void OpenModelMonitor()
    {
        if (_closed || ModelMonitorHost is null) return;
        if (ReturnFromDemoMonitorInbox()) return;
        ClearMonitorReturnRoute();
        var opening = !IsModelMonitorOpen;
        if (opening)
        {
            _monitorTransitionRevision++;
            _monitorClosing = false;
            ModelMonitorHost.BeginAnimation(OpacityProperty, null);
            ModelMonitorHost.IsHitTestVisible = true;
            ModelMonitorPanel?.ExitTestMode();
        }
        var hub = _modelActivityHub ?? (ModelActivityHub.Current ??= new ModelActivityHub());
        if (_modelActivityHub is null) ConfigureModelMonitor(hub);
        else ConfigureEmbeddedMonitorPanel(hub);

        if (_academicDrawerOpen) CloseAcademicDrawer(animate: false, restoreFocus: false);
        ModelMonitorHost.Visibility = Visibility.Visible;
        ModelMonitorPanel?.RefreshWorkspaceClip();
        if (opening) AcademicDrawer.Reveal(ModelMonitorHost, offset: 5);
        ModelMonitorPanel?.Focus();
    }

    internal void CloseModelMonitor() => CloseModelMonitor(animate: true);

    private void CloseModelMonitor(bool animate)
    {
        if (ReturnFromDemoMonitorInbox()) return;
        if (ModelMonitorHost is not { Visibility: Visibility.Visible } host || (animate && _monitorClosing)) return;
        var revision = ++_monitorTransitionRevision;
        void Finish()
        {
            if (revision != _monitorTransitionRevision) return;
            host.Visibility = Visibility.Collapsed;
            host.BeginAnimation(OpacityProperty, null);
            _monitorClosing = false;
            ModelMonitorPanel?.ExitTestMode();
        }

        if (!animate || !host.IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            Finish();
            return;
        }

        _monitorClosing = true;
        host.IsHitTestVisible = false;
        var fade = new DoubleAnimation(host.Opacity, 0, TimeSpan.FromMilliseconds(165))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            FillBehavior = FillBehavior.Stop
        };
        fade.Completed += (_, _) => Finish();
        host.BeginAnimation(OpacityProperty, fade);
    }

    private void ModelMonitorCapsule_OnClick(object sender, RoutedEventArgs args)
    {
        if (IsModelMonitorOpen) CloseModelMonitor();
        else OpenModelMonitor();
    }

    private void MainWindow_OnModelMonitorPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt && ReturnToModelMonitor())
            e.Handled = true;
        else if (key == Key.Escape && ReturnFromDemoMonitorInbox())
            e.Handled = true;
        else if (key == Key.Escape && IsModelMonitorOpen && ModelMonitorPanel?.LedgerHasKeyboardFocus != true)
        {
            CloseModelMonitor();
            e.Handled = true;
        }
    }

    private void QueueModelMonitorCapsuleRefresh()
    {
        if (_closed || Dispatcher.HasShutdownStarted) return;
        if (Interlocked.Exchange(ref _monitorCapsuleRefreshQueued, 1) != 0) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _monitorCapsuleRefreshQueued, 0);
            if (!_closed) RefreshModelMonitorCapsule();
        }, DispatcherPriority.Background);
    }

    private void RefreshModelMonitorCapsule()
    {
        if (ModelMonitorCapsuleButton is null || ModelMonitorCapsuleDot is null || ModelMonitorCapsuleText is null)
            return;

        var snapshot = _modelActivityHub?.GetSnapshot();
        var activeCount = snapshot?.ActiveCallCount ?? 0;
        var rateLimited = snapshot?.IsRateLimited == true;

        if (activeCount > 0)
        {
            ModelMonitorCapsuleButton.Background = MonitorCapsuleActiveBg;
            ModelMonitorCapsuleButton.BorderBrush = MonitorCapsuleActiveBorder;
            ModelMonitorCapsuleButton.Foreground = MonitorCapsuleActiveInk;
            ModelMonitorCapsuleDot.Fill = MonitorCapsuleActiveDot;
            ModelMonitorCapsuleText.Text = $"监控 · {activeCount}";
            ModelMonitorCapsuleButton.ToolTip = $"当前有 {activeCount} 路模型调用进行中，点击打开模型监控看板";
            SetMonitorCapsuleDotBreathing(true);
        }
        else if (rateLimited)
        {
            ModelMonitorCapsuleButton.Background = MonitorCapsuleAlertBg;
            ModelMonitorCapsuleButton.BorderBrush = MonitorCapsuleAlertBorder;
            ModelMonitorCapsuleButton.Foreground = MonitorCapsuleAlertInk;
            ModelMonitorCapsuleDot.Fill = MonitorCapsuleAlertDot;
            ModelMonitorCapsuleText.Text = "监控 · 受限";
            ModelMonitorCapsuleButton.ToolTip = snapshot?.RateLimitMessage ?? "模型频率或额度受限，点击打开模型监控查看详情";
            SetMonitorCapsuleDotBreathing(false);
        }
        else
        {
            ModelMonitorCapsuleButton.Background = MonitorCapsuleIdleBg;
            ModelMonitorCapsuleButton.BorderBrush = MonitorCapsuleIdleBorder;
            ModelMonitorCapsuleButton.Foreground = MonitorCapsuleIdleInk;
            ModelMonitorCapsuleDot.Fill = MonitorCapsuleIdleDot;
            ModelMonitorCapsuleText.Text = "监控";
            ModelMonitorCapsuleButton.ToolTip = "打开模型监控看板，实时查看调用上下文与后台状态";
            SetMonitorCapsuleDotBreathing(false);
        }
    }

    private void SetMonitorCapsuleDotBreathing(bool active)
    {
        if (ModelMonitorCapsuleDot is null) return;
        var shouldBreathe = active && IsVisible && SystemParameters.ClientAreaAnimation;
        if (_monitorDotBreathing == shouldBreathe) return;
        _monitorDotBreathing = shouldBreathe;
        if (shouldBreathe)
        {
            var anim = new DoubleAnimation(1.0, 0.32, new Duration(TimeSpan.FromMilliseconds(1600)))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            ModelMonitorCapsuleDot.BeginAnimation(OpacityProperty, anim);
        }
        else
        {
            ModelMonitorCapsuleDot.BeginAnimation(OpacityProperty, null);
            ModelMonitorCapsuleDot.Opacity = 1.0;
        }
    }

    private static SolidColorBrush FreezeMonitorBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
