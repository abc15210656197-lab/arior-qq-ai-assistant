using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App;

/// <summary>Hosts the supplied v6 module unchanged, in a local-only browser surface.</summary>
internal sealed class StartupWindow : Window
{
    private readonly Grid _surface = new();
    private readonly Rectangle _fallback = new()
    {
        Width = 84, Height = 106,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
    };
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
        Content = "跳过联网准备", HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(18, 8, 18, 8),
        ToolTip = "本地资料核验完成后，取消并等待联网任务退出，按已有归档进入。"
    };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationTokenSource _windowLifetime = new();
    private readonly SplashAnimationLifetime _animation = new();
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly DispatcherTimer _elapsedTimer;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _browserExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebView2? _browser;
    private CoreWebView2Environment? _environment;
    private Task? _initialization;
    private Task? _stopTask;
    private StartupPromptSession? _prompt;
    private string _stage = "正在检查本地资料";
    private bool _closed;
    private bool _initializationFinished = true;
    private bool _browserProcessesMayExist;
    private bool _controllerWasCreated;

    public StartupWindow()
    {
        Title = "南大 QQ AI 学业助手";
        Width = Math.Min(1280, SystemParameters.WorkArea.Width);
        Height = Math.Min(820, SystemParameters.WorkArea.Height);
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(106, 0, 94));
        Foreground = new SolidColorBrush(Color.FromRgb(227, 194, 140));
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 120 });
        // Reserve this space from the first frame. Prompt visibility and text
        // length may change only the scrollable contents, never the viewport.
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(280) });
        var title = new TextBlock
        {
            Text = "南大学业助手", FontSize = 25, FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center, Margin = new Thickness(24, 35, 24, 18)
        };
        AutomationProperties.SetAutomationId(title, "StartupTitle");
        AutomationProperties.SetAutomationId(_surface, "StartupAnimation");
        AutomationProperties.SetAutomationId(_stageLabel, "StartupStage");
        AutomationProperties.SetAutomationId(_elapsedLabel, "StartupElapsed");
        AutomationProperties.SetAutomationId(_animationNotice, "StartupAnimationNotice");
        AutomationProperties.SetAutomationId(_promptMessage, "StartupPromptMessage");
        AutomationProperties.SetAutomationId(_fallback, "StartupEmblem");
        AutomationProperties.SetName(_fallback, "南京大学校徽");
        var emblem = BitmapFrame.Create(new Uri("pack://application:,,,/QqAiAssistant.App;component/Assets/Brand/nju-emblem.png"),
            BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        emblem.Freeze();
        _fallback.Fill = Foreground;
        _fallback.OpacityMask = new ImageBrush(emblem) { Stretch = Stretch.Uniform };
        root.Children.Add(title);
        Grid.SetRow(_surface, 1);
        _surface.Children.Add(_fallback);
        root.Children.Add(_surface);
        var footer = new Grid
        {
            Margin = new Thickness(32, 12, 32, 22), MaxWidth = 920,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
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
        _skipButton.BorderBrush = new SolidColorBrush(Color.FromRgb(168, 131, 74));
        AutomationProperties.SetAutomationId(_skipButton, "StartupSkip");
        _skipButton.Click += (_, _) =>
        {
            RequestSkipOnlinePreparation();
        };
        Grid.SetRow(_skipButton, 4);
        footer.Children.Add(_skipButton);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        Content = root;
        _elapsedTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => _elapsedLabel.Text = $"已等待 {(int)_elapsed.Elapsed.TotalMinutes:00}:{_elapsed.Elapsed.Seconds:00}", Dispatcher);
        Closed += (_, _) =>
        {
            _closed = true;
            _elapsedTimer.Stop();
            _prompt?.TryComplete(StartupPromptChoice.Cancel);
            _windowLifetime.Cancel();
            _ = StopAnimationAsync();
        };
    }

    public string? AnimationFailure { get; private set; }
    public bool SkipOnlinePreparationRequested => _skip.IsRequested;
    public CancellationToken SkipOnlinePreparationToken => _skip.OnlineCancellation;
    public void RequestSkipOnlinePreparation()
    {
        if (!_skip.Request()) return;
        _skipButton.IsEnabled = false;
        _skipButton.Content = "已选择跳过 · 等待本地准备";
    }
    public CancellationToken WindowLifetimeToken => _windowLifetime.Token;
    /// <summary>False after a bounded shutdown timeout; do not begin another full-tree probe yet.</summary>
    public bool BrowserResourcesReleased => _initializationFinished &&
        (!_browserProcessesMayExist || _browserExited.Task.IsCompletedSuccessfully);

    public void StartAnimation()
    {
        if (_closed || !_animation.TryStart(out var generation)) return;
        _initializationFinished = false;
        _initialization = InitializeAsync(generation);
    }

    private async Task InitializeAsync(int generation)
    {
        try
        {
            var paths = await Task.Run(SplashHostPolicy.PrepareLocalPaths, _lifetime.Token);
            if (!CanContinue(generation)) return;
            var options = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments = SplashHostPolicy.BrowserArguments
            };
            var environment = await CoreWebView2Environment.CreateAsync(null, paths.CacheDirectory, options);
            _environment = environment;
            environment.BrowserProcessExited += OnBrowserProcessExited;
            if (!SplashHostPolicy.IsExpectedCacheDirectory(environment.UserDataFolder))
            {
                FailAnimation();
                return;
            }
            if (!CanContinue(generation)) return;
            var browser = new WebView2
            {
                DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 106, 0, 94),
                Visibility = Visibility.Hidden
            };
            _browser = browser;
            // Keep the emblem above the browser's initial blank purple surface
            // until the original module explicitly reports that it is ready.
            _surface.Children.Insert(0, browser);
            _browserProcessesMayExist = true;
            await browser.EnsureCoreWebView2Async(environment);
            _controllerWasCreated = true;
            if (!CanContinue(generation) || !ReferenceEquals(_browser, browser)) return;
            var core = browser.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsBuiltInErrorPageEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.SetVirtualHostNameToFolderMapping(SplashHostPolicy.Host, paths.AssetDirectory,
                CoreWebView2HostResourceAccessKind.DenyCors);
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                if (!SplashHostPolicy.IsAllowedResource(e.Request.Uri))
                    e.Response = environment.CreateWebResourceResponse(new MemoryStream(), 403, "Blocked", "");
            };
            core.NavigationStarting += (_, e) => e.Cancel = !SplashHostPolicy.IsHostPage(e.Uri);
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.ProcessFailed += (_, _) => FailAnimation();
            core.NavigationCompleted += (_, e) => { if (!e.IsSuccess) FailAnimation(); };
            core.WebMessageReceived += OnWebMessage;
            core.Navigate(SplashHostPolicy.PageUrl);
        }
        catch (OperationCanceledException) when (_closed || _animation.IsStopping) { }
        catch (Exception) { if (!_closed && !_animation.IsStopping) FailAnimation(); }
        finally
        {
            _initializationFinished = true;
            if (_animation.IsStopping || _animation.HasFailed || _closed) DisposeBrowser();
        }
    }

    private bool CanContinue(int generation) => !_closed && _animation.CanContinue(generation);

    private void OnBrowserProcessExited(object? sender, CoreWebView2BrowserProcessExitedEventArgs e)
    {
        if (!ReferenceEquals(sender, _environment)) return;
        _browserExited.TrySetResult();
        if (!_animation.IsStopping && !_animation.HasFailed && !_closed) FailAnimation();
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_closed || _animation.IsStopping || _animation.HasFailed ||
            !SplashHostPolicy.IsHostPage(e.Source) || e.WebMessageAsJson.Length > 1024) return;
        try
        {
            using var message = JsonDocument.Parse(e.WebMessageAsJson);
            switch (message.RootElement.GetProperty("type").GetString())
            {
                case "ready":
                    if (_browser is { } readyBrowser) readyBrowser.Visibility = Visibility.Visible;
                    _fallback.Visibility = Visibility.Collapsed;
                    _ready.TrySetResult();
                    break;
                case "finished":
                    if (message.RootElement.GetProperty("errors").GetInt32() != 0 ||
                        message.RootElement.GetProperty("remaining").GetInt32() != 0) FailAnimation();
                    _finished.TrySetResult();
                    break;
                case "failed": FailAnimation(); break;
            }
        }
        catch (Exception) { FailAnimation(); }
    }

    private void FailAnimation(string? reason = null)
    {
        if (!_animation.TryFail()) return;
        AnimationFailure ??= reason ?? "开屏动画未能正常载入，已跳过；本地资料未受影响。";
        _ready.TrySetResult();
        _finished.TrySetResult();
        DisposeBrowser();
        if (!_closed)
        {
            _surface.Children.Clear();
            _fallback.Visibility = Visibility.Visible;
            _surface.Children.Add(_fallback);
            _animationNotice.Text = AnimationFailure;
            _animationNotice.Visibility = Visibility.Visible;
        }
        _ = StopAnimationAsync();
    }

    private void DisposeBrowser()
    {
        var browser = _browser;
        _browser = null;
        if (browser is null) return;
        try { browser.Dispose(); }
        catch (Exception) { AnimationFailure ??= "开屏浏览器释放未能确认；本地资料未受影响。"; }
    }

    public void SetStage(string stage)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                Dispatcher.BeginInvoke(new Action(() => SetStage(stage)));
            return;
        }
        if (_closed || string.IsNullOrWhiteSpace(stage)) return;
        _stage = StartupPromptOptions.ToDisplayText(stage, 120);
        _stageLabel.Text = _stage;
    }

    /// <summary>Animation readiness is bounded and never replaces a core preparation error.</summary>
    public async Task WaitForAnimationReadyAsync(CancellationToken cancellationToken = default)
    {
        StartAnimation();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _windowLifetime.Token);
        try
        {
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(12), linked.Token);
        }
        catch (TimeoutException) { if (!_closed && !_animation.IsStopping) FailAnimation(); }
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
                BorderBrush = new SolidColorBrush(Color.FromRgb(168, 131, 74)),
                Margin = new Thickness(5, 0, 5, 6), MinWidth = 92,
                Padding = new Thickness(17, 9, 17, 9)
            };
            AutomationProperties.SetAutomationId(button, "Startup" + choice);
            button.Click += (_, _) => prompt.TryComplete(choice);
            _promptButtons.Children.Add(button);
        }
        _promptPanel.Visibility = Visibility.Visible;
        _promptButtons.Visibility = Visibility.Visible;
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
            }
        }
    }

    public async Task FinishAnimationAsync(CancellationToken cancellationToken = default)
    {
        StartAnimation();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _windowLifetime.Token);
        try
        {
            await WaitForAnimationReadyAsync(linked.Token);
            if (!_animation.HasFailed && !_animation.IsStopping && !_closed && _browser?.CoreWebView2 is { } core)
            {
                await core.ExecuteScriptAsync("void window.splashHost.finish();");
                await _finished.Task.WaitAsync(TimeSpan.FromSeconds(8), linked.Token);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { throw; }
        // The animation had played; only its closing step did not finish in time.
        catch (Exception) { if (!_closed) FailAnimation("开屏动画收尾未能正常完成，已跳过；本地资料未受影响。"); }
        finally { await StopAnimationAsync(); }
    }

    /// <summary>Idempotent UI-thread cleanup barrier. Timeout never claims the profile has been released.</summary>
    public Task StopAnimationAsync() => _stopTask ??= StopAnimationCoreAsync();

    public async Task RetryBrowserShutdownAsync(CancellationToken token)
    {
        await StopAnimationAsync();
        ConfirmNoControllerProcess();
        if (BrowserResourcesReleased) return;
        try { await _browserExited.Task.WaitAsync(TimeSpan.FromSeconds(3), token); }
        catch (TimeoutException) { }
    }

    private void ConfirmNoControllerProcess()
    {
        if (!_initializationFinished || _controllerWasCreated || _browser is not null || _environment is null) return;
        try
        {
            // An initialization failure may never have created a browser, so no
            // BrowserProcessExited event could exist. Query only this environment.
            if (_environment.GetProcessInfos().Count == 0) _browserProcessesMayExist = false;
        }
        catch (Exception) { /* Unknown release state remains closed, never accepted. */ }
    }

    private async Task StopAnimationCoreAsync()
    {
        try
        {
            _animation.TryStop();
            _ready.TrySetResult();
            _finished.TrySetResult();
            _lifetime.Cancel();
            DisposeBrowser();
            var elapsed = Stopwatch.StartNew();
            if (_initialization is { } initialization) await initialization.WaitAsync(TimeSpan.FromSeconds(10));
            DisposeBrowser();
            if (_browserProcessesMayExist && !_browserExited.Task.IsCompleted)
            {
                var remaining = TimeSpan.FromSeconds(10) - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero) throw new TimeoutException();
                await _browserExited.Task.WaitAsync(remaining);
            }
        }
        catch (Exception)
        {
            // Shown after the workspace opens, when startup has already confirmed the
            // browser released its resources: describe what happened, not stale advice.
            AnimationFailure ??= "开屏浏览器退出较慢，已跳过动画；本地资料未受影响。";
        }
        finally
        {
            // Cleanup must never replace the original startup failure with a disposal exception.
            try
            {
                ConfirmNoControllerProcess();
                if (BrowserResourcesReleased && _environment is { } environment)
                {
                    environment.BrowserProcessExited -= OnBrowserProcessExited;
                    _environment = null;
                }
                // No deletion: another app process may still share this fixed profile.
                if (!_closed)
                {
                    _surface.Children.Clear();
                    _fallback.Visibility = AnimationFailure is null ? Visibility.Collapsed : Visibility.Visible;
                    _surface.Children.Add(_fallback);
                }
            }
            catch (Exception) { AnimationFailure ??= "开屏资源清理未能确认；已跳过动画。"; }
        }
    }
}
