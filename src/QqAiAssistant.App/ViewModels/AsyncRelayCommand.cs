using System.Windows.Input;
using QqAiAssistant.App.Services;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.ViewModels;

/// <summary>Serializes button invocations. Owners provide a handled operation.</summary>
public sealed class AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null) : ICommand
{
    private bool _isRunning;
    public event EventHandler? CanExecuteChanged;
    public DiagnosticOperation DiagnosticOperation { get; set; }
    /// <summary>True from the start of an invocation until it has finished (CanExecuteChanged is raised on both edges).</summary>
    public bool IsRunning => _isRunning;
    public bool CanExecute(object? parameter) => !_isRunning && (canExecute?.Invoke() ?? true);
    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        _isRunning = true;
        NotifyCanExecuteChanged();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var diagnosticOperation = DiagnosticEvents.BeginOperation();
        DiagnosticEvents.Record(DiagnosticOperation, DiagnosticOutcome.Started);
        try { await execute(); DiagnosticEvents.Record(DiagnosticOperation, DiagnosticOutcome.FinishedAttempt,
            milliseconds: clock.ElapsedMilliseconds); }
        catch (OperationCanceledException)
        {
            DiagnosticEvents.Record(DiagnosticOperation, DiagnosticOutcome.Cancelled, DiagnosticFailure.Cancelled,
                clock.ElapsedMilliseconds);
            throw;
        }
        catch
        {
            DiagnosticEvents.Record(DiagnosticOperation, DiagnosticOutcome.Failed, DiagnosticFailure.Unexpected,
                clock.ElapsedMilliseconds);
            throw;
        }
        finally { _isRunning = false; NotifyCanExecuteChanged(); }
    }
    public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
