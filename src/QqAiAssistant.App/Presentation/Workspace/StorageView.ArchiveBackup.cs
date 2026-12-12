using System.Windows;
using Microsoft.Win32;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

public partial class StorageView
{
    private async void ExportArchiveKeyBackup_OnClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MainWindowViewModel model || !model.CanRunArchiveBackup ||
            Window.GetWindow(this) is not { } owner) return;
        var passphrase = ArchiveKeyPassphraseWindow.PromptForExportPassphrase(owner);
        if (string.IsNullOrEmpty(passphrase)) return;

        var saveDialog = new SaveFileDialog
        {
            Title = "保存归档密钥恢复文件",
            Filter = "Arior 密钥恢复文件 (*.qqai-key)|*.qqai-key|所有文件 (*.*)|*.*",
            DefaultExt = ".qqai-key",
            AddExtension = true,
            FileName = $"arior-archive-key-{DateTimeOffset.Now:yyyyMMdd}.qqai-key"
        };
        if (saveDialog.ShowDialog(owner) != true || string.IsNullOrWhiteSpace(saveDialog.FileName)) return;

        await model.ExportArchiveKeyRecoveryAsync(saveDialog.FileName, passphrase);
    }

    private async void VerifyArchiveKeyBackup_OnClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MainWindowViewModel model || !model.CanRunArchiveBackup ||
            Window.GetWindow(this) is not { } owner) return;
        var openDialog = new OpenFileDialog
        {
            Title = "选择要校验的归档密钥恢复文件",
            Filter = "Arior 密钥恢复文件 (*.qqai-key)|*.qqai-key|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (openDialog.ShowDialog(owner) != true || string.IsNullOrWhiteSpace(openDialog.FileName)) return;

        var passphrase = ArchiveKeyPassphraseWindow.PromptForVerifyPassphrase(owner, openDialog.FileName);
        if (string.IsNullOrEmpty(passphrase)) return;

        await model.VerifyArchiveKeyRecoveryAsync(openDialog.FileName, passphrase);
    }

    private async void ExportPortableArchive_OnClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MainWindowViewModel model || !model.CanRunArchiveBackup ||
            Window.GetWindow(this) is not { } owner) return;
        var folderDialog = new OpenFolderDialog
        {
            Title = "选择明文归档导出目录（将在其中新建带时间戳的子目录）"
        };
        if (folderDialog.ShowDialog(owner) != true || string.IsNullOrWhiteSpace(folderDialog.FolderName)) return;

        await model.ExportPortableArchiveAsync(folderDialog.FolderName);
    }
}
