using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// Cleanup actions open the storage confirmation overlay. The model executes only the plan the user confirms.
/// </summary>
public partial class StorageView : Grid
{
    public StorageView() => InitializeComponent();

    private void StorageManagement_OnLoaded(object sender, RoutedEventArgs args)
    {
        InstallStorageUsageBar(StorageUsageBarHost);
        if (DataContext is MainWindowViewModel model) model.EnsureStorageManagementLoaded();
    }

    internal static StorageUsageBar InstallStorageUsageBar(Border host)
    {
        if (host.Child is StorageUsageBar existing) return existing;
        var bar = new StorageUsageBar();
        bar.SetBinding(StorageUsageBar.RowsProperty, new Binding(nameof(MainWindowViewModel.StoragePhysicalRows)));
        host.Child = bar;
        return bar;
    }

    private void StorageCleanup_OnClick(object sender, RoutedEventArgs args) =>
        OpenStorageConfirmation(sender, model => model.BeginStorageCleanupConfirmation());

    private void CleanOldReleases_OnClick(object sender, RoutedEventArgs args) =>
        OpenStorageConfirmation(sender, model => model.BeginReleaseCleanup());

    private void ConversationCacheCleanup_OnClick(object sender, RoutedEventArgs args) =>
        OpenConversationConfirmation(sender, StorageConversationCleanupKind.Cache);

    private void ConversationFullCleanup_OnClick(object sender, RoutedEventArgs args) =>
        OpenConversationConfirmation(sender, StorageConversationCleanupKind.Everything);

    // The card opens in its computing state now; the preview fills it in, and only that preview can run.
    private void OpenConversationConfirmation(object sender, StorageConversationCleanupKind kind)
    {
        if (sender is not FrameworkElement { DataContext: StorageConversationOption option }) return;
        OpenStorageConfirmation(sender, model => model.BeginConversationCleanup(option.Id, kind));
    }

    private void CleanCache_OnClick(object sender, RoutedEventArgs args) =>
        OpenStorageConfirmation(sender, model => model.BeginCacheCleanup());

    private void RestoreStorageRanges_OnClick(object sender, RoutedEventArgs args) =>
        OpenStorageConfirmation(sender, model => model.BeginStorageRestoreConfirmation());

    private void DeleteFileLibraryCopy_OnClick(object sender, RoutedEventArgs args) =>
        OpenStorageConfirmation(sender, model => model.BeginFileLibraryDelete());

    private void OpenStorageConfirmation(object sender, Func<MainWindowViewModel, StorageConfirmation?> begin)
    {
        if (DataContext is not MainWindowViewModel model) return;
        // Read when the card opens, which happens inside begin: focus returns to the button that opened it.
        StorageConfirmationLayer.ReturnFocusTarget = sender as IInputElement;
        StorageConfirmationLayer.FallbackFocusTarget = StorageManagementPage;
        if (begin(model) is null) StorageConfirmationLayer.ReturnFocusTarget = null;
    }
}
