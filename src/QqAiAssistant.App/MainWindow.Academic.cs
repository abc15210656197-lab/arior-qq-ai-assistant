using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private const int AcademicDrawerCoveredMilliseconds = 370;
    private const int AcademicDrawerOpenMilliseconds = 455;
    private const int AcademicDrawerCloseLeadMilliseconds = 65;
    private const int AcademicDrawerCloseMilliseconds = 240;
    private AcademicDrawer? _academicDrawer;
    private IAcademicDrawerSource? _academicDrawerSource;
    private readonly DispatcherTimer _academicSchedulePeekClock = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMinutes(1) };
    private AcademicSchedulePeekRow[] _academicSchedulePeekRows = [];
    private int _academicSchedulePeekRefreshQueued;
    private AcademicSchedulePeekRefresh? _academicSchedulePeekRefresh;
    private bool _academicDrawerOpen;
    private int _academicDrawerTransition;
    private RectangleGeometry? _academicDrawerReveal;
    private GeometryDrawing? _academicDrawerPeekDrawing;
    private DrawingGroup? _academicDrawerPeekBody;
    private GeometryDrawing? _academicDrawerFixedEdge;
    private Rect _academicDrawerPeekRest = Rect.Empty;
    private (Rect Crop, BitmapSource Image)? _academicDrawerPeekSnapshot;
    private bool _academicDrawerWarmupQueued;
    private bool _academicPeekEntrancePending;
    private bool _academicPeekMoving;
    private int _academicPeekMotionVersion;

    internal void ConfigureAcademicDrawer(IAcademicDrawerSource source, ClientPreferences? preferences = null, bool chatWindowOnly = false)
    {
        if (_academicDrawer is not null) _academicDrawer.Detach();
        var replaced = _academicDrawerSource is { } previous && !ReferenceEquals(previous, source);
        if (_academicDrawerSource is not null) _academicDrawerSource.Changed -= QueueAcademicSchedulePeekRefresh;
        else
        {
            _academicSchedulePeekClock.Tick += (_, _) =>
            {
                _academicSchedulePeekClock.Stop();
                RefreshAcademicSchedulePeek();
                RestartAcademicSchedulePeekClock();
            };
            AcademicDrawerLayer.SizeChanged += (_, args) => UpdateAcademicDrawerWorkspaceClip(args.NewSize);
            AcademicSchedulePeek.SizeChanged += (_, _) => QueueAcademicDrawerWarmup();
            Closed += (_, _) =>
            {
                _academicDrawer?.Detach();
                GroupMemoryManagement.Detach();
                _academicSchedulePeekClock.Stop();
                if (_academicDrawerSource is { } attached) attached.Changed -= QueueAcademicSchedulePeekRefresh;
                _academicDrawerSource = null;
                ResetAcademicPeekMotion();
            };
        }
        _academicDrawerSource = source;
        if (!chatWindowOnly) GroupMemoryManagement.Configure(source, preferences);
        source.Changed += QueueAcademicSchedulePeekRefresh;
        QueueAcademicSettingsRefresh();
        _academicDrawer = new AcademicDrawer(source, preferences, chatWindowOnly, readInitialSnapshotInBackground: true);
        _academicDrawer.TimetableVisibilityChanged += QueueAcademicSchedulePeekRefresh;
        _academicDrawer.CloseRequested += () => CloseAcademicDrawer();
        _academicDrawer.ReturnToModelMonitorRequested += () => ReturnToModelMonitor();
        _academicDrawer.AcademicSettingsRequested += () =>
        {
            if (DataContext is not MainWindowViewModel viewModel) return;
            CloseAcademicDrawer(animate: false, restoreFocus: false);
            viewModel.OpenAcademicSettings();
        };
        AcademicDrawerHost.Content = _academicDrawer;
        ConfigureAcademicSidebar(_academicDrawer.SidebarContent);
        UpdateAcademicDrawerWorkspaceClip(AcademicDrawerLayer.RenderSize);
        AcademicSchedulePeek.Visibility = Visibility.Visible;
        // The rows are now read off the UI thread: never leave another account's items on screen meanwhile.
        if (replaced) ApplyAcademicSchedulePeekRows([]);
        RefreshAcademicSchedulePeek();
        RefreshShellUndoRedoState();
    }

    private int _shellUndoRedoVersion;
    private bool _shellUndoRedoBusy;

    private void RefreshShellUndoRedoState()
    {
        if (_closed || _academicDrawerSource is not { } source)
        {
            ApplyShellUndoRedoState(null);
            return;
        }
        var version = ++_shellUndoRedoVersion;
        _ = Task.Run(() =>
        {
            try { return source.GetScheduleSnapshot().Workflow?.UndoState; }
            catch { return null; }
        }).ContinueWith(task =>
        {
            if (_closed || Dispatcher.HasShutdownStarted) return;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (_closed || version != _shellUndoRedoVersion) return;
                ApplyShellUndoRedoState(task.IsCompletedSuccessfully ? task.Result : null);
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private void ApplyShellUndoRedoState(AcademicUndoState? state)
    {
        if (ShellUndoButton is null || ShellRedoButton is null) return;
        ShellUndoButton.IsEnabled = !_shellUndoRedoBusy && state?.CanUndo == true;
        ShellRedoButton.IsEnabled = !_shellUndoRedoBusy && state?.CanRedo == true;
        ShellUndoButton.ToolTip = state is { CanUndo: true, UndoLabel: { Length: > 0 } undoLabel }
            ? $"撤回：{undoLabel}（Ctrl+Z）" : "暂无可撤回的操作（Ctrl+Z）";
        ShellRedoButton.ToolTip = state is { CanRedo: true, RedoLabel: { Length: > 0 } redoLabel }
            ? $"重做：{redoLabel}（Ctrl+Y）" : "暂无可重做的操作（Ctrl+Y）";
    }

    private async void ShellUndo_OnClick(object sender, RoutedEventArgs args) => await ExecuteShellUndoRedoAsync(isUndo: true);

    private async void ShellRedo_OnClick(object sender, RoutedEventArgs args) => await ExecuteShellUndoRedoAsync(isUndo: false);

    private void MainWindow_OnUndoRedoPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (_closed || _shellUndoRedoBusy || Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;
        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.Control && args.Key == Key.Z)
        {
            if (ShellUndoButton.IsEnabled)
            {
                args.Handled = true;
                _ = ExecuteShellUndoRedoAsync(isUndo: true);
            }
        }
        else if ((mods == ModifierKeys.Control && args.Key == Key.Y) ||
                 (mods == (ModifierKeys.Control | ModifierKeys.Shift) && args.Key == Key.Z))
        {
            if (ShellRedoButton.IsEnabled)
            {
                args.Handled = true;
                _ = ExecuteShellUndoRedoAsync(isUndo: false);
            }
        }
    }

    private async Task ExecuteShellUndoRedoAsync(bool isUndo)
    {
        if (_closed || _shellUndoRedoBusy || _academicDrawerSource is not { } source) return;
        _shellUndoRedoBusy = true;
        ShellUndoButton.IsEnabled = false;
        ShellRedoButton.IsEnabled = false;
        var applied = false;
        try
        {
            var label = isUndo ? await source.UndoAsync() : await source.RedoAsync();
            applied = label is not null;
            if (_closed) return;
            if (_academicDrawer is { } drawer)
                await drawer.SyncAfterExternalUndoRedoAsync();
            RefreshAcademicSchedulePeek();
        }
        catch (Exception)
        {
            if (_closed) return;
            var action = isUndo ? "撤回" : "重做";
            var message = applied ? $"已{action}，列表暂时无法刷新。"
                : $"{action}未完成。请刷新后核对卡片的最新内容。";
            if (_academicDrawerOpen && _academicDrawer is { } drawer) drawer.SetActionError(message);
            else if (DataContext is MainWindowViewModel viewModel) viewModel.ReportAcademicActionError(message);
        }
        finally
        {
            if (!_closed)
            {
                _shellUndoRedoBusy = false;
                RefreshShellUndoRedoState();
            }
        }
    }

    private void PrepareAcademicPeekEntrance()
    {
        if (_closed || _academicDrawerSource is null || !SystemParameters.ClientAreaAnimation) return;
        ResetAcademicPeekMotion();
        AcademicSchedulePeekEntranceOffset.X = AcademicPeekTravel;
        _academicPeekEntrancePending = _academicPeekMoving = true;
        AcademicSchedulePeek.IsHitTestVisible = false;
    }

    internal void PlayNewChatAcademicPeek()
    {
        if (_chatViewModel is not { IsChatEmpty: true }) return;
        PrepareAcademicPeekEntrance();
        if (!_academicPeekEntrancePending) return;
        var version = _academicPeekMotionVersion;
        // The host changed DataContext. Let the empty-chat visibility binding catch up
        // while the peek is staged beyond the right edge.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (version == _academicPeekMotionVersion) PlayAcademicPeekEntrance();
        }, DispatcherPriority.Loaded);
    }

    private double AcademicPeekTravel => Math.Max(0, AcademicSchedulePeek.Width - AcademicSchedulePeekOffset.X);

    private void PlayAcademicPeekEntrance()
    {
        if (!_academicPeekEntrancePending) return;
        _academicPeekEntrancePending = false;
        var offset = AcademicSchedulePeekEntranceOffset;
        if (_closed || _academicDrawerSource is null || !AcademicSchedulePeek.IsVisible ||
            !SystemParameters.ClientAreaAnimation || offset.X <= 0)
        {
            ResetAcademicPeekMotion();
            return;
        }

        RefreshAcademicSchedulePeek();
        AnimateAcademicPeek(CreateAcademicPeekSlide(offset.X));
    }

    private void PlayFirstQuestionAcademicPeekExit()
    {
        if (_closed || _academicDrawerSource is null || !ConversationStage.IsVisible || _academicDrawerOpen ||
            AcademicSchedulePeek.Visibility != Visibility.Visible || !SystemParameters.ClientAreaAnimation) return;
        var from = AcademicSchedulePeekEntranceOffset.X;
        var to = AcademicPeekTravel;
        if (from >= to)
        {
            ResetAcademicPeekMotion();
            return;
        }

        // Composer state already hides the idle peek. Keep this layer visible only while it slides out.
        AcademicSchedulePeekLayer.Visibility = Visibility.Visible;
        _academicPeekEntrancePending = false;
        AnimateAcademicPeek(CreateAcademicPeekExit(from, to));
    }

    private void AnimateAcademicPeek(DoubleAnimation slide)
    {
        var version = ++_academicPeekMotionVersion;
        _academicPeekMoving = true;
        AcademicSchedulePeek.IsHitTestVisible = false;
        var offset = AcademicSchedulePeekEntranceOffset;
        offset.X = slide.To.GetValueOrDefault();
        slide.Completed += (_, _) =>
        {
            if (version == _academicPeekMotionVersion) ResetAcademicPeekMotion();
        };
        offset.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    internal static DoubleAnimation CreateAcademicPeekSlide(double exposedWidth) =>
        new(exposedWidth, 0, TimeSpan.FromMilliseconds(330))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };

    internal static DoubleAnimation CreateAcademicPeekExit(double currentOffset, double exposedWidth) =>
        new(currentOffset, exposedWidth, TimeSpan.FromMilliseconds(245))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            FillBehavior = FillBehavior.Stop
        };

    private void ResetAcademicPeekMotion()
    {
        ++_academicPeekMotionVersion;
        AcademicSchedulePeekLayer.ClearValue(VisibilityProperty);
        AcademicSchedulePeekEntranceOffset.BeginAnimation(TranslateTransform.XProperty, null);
        AcademicSchedulePeekEntranceOffset.X = 0;
        _academicPeekEntrancePending = _academicPeekMoving = false;
        AcademicSchedulePeek.ClearValue(IsHitTestVisibleProperty);
        if (!_closed && _academicDrawerSource is not null) QueueAcademicDrawerWarmup();
    }

    private void AcademicSchedulePeek_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is true)
        {
            QueueAcademicSchedulePeekRefresh();
            QueueAcademicDrawerWarmup();
            RestartAcademicSchedulePeekClock();
        }
        else _academicSchedulePeekClock.Stop();
    }

    private void RestartAcademicSchedulePeekClock()
    {
        if (_closed || !AcademicSchedulePeek.IsVisible) return;
        _academicSchedulePeekClock.Interval = AcademicScheduleClock.UntilNextMinute(DateTimeOffset.UtcNow);
        _academicSchedulePeekClock.Start();
    }

    private void QueueAcademicSchedulePeekRefresh()
    {
        if (Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _academicSchedulePeekRefreshQueued, 1) != 0)
            return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _academicSchedulePeekRefreshQueued, 0);
            QueueAcademicSettingsRefresh();
            RefreshAcademicSchedulePeek();
            RefreshShellUndoRedoState();
        }, DispatcherPriority.Background);
    }

    // The snapshot is read off the UI thread: GetSnapshot waits on the workflow lock, which froze the window here.
    private void RefreshAcademicSchedulePeek() =>
        (_academicSchedulePeekRefresh ??= new AcademicSchedulePeekRefresh(Dispatcher, CurrentAcademicSchedulePeekSource,
            () => _academicDrawer?.ShowTimetable ?? true, ApplyAcademicSchedulePeekRows)).Request();

    // Null while the peek is not on screen or the drawer covers it; the next show, close or change requests again.
    private IAcademicDrawerSource? CurrentAcademicSchedulePeekSource() =>
        _academicDrawerOpen || _academicDrawerReveal is not null || !AcademicSchedulePeek.IsVisible ? null : _academicDrawerSource;

    private void ApplyAcademicSchedulePeekRows(AcademicSchedulePeekRow[] rows)
    {
        if (_academicSchedulePeekRows.SequenceEqual(rows)) return;
        _academicSchedulePeekRows = rows;
        AcademicSchedulePeekRows.ItemsSource = rows;
        _academicDrawerPeekSnapshot = null;
        QueueAcademicDrawerWarmup();
    }

    /// <summary>
    /// Reads the snapshot and builds the peek rows on the thread pool, then applies them on the UI thread only while
    /// the peek still shows the same source and no newer request was made. One read runs at a time; requests made
    /// during it cause exactly one more read.
    /// </summary>
    internal sealed class AcademicSchedulePeekRefresh(Dispatcher dispatcher, Func<IAcademicDrawerSource?> currentSource,
        Func<bool> showTimetable, Action<AcademicSchedulePeekRow[]> apply)
    {
        private int _revision;
        private bool _reading;

        /// <summary>The latest read; completes once its rows were applied or dropped.</summary>
        internal Task Pending { get; private set; } = Task.CompletedTask;

        internal void Request()
        {
            if (currentSource() is null) return;
            _revision++;
            if (_reading) return;
            Pending = ReadAsync();
        }

        private async Task ReadAsync()
        {
            _reading = true;
            try
            {
                int revision;
                do
                {
                    revision = _revision;
                    if (currentSource() is not { } source) return;
                    var timetable = showTimetable();
                    var rows = await new OffDispatcherRead<AcademicSchedulePeekRow[]>(() =>
                        BuildAcademicSchedulePeekRows(source.GetScheduleSnapshot(), DateTimeOffset.UtcNow, timetable), dispatcher);
                    if (revision != _revision) continue;
                    // Opened, hidden or reconfigured meanwhile, or the read failed: keep the rows already shown.
                    if (rows is null || !ReferenceEquals(currentSource(), source)) return;
                    apply(rows);
                }
                while (revision != _revision);
            }
            catch (Exception) { /* Keep the rows already shown. The next change or minute retries. */ }
            finally { _reading = false; }
        }
    }

    internal static AcademicSchedulePeekRow[] BuildAcademicSchedulePeekRows(AcademicDrawerSnapshot snapshot, DateTimeOffset instant,
        bool showTimetable = true)
    {
        var (today, time) = AcademicScheduleClock.BeijingNow(instant);
        var dayCount = Math.Min(7, DateOnly.MaxValue.DayNumber - today.DayNumber + 1);
        var end = today.AddDays(dayCount - 1);
        var byDate = AcademicDrawer.WeekCalendarItems(AcademicDrawer.PlacedCalendarItems(snapshot),
                today, end, today, time, showTimetable: showTimetable, includePastTimetable: false)
            .ToLookup(item => item.Value.Date.GetValueOrDefault());
        return Enumerable.Range(0, dayCount).Select(offset =>
        {
            var date = today.AddDays(offset);
            var agenda = byDate[date];
            var count = agenda.Count();
            var first = agenda.OrderBy(item => item.Value.Time ?? TimeOnly.MaxValue)
                .ThenBy(AcademicItemTitle.Display, StringComparer.CurrentCulture).FirstOrDefault();
            return new AcademicSchedulePeekRow(offset == 0 ? "今天" : BeijingTime.Weekday(date.DayOfWeek),
                date.ToString("M/d", CultureInfo.InvariantCulture),
                count == 0 ? "—" : count > 99 ? "99+" : $"{count}项",
                first is null ? "暂无事项" : (first.Status == AcademicItemStatus.Review ? "待确认 · " : "") + AcademicItemTitle.Display(first),
                offset == 0);
        }).ToArray();
    }

    private void FocusAcademicItemFromChat(string itemId)
    {
        if (_closed || _academicDrawer is null || string.IsNullOrWhiteSpace(itemId)) return;
        if (DataContext is MainWindowViewModel vm && !vm.IsAiMode) vm.ShowAiCommand.Execute(null);
        OpenAcademicDrawerDirect(() =>
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!_closed && _academicDrawerOpen) _academicDrawer?.FocusItem(itemId);
            }, DispatcherPriority.Loaded));
    }

    // From memory management: current matters live in the schedule, so the page closes and the drawer opens.
    private void OpenScheduleFromMemory()
    {
        if (_closed || _academicDrawer is null || DataContext is not MainWindowViewModel viewModel) return;
        viewModel.CloseMemoryManagementCommand.Execute(null);
        if (!viewModel.IsAiMode) viewModel.ShowAiCommand.Execute(null);
        OpenAcademicDrawerDirect();
    }

    private void OpenAcademicDrawerDirect(Action? afterOpened = null)
    {
        // On non-empty chats AcademicDrawerLayer's style collapses it; temporarily elevate local visibility
        // while the drawer is opened directly, and restore style control on close.
        if (!AcademicDrawerLayer.IsVisible) AcademicDrawerLayer.Visibility = Visibility.Visible;
        if (_academicDrawerOpen || AcademicDrawerHost.Visibility == Visibility.Visible)
        {
            afterOpened?.Invoke();
            return;
        }
        CloseComposerMenus();
        _academicDrawerOpen = true;
        AnimateAcademicDrawer(opening: true, () =>
        {
            AcademicSchedulePeek.Visibility = Visibility.Hidden;
            afterOpened?.Invoke();
        });
        if (!SystemParameters.ClientAreaAnimation) SetAcademicSidebarOpen(true, animate: false);
        else _ = Dispatcher.InvokeAsync(() =>
        {
            if (_academicDrawerOpen) SetAcademicSidebarOpen(true);
        }, DispatcherPriority.Background);
    }

    private void AcademicSchedulePeek_OnClick(object sender, RoutedEventArgs args)
    {
        if (_academicDrawer is null || _academicPeekMoving || _academicDrawerOpen ||
            AcademicDrawerHost.Visibility == Visibility.Visible) return;
        var openedFromKeyboard = InputManager.Current.MostRecentInputDevice is KeyboardDevice;
        CloseComposerMenus();
        _academicDrawerOpen = true;
        AnimateAcademicDrawer(opening: true, () =>
        {
            AcademicSchedulePeek.Visibility = Visibility.Hidden;
            if (!openedFromKeyboard) return;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (_academicDrawerOpen && AcademicDrawerHost.IsHitTestVisible)
                    _academicDrawer.FocusCloseButton();
            }, DispatcherPriority.Input);
        });
        if (!SystemParameters.ClientAreaAnimation) SetAcademicSidebarOpen(true, animate: false);
        else _ = Dispatcher.InvokeAsync(() =>
        {
            if (_academicDrawerOpen) SetAcademicSidebarOpen(true);
        }, DispatcherPriority.Background);
    }

    private void AcademicDrawerLayer_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is false && _academicDrawer is not null)
            CloseAcademicDrawer(animate: false, restoreFocus: false);
    }

    private void CloseAcademicDrawer(bool animate = true, bool restoreFocus = true)
    {
        if (!_academicDrawerOpen && (animate || AcademicDrawerHost.Visibility != Visibility.Visible)) return;
        _academicDrawerOpen = false;
        ClearMonitorReturnRouteIfAcademicDrawer();
        restoreFocus = restoreFocus && InputManager.Current.MostRecentInputDevice is KeyboardDevice;
        SetAcademicSidebarOpen(false, animate && AcademicDrawerLayer.IsVisible);
        AcademicSchedulePeek.Visibility = Visibility.Visible;
        void Finish()
        {
            AcademicDrawerHost.Visibility = Visibility.Hidden;
            AcademicDrawerLayer.ClearValue(VisibilityProperty);
            QueueAcademicSchedulePeekRefresh();
            QueueAcademicDrawerWarmup();
            if (restoreFocus && AcademicSchedulePeek.IsVisible) AcademicSchedulePeek.Focus();
        }
        if (animate && AcademicDrawerLayer.IsVisible)
            AnimateAcademicDrawer(opening: false, Finish);
        else
        {
            _academicDrawerTransition++;
            ResetAcademicDrawerMotion();
            Finish();
        }
    }

    private Rect AcademicSchedulePeekBounds(Rect workspace)
    {
        if (!AcademicSchedulePeekLayer.IsVisible) return Rect.Empty;
        var preview = AcademicSchedulePeek.TransformToVisual(AcademicDrawerLayer)
            .TransformBounds(new Rect(AcademicSchedulePeek.RenderSize));
        var viewport = AcademicSchedulePeekLayer.TransformToVisual(AcademicDrawerLayer)
            .TransformBounds(new Rect(AcademicSchedulePeekLayer.RenderSize));
        return Rect.Intersect(Rect.Intersect(preview, viewport), workspace);
    }

    private void AnimateAcademicDrawer(bool opening, Action finished)
    {
        var transition = ++_academicDrawerTransition;
        var workspace = new Rect(AcademicDrawerLayer.RenderSize);
        var peek = AcademicSchedulePeekBounds(workspace);
        if (!SystemParameters.ClientAreaAnimation)
        {
            if (opening) ShowAcademicDrawerContent(AcademicDrawerHost);
            ResetAcademicDrawerMotion();
            finished();
            return;
        }
        if (peek.IsEmpty || peek.Width <= 0 || peek.Height <= 0)
        {
            AnimateAcademicDrawerFallback(opening, transition, finished);
            return;
        }

        // The table fills the already arranged workspace. Only the moving paper needs geometry.
        var peekOutline = peek;
        if (Math.Abs(peek.Right - workspace.Right) < 1)
            peekOutline.Width += 14; // The preview is cut off at the window's right edge.
        var from = _academicDrawerReveal?.Rect ?? (opening ? peekOutline : workspace);
        var to = opening ? workspace : peekOutline;
        var peekRadius = (AcademicSchedulePeek.Template?.FindName("ScheduleSurface", AcademicSchedulePeek) as Border)
            ?.CornerRadius.TopLeft ?? 13;
        var initialRadius = opening ? peekRadius : 0;
        var reveal = _academicDrawerReveal ??= new RectangleGeometry(from, initialRadius, initialRadius);
        reveal.BeginAnimation(RectangleGeometry.RectProperty, null);
        reveal.Rect = from;

        var previewOpacity = _academicDrawerPeekBody?.Opacity ?? (opening ? 1 : 0);
        _academicDrawerPeekDrawing ??= CreateAcademicPeekDrawing(peek);
        var preview = _academicDrawerPeekDrawing?.Geometry as RectangleGeometry;
        if (preview is not null && _academicDrawerPeekRest.IsEmpty)
            _academicDrawerPeekRest = preview.Rect;
        if (preview is not null && !opening && previewOpacity == 0)
        {
            var offset = _academicDrawerPeekRest.Location - peek.Location;
            preview.Rect = new Rect(from.Location + offset, _academicDrawerPeekRest.Size);
        }
        var previewBody = _academicDrawerPeekBody = new DrawingGroup { ClipGeometry = reveal, Opacity = previewOpacity };
        if (_academicDrawerPeekDrawing is not null) previewBody.Children.Add(_academicDrawerPeekDrawing);

        var drawing = new DrawingGroup
        {
            Children =
            {
                new GeometryDrawing((Brush)FindResource("AcademicGoldPaper"), null, reveal),
                previewBody
            }
        };
        AcademicDrawerMotion.ShowDrawing(drawing);
        AcademicDrawerMotion.Visibility = Visibility.Visible;
        ShowAcademicDrawerEdge(AcademicDrawerLayer.Clip, reveal);
        AcademicSchedulePeek.Opacity = 0;
        AcademicDrawerHost.IsHitTestVisible = false;
        KeyboardNavigation.SetTabNavigation(AcademicDrawerHost, KeyboardNavigationMode.None);
        AcademicDrawerLayer.Background = Brushes.Transparent;

        var outline = opening ? AcademicDrawerPop(from, to) : AcademicDrawerContract(from, to);
        if (preview is not null)
        {
            var previewNow = preview.Rect;
            preview.BeginAnimation(RectangleGeometry.RectProperty, null);
            preview.Rect = previewNow;
            var body = outline.Clone();
            var inset = previewNow.Location - from.Location;
            foreach (RectKeyFrame frame in body.KeyFrames)
                frame.Value = new Rect(frame.Value.Location + inset, previewNow.Size);
            if (!opening) body.KeyFrames[^1].Value = _academicDrawerPeekRest;
            preview.BeginAnimation(RectangleGeometry.RectProperty, body);
        }

        previewBody.BeginAnimation(DrawingGroup.OpacityProperty,
            AcademicDrawerFade(previewOpacity, opening ? 0 : 1, opening ? 65 : 100, opening ? 140 : 110));
        if (!opening && AcademicDrawerHost.Visibility == Visibility.Visible)
        {
            var hostOpacity = AcademicDrawerHost.Opacity;
            AcademicDrawerHost.BeginAnimation(OpacityProperty,
                AcademicDrawerFade(hostOpacity, 0, 0, AcademicDrawerCloseLeadMilliseconds));
        }
        var corner = AcademicDrawerFade(reveal.RadiusX, opening ? 0 : peekRadius, 0,
            opening ? AcademicDrawerOpenMilliseconds : AcademicDrawerCloseMilliseconds);
        reveal.BeginAnimation(RectangleGeometry.RadiusXProperty, corner);
        reveal.BeginAnimation(RectangleGeometry.RadiusYProperty, corner);

        outline.Completed += (_, _) =>
        {
            if (transition != _academicDrawerTransition) return;
            if (!opening)
            {
                Finish();
                return;
            }

            // Mount and measure the interactive list only after the moving paper has settled.
            AcademicDrawerHost.Opacity = 0;
            ShowAcademicDrawerContent(AcademicDrawerHost);
            var fade = AcademicDrawerFade(0, 1, 0, 115);
            fade.Completed += (_, _) => Finish();
            AcademicDrawerHost.BeginAnimation(OpacityProperty, fade);
        };
        reveal.BeginAnimation(RectangleGeometry.RectProperty, outline);

        void Finish()
        {
            if (transition != _academicDrawerTransition) return;
            ResetAcademicDrawerMotion();
            finished();
        }
    }

    internal static void ShowAcademicDrawerContent(ContentControl host)
    {
        var drawer = host.Content as AcademicDrawer;
        var wasVisible = drawer?.IsVisible == true;
        host.Visibility = Visibility.Visible;
        // Normally the drawer's IsVisibleChanged reapplies the clock and requests a fresh read.
        // A reversed close or a still-hidden workspace has no such transition.
        if (wasVisible || !host.IsVisible) drawer?.ShowPreparedSnapshot();
    }

    private Rect BoundsInAcademicDrawer(FrameworkElement visual) =>
        visual.TransformToVisual(AcademicDrawerLayer).TransformBounds(new Rect(visual.RenderSize));

    private void UpdateAcademicDrawerWorkspaceClip(Size size)
    {
        var clip = CreateAcademicWorkspaceClip(size);
        AcademicDrawerLayer.Clip = clip;
        if (_academicDrawerFixedEdge is not null) _academicDrawerFixedEdge.Geometry = clip;
        QueueAcademicDrawerWarmup();
    }

    private void ShowAcademicDrawerEdge(Geometry? workspace, Geometry? paper = null)
    {
        if (workspace is null)
        {
            _academicDrawerFixedEdge = null;
            AcademicDrawerEdge.ShowDrawing(null);
            AcademicDrawerEdge.Visibility = Visibility.Collapsed;
            return;
        }

        var pen = new Pen((Brush)FindResource("AcademicGoldFrame"), 2);
        var fixedEdge = _academicDrawerFixedEdge = new GeometryDrawing(null, pen, workspace);
        Drawing drawing = fixedEdge;
        if (paper is not null)
        {
            // The moving stroke covers the paper edge; the fixed stroke shows through
            // only where the paper has reached the workspace boundary.
            drawing = new DrawingGroup
            {
                Children =
                {
                    new GeometryDrawing(null, pen, paper),
                    new DrawingGroup { ClipGeometry = paper, Children = { fixedEdge } }
                }
            };
        }
        AcademicDrawerEdge.ShowDrawing(drawing);
        AcademicDrawerEdge.Visibility = Visibility.Visible;
    }

    internal static Geometry CreateAcademicWorkspaceClip(Size size)
    {
        // The main workspace rounds only its inner top-left corner.
        var radius = Math.Min(16, Math.Min(size.Width, size.Height));
        var clip = new StreamGeometry();
        using (var path = clip.Open())
        {
            path.BeginFigure(new Point(0, radius), isFilled: true, isClosed: true);
            path.ArcTo(new Point(radius, 0), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            path.LineTo(new Point(size.Width, 0), true, false);
            path.LineTo(new Point(size.Width, size.Height), true, false);
            path.LineTo(new Point(0, size.Height), true, false);
        }
        clip.Freeze();
        return clip;
    }

    private void QueueAcademicDrawerWarmup()
    {
        if (_academicDrawerWarmupQueued || Dispatcher.HasShutdownStarted) return;
        _academicDrawerWarmupQueued = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            _academicDrawerWarmupQueued = false;
            if (_closed || _academicPeekMoving || _academicDrawerOpen || _academicDrawerReveal is not null || !AcademicSchedulePeek.IsVisible ||
                _academicDrawer is null || !SystemParameters.ClientAreaAnimation) return;
            // Hidden retains the first layout pass without presenting or enabling the list.
            if (AcademicDrawerHost.Visibility == Visibility.Collapsed) AcademicDrawerHost.Visibility = Visibility.Hidden;
            PrepareAcademicPeekSnapshot();
        }, DispatcherPriority.ContextIdle);
    }

    private void PrepareAcademicPeekSnapshot()
    {
        if (AcademicSchedulePeek.Content is not FrameworkElement content) return;
        var crop = AcademicPeekCrop(content, AcademicSchedulePeekBounds(new Rect(AcademicDrawerLayer.RenderSize)), out _);
        if (crop.IsEmpty || _academicDrawerPeekSnapshot is { } current && current.Crop == crop) return;
        var dpi = VisualTreeHelper.GetDpi(content);
        var visual = new DrawingVisual();
        using (var paint = visual.RenderOpen())
            paint.DrawRectangle(CreateAcademicPeekBrush(content, crop), null, new Rect(crop.Size));
        var image = new RenderTargetBitmap((int)Math.Ceiling(crop.Width * dpi.DpiScaleX),
            (int)Math.Ceiling(crop.Height * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        image.Render(visual);
        image.Freeze();
        _academicDrawerPeekSnapshot = (crop, image);
    }

    private Rect AcademicPeekCrop(FrameworkElement content, Rect peek, out Rect visible)
    {
        var full = BoundsInAcademicDrawer(content);
        visible = Rect.Intersect(full, peek);
        return visible.IsEmpty || visible.Width <= 0 || visible.Height <= 0 ? Rect.Empty :
            new Rect(new Point(visible.Left - full.Left, visible.Top - full.Top), visible.Size);
    }

    private static VisualBrush CreateAcademicPeekBrush(Visual content, Rect crop) =>
        new(content)
        {
            AutoLayoutContent = false,
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = crop,
            Stretch = Stretch.Fill
        };

    private GeometryDrawing? CreateAcademicPeekDrawing(Rect peek)
    {
        if (AcademicSchedulePeek.Content is not FrameworkElement content) return null;
        var crop = AcademicPeekCrop(content, peek, out var visible);
        if (crop.IsEmpty) return null;
        Brush brush = _academicDrawerPeekSnapshot is { } prepared && prepared.Crop == crop
            ? new ImageBrush(prepared.Image) { Stretch = Stretch.Fill }
            : CreateAcademicPeekBrush(content, crop);
        return new GeometryDrawing(brush, null, new RectangleGeometry(visible));
    }

    private static DoubleAnimation AcademicDrawerFade(double from, double to, int delay, int duration) =>
        new(from, to, TimeSpan.FromMilliseconds(duration))
        {
            BeginTime = TimeSpan.FromMilliseconds(delay),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };

    internal static RectAnimationUsingKeyFrames AcademicDrawerPop(Rect from, Rect to)
    {
        var lift = from;
        lift.Inflate(12, 8);
        lift.Offset(-12, -14);
        var overshoot = to;
        overshoot.Inflate(13, 9);
        return new RectAnimationUsingKeyFrames
        {
            KeyFrames =
            {
                new DiscreteRectKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new EasingRectKeyFrame(lift, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(55)),
                    new CubicEase { EasingMode = EasingMode.EaseOut }),
                new SplineRectKeyFrame(overshoot, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(AcademicDrawerCoveredMilliseconds)),
                    new KeySpline(0.24, 0.20, 0.44, 0.86)),
                new EasingRectKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(AcademicDrawerOpenMilliseconds)),
                    new CubicEase { EasingMode = EasingMode.EaseOut })
            }
        };
    }

    private static RectAnimationUsingKeyFrames AcademicDrawerContract(Rect from, Rect to) =>
        new()
        {
            KeyFrames =
            {
                new DiscreteRectKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new DiscreteRectKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(AcademicDrawerCloseLeadMilliseconds))),
                new EasingRectKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(AcademicDrawerCloseMilliseconds)),
                    new CubicEase { EasingMode = EasingMode.EaseInOut })
            }
        };

    private void AnimateAcademicDrawerFallback(bool opening, int transition, Action finished)
    {
        if (opening)
        {
            ShowAcademicDrawerContent(AcademicDrawerHost);
            ResetAcademicDrawerMotion();
            ShowAcademicDrawerEdge(AcademicDrawerLayer.Clip);
            var shift = new TranslateTransform();
            AcademicDrawerHost.RenderTransform = shift;
            AcademicDrawerHost.Opacity = 1;
            AcademicDrawerEdge.Opacity = 1;
            var duration = TimeSpan.FromMilliseconds(220);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var fade = new DoubleAnimation(0, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
            fade.Completed += (_, _) => Finish();
            AcademicDrawerHost.BeginAnimation(OpacityProperty, fade);
            AcademicDrawerEdge.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            });
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            });
        }
        else
        {
            if (AcademicDrawerHost.Visibility != Visibility.Visible)
            {
                ResetAcademicDrawerMotion();
                finished();
                return;
            }
            AcademicDrawerHost.IsHitTestVisible = false;
            KeyboardNavigation.SetTabNavigation(AcademicDrawerHost, KeyboardNavigationMode.None);
            var startOpacity = AcademicDrawerHost.Opacity;
            var shift = AcademicDrawerHost.RenderTransform as TranslateTransform;
            if (shift is null || shift.IsFrozen)
            {
                shift = new TranslateTransform();
                AcademicDrawerHost.RenderTransform = shift;
            }
            var startY = shift.Y;
            var duration = TimeSpan.FromMilliseconds(180);
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var fade = new DoubleAnimation(startOpacity, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
            fade.Completed += (_, _) => Finish();
            AcademicDrawerHost.BeginAnimation(OpacityProperty, fade);
            if (AcademicDrawerEdge.Visibility == Visibility.Visible)
            {
                AcademicDrawerEdge.BeginAnimation(OpacityProperty, new DoubleAnimation(AcademicDrawerEdge.Opacity, 0, duration)
                {
                    EasingFunction = ease,
                    FillBehavior = FillBehavior.HoldEnd
                });
            }
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(startY, 12, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd
            });
        }

        void Finish()
        {
            if (transition != _academicDrawerTransition) return;
            ResetAcademicDrawerMotion();
            finished();
        }
    }

    private void ResetAcademicDrawerMotion()
    {
        if (_academicDrawerReveal is not null)
        {
            _academicDrawerReveal.BeginAnimation(RectangleGeometry.RectProperty, null);
            _academicDrawerReveal.BeginAnimation(RectangleGeometry.RadiusXProperty, null);
            _academicDrawerReveal.BeginAnimation(RectangleGeometry.RadiusYProperty, null);
            _academicDrawerReveal = null;
        }
        _academicDrawerPeekDrawing = null;
        _academicDrawerPeekBody = null;
        _academicDrawerPeekRest = Rect.Empty;
        AcademicDrawerMotion.Visibility = Visibility.Collapsed;
        AcademicDrawerMotion.ShowDrawing(null);
        AcademicDrawerEdge.BeginAnimation(OpacityProperty, null);
        AcademicDrawerEdge.ClearValue(OpacityProperty);
        ShowAcademicDrawerEdge(_academicDrawerOpen ? AcademicDrawerLayer.Clip : null);
        AcademicDrawerHost.BeginAnimation(OpacityProperty, null);
        AcademicDrawerHost.ClearValue(OpacityProperty);
        if (AcademicDrawerHost.RenderTransform is TranslateTransform { IsFrozen: false } hostShift)
            hostShift.BeginAnimation(TranslateTransform.YProperty, null);
        AcademicDrawerHost.ClearValue(RenderTransformProperty);
        AcademicDrawerHost.IsHitTestVisible = true;
        AcademicDrawerHost.ClearValue(KeyboardNavigation.TabNavigationProperty);
        AcademicDrawerLayer.Background = null;
        AcademicSchedulePeek.ClearValue(OpacityProperty);
    }

    internal sealed record AcademicSchedulePeekRow(string DayLabel, string DateLabel, string ItemCountLabel,
        string Summary, bool IsToday);
}
