using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool _isArchiveBackupBusy;
    private string _archiveBackupStatus =
        "归档密钥绑定当前 Windows 账户；重装系统或换机前建议导出恢复文件，也可随时离线导出明文归档。";
    private bool _archiveBackupStatusIsError;

    public bool IsArchiveBackupBusy
    {
        get => _isArchiveBackupBusy;
        private set
        {
            if (!SetProperty(ref _isArchiveBackupBusy, value)) return;
            OnPropertyChanged(nameof(CanRunArchiveBackup));
        }
    }

    public bool CanRunArchiveBackup =>
        !_disposed && _storageManagementService is not null && !IsStorageManagementBusy && !IsArchiveBackupBusy;

    public string ArchiveBackupStatus
    {
        get => _archiveBackupStatus;
        private set => SetProperty(ref _archiveBackupStatus, value);
    }

    public bool ArchiveBackupStatusIsError
    {
        get => _archiveBackupStatusIsError;
        private set => SetProperty(ref _archiveBackupStatusIsError, value);
    }

    public async Task<ArchiveKeyBackupSummary?> ExportArchiveKeyRecoveryAsync(string destinationPath, string passphrase,
        CancellationToken token = default)
    {
        if (!CanRunArchiveBackup || _storageManagementService is not { } service) return null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, token);
        IsArchiveBackupBusy = true;
        SetArchiveBackupStatus("正在导出并回读校验密钥恢复文件…");
        try
        {
            var summary = await service.ExportArchiveKeyRecoveryAsync(destinationPath, passphrase, cancellation.Token);
            if (_disposed) return null;
            var scope = summary.IncludesModelUsageKey ? "已包含归档主密钥与模型用量密钥" : "已包含归档主密钥";
            SetArchiveBackupStatus(
                $"已导出恢复文件并通过回读自检：{summary.DestinationPath}（{scope}，指纹 {summary.KeyFingerprint}）。请与恢复口令分开保管。");
            return summary;
        }
        catch (OperationCanceledException)
        {
            if (!_disposed) SetArchiveBackupStatus("已取消导出密钥恢复文件。");
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or IOException or UnauthorizedAccessException)
        {
            if (!_disposed) SetArchiveBackupStatus($"导出密钥恢复文件失败：{ex.Message}", error: true);
            return null;
        }
        finally
        {
            IsArchiveBackupBusy = false;
        }
    }

    public async Task<ArchiveKeyVerificationResult?> VerifyArchiveKeyRecoveryAsync(string backupPath, string passphrase,
        CancellationToken token = default)
    {
        if (!CanRunArchiveBackup || _storageManagementService is not { } service) return null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, token);
        IsArchiveBackupBusy = true;
        SetArchiveBackupStatus("正在校验恢复文件与本机归档一致性…");
        try
        {
            var result = await service.VerifyArchiveKeyRecoveryAsync(backupPath, passphrase, cancellation.Token);
            if (_disposed) return null;
            if (result.MatchesCurrentArchiveKey && result.MatchesDatabase)
            {
                SetArchiveBackupStatus(
                    $"校验通过：口令正确，恢复文件（指纹 {result.KeyFingerprint}）与当前本机密钥及归档数据库完全匹配。");
            }
            else if (result.MatchesDatabase)
            {
                SetArchiveBackupStatus(
                    $"恢复文件可解密当前归档数据库（指纹 {result.KeyFingerprint}），但与当前 .dpapi 密钥文件状态不一致。");
            }
            else if (result.MatchesCurrentArchiveKey)
            {
                SetArchiveBackupStatus(
                    $"恢复文件与当前本机密钥匹配（指纹 {result.KeyFingerprint}）；本机暂未检测到已创建的归档数据库文件。");
            }
            else
            {
                SetArchiveBackupStatus(
                    $"恢复文件本身可正常解密（指纹 {result.KeyFingerprint}），但与当前本机归档密钥及数据库不匹配，请确认是否对应同一份归档。",
                    error: true);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            if (!_disposed) SetArchiveBackupStatus("已取消校验密钥恢复文件。");
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or IOException or UnauthorizedAccessException)
        {
            if (!_disposed) SetArchiveBackupStatus($"校验失败：{ex.Message}", error: true);
            return null;
        }
        finally
        {
            IsArchiveBackupBusy = false;
        }
    }

    public async Task<ArchivePortableExportResult?> ExportPortableArchiveAsync(string targetParentDirectory,
        CancellationToken token = default)
    {
        if (!CanRunArchiveBackup || _storageManagementService is not { } service) return null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, token);
        IsArchiveBackupBusy = true;
        SetArchiveBackupStatus("正在准备离线明文归档导出…");
        try
        {
            var progress = new Progress<ArchiveExportProgress>(update =>
            {
                if (_disposed) return;
                SetArchiveBackupStatus(update.TotalConversations > 0
                    ? $"{update.CurrentStage}（累计 {update.ExportedMessages:N0} 条消息）"
                    : update.CurrentStage);
            });
            var result = await service.ExportPortableArchiveAsync(targetParentDirectory, progress, cancellation.Token);
            if (_disposed) return null;
            var extra = new List<string>();
            if (result.ChatSessionsExported > 0) extra.Add($"问答 {result.ChatSessionsExported:N0} 段");
            if (result.IncludedAcademicWorkspace) extra.Add("含学业工作区");
            var extraSuffix = extra.Count > 0 ? "，" + string.Join("，", extra) : string.Empty;
            SetArchiveBackupStatus(
                $"离线导出完成：共 {result.ConversationsExported:N0} 个会话、{result.MessagesExported:N0} 条消息{extraSuffix}。位置：{result.OutputDirectory}（未加密明文，请妥善保管）。");
            return result;
        }
        catch (OperationCanceledException)
        {
            if (!_disposed) SetArchiveBackupStatus("已取消离线归档导出。");
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!_disposed) SetArchiveBackupStatus($"导出归档失败：{ex.Message}", error: true);
            return null;
        }
        finally
        {
            IsArchiveBackupBusy = false;
        }
    }

    private void SetArchiveBackupStatus(string text, bool error = false)
    {
        ArchiveBackupStatus = text;
        ArchiveBackupStatusIsError = error;
    }
}
