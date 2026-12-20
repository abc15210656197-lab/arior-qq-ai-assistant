using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App;

/// <summary>
/// Modal passphrase and key-recovery dialog built without MessageBox so storage actions follow the app's inline UI rules.
/// </summary>
internal sealed class ArchiveKeyPassphraseWindow : Window
{
    private readonly PasswordBox _primaryBox;
    private readonly PasswordBox? _confirmBox;
    private readonly TextBox? _filePathBox;
    private readonly TextBlock _validationText;
    private readonly Button _confirmButton;
    private readonly Button _cancelButton;
    private readonly Button? _browseButton;
    private readonly VerifiedRuntimeLayout? _recoveryRuntime;
    private readonly bool _requireConfirmation;
    private bool _busy;
    private bool _closed;

    private ArchiveKeyPassphraseWindow(string title, string description, bool requireConfirmation,
        string? initialFilePath = null, VerifiedRuntimeLayout? recoveryRuntime = null)
    {
        _requireConfirmation = requireConfirmation;
        _recoveryRuntime = recoveryRuntime;
        Closed += (_, _) => _closed = true;

        Title = title;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.White;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        FontSize = 13;

        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        root.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x23, 0x1F, 0x26))
        });
        root.Children.Add(new TextBlock
        {
            Text = description,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 14),
            Foreground = new SolidColorBrush(Color.FromRgb(0x5E, 0x56, 0x66))
        });

        if (recoveryRuntime is not null)
        {
            root.Children.Add(new TextBlock
            {
                Text = "密钥恢复文件（.qqai-key）",
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });
            var fileRow = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            fileRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _filePathBox = new TextBox
            {
                IsReadOnly = true,
                Text = initialFilePath ?? string.Empty,
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            _browseButton = new Button
            {
                Content = "选择文件…",
                Padding = new Thickness(12, 6, 12, 6),
                MinHeight = 32
            };
            _browseButton.Click += OnBrowseBackupFileClick;
            Grid.SetColumn(_browseButton, 1);
            fileRow.Children.Add(_filePathBox);
            fileRow.Children.Add(_browseButton);
            root.Children.Add(fileRow);
        }

        root.Children.Add(new TextBlock
        {
            Text = $"恢复口令（至少 {ArchiveKeyRecovery.MinimumPassphraseLength} 位字符）",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        });
        _primaryBox = new PasswordBox
        {
            MaxLength = 256,
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, requireConfirmation ? 10 : 6)
        };
        _primaryBox.PasswordChanged += (_, _) => UpdateValidation();
        root.Children.Add(_primaryBox);

        if (requireConfirmation)
        {
            root.Children.Add(new TextBlock
            {
                Text = "再次输入恢复口令",
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });
            _confirmBox = new PasswordBox
            {
                MaxLength = 256,
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 6)
            };
            _confirmBox.PasswordChanged += (_, _) => UpdateValidation();
            root.Children.Add(_confirmBox);
        }

        _validationText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 14),
            Foreground = new SolidColorBrush(Color.FromRgb(0x6D, 0x65, 0x76))
        };
        root.Children.Add(_validationText);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _cancelButton = new Button
        {
            Content = recoveryRuntime is not null ? "退出程序" : "取消",
            IsCancel = true,
            MinWidth = 84,
            MinHeight = 32,
            Padding = new Thickness(14, 5, 14, 5),
            Margin = new Thickness(0, 0, 8, 0)
        };
        _confirmButton = new Button
        {
            Content = recoveryRuntime is not null ? "恢复密钥并继续" : "确定",
            IsDefault = true,
            MinWidth = 96,
            MinHeight = 32,
            Padding = new Thickness(14, 5, 14, 5)
        };
        _confirmButton.Click += OnConfirmClick;
        actions.Children.Add(_cancelButton);
        actions.Children.Add(_confirmButton);
        root.Children.Add(actions);

        Content = root;
        Loaded += (_, _) => _primaryBox.Focus();
        UpdateValidation();
    }

    internal static string? PromptForExportPassphrase(Window? owner)
    {
        var dialog = new ArchiveKeyPassphraseWindow(
            "导出归档密钥恢复文件",
            "请设置用于加密恢复文件的口令。恢复文件与本机 Windows 账户无关，重装系统或换电脑后可用此文件 + 口令解锁既有归档。请务必妥善保存口令，遗忘后无法找回。",
            requireConfirmation: true)
        {
            Owner = owner
        };
        if (owner is null) dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dialog.ShowDialog() == true ? dialog._capturedPassphrase : null;
    }

    internal static string? PromptForVerifyPassphrase(Window? owner, string backupFilePath)
    {
        var fileName = Path.GetFileName(backupFilePath);
        var dialog = new ArchiveKeyPassphraseWindow(
            "校验密钥恢复文件",
            $"请输入恢复文件「{fileName}」的加密口令，用于核对口令是否正确以及密钥是否与当前本机归档一致。",
            requireConfirmation: false)
        {
            Owner = owner
        };
        if (owner is null) dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dialog.ShowDialog() == true ? dialog._capturedPassphrase : null;
    }

    internal static bool ShowStartupRecoveryDialog(Window? owner, VerifiedRuntimeLayout runtime)
    {
        var dialog = new ArchiveKeyPassphraseWindow(
            "恢复本机归档密钥",
            "检测到 D 盘已有加密归档数据库，但当前的本机密钥（archive-key.dpapi）缺失或无法由当前 Windows 账户解锁（常见于重装系统或换机迁移）。请选择先前导出的 .qqai-key 恢复文件并输入口令以重新绑定当前账户。",
            requireConfirmation: false,
            initialFilePath: null,
            recoveryRuntime: runtime)
        {
            Owner = owner is { IsVisible: true } ? owner : null
        };
        if (dialog.Owner is null) dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dialog.ShowDialog() == true;
    }

    private string? _capturedPassphrase;

    protected override void OnClosed(EventArgs e)
    {
        _primaryBox.Clear();
        _confirmBox?.Clear();
        base.OnClosed(e);
    }

    private void OnBrowseBackupFileClick(object sender, RoutedEventArgs e)
    {
        if (_filePathBox is null || _busy) return;
        var openDialog = new OpenFileDialog
        {
            Title = "选择归档密钥恢复文件",
            Filter = "Arior 密钥恢复文件 (*.qqai-key)|*.qqai-key|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (openDialog.ShowDialog(this) == true)
        {
            _filePathBox.Text = openDialog.FileName;
            UpdateValidation();
        }
    }

    private async void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var passphrase = _primaryBox.Password;
        if (passphrase.Length < ArchiveKeyRecovery.MinimumPassphraseLength)
        {
            ShowError($"恢复口令至少需要 {ArchiveKeyRecovery.MinimumPassphraseLength} 位字符。");
            return;
        }

        if (_requireConfirmation && !string.Equals(passphrase, _confirmBox?.Password, StringComparison.Ordinal))
        {
            ShowError("两次输入的恢复口令不一致。");
            return;
        }

        if (_recoveryRuntime is null)
        {
            _capturedPassphrase = passphrase;
            DialogResult = true;
            return;
        }

        var path = _filePathBox?.Text?.Trim();
        if (string.IsNullOrEmpty(path))
        {
            ShowError("请先选择 .qqai-key 密钥恢复文件。");
            return;
        }

        SetBusy(true, "正在验证恢复文件并解锁本机归档数据库…");
        try
        {
            await Task.Run(() => ArchiveKeyRecovery.RestoreRecoveryFile(
                _recoveryRuntime, path, passphrase, overwriteUnreadableKey: true));
            if (_closed || !IsLoaded) return;
            DialogResult = true;
        }
        catch (InvalidOperationException) when (_closed || !IsLoaded)
        {
            // The dialog closed while recovery finished; ignore DialogResult transition failure.
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or IOException or UnauthorizedAccessException)
        {
            if (_closed || !IsLoaded) return;
            SetBusy(false);
            ShowError($"恢复失败：{ex.Message}");
        }
    }

    private void SetBusy(bool busy, string? message = null)
    {
        _busy = busy;
        _primaryBox.IsEnabled = !busy;
        if (_confirmBox is not null) _confirmBox.IsEnabled = !busy;
        if (_browseButton is not null) _browseButton.IsEnabled = !busy;
        _cancelButton.IsEnabled = !busy;
        _confirmButton.IsEnabled = !busy;
        if (message is not null)
        {
            _validationText.Foreground = new SolidColorBrush(Color.FromRgb(0x5E, 0x56, 0x66));
            _validationText.Text = message;
        }
    }

    private void ShowError(string message)
    {
        _validationText.Foreground = new SolidColorBrush(Color.FromRgb(0xB1, 0x3C, 0x42));
        _validationText.Text = message;
    }

    private void UpdateValidation()
    {
        if (_busy) return;
        var passphrase = _primaryBox.Password;
        var hasFile = _recoveryRuntime is null || !string.IsNullOrWhiteSpace(_filePathBox?.Text);
        var hasMinLength = passphrase.Length >= ArchiveKeyRecovery.MinimumPassphraseLength;
        var confirmed = !_requireConfirmation || string.Equals(passphrase, _confirmBox?.Password, StringComparison.Ordinal);

        _validationText.Foreground = new SolidColorBrush(Color.FromRgb(0x6D, 0x65, 0x76));
        if (!hasFile)
        {
            _validationText.Text = "请选择先前导出的 .qqai-key 密钥恢复文件。";
        }
        else if (!hasMinLength)
        {
            _validationText.Text = $"还差 {ArchiveKeyRecovery.MinimumPassphraseLength - passphrase.Length} 位（至少 {ArchiveKeyRecovery.MinimumPassphraseLength} 位字符）。";
        }
        else if (!confirmed)
        {
            _validationText.Text = "请在下方再次输入完全一致的恢复口令。";
        }
        else
        {
            _validationText.Foreground = new SolidColorBrush(Color.FromRgb(0x2E, 0x6F, 0x40));
            _validationText.Text = _recoveryRuntime is not null ? "准备就绪，点击「恢复密钥并继续」。" : "口令格式有效。";
        }

        _confirmButton.IsEnabled = hasFile && hasMinLength && confirmed;
    }
}
