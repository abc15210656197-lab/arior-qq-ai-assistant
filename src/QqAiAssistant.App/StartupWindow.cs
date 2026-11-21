using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App;

internal sealed class StartupWindow : Window
{
    private const double OpeningCanvasSize = 535;
    private const double LeadLogoSize = 170;
    private const double OpeningBlendSeconds = 0.145;
    private const double OpeningInitialScale = 0.45;
    private const double FooterHeight = 280;
    private const double WaitingContentOffset = 24;
    // L02's authored tunnel focus projected into its 240-pixel crop.
    internal static readonly Point LoadingFocus = new(0.488037109375, 0.6341552734375);
    private static readonly Thickness CompactMargin = new(0, 0, 0, 12);
    private readonly Grid _surface = new();
    private readonly Grid _openingSurface = new() { ClipToBounds = true };
    private readonly StartupLandmarkView _landmarks = new()
    {
        IsHitTestVisible = false, Visibility = Visibility.Collapsed
    };
    private readonly StackPanel _waitingBrand = new()
    {
        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 16, 0, 4 + WaitingContentOffset),
        IsHitTestVisible = false, Visibility = Visibility.Collapsed
    };
    private readonly Image _logo = new()
    {
        MaxWidth = LeadLogoSize, MaxHeight = LeadLogoSize, Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
    };
    private readonly Image _motion = new()
    {
        MaxWidth = OpeningCanvasSize, MaxHeight = OpeningCanvasSize, Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Opacity = 0
    };
    private readonly TextBlock _fallback = new()
    {
        Text = "Arior", FontSize = 64, FontWeight = FontWeights.SemiBold,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false, Visibility = Visibility.Collapsed
    };
    private readonly Grid _footer = new()
    {
        Margin = new Thickness(32, 12, 32, 22), MaxWidth = 920,
        HorizontalAlignment = HorizontalAlignment.Stretch, Opacity = 0,
        IsHitTestVisible = false, IsEnabled = false
    };
    private readonly RowDefinition _footerRow = new() { Height = new GridLength(FooterHeight) };
    private readonly Brush _buttonOutline = new SolidColorBrush(Color.FromRgb(168, 131, 74));
    private readonly TextBlock _stageLabel = new()
    {
        Text = "正在检查本地资料", FontSize = 15,
        TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock _elapsedLabel = new()
    {
        FontSize = 12, TextAlignment = TextAlignment.Center
    };
    private readonly TextBlock _animationNotice = new()
    {
        FontSize = 12, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed
    };
    private readonly TextBlock _promptMessage = new()
    {
        FontSize = 14, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 16, 0, 12)
    };
    private readonly StackPanel _promptPanel = new() { Visibility = Visibility.Collapsed };
    private readonly WrapPanel _promptButtons = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed
    };
    private readonly StartupSkipRequest _skip = new();
    private readonly Button _skipButton = new()
    {
        Content = "跳过等待，先进入", HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(18, 8, 18, 8),
        ToolTip = "本地资料核验完成后先进入工作台。自动收件已开启时，QQ 继续在后台连接。"
    };
    private readonly CancellationTokenSource _windowLifetime = new();
    private readonly CancellationTokenSource _motionLifetime = new();
    private readonly BrandMotionPlayer _player;
    private readonly BrandMotionPlayer _loadingPlayer;
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly DispatcherTimer _elapsedTimer;
    private readonly DispatcherTimer _progressTimer;
    private readonly TaskCompletionSource _entranceComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TimeSpan MotionStallTimeout = TimeSpan.FromSeconds(8);
    private StartupLandmarkLoop? _startupLandmarkLoop;
    private long _lastMotionProgress = Stopwatch.GetTimestamp();
    private StartupPromptSession? _prompt;
    private string? _pendingProgress;
    private bool _closed;
    private bool _motionStarted;
    private bool _motionStopped;
    private bool _footerRevealed;
    private bool _pouncePlaying;
    private bool _workspaceHandoffRequested;

    public StartupWindow()
    {
        SetResourceReference(FontFamilyProperty, "AppReadingFont");
        Title = "Arior";
        Width = Math.Min(1280, SystemParameters.WorkArea.Width);
        Height = Math.Min(820, SystemParameters.WorkArea.Height);
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(106, 0, 94));
        Foreground = new SolidColorBrush(Color.FromRgb(227, 194, 140));
        _player = new BrandMotionPlayer(Dispatcher, frame => _motion.Source = frame);
        _loadingPlayer = new BrandMotionPlayer(Dispatcher, frame => _logo.Source = frame);
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 32,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
        SourceInitialized += (_, _) =>
        {
            if (HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.CompositionTarget is { } target &&
                Background is SolidColorBrush canvas)
                target.BackgroundColor = canvas.Color;
        };
        WindowMaterial.UseContinuousCorners(this);
        var root = new Grid { Margin = CompactMargin };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 120 });
        // Reserve this space from the first frame. Prompt visibility and text
        // length may change only the scrollable contents, never the viewport.
        root.RowDefinitions.Add(_footerRow);
        AutomationProperties.SetAutomationId(_surface, "StartupAnimation");
        AutomationProperties.SetAutomationId(_stageLabel, "StartupStage");
        AutomationProperties.SetAutomationId(_elapsedLabel, "StartupElapsed");
        AutomationProperties.SetAutomationId(_animationNotice, "StartupAnimationNotice");
        AutomationProperties.SetAutomationId(_promptMessage, "StartupPromptMessage");
        AutomationProperties.SetAutomationId(_logo, "StartupLogo");
        AutomationProperties.SetAutomationId(_motion, "StartupPounce");
        AutomationProperties.SetName(_logo, "Arior");
        _logo.RenderTransform = new TranslateTransform(
            (0.5 - LoadingFocus.X) * LeadLogoSize, (0.5 - LoadingFocus.Y) * LeadLogoSize);
        try { _logo.Source = BrandMotionPlayer.LoadingLogo; }
        catch (Exception) { _fallback.Visibility = Visibility.Visible; }
        var close = new Button
        {
            Content = "×", Width = 40, Height = 32, MinHeight = 0, FontSize = 23,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 4, 0), Padding = new Thickness(0),
            Background = Brushes.Transparent, BorderBrush = Brushes.Transparent, Foreground = Foreground,
            ToolTip = "关闭助手"
        };
        AutomationProperties.SetName(close, "关闭助手");
        AutomationProperties.SetAutomationId(close, "StartupClose");
        WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        close.Click += (_, _) => Close();
        Panel.SetZIndex(close, 1);
        root.Children.Add(close);
        AutomationProperties.SetAutomationId(_waitingBrand, "StartupWaitingBrand");
        var mark = new Image
        {
            Width = 55, Height = 50, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 14, 0)
        };
        try
        {
            var art = new ResourceDictionary
            {
                Source = new Uri("/QqAiAssistant.App;component/Assets/Brand/FinalMotion/AriorSidebarMark.xaml", UriKind.Relative)
            };
            mark.Source = (ImageSource)art["AriorSidebarMark"];
            _waitingBrand.Children.Add(mark);
        }
        catch (Exception) { /* The wordmark is still available if the image cannot load. */ }
        _waitingBrand.Children.Add(new TextBlock
        {
            Text = "Arior", FontSize = 37, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center
        });
        root.Children.Add(_waitingBrand);
        Grid.SetRow(_surface, 1);
        _surface.ClipToBounds = true;
        AutomationProperties.SetAutomationId(_landmarks, "StartupLandmarks");
        RenderOptions.SetBitmapScalingMode(_landmarks, BitmapScalingMode.HighQuality);
        _surface.Children.Add(_landmarks);
        root.Children.Add(_surface);
        _openingSurface.Children.Add(_motion);
        _openingSurface.Children.Add(_logo);
        _openingSurface.Children.Add(_fallback);
        Grid.SetRowSpan(_openingSurface, root.RowDefinitions.Count);
        root.Children.Add(_openingSurface);
        var footer = _footer;
        AutomationProperties.SetAutomationId(footer, "StartupFooter");
        footer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) });
        footer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(22) });
        footer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        // The choices sit outside the scrolling message. Inside it, a long message pushed
        // them below the fixed viewport, leaving only their top borders visible.
        footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        footer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(56) });
        footer.Children.Add(_stageLabel);
        Grid.SetRow(_elapsedLabel, 1);
        footer.Children.Add(_elapsedLabel);
        var promptContents = new StackPanel();
        promptContents.Children.Add(_animationNotice);
        _promptPanel.Children.Add(_promptMessage);
        promptContents.Children.Add(_promptPanel);
        var promptScroll = new ScrollViewer
        {
            Content = promptContents, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 4, 0)
        };
        AutomationProperties.SetAutomationId(promptScroll, "StartupPromptScroll");
        Grid.SetRow(promptScroll, 2);
        footer.Children.Add(promptScroll);
        AutomationProperties.SetAutomationId(_promptButtons, "StartupPromptButtons");
        Grid.SetRow(_promptButtons, 3);
        footer.Children.Add(_promptButtons);
        _skipButton.Background = Background;
        _skipButton.Foreground = Foreground;
        _skipButton.BorderBrush = _buttonOutline;
        AutomationProperties.SetAutomationId(_skipButton, "StartupSkip");
        _skipButton.Click += (_, _) =>
        {
            RequestSkipForegroundWait();
        };
        Grid.SetRow(_skipButton, 4);
        footer.Children.Add(_skipButton);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        Content = root;
        _elapsedTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => _elapsedLabel.Text = $"已等待 {(int)_elapsed.Elapsed.TotalMinutes:00}:{_elapsed.Elapsed.Seconds:00}", Dispatcher);
        _elapsedLabel.Typography.NumeralAlignment = FontNumeralAlignment.Tabular;
        _progressTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _progressTimer.Tick += (_, _) =>
        {
            _progressTimer.Stop();
            if (_pendingProgress is { } next) UpdateStageLabel(next);
            _pendingProgress = null;
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _elapsedTimer.Stop();
            _progressTimer.Stop();
            _prompt?.TryComplete(StartupPromptChoice.Cancel);
            _windowLifetime.Cancel();
            StopAnimation();
        };
    }

    public string? AnimationFailure { get; private set; }
    public bool SkipForegroundWaitRequested => _skip.IsRequested;
    public CancellationToken SkipForegroundWaitToken => _skip.ForegroundCancellation;
    public void RequestSkipForegroundWait()
    {
        if (!_skip.Request()) return;
        _skipButton.IsEnabled = false;
        _skipButton.Content = "本地资料就绪后进入";
    }
    public CancellationToken WindowLifetimeToken => _windowLifetime.Token;
    public void StartAnimation()
    {
        if (_closed || _motionStarted || _motionStopped) return;
        _motionStarted = true;
        if (!SystemParameters.ClientAreaAnimation)
        {
            RevealFooter(animate: false);
            _entranceComplete.TrySetResult();
            return;
        }
        _ = PlayOpeningAsync(_motionLifetime.Token);
    }

    private async Task PlayOpeningAsync(CancellationToken token)
    {
        try
        {
            await using var landmarks = new StartupLandmarkLoop(token);
            var entrance = BrandMotionPlayer.LoadEntranceAsync(token);
            var loading = await BrandMotionPlayer.LoadLoadingAsync().WaitAsync(token);
            _loadingPlayer.StartLoop(loading);
            RecordMotionProgress();
            await Task.WhenAll(entrance, Task.Delay(TimeSpan.FromMilliseconds(900), token));
            token.ThrowIfCancellationRequested();
            RecordMotionProgress();

            var waitingFrame = landmarks.TryPrepare();
            if (!_footerRevealed)
            {
                var transform = new ScaleTransform();
                var cover = PounceCoverScale(_openingSurface.RenderSize);
                _motion.RenderTransformOrigin = new Point(0.5, 0.5);
                _motion.RenderTransform = transform;
                _pouncePlaying = true;
                try
                {
                    var lastOpeningSeconds = -1d;
                    await _player.PlayOnceAsync(await entrance, seconds =>
                    {
                        if (seconds > lastOpeningSeconds)
                        {
                            lastOpeningSeconds = seconds;
                            RecordMotionProgress();
                        }
                        var blend = EaseInOut(seconds / OpeningBlendSeconds);
                        _motion.Opacity = blend;
                        _logo.Opacity = _fallback.Opacity = 1 - blend;
                        // The first vector silhouette matches the loader's apparent size.
                        // Expand only as the authored thrust begins, independently of opacity.
                        var expansion = EaseInOut((seconds - 0.10) / 0.21);
                        var scale = OpeningInitialScale + (1 - OpeningInitialScale) * expansion;
                        transform.ScaleX = transform.ScaleY = scale * PounceScaleAt(seconds, cover);
                        if (blend == 1 && _logo.Visibility == Visibility.Visible) HideLeadLoading();
                    }, token);
                    // Completion publishes the last vector frame during rendering. Leave it in place
                    // through a render pass before switching to the landmark's original draw phase.
                    await WaitForOpeningFrameAsync(token);
                }
                finally { _pouncePlaying = false; }
                token.ThrowIfCancellationRequested();
            }

            waitingFrame ??= await landmarks.PrepareAsync(token);
            _openingSurface.Visibility = Visibility.Collapsed;
            _motion.Source = null;
            if (_footerRevealed) DockWaitingSurface();
            RevealFooter(animate: true);
            _waitingBrand.Opacity = 0;
            RevealLandmark(waitingFrame);
            SetWaitingSceneVisibility(Visibility.Visible);
            FadeIn(_waitingBrand, 240);
            HideLeadLoading();
            RecordMotionProgress();
            _startupLandmarkLoop = landmarks;
            if (_workspaceHandoffRequested) landmarks.RequestHandoff();
            await landmarks.PlayAsync(waitingFrame, RecordMotionProgress, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { ShowAnimationFallback(); }
        finally
        {
            _startupLandmarkLoop = null;
            _entranceComplete.TrySetResult();
        }
    }

    private void RecordMotionProgress() => _lastMotionProgress = Stopwatch.GetTimestamp();

    private static async Task WaitForOpeningFrameAsync(CancellationToken token)
    {
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CompositionTarget.Rendering += OnRendering;
        try { await rendered.Task.WaitAsync(token); }
        finally { CompositionTarget.Rendering -= OnRendering; }

        void OnRendering(object? sender, EventArgs args) => rendered.TrySetResult();
    }

    private void RevealLandmark(BitmapSource frame)
    {
        if (_landmarks.Frame is not null) return;
        _landmarks.Frame = frame;
        _landmarks.Opacity = 0;
        _landmarks.Visibility = Visibility.Visible;
        FadeIn(_landmarks, 350);
    }

    private static void FadeIn(UIElement element, int milliseconds) =>
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        });

    private void HideLeadLoading()
    {
        _loadingPlayer.Stop();
        _logo.Visibility = Visibility.Collapsed;
        _fallback.Visibility = Visibility.Collapsed;
    }

    private void SetWaitingSceneVisibility(Visibility visibility)
    {
        // Move the art and status together by using the same space above the art and below the status.
        _footerRow.Height = new GridLength(FooterHeight - (visibility == Visibility.Visible ? WaitingContentOffset : 0));
        _waitingBrand.Visibility = _landmarks.Visibility = visibility;
    }

    internal static double PounceCoverScale(Size viewport)
    {
        var baseSide = Math.Min(OpeningCanvasSize, Math.Min(viewport.Width, viewport.Height));
        return baseSide > 0 ? Math.Max(viewport.Width, viewport.Height) / baseSide * 1.04 : 1;
    }

    internal static double PounceScaleAt(double seconds, double cover)
    {
        return 1 + (cover - 1) * EaseInOut((seconds - 0.185) / 0.220);
    }

    private static double EaseInOut(double fraction)
    {
        var progress = Math.Clamp(fraction, 0, 1);
        return progress * progress * (3 - 2 * progress);
    }

    private void DockWaitingSurface()
    {
        _motion.RenderTransform = Transform.Identity;
        if (_openingSurface.Parent is Grid root && !ReferenceEquals(root, _surface))
        {
            root.Children.Remove(_openingSurface);
            Grid.SetRowSpan(_openingSurface, 1);
            _surface.Children.Add(_openingSurface);
        }
    }

    private void RevealFooter(bool animate)
    {
        if (_footerRevealed)
        {
            if (!animate)
            {
                _footer.BeginAnimation(OpacityProperty, null);
                _footer.Opacity = 1;
            }
            return;
        }

        _footerRevealed = true;
        if (!_pouncePlaying) DockWaitingSurface();
        _footer.Opacity = 1;
        _footer.IsEnabled = true;
        _footer.IsHitTestVisible = true;
        if (animate && SystemParameters.ClientAreaAnimation)
        {
            _footer.Opacity = 0;
            FadeIn(_footer, 280);
        }
    }

    private void ShowAnimationFallback()
    {
        if (_closed) return;
        AnimationFailure ??= "开屏动画未能正常载入，已显示静态标志。";
        _loadingPlayer.Stop();
        SetWaitingSceneVisibility(Visibility.Collapsed);
        _openingSurface.Visibility = Visibility.Visible;
        _motion.Visibility = Visibility.Collapsed;
        _logo.Opacity = _fallback.Opacity = 1;
        (_logo.Source is not null ? (FrameworkElement)_logo : _fallback).Visibility = Visibility.Visible;
        _animationNotice.Text = AnimationFailure;
        _animationNotice.Visibility = Visibility.Visible;
        RevealFooter(animate: false);
    }

    public void SetStage(string stage, bool isProgressUpdate = false)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                Dispatcher.BeginInvoke(new Action(() => SetStage(stage, isProgressUpdate)));
            return;
        }
        if (_closed || string.IsNullOrWhiteSpace(stage)) return;
        var text = StartupPromptOptions.ToDisplayText(stage, 120);
        if (isProgressUpdate)
        {
            _pendingProgress = text;
            if (!_progressTimer.IsEnabled) _progressTimer.Start();
            return;
        }
        _pendingProgress = null;
        _progressTimer.Stop();
        UpdateStageLabel(text);
    }

    private void UpdateStageLabel(string text)
    {
        if (_stageLabel.Text != text) _stageLabel.Text = text;
    }

    /// <summary>Finish drawing the current landmark before handing its rendered frame to the workspace.</summary>
    public async Task WaitForEntranceAsync(CancellationToken cancellationToken)
    {
        StartAnimation();
        _workspaceHandoffRequested = true;
        _startupLandmarkLoop?.RequestHandoff();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _windowLifetime.Token);
        var waitStarted = Stopwatch.GetTimestamp();
        while (!_entranceComplete.Task.IsCompleted)
        {
            linked.Token.ThrowIfCancellationRequested();
            var remaining = MotionStallTimeout - Stopwatch.GetElapsedTime(Math.Max(waitStarted, _lastMotionProgress));
            if (remaining <= TimeSpan.Zero)
            {
                StopAnimation();
                ShowAnimationFallback();
                return;
            }
            try { await _entranceComplete.Task.WaitAsync(remaining, linked.Token); }
            catch (TimeoutException) { /* Advancing frames extend the stall deadline. */ }
        }
        linked.Token.ThrowIfCancellationRequested();
    }

    /// <summary>Only displays fixed caller-supplied reasons. No authentication or network action occurs here.</summary>
    public Task<StartupPromptChoice> PromptAsync(StartupPromptOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Dispatcher.CheckAccess())
            return Dispatcher.InvokeAsync(() => PromptAsync(options, cancellationToken)).Task.Unwrap();
        return ShowPromptAsync(options, cancellationToken);
    }

    private async Task<StartupPromptChoice> ShowPromptAsync(StartupPromptOptions options, CancellationToken cancellationToken)
    {
        if (_closed) return StartupPromptChoice.Cancel;
        cancellationToken.ThrowIfCancellationRequested();
        if (_prompt is not null) throw new InvalidOperationException("A startup choice is already pending.");
        RevealFooter(animate: false);
        var prompt = new StartupPromptSession(options);
        _prompt = prompt;
        _promptMessage.Text = options.DisplayMessage;
        _promptButtons.Children.Clear();
        foreach (var (choice, label) in StartupPromptOptions.Buttons)
        {
            if (!options.Allows(choice)) continue;
            var button = new Button
            {
                Content = choice == StartupPromptChoice.Offline ? options.ArchiveEntryLabel : label,
                Background = Background, Foreground = Foreground,
                BorderBrush = _buttonOutline,
                Margin = new Thickness(5, 0, 5, 6), MinWidth = 92,
                Padding = new Thickness(17, 9, 17, 9)
            };
            AutomationProperties.SetAutomationId(button, "Startup" + choice);
            button.Click += (_, _) => prompt.TryComplete(choice);
            _promptButtons.Children.Add(button);
        }
        _promptPanel.Visibility = Visibility.Visible;
        _promptButtons.Visibility = Visibility.Visible;
        // Keep the skip button's layout slot reserved (avoiding animation jumps) while hiding the duplicate entry control.
        _skipButton.Visibility = Visibility.Hidden;
        _elapsed.Stop();
        _elapsedTimer.Stop();
        using var registration = cancellationToken.Register(() => prompt.TryCancel(cancellationToken));
        try { return await prompt.Completion; }
        finally
        {
            if (ReferenceEquals(_prompt, prompt))
            {
                _prompt = null;
                _promptPanel.Visibility = Visibility.Collapsed;
                _promptButtons.Visibility = Visibility.Collapsed;
                _promptButtons.Children.Clear();
                _promptMessage.Text = "";
                _skipButton.Visibility = Visibility.Visible;
                if (!_closed)
                {
                    _elapsed.Start();
                    _elapsedTimer.Start();
                }
            }
        }
    }

    public void StopAnimation()
    {
        if (_motionStopped) return;
        _motionStopped = true;
        _motionLifetime.Cancel();
        _player.Dispose();
        _loadingPlayer.Dispose();
        _entranceComplete.TrySetResult();
    }
}
