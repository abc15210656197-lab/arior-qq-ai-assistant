using QqAiAssistant.App.Services;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private LocalDiagnosticLog? _diagnostics;
    private bool _isDiagnosticsChanging;
    public bool IsDiagnosticsAvailable => _diagnostics is not null;
    public bool IsDiagnosticsChanging { get => _isDiagnosticsChanging; private set => SetProperty(ref _isDiagnosticsChanging, value); }
    public string DiagnosticsStatus => _diagnostics is null ? "本地诊断未启动" :
        $"仅保存操作、耗时、计数和错误码 · D:\\QQ-AI-Assistant\\Logs\\Diagnostics · 最多 10 MB / 7 天 · 丢弃 {_diagnostics.DroppedEvents} 条诊断事件";
    public bool DiagnosticsEnabled
    {
        get => _diagnostics?.Enabled ?? false;
        set
        {
            if (_diagnostics is null || IsDiagnosticsChanging || value == _diagnostics.Enabled) return;
            DiagnosticsPreferenceTask = ChangeDiagnosticsAsync(value);
        }
    }
    public Task DiagnosticsPreferenceTask { get; private set; } = Task.CompletedTask;

    public void ConfigureDiagnostics(LocalDiagnosticLog log)
    {
        _diagnostics = log;
        OnPropertyChanged(nameof(IsDiagnosticsAvailable));
        OnPropertyChanged(nameof(DiagnosticsEnabled));
        OnPropertyChanged(nameof(DiagnosticsStatus));
        foreach (var (command, operation) in new[]
        {
            (ConnectCommand, DiagnosticOperation.ConnectQq), (SynchronizeCommand, DiagnosticOperation.Backfill),
            (RefreshMessagesCommand, DiagnosticOperation.RefreshMessages),
            (RecheckMessagesCommand, DiagnosticOperation.RefreshMessages), (AskAiCommand, DiagnosticOperation.AskAi),
            (ConnectAiModelCommand, DiagnosticOperation.ConnectModel), (RefreshInboxCommand, DiagnosticOperation.OpenInbox)
        }) command.DiagnosticOperation = operation;
        foreach (var (command, operation) in new[]
        {
            (ShowInboxCommand, DiagnosticOperation.OpenInbox), (ShowAiCommand, DiagnosticOperation.OpenChat),
            (PauseHistoryCommand, DiagnosticOperation.PauseBackfill)
        }) command.DiagnosticOperation = operation;
    }

    private async Task ChangeDiagnosticsAsync(bool enabled)
    {
        IsDiagnosticsChanging = true;
        try
        {
            await Task.Run(() =>
            {
                _diagnostics!.SetEnabled(enabled);
                TokenAuditEvents.Current?.SyncEnabled(enabled);
            });
        }
        catch { SetWorkspaceNotice(enabled ? "本地诊断开启设置未能保存；不影响收件和问答。" :
            "本次已停止诊断记录，但关闭设置未能保存；重启后请核对开关。不影响收件和问答。"); }
        finally
        {
            IsDiagnosticsChanging = false;
            OnPropertyChanged(nameof(DiagnosticsEnabled));
            OnPropertyChanged(nameof(DiagnosticsStatus));
        }
    }

    private void RecordReceptionDiagnostic(DesktopSessionStatus status)
    {
        if (status.ReceptionHealth is { } health)
            DiagnosticEvents.Record(DiagnosticOperation.AutoReceive,
                health.State is ReceptionHealthState.Failed or ReceptionHealthState.Paused ? DiagnosticOutcome.Failed : DiagnosticOutcome.Changed,
                health.State == ReceptionHealthState.Failed ? DiagnosticFailure.StorageDenied :
                    health.HasPotentialGap ? DiagnosticFailure.SourceUnavailable : DiagnosticFailure.None,
                count: health.RetryAttempt);
        if (status.HistoryProgress is { } progress)
            DiagnosticEvents.Record(DiagnosticOperation.Backfill,
                progress.Phase == DesktopHistoryPhase.Failed ? DiagnosticOutcome.Failed : DiagnosticOutcome.Changed,
                DiagnosticEvents.ForHistory(progress.ErrorCode),
                count: progress.Processed, pages: progress.Pages);
    }
}
