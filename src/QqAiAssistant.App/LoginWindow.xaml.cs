using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App;

public partial class LoginWindow : Window
{
    private readonly RefreshableLoginCoordinator<IQqLoginSession> _coordinator;
    private readonly CancellationTokenSource _cancellation;
    private readonly DispatcherTimer _cooldownTimer;
    private readonly DeferredLoginPresentation _presentation = new();
    private readonly CancellationToken _callerCancellation;
    private Action<string>? _reportPreparing;
    private string? _hiddenFailure;
    private bool _runStarted;
    private Stopwatch? _refreshCooldown;
    private IQqLoginSession? _completedSession;
    private bool _finished;
    private bool _allowClose;
    private bool _closed;
    private bool _loginPending;
    private bool _closingRequested;
    private bool _cancellationDisposed;
    private bool _qrHidden = true;

    public LoginWindow(CancellationToken cancellation = default, Action? skipStartup = null)
    {
        _callerCancellation = cancellation;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _coordinator = new RefreshableLoginCoordinator<IQqLoginSession>(
            QqLoginSessions.CreateAsync,
            (session, generation, token) => session.LoginAsync(
                new OrderedLoginProgress(progress => QueueProgress(generation, progress)), token));
        _cooldownTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _cooldownTimer.Tick += OnCooldownTick;
        InitializeComponent();
        OwnedWindowMotion.Attach(this);
        if (skipStartup is not null)
        {
            CancelButton.Content = "跳过，先进入";
            CancelButton.Click += (_, _) => skipStartup();
        }
    }

    // Transfers only the final successful generation to App, at most once.
    public IQqLoginSession? TakeCompletedSession()
    {
        var session = _completedSession;
        _completedSession = null;
        return session;
    }

    /// <summary>Prepare without opening an empty window; show only a current, valid QR image.</summary>
    public async Task<bool> RunUntilCompletedAsync(Action<string>? reportPreparing = null)
    {
        if (_runStarted) throw new InvalidOperationException("A login prompt can only be run once.");
        _runStarted = true;
        _reportPreparing = reportPreparing;
        var owner = Owner;
        if (owner is not null) owner.Closed += OnOwnerClosed;
        try
        {
            var result = await RunLoginAsync();
            if (_hiddenFailure is { } failure && !_callerCancellation.IsCancellationRequested)
                throw new NapCatLoginException(failure);
            return result;
        }
        finally
        {
            if (owner is not null) owner.Closed -= OnOwnerClosed;
            _reportPreparing = null;
            _presentation.Finish();
            if (!_cancellationDisposed) DisposeCancellation();
        }
    }

    private async Task<bool> RunLoginAsync()
    {
        if (_closed || _loginPending || _finished) return false;
        _loginPending = true;
        try
        {
            var session = await _coordinator.RunAsync(QueueState, _cancellation.Token);
            if (_closed || _closingRequested || _cancellation.IsCancellationRequested)
            {
                await session.DisposeAsync();
                FinishDialog(false);
                return false;
            }
            _completedSession = session;
            _finished = true;
            FinishDialog(true);
            return true;
        }
        catch (OperationCanceledException)
        {
            FinishDialog(false);
            return false;
        }
        catch (Exception)
        {
            if (_closed) return false;
            ClearQr("本次登录未完成");
            StatusText.Text = _coordinator.CurrentState.Phase == LoginAttemptPhase.CleanupFailed
                ? "本次登录进程清理未能确认，已停止刷新。请关闭窗口并手动检查 QQ；不会启动第二个后端。"
                :
                "本次登录因本机配置或连接错误停止。没有读取群消息或操作其他 QQ，请关闭后重试。";
            RefreshButton.IsEnabled = false;
            CancelButton.Content = "关闭";
            CancelButton.IsEnabled = true;
            _allowClose = true;
            _hiddenFailure = StatusText.Text;
            ReportPreparing(StatusText.Text);
            FinishDialog(false);
            return false;
        }
        finally
        {
            _loginPending = false;
            LoginLoading.Visibility = Visibility.Collapsed;
            if (_closed) DisposeCancellation();
        }
    }

    private void QueueState(LoginAttemptState state)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_closed || _finished || _closingRequested || state != _coordinator.CurrentState) return;
            _presentation.ObserveAttempt(state);
            switch (state.Phase)
            {
                case LoginAttemptPhase.Preparing:
                    ClearQr("正在检查登录环境并准备新的登录尝试…");
                    StatusText.Text = "正在准备登录，请稍候…";
                    break;
                case LoginAttemptPhase.Waiting:
                    StatusText.Text = "正在尝试已保存登录；需要时会显示新的二维码。";
                    break;
                case LoginAttemptPhase.Refreshing:
                    ClearQr("正在重新获取二维码，请稍候…");
                    StatusText.Text = "正在停止助手本次登录，完成后重新获取；不会清除已保存登录。";
                    break;
                case LoginAttemptPhase.RetryableFailure:
                    ClearQr("本次登录未完成，可点击下方重新获取二维码");
                    StatusText.Text = state.Error is NapCatLoginException
                        ? state.Error.Message
                        : "本次登录未完成；已有数据和登录保留，可重新获取二维码。";
                    break;
                case LoginAttemptPhase.CleanupFailed:
                    ClearQr("清理未能确认，已停止刷新");
                    StatusText.Text = "本次登录进程清理未能确认。请关闭窗口并手动检查 QQ；不会启动第二个后端。";
                    break;
            }
            ReportPreparing(StatusText.Text);
            if (_presentation.ShouldReportHiddenFailure(state))
            {
                _hiddenFailure = StatusText.Text;
                _cancellation.Cancel();
            }
            UpdateRefreshButton();
        });
    }

    private void QueueProgress(long generation, NapCatLoginProgress progress)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_closed || _finished || _closingRequested || !_loginPending ||
                !_coordinator.IsCurrentAttempt(generation)) return;
            StatusText.Text = progress.Message;
            ReportPreparing(progress.Message);
            if (progress.ClearQrCode) ClearQr(progress.Message);
            if (progress.QrCode is not null)
            {
                QrImage.Source = progress.QrCode;
                QrPlaceholder.Visibility = Visibility.Collapsed;
                _qrHidden = false;
                // Fill the image before Show(), so a newly visible login window
                // never spends preparation time as a blank modal placeholder.
                if (_presentation.TryPresentQr(generation, _coordinator.IsCurrentAttempt(generation)))
                    Show();
            }
            UpdateRefreshButton();
        });
    }

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        if (_closed || _finished || _closingRequested || !RefreshButton.IsEnabled ||
            !_coordinator.TryRequestRefresh()) return;
        _refreshCooldown = Stopwatch.StartNew();
        _cooldownTimer.Start();
        ClearQr("正在重新获取二维码，请稍候…");
        StatusText.Text = "正在刷新，请稍候；旧二维码已清除。";
        UpdateRefreshButton();
    }

    private void OnCooldownTick(object? sender, EventArgs e)
    {
        if (_refreshCooldown is not { } cooldown || cooldown.Elapsed >= TimeSpan.FromSeconds(3))
        {
            _refreshCooldown = null;
            _cooldownTimer.Stop();
        }
        UpdateRefreshButton();
    }

    private void UpdateRefreshButton()
    {
        var phase = _coordinator.CurrentState.Phase;
        var busy = phase is LoginAttemptPhase.Preparing or LoginAttemptPhase.Refreshing;
        LoginLoading.Visibility = !_closed && !_finished && !_closingRequested &&
            (busy || phase == LoginAttemptPhase.Waiting && _qrHidden) ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.Content = busy ? "正在准备…" : _qrHidden ? "重新获取二维码" : "刷新二维码";
        AutomationProperties.SetName(RefreshButton, (string)RefreshButton.Content);
        RefreshButton.IsEnabled = !_closed && !_finished && !_closingRequested &&
            _refreshCooldown is null && phase is (LoginAttemptPhase.Waiting or LoginAttemptPhase.RetryableFailure);
    }

    private void ClearQr(string placeholder)
    {
        QrImage.Source = null;
        QrPlaceholder.Text = placeholder;
        QrPlaceholder.Visibility = Visibility.Visible;
        _qrHidden = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnOwnerClosed(object? sender, EventArgs e)
    {
        if (!_cancellationDisposed) _cancellation.Cancel();
    }

    private void ReportPreparing(string message)
    {
        if (!_presentation.HasBeenShown) _reportPreparing?.Invoke(message);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_finished || _allowClose) return;
        e.Cancel = true;
        _closingRequested = true;
        RefreshButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        _cooldownTimer.Stop();
        ClearQr("正在停止本次登录…");
        StatusText.Text = "正在停止本次登录，请稍候…";
        _cancellation.Cancel();
    }

    private void FinishDialog(bool result)
    {
        if (_closed) return;
        _allowClose = true;
        _cooldownTimer.Stop();
        QrImage.Source = null;
        RefreshButton.IsEnabled = false;
        // This window is shown asynchronously, rather than through ShowDialog.
        // Completion belongs to RunUntilCompletedAsync, including hidden success.
        Close();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _cooldownTimer.Stop();
        _cooldownTimer.Tick -= OnCooldownTick;
        if (!_cancellationDisposed) _cancellation.Cancel();
        if (!_loginPending) DisposeCancellation();
    }

    private void DisposeCancellation()
    {
        if (_cancellationDisposed) return;
        _cancellationDisposed = true;
        _cancellation.Dispose();
    }

    // Login runs on a worker after preparation. Avoid a second thread-pool
    // Progress queue that could reorder same-generation QR / clear events.
    private sealed class OrderedLoginProgress(Action<NapCatLoginProgress> report) : IProgress<NapCatLoginProgress>
    {
        public void Report(NapCatLoginProgress value) => report(value);
    }
}
