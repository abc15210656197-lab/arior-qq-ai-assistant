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
    private DispatcherTimer? _monitorCapsuleExpiryTimer;
    private bool _monitorDotBreathing;
    private MonitorReturnRoute? _monitorReturnRoute;
    private FrameworkElement? _monitorDemoDestination;
    private IInputElement? _monitorDemoReturnFocus;

    private enum MonitorDestination { Inbox, Chat, Settings, GroupMemory, PersonalMemory, AcademicDrawer }
    private sealed record MonitorReturnRoute(MainWindowViewModel Workspace, MonitorDestination Destination,
        string? GroupId, int SettingsPage);

    private static readonly DependencyPropertyKey CanReturnToModelMonitorPropertyKey =
        DependencyProperty.RegisterReadOnly(nameof(CanReturnToModelMonitor), typeof(bool), typeof(MainWindow),
            new PropertyMetadata(false));

    public static readonly DependencyProperty CanReturnToModelMonitorProperty = CanReturnToModelMonitorPropertyKey.DependencyProperty;
    public bool CanReturnToModelMonitor => (bool)GetValue(CanReturnToModelMonitorProperty);

    internal bool IsModelMonitorOpen => ModelMonitorHost?.Visibility == Visibility.Visible && !_monitorClosing;
    internal bool IsModelMonitorDemoInboxOpen => IsModelMonitorOpen &&
        ReferenceEquals(_monitorDemoDestination, ModelMonitorDemoInboxPanel);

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
            DataContextChanged += OnModelMonitorDataContextChanged;
            if (DataContext is MainWindowViewModel workspace)
                workspace.PropertyChanged += OnModelMonitorWorkspaceChanged;
            Closed += (_, _) =>
            {
                PreviewKeyDown -= MainWindow_OnModelMonitorPreviewKeyDown;
                DataContextChanged -= OnModelMonitorDataContextChanged;
                if (DataContext is MainWindowViewModel currentWorkspace)
                    currentWorkspace.PropertyChanged -= OnModelMonitorWorkspaceChanged;
                ClearMonitorReturnRoute();
                if (_modelActivityHub is not null) _modelActivityHub.Changed -= QueueModelMonitorCapsuleRefresh;
                _modelActivityHub = null;
                _monitorCapsuleExpiryTimer?.Stop();
                SetMonitorCapsuleDotBreathing(false);
                ModelMonitorPanel?.Detach();
            };
        }
        ConfigureEmbeddedMonitorPanel(hub);
        RefreshModelMonitorCapsule();
    }

    private void OnModelMonitorDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.OldValue is MainWindowViewModel previous)
            previous.PropertyChanged -= OnModelMonitorWorkspaceChanged;
        if (args.NewValue is MainWindowViewModel current)
            current.PropertyChanged += OnModelMonitorWorkspaceChanged;
        ClearMonitorReturnRoute();
        QueueModelMonitorCapsuleRefresh();
    }

    private void OnModelMonitorWorkspaceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MainWindowViewModel.IsAiBusy) or nameof(MainWindowViewModel.RunningChatSessionIds))
            QueueModelMonitorCapsuleRefresh();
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
            openDemoInboxBatch: OpenDemoMonitorInbox,
            openGroupBackground: OpenMonitorGroupBackground,
            openDemoGroupBackground: OpenDemoMonitorGroupBackground,
            openAcademicDrawer: OpenMonitorAcademicDrawer,
            openPersonalMemory: OpenMonitorPersonalMemory);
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
        if (!CanOpenMonitorDemoDestination || group.MessageIds.Count == 0) return;

        ModelMonitorDemoInboxPanel.ShowBatch(group);
        ShowMonitorDemoDestination(ModelMonitorDemoInboxPanel, ModelMonitorDemoInboxPanel.FocusReturnButton);
    }

    internal void OpenMonitorGroupBackground(ModelMonitorGroupBackgroundTarget target)
    {
        if (_closed || !IsModelMonitorOpen || ModelMonitorPanel?.IsDemoMode != false ||
            DataContext is not MainWindowViewModel viewModel) return;
        RememberModelMonitorDestinationFocus();
        if (!OpenMemoryManagementForMonitorGroup(viewModel, target))
        {
            ModelMonitorPanel.ShowGroupBackgroundNavigationNotice($"暂时无法打开「{target.GroupName}」的群聊背景和知识卡。");
            return;
        }

        CloseModelMonitor(animate: false);
        TrackMonitorReturnRoute(viewModel, MonitorDestination.GroupMemory, target.GroupId);
    }

    internal void OpenMonitorAcademicDrawer(string? itemId)
    {
        if (_closed || !IsModelMonitorOpen || ModelMonitorPanel?.IsDemoMode != false ||
            _academicDrawer is null || DataContext is not MainWindowViewModel viewModel) return;
        RememberModelMonitorDestinationFocus();
        CloseModelMonitor(animate: false);
        PrepareInboxNavigation(viewModel);
        if (!viewModel.IsAiMode) viewModel.ShowAiCommand.Execute(null);
        if (!string.IsNullOrWhiteSpace(itemId)) _academicDrawer.FocusItem(itemId);
        OpenAcademicDrawerDirect(() =>
        {
            if (string.IsNullOrWhiteSpace(itemId)) return;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!_closed && _academicDrawerOpen) _academicDrawer?.FocusItem(itemId);
            }, DispatcherPriority.Loaded);
        });
        TrackMonitorReturnRoute(viewModel, MonitorDestination.AcademicDrawer);
    }

    internal void OpenMonitorPersonalMemory()
    {
        if (_closed || !IsModelMonitorOpen || ModelMonitorPanel?.IsDemoMode != false ||
            DataContext is not MainWindowViewModel viewModel) return;
        RememberModelMonitorDestinationFocus();
        CloseModelMonitor(animate: false);
        if (viewModel.IsSettingsVisible) viewModel.IsSettingsVisible = false;
        if (viewModel.IsHistoryVisible) viewModel.IsHistoryVisible = false;
        OpenMemoryManagement(groups: false);
        TrackMonitorReturnRoute(viewModel, MonitorDestination.PersonalMemory);
    }

    private void ClearMonitorReturnRouteIfAcademicDrawer()
    {
        if (_monitorReturnRoute?.Destination == MonitorDestination.AcademicDrawer)
            ClearMonitorReturnRoute();
    }

    private void OpenDemoMonitorGroupBackground(ModelMonitorGroupBackgroundTarget target)
    {
        if (!CanOpenMonitorDemoDestination) return;

        ModelMonitorDemoGroupBackgroundPanel.ShowGroup(target);
        ShowMonitorDemoDestination(ModelMonitorDemoGroupBackgroundPanel,
            ModelMonitorDemoGroupBackgroundPanel.FocusReturnButton);
    }

    private bool CanOpenMonitorDemoDestination => !_closed && IsModelMonitorOpen &&
        _monitorDemoDestination is null && ModelMonitorPanel?.IsDemoMode == true;

    private void ShowMonitorDemoDestination(FrameworkElement destination, Action focus)
    {
        _monitorDemoDestination = destination;
        _monitorDemoReturnFocus = ModelMonitorPanel.IsKeyboardFocusWithin ? Keyboard.FocusedElement : null;
        ModelMonitorPanel.SetDemoDrilldownOpen(true);
        SwapModelMonitorDemoPage(ModelMonitorPanel, destination, Visibility.Hidden);
        focus();
    }

    private bool ReturnFromMonitorDemoDestination()
    {
        if (_monitorDemoDestination is not { } destination) return false;

        _monitorDemoDestination = null;
        ModelMonitorPanel.SetDemoDrilldownOpen(false);
        SwapModelMonitorDemoPage(destination, ModelMonitorPanel, Visibility.Collapsed, () =>
        {
            if (ReferenceEquals(_monitorDemoDestination, destination)) return;
            if (destination is ModelMonitorDemoInbox inbox) inbox.ClearBatch();
            else if (destination is ModelMonitorDemoGroupBackground background) background.ClearGroup();
        });
        if (_monitorDemoReturnFocus is UIElement { IsVisible: true, IsEnabled: true, Focusable: true } previous)
            previous.Focus();
        else
            FocusModelMonitorPage();
        _monitorDemoReturnFocus = null;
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
            MonitorDestination.GroupMemory => route.Workspace.IsWorkspaceVisible && route.Workspace.IsMemoryManagementVisible &&
                (route.Workspace.SelectedMemoryGroupId is null || route.Workspace.SelectedMemoryGroupId == route.GroupId),
            MonitorDestination.PersonalMemory => route.Workspace.IsWorkspaceVisible && route.Workspace.IsMemoryManagementVisible,
            MonitorDestination.AcademicDrawer => route.Workspace.IsWorkspaceVisible && _academicDrawerOpen,
            _ => false
        });

    private void OnMonitorDestinationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is MainWindowViewModel viewModel && args.PropertyName is nameof(MainWindowViewModel.IsInboxMode)
            or nameof(MainWindowViewModel.IsAiMode) or nameof(MainWindowViewModel.IsSettingsVisible)
            or nameof(MainWindowViewModel.IsHistoryVisible) or nameof(MainWindowViewModel.SettingsPageIndex)
            or nameof(MainWindowViewModel.ActiveConversation) or nameof(MainWindowViewModel.IsMemoryManagementVisible)
            or nameof(MainWindowViewModel.SelectedMemoryGroupId))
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
        else if (route.Destination == MonitorDestination.GroupMemory)
        {
            route.Workspace.ClearMonitorGroupMemoryTarget();
            GroupMemoryManagement?.SetMonitorGroupHint(null);
        }
    }

    internal bool ReturnToModelMonitor()
    {
        if (ReturnFromMonitorDemoDestination()) return true;
        if (_monitorReturnRoute is not { } route || !IsMonitorDestinationCurrent(route)) return false;
        if (route.Destination is MonitorDestination.GroupMemory or MonitorDestination.PersonalMemory)
            route.Workspace.IsMemoryManagementVisible = false;
        if (route.Destination == MonitorDestination.AcademicDrawer)
            CloseAcademicDrawer(animate: false, restoreFocus: false);
        ClearMonitorReturnRoute();
        if (route.Destination == MonitorDestination.Settings) route.Workspace.IsSettingsVisible = false;
        OpenModelMonitor(fromDestination: true);
        return true;
    }

    private void ReturnToModelMonitor_OnClick(object sender, RoutedEventArgs e) => ReturnToModelMonitor();

    private void MonitorAwareSettingsBack_OnClick(object sender, RoutedEventArgs e)
    {
        if (!ReturnToModelMonitor() && DataContext is MainWindowViewModel viewModel)
            viewModel.CloseSettingsCommand.Execute(null);
    }

    internal void OpenModelMonitor(bool fromDestination = false)
    {
        if (_closed || ModelMonitorHost is null) return;
        if (ReturnFromMonitorDemoDestination()) return;
        ClearMonitorReturnRoute();
        var opening = !IsModelMonitorOpen;
        if (opening)
            ModelMonitorPanel?.ExitTestMode();
        var hub = _modelActivityHub ?? (ModelActivityHub.Current ??= new ModelActivityHub());
        if (_modelActivityHub is null) ConfigureModelMonitor(hub);
        else ConfigureEmbeddedMonitorPanel(hub);

        if (_academicDrawerOpen) CloseAcademicDrawer(animate: false, restoreFocus: false);
        if (opening) TransitionModelMonitorPage(open: true, animate: true);
        ModelMonitorPanel?.RefreshWorkspaceClip();
        FocusModelMonitorPage(fromDestination);
    }

    internal void CloseModelMonitor() => CloseModelMonitor(animate: true);

    private void CloseModelMonitor(bool animate)
    {
        if (ReturnFromMonitorDemoDestination()) return;
        if (ModelMonitorHost.Visibility != Visibility.Visible || (animate && _monitorClosing)) return;
        DismissModelMonitorHost(animate);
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
        else if (key == Key.Escape && ReturnFromMonitorDemoDestination())
            e.Handled = true;
        else if (key == Key.Escape && IsModelMonitorOpen && ModelMonitorPanel?.LedgerHasKeyboardFocus != true)
        {
            if (ModelMonitorPanel?.TryCloseTopDetailPane() == true)
            {
                e.Handled = true;
                return;
            }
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
        _monitorCapsuleExpiryTimer?.Stop();
        if (ModelMonitorCapsuleButton is null || ModelMonitorCapsuleDot is null || ModelMonitorCapsuleText is null)
            return;

        var status = _modelActivityHub?.GetStatus() ?? default;
        var activeCount = status.ActiveCallCount;

        var localChatActive = !status.IsRateLimited && DataContext is MainWindowViewModel { HasAnyActiveChatQuestion: true };
        if (activeCount > 0 || localChatActive)
        {
            ModelMonitorCapsuleButton.Background = MonitorCapsuleActiveBg;
            ModelMonitorCapsuleButton.BorderBrush = MonitorCapsuleActiveBorder;
            ModelMonitorCapsuleButton.Foreground = MonitorCapsuleActiveInk;
            ModelMonitorCapsuleDot.Fill = MonitorCapsuleActiveDot;
            ModelMonitorCapsuleText.Text = activeCount > 0 ? $"监控 · {activeCount}" : "监控 · 处理中";
            ModelMonitorCapsuleButton.ToolTip = activeCount > 0
                ? $"当前有 {activeCount} 路模型调用进行中，点击打开模型监控看板"
                : "主对话正在本地处理本轮任务，点击打开模型监控看板";
            SetMonitorCapsuleDotBreathing(true);
        }
        else if (status.IsRateLimited)
        {
            ModelMonitorCapsuleButton.Background = MonitorCapsuleAlertBg;
            ModelMonitorCapsuleButton.BorderBrush = MonitorCapsuleAlertBorder;
            ModelMonitorCapsuleButton.Foreground = MonitorCapsuleAlertInk;
            ModelMonitorCapsuleDot.Fill = MonitorCapsuleAlertDot;
            ModelMonitorCapsuleText.Text = "监控 · 受限";
            ModelMonitorCapsuleButton.ToolTip = status.RateLimitMessage ?? "模型频率或额度受限，点击打开模型监控查看详情";
            SetMonitorCapsuleDotBreathing(false);
            if (status.RateLimitRetryAtUtc is { } retryAtUtc)
                ScheduleMonitorCapsuleExpiry(retryAtUtc);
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

    private void ScheduleMonitorCapsuleExpiry(DateTimeOffset retryAtUtc)
    {
        if (_monitorCapsuleExpiryTimer is null)
        {
            _monitorCapsuleExpiryTimer = new DispatcherTimer(DispatcherPriority.Background);
            _monitorCapsuleExpiryTimer.Tick += (_, _) => RefreshModelMonitorCapsule();
        }
        var delayMs = Math.Ceiling((retryAtUtc - DateTimeOffset.UtcNow).TotalMilliseconds);
        _monitorCapsuleExpiryTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(delayMs, 1, int.MaxValue));
        _monitorCapsuleExpiryTimer.Start();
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
