namespace QqAiAssistant.App.ViewModels;

/// <summary>Where an in-app confirmation stands.</summary>
public enum StorageConfirmationPhase
{
    /// <summary>The exact plan is being computed; nothing can be confirmed yet.</summary>
    Computing,
    /// <summary>The exact plan is shown and can be confirmed while it stays valid.</summary>
    Ready,
    /// <summary>Nothing to do, or the plan could not be made; only 关闭 remains.</summary>
    Unavailable,
    /// <summary>The confirmed plan is running; it cannot be cancelled from the card.</summary>
    Executing,
    /// <summary>The result is shown; only 关闭 remains.</summary>
    Done
}

/// <summary>
/// One in-app confirmation (shown by <c>StorageConfirmationOverlay</c>). It opens at once, can compute its plan while
/// open, and runs only the action bound to the plan it shows, once. Cancelling while computing cancels <see cref="Token"/>.
/// </summary>
public sealed class StorageConfirmation : ObservableObject
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Action<StorageConfirmation> _cancel;
    private readonly Action<StorageConfirmation> _confirm;
    private Func<string?> _blockedReason = () => null;
    private Func<Task>? _run;
    private StorageConfirmationPhase _phase;
    private string _body;
    private string _progressText;
    private bool _isError;

    /// <param name="cancel">Declines (or closes) this confirmation.</param>
    /// <param name="confirm">Asks the owner to run the action bound to the shown plan.</param>
    public StorageConfirmation(string title, string confirmLabel, bool isDestructive, string computingText,
        Action<StorageConfirmation> cancel, Action<StorageConfirmation> confirm)
    {
        Title = title; ConfirmLabel = confirmLabel; IsDestructive = isDestructive;
        _progressText = computingText; _body = string.Empty; _cancel = cancel; _confirm = confirm;
        ConfirmCommand = new RelayCommand(() => _confirm(this), () => CanConfirm);
        CancelCommand = new RelayCommand(() => _cancel(this), () => CanCancel);
    }

    public string Title { get; }
    public string ConfirmLabel { get; }
    /// <summary>Destructive confirmations use the danger colour and are never triggered by Enter.</summary>
    public bool IsDestructive { get; }
    public StorageConfirmationPhase Phase => _phase;
    public bool IsComputing => _phase == StorageConfirmationPhase.Computing;
    public bool IsExecuting => _phase == StorageConfirmationPhase.Executing;
    public bool IsFinished => _phase is StorageConfirmationPhase.Done or StorageConfirmationPhase.Unavailable;
    public bool ShowsProgress => _phase is StorageConfirmationPhase.Computing or StorageConfirmationPhase.Executing;
    public bool ShowsConfirm => _phase is StorageConfirmationPhase.Computing or StorageConfirmationPhase.Ready;
    public string ProgressText => _progressText;
    /// <summary>What will be deleted (Ready), or the outcome (Unavailable / Done).</summary>
    public string Body => _body;
    public bool HasBody => _body.Length > 0;
    public bool IsError => _isError;
    /// <summary>Why the shown plan cannot run right now (it became stale, or work is in progress).</summary>
    public string BlockedText => _phase == StorageConfirmationPhase.Ready ? _blockedReason() ?? string.Empty : string.Empty;
    public bool HasBlockedText => BlockedText.Length > 0;
    public bool CanConfirm => _phase == StorageConfirmationPhase.Ready && _blockedReason() is null;
    public bool CanCancel => _phase != StorageConfirmationPhase.Executing;
    public string CancelLabel => IsFinished ? "关闭" : "取消";
    public RelayCommand ConfirmCommand { get; }
    public RelayCommand CancelCommand { get; }
    /// <summary>Cancelled when the user cancels while the plan is computing, or when the confirmation is replaced.</summary>
    public CancellationToken Token => _cancellation.Token;
    /// <summary>Runs after the user declines while computing or ready (for instance to drop the shown preview).</summary>
    internal Action? Declined { get; init; }
    /// <summary>The page status after declining; null leaves it as it is.</summary>
    internal string? CancelledText { get; init; } = "已取消，没有删除任何内容。";
    /// <summary>The outcome shown once the action has run.</summary>
    internal Func<(string Text, bool IsError)>? Result { get; init; }
    /// <summary>The action bound to the shown plan; set only together with it.</summary>
    internal Func<Task>? Run => _run;

    /// <param name="blockedReason">Null while the shown plan can run; otherwise why not (stale, or work in progress).</param>
    /// <param name="run">Runs exactly the shown plan; the owner's own gates check its identity again.</param>
    internal void SetReady(string body, Func<string?> blockedReason, Func<Task> run)
    {
        if (_phase != StorageConfirmationPhase.Computing) return;
        _blockedReason = blockedReason; _body = body; _run = run;
        SetPhase(StorageConfirmationPhase.Ready);
    }

    internal void SetUnavailable(string body, bool isError)
    {
        if (_phase != StorageConfirmationPhase.Computing) return;
        _body = body; _isError = isError;
        SetPhase(StorageConfirmationPhase.Unavailable);
    }

    /// <summary>Single use: only a Ready confirmation moves on, so a second confirm does nothing.</summary>
    internal bool TryBeginExecuting(string progressText)
    {
        if (!CanConfirm || _run is null) return false;
        _progressText = progressText;
        SetPhase(StorageConfirmationPhase.Executing);
        return true;
    }

    internal void SetDone(string body, bool isError)
    {
        if (_phase != StorageConfirmationPhase.Executing) return;
        _body = body; _isError = isError;
        SetPhase(StorageConfirmationPhase.Done);
    }

    internal void CancelPending()
    {
        if (_cancellation.IsCancellationRequested) return;
        try { _cancellation.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Re-evaluates whether the shown plan can still run.</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(CanConfirm)); OnPropertyChanged(nameof(BlockedText)); OnPropertyChanged(nameof(HasBlockedText));
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    private void SetPhase(StorageConfirmationPhase phase)
    {
        _phase = phase;
        foreach (var name in new[] { nameof(Phase), nameof(IsComputing), nameof(IsExecuting), nameof(IsFinished), nameof(ShowsProgress),
                     nameof(ShowsConfirm), nameof(ProgressText), nameof(Body), nameof(HasBody), nameof(IsError), nameof(CancelLabel), nameof(CanCancel) })
            OnPropertyChanged(name);
        Refresh(); CancelCommand.NotifyCanExecuteChanged();
    }
}
