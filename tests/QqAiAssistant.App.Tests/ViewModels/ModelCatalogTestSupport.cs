using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.ViewModels;

internal static class ModelCatalogTestSupport
{
    internal static async Task RefreshAsync(MainWindowViewModel viewModel)
    {
        var command = viewModel.ConnectAiModelCommand;
        Assert.True(command.CanExecute(null));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler finished = (_, _) =>
        {
            if (command.CanExecute(null)) completed.TrySetResult();
        };
        command.CanExecuteChanged += finished;
        try
        {
            command.Execute(null);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await viewModel.AiModelCatalogTask;
        }
        finally { command.CanExecuteChanged -= finished; }
    }
}
