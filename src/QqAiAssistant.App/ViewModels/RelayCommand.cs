using System.Windows.Input;
using QqAiAssistant.App.Services;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.ViewModels;

public sealed class RelayCommand(
    Action execute,
    Func<bool>? canExecute = null) : ICommand
{
    private readonly Action _execute = execute ??
        throw new ArgumentNullException(nameof(execute));
    private readonly Func<bool>? _canExecute = canExecute;

    public event EventHandler? CanExecuteChanged;
    public DiagnosticOperation DiagnosticOperation { get; set; }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

    public void Execute(object? parameter)
    {
        if (CanExecute(parameter))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var diagnosticOperation = DiagnosticEvents.BeginOperation();
            DiagnosticEvents.Record(DiagnosticOperation, DiagnosticOutcome.Started);
            try
            {
                _execute();
                DiagnosticEvents.Record(DiagnosticOperation, DiagnosticOutcome.FinishedAttempt, milliseconds: clock.ElapsedMilliseconds);
            }
            catch
            {
                DiagnosticEvents.Record(DiagnosticOperation, DiagnosticOutcome.Failed, DiagnosticFailure.Unexpected,
                    clock.ElapsedMilliseconds);
                throw;
            }
        }
    }

    public void NotifyCanExecuteChanged() =>
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
