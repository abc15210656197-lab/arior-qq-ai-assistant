using System.Windows;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private void StorageManagement_OnLoaded(object sender, RoutedEventArgs args)
    { if (DataContext is MainWindowViewModel model) model.EnsureStorageManagementLoaded(); }

    private async void StorageCleanup_OnClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MainWindowViewModel model || !model.CanExecuteStorageCleanup || model.StorageCleanupPreview is not { } plan) return;
        var confirmedPlanId = plan.Id;
        if (MessageBox.Show(this, model.StorageCleanupConfirmationText, "确认清理助手存储", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        // A nested dialog can process selection changes. The model accepts only this same preview.
        await model.ExecuteStorageCleanupAsync(confirmedPlanId);
    }

    private async void RestoreStorageRanges_OnClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MainWindowViewModel model || !model.CanRestoreStorageRanges) return;
        var confirmedIds = model.CaptureStorageRestoreConversationIds();
        if (confirmedIds.Count == 0 || MessageBox.Show(this, model.StorageRestoreConfirmationText(confirmedIds),
                "允许重新补查已清理区段", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await model.RestoreStorageRangesAsync(confirmedIds);
    }
}
