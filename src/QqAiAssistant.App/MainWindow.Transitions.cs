using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private readonly CancellationTokenSource _transitionsLifetime = new();
    private CancellationTokenSource? _greetingAnimation;
    private CancellationTokenSource? _newChatTransition;
    private MainWindowViewModel? _newChatTransitionTarget;
    private bool _shellEntranceFinished;
    private bool _newChatTransitionRunning => _newChatTransition is not null;
    private readonly TaskCompletionSource _firstWorkspaceFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _entranceHandoff;

    internal Task FirstWorkspaceFrame => _firstWorkspaceFrame.Task;
    internal void HoldWorkspaceEntrance()
    {
        _entranceHandoff = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PrepareAcademicPeekEntrance();
    }
    internal void ReleaseWorkspaceEntrance() => _entranceHandoff?.TrySetResult();

    internal void PrepareWorkspaceEntranceCover(FrameworkElement visual)
    {
        if (!SystemParameters.ClientAreaAnimation || visual.ActualWidth < 1 || visual.ActualHeight < 1) return;
        var dpi = VisualTreeHelper.GetDpi(visual);
        var scale = Math.Min(dpi.DpiScaleX, 1920 / visual.ActualWidth);
        var frame = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth * scale),
            (int)Math.Ceiling(visual.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        frame.Render(visual);
        frame.Freeze();
        StartupHandoffImage.Source = frame;
        StartupHandoffCover.Visibility = Visibility.Visible;
    }

    private void ConfigureWorkspaceTransitions()
    {
        ChatLandmarkImage.Opacity = 0;
        Loaded += ShowInitialWorkspaceGreeting;
        ContentRendered += StartShellEntrance;
        ConfigureViewTransitions();
    }

    private void ConfigureViewTransitions()
    {
        ConversationStage.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is not true || !_shellEntranceFinished || _closed || _newChatTransitionRunning) return;
            if (_chatViewModel is { IsChatEmpty: true } viewModel)
                ReplayEmptyWorkspaceReturn(viewModel);
            else
                MotionReveal.Play(ConversationContent, offsetY: 0, durationMs: 185);
        };
        InboxPanel.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is true && _shellEntranceFinished && !_closed)
            {
                MotionReveal.Play(InboxPanel, offsetY: 0, durationMs: 185);
                if (_chatViewModel is { IsInboxMessageContext: false } vm && vm.InboxTimelineMessages.LastOrDefault() is { } newest)
                {
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        if (!_closed && InboxPanel.IsVisible && ReferenceEquals(DataContext, vm))
                            ScrollInboxToBottom(newest);
                    }, DispatcherPriority.Loaded);
                }
            }
        };
        MemoryManagementPage.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is true && _shellEntranceFinished && !_closed)
                MotionReveal.Play(MemoryManagementPage, offsetY: 0, durationMs: 185);
        };
        MemoryManagementTabs.SelectionChanged += (_, args) =>
        {
            if (!ReferenceEquals(args.OriginalSource, MemoryManagementTabs) || !_shellEntranceFinished || _closed ||
                !MemoryManagementPage.IsVisible) return;
            MemoryManagementTabs.ApplyTemplate();
            if (MemoryManagementTabs.Template?.FindName("PART_SelectedContentHost", MemoryManagementTabs) is FrameworkElement host)
                MotionReveal.Play(host, offsetY: 0, durationMs: 170);
        };
    }

    private void ShowInitialWorkspaceGreeting(object sender, RoutedEventArgs args)
    {
        Loaded -= ShowInitialWorkspaceGreeting;
        if (_chatViewModel is { IsChatEmpty: true } viewModel)
            WorkspaceGreetingText.Text = viewModel.WorkspaceGreeting;
    }

    private async void StartShellEntrance(object? sender, EventArgs args)
    {
        ContentRendered -= StartShellEntrance;
        var token = _transitionsLifetime.Token;
        try
        {
            _firstWorkspaceFrame.TrySetResult();
            if (_entranceHandoff is { } handoff) await handoff.Task.WaitAsync(token);
            await FadeEntranceCoverAsync(token);
            EnableShellTransitions();
            PlayAcademicPeekEntrance();
            ShowWorkspaceNoticeCountdown();
            await RevealEntranceWelcomeAsync(token);
            _shellEntranceFinished = true;
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!_closed)
            {
                ShowWorkspaceNoticeCountdown();
                if (_chatViewModel is { IsChatEmpty: true } && !_newChatTransitionRunning)
                    WorkspaceGreetingText.Opacity = 1;
            }
        }
    }

    private void ShowWorkspaceNoticeCountdown()
    {
        if (_workspaceNoticeReady) return;
        _workspaceNoticeReady = true;
        RefreshWorkspaceNoticePresentation();
        RefreshWorkspaceNoticeCountdown();
    }

    private async Task FadeEntranceCoverAsync(CancellationToken token)
    {
        if (StartupHandoffCover.Visibility != Visibility.Visible) return;
        try { await FadeAsync(StartupHandoffCover, 0, 250, token); }
        finally
        {
            StartupHandoffCover.Visibility = Visibility.Collapsed;
            StartupHandoffImage.Source = null;
        }
    }

    private async Task RevealEntranceWelcomeAsync(CancellationToken token)
    {
        if (_closed || _chatViewModel is not { IsChatEmpty: true } || _newChatTransitionRunning) return;
        await RevealEmptyWorkspaceAsync(token, animateGreeting: false);
    }

    private void ReplayEmptyWorkspaceReturn(MainWindowViewModel viewModel)
    {
        if (_closed || !_shellEntranceFinished || _newChatTransitionRunning || !SystemParameters.ClientAreaAnimation) return;
        CancelGreetingAnimation();
        WorkspaceGreetingText.Text = viewModel.WorkspaceGreeting;
        FadeInAfterSettings(WorkspaceGreetingText, 250);
        if (_workspaceLandmark is not { } landmark) return;
        _landmarkExitRequested = false;
        PlayLandmarkFrames(landmark.Entrance);
        FadeInAfterSettings(ChatLandmarkImage, 200);
    }

    private static void FadeInAfterSettings(UIElement element, int milliseconds)
    {
        element.Opacity = 1;
        var animation = CreateFadeAnimation(0, 1, milliseconds);
        animation.FillBehavior = FillBehavior.Stop;
        element.BeginAnimation(OpacityProperty, animation);
    }

    private async Task RevealEmptyWorkspaceAsync(CancellationToken token, bool animateGreeting = true)
    {
        var landmark = _workspaceLandmark ?? await _workspaceLandmarkLoading.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        if (_closed || _chatViewModel is not { IsChatEmpty: true }) return;
        _workspaceLandmark = landmark;
        _landmarkExitRequested = false;
        ChatLandmarkImage.Opacity = 0;
        if (landmark is { } frames)
        {
            if (SystemParameters.ClientAreaAnimation) PlayLandmarkFrames(frames.Entrance);
            else ChatLandmarkImage.Source = frames.Still;
        }
        var imageFade = FadeAsync(ChatLandmarkImage, 1, 200, token);
        if (animateGreeting)
        {
            await Task.Delay(SystemParameters.ClientAreaAnimation ? 110 : 0, token);
            StartGreetingAnimation(fadeOld: false);
        }
        await imageFade;
    }

    internal void ShowNewChatThread(MainWindowViewModel viewModel)
    {
        PlayNewChatTransition(viewModel);
        DataContext = viewModel;
        PlayNewChatAcademicPeek();
    }

    private void OnNewChatStarting(object? sender, EventArgs args)
    {
        if (sender is MainWindowViewModel { IsChatEmpty: false } viewModel)
            PlayNewChatTransition(viewModel);
    }

    private async void PlayNewChatTransition(MainWindowViewModel destination)
    {
        if (_closed || !IsLoaded || !SystemParameters.ClientAreaAnimation) return;
        CancelNewChatTransition();
        using var transition = CancellationTokenSource.CreateLinkedTokenSource(_transitionsLifetime.Token);
        _newChatTransition = transition;
        _newChatTransitionTarget = destination;
        var token = transition.Token;
        PageTurnDismissalView? page = null;
        try
        {
            page = CaptureConversationPage();
            if (page is not null) ConversationTransitionLayer.Children.Add(page);
            var previousLandmarkId = _workspaceLandmark?.Id;
            ResetThreadWelcome(destination, deferWelcome: true);
            _workspaceLandmark = null;
            _workspaceLandmarkLoading = Task.Run(() => WorkspaceLandmarkFrames.LoadRandom(previousLandmarkId), token);
            // The host swaps the active thread (or the demo clears its turns) before the next frame.
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, token);
            if (!ReferenceEquals(destination, _chatViewModel) || !destination.IsChatEmpty) return;
            // Decode the building during the turn and play its entrance once the page has cleared.
            if (page is not null) await page.PlayAsync(token);
            await RevealEmptyWorkspaceAsync(token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (page is not null)
            {
                page.Dispose();
                ConversationTransitionLayer.Children.Remove(page);
            }
            if (ReferenceEquals(transition, _newChatTransition))
            {
                _newChatTransition = null;
                _newChatTransitionTarget = null;
            }
        }
    }

    private PageTurnDismissalView? CaptureConversationPage()
    {
        if (_academicDrawerOpen || _chatViewModel is not { IsWorkspaceVisible: true, IsAiMode: true, IsChatEmpty: false } ||
            !ConversationContent.IsVisible || ConversationContent.ActualWidth <= 1 || ConversationContent.ActualHeight <= 1)
            return null;

        // The composer and timelines remain outside the captured conversation viewport.
        var width = ConversationContent.ActualWidth;
        var height = ConversationContent.ActualHeight;
        var scale = Math.Min(1.5, Math.Min(1800 / width, 1200 / height));
        try
        {
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale),
                96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(ConversationContent);
            bitmap.Freeze();
            return new PageTurnDismissalView(bitmap, new Size(width, height));
        }
        catch (InvalidOperationException) { return null; }
    }

    private void CancelNewChatTransition()
    {
        if (_newChatTransition is not { } transition) return;
        _newChatTransition = null;
        _newChatTransitionTarget = null;
        transition.Cancel();
        ConversationTransitionLayer.Children.Clear();
    }

    private void RefreshGreetingAnimation(bool fadeOld = true)
    {
        if (!_shellEntranceFinished || _newChatTransitionRunning || _closed ||
            _chatViewModel is not { IsChatEmpty: true }) return;
        StartGreetingAnimation(fadeOld);
    }

    private async void StartGreetingAnimation(bool fadeOld)
    {
        CancelGreetingAnimation();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_transitionsLifetime.Token);
        _greetingAnimation = cancellation;
        try
        {
            var text = _chatViewModel?.WorkspaceGreeting ?? string.Empty;
            if (fadeOld && WorkspaceGreetingText.Text.Length != 0)
                await FadeAsync(WorkspaceGreetingText, 0, 200, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            WorkspaceGreetingText.Text = string.Empty;
            WorkspaceGreetingText.Opacity = 1;
            if (!SystemParameters.ClientAreaAnimation)
            {
                WorkspaceGreetingText.Text = text;
                return;
            }
            var elements = StringInfo.ParseCombiningCharacters(text);
            var delay = Math.Clamp(1050 / Math.Max(1, elements.Length), 18, 38);
            for (var index = 0; index < elements.Length; index++)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var end = index + 1 < elements.Length ? elements[index + 1] : text.Length;
                WorkspaceGreetingText.Text = text[..end];
                await Task.Delay(delay, cancellation.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_greetingAnimation, cancellation)) _greetingAnimation = null;
            cancellation.Dispose();
        }
    }

    private void CancelGreetingAnimation()
    {
        _greetingAnimation?.Cancel();
        WorkspaceGreetingText.BeginAnimation(OpacityProperty, null);
    }

    private static async Task FadeAsync(UIElement target, double opacity, int milliseconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var from = target.Opacity;
        target.BeginAnimation(OpacityProperty, null);
        if (!SystemParameters.ClientAreaAnimation || Math.Abs(from - opacity) < 0.001)
        {
            target.Opacity = opacity;
            return;
        }
        // Keep the current value until the compositor activates the animation clock.
        target.Opacity = from;
        var animation = CreateFadeAnimation(from, opacity, milliseconds);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        animation.Completed += (_, _) => finished.TrySetResult();
        // Clock completion follows the compositor's actual start, even when the first render was deferred.
        target.BeginAnimation(OpacityProperty, animation);
        await finished.Task.WaitAsync(token);
        target.Opacity = opacity;
        target.BeginAnimation(OpacityProperty, null);
    }

    private static DoubleAnimation CreateFadeAnimation(double from, double to, int milliseconds) =>
        new(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };

    private void StopWorkspaceTransitions()
    {
        CancelNewChatTransition();
        _transitionsLifetime.Cancel();
        _firstWorkspaceFrame.TrySetCanceled();
        _entranceHandoff?.TrySetCanceled();
        CancelGreetingAnimation();
        _transitionsLifetime.Dispose();
    }
}
