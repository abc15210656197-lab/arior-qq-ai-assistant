using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App;

public partial class ProxySubscriptionLoginWindow : Window
{
    private readonly CliProxyRuntime _runtime;
    private readonly CancellationTokenSource _cancellation;
    private readonly OwnedWindowMotion _motion;
    private bool _loginPending;
    private bool _allowClose;
    private bool _closed;
    private bool _cancellationDisposed;

    public ProxySubscriptionLoginWindow(CliProxyRuntime runtime, CancellationToken cancellation = default)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        InitializeComponent();
        _motion = OwnedWindowMotion.Attach(this);
    }

    public bool IsLoginSuccessful { get; private set; }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_closed || _loginPending || IsLoginSuccessful) return;
        _loginPending = true;
        try
        {
            var result = await _runtime.LoginAsync(new Progress<string>(message =>
            {
                if (_closed || !_loginPending || IsLoginSuccessful) return;
                StatusText.Text = message;
                const string prefix = "设备代码：";
                if (message.StartsWith(prefix, StringComparison.Ordinal))
                {
                    DeviceCodeText.Text = message[prefix.Length..];
                    OpenAuthorizationButton.IsEnabled = true;
                    DeviceCodeLoading.Visibility = Visibility.Collapsed;
                }
            }), _cancellation.Token);
            IsLoginSuccessful = result;
            FinishDialog(result);
        }
        catch (OperationCanceledException) { FinishDialog(false); }
        catch (Exception exception)
        {
            if (_closed) return;
            ClearDeviceCode();
            StatusText.Text = exception is CliProxyRuntimeException ? exception.Message :
                "本次设备授权未完成。未自动批准授权，也未读取其他登录凭据，请关闭窗口后重试。";
            CancelButton.Content = "关闭";
            CancelButton.IsEnabled = true;
            _allowClose = true;
        }
        finally
        {
            _loginPending = false;
            DeviceCodeLoading.Visibility = Visibility.Collapsed;
            if (_closed) DisposeCancellation();
        }
    }

    private void OnOpenAuthorization(object sender, RoutedEventArgs e)
    {
        if (_closed || !_loginPending || !OpenAuthorizationButton.IsEnabled) return;
        try
        {
            // Only a direct user click opens this fixed official page; no code or token is attached.
            _ = Process.Start(new ProcessStartInfo(CliProxyRuntimePolicy.DeviceAuthorizationUrl) { UseShellExecute = true });
        }
        catch (Exception)
        {
            StatusText.Text = "未能打开默认浏览器。你可以手动打开上方官方地址，核对账号并输入本窗口设备代码。";
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose || IsLoginSuccessful || !_loginPending) return;
        e.Cancel = true;
        CancelButton.IsEnabled = false;
        ClearDeviceCode();
        StatusText.Text = "正在停止本次授权，请稍候…";
        _cancellation.Cancel();
    }

    private void FinishDialog(bool result)
    {
        if (_closed) return;
        _allowClose = true;
        ClearDeviceCode();
        _motion.Dismiss(() => DialogResult = result);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        ClearDeviceCode();
        if (!_cancellationDisposed) _cancellation.Cancel();
        if (!_loginPending) DisposeCancellation();
    }

    private void ClearDeviceCode()
    {
        DeviceCodeText.Text = string.Empty;
        OpenAuthorizationButton.IsEnabled = false;
    }

    private void DisposeCancellation()
    {
        if (_cancellationDisposed) return;
        _cancellationDisposed = true;
        _cancellation.Dispose();
    }
}
