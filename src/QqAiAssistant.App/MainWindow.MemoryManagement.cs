using System.Windows;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private void OpenMemoryAiEditor(string target, string text, Action<string> apply)
    {
        if (_academicDrawerSource is not { } source) return;
        var displayTarget = MemoryDisplayText.Clean(target);
        var dialog = new MemoryAiEditWindow(displayTarget, MemoryDisplayText.Clean(text),
            (draft, instruction, token) => source.ProposeMemoryEditAsync(displayTarget, draft, instruction, token),
            edited => apply(MemoryDisplayText.Clean(edited))) { Owner = this };
        dialog.ShowDialog();
    }

    private void EditPersonalMemoryWithAi_OnClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MainWindowViewModel viewModel || !viewModel.CanEditMemoryDocument) return;
        var original = viewModel.MemoryDocumentDraft;
        OpenMemoryAiEditor("整体记忆 · 个人资料与背景", original, text =>
        {
            // Avoid applying an old dialog to a different or externally refreshed draft.
            if (ReferenceEquals(DataContext, viewModel) && viewModel.MemoryDocumentDraft == original)
            {
                viewModel.MemoryDocumentDraft = text;
                SetPersonalMemoryEditing(true);
            }
        });
    }

    private void TogglePersonalMemoryEdit_OnClick(object sender, RoutedEventArgs args) =>
        SetPersonalMemoryEditing(PersonalMemoryEditor.Visibility != Visibility.Visible);

    private void SetPersonalMemoryEditing(bool editing)
    {
        PersonalMemoryReading.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        PersonalMemoryEditor.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        PersonalMemoryEditButton.Content = editing ? "预览" : "编辑";
        if (_shellEntranceFinished && MemoryManagementPage.IsVisible)
            MotionReveal.Play(editing ? PersonalMemoryEditor : PersonalMemoryReading, offsetY: 4, durationMs: 165);
        if (editing) PersonalMemoryEditor.Focus();
    }
    internal void OpenMemoryManagement(bool groups = true)
    {
        if (DataContext is not MainWindowViewModel viewModel) return;
        CloseAcademicDrawer(animate: false, restoreFocus: false);
        viewModel.OpenMemoryManagementCommand.Execute(null);
        MemoryManagementTabs.SelectedIndex = groups ? 1 : 0;
        if (DataContext is MainWindowViewModel memoryOwner) SynchronizeSelectedGroupMemory(memoryOwner);
    }

    private bool OpenMemoryManagementForMonitorGroup(MainWindowViewModel viewModel, ModelMonitorGroupBackgroundTarget target)
    {
        if (_academicDrawerSource is null || !viewModel.OpenMonitorGroupMemory(target.GroupId)) return false;

        MemoryManagementTabs.SelectedIndex = 1;
        GroupMemoryManagement.SetMonitorGroupHint(target.GroupName);
        SynchronizeSelectedGroupMemory(viewModel);
        GroupMemoryManagement.ScrollToGroupStart();
        return true;
    }

    private void MemoryManagement_OnClick(object sender, RoutedEventArgs args) => OpenMemoryManagement();

    internal void EditLongTermPreference()
    {
        OpenMemoryManagement(groups: false);
        if (DataContext is not MainWindowViewModel { CanEditMemoryDocument: true }) return;
        SetPersonalMemoryEditing(true);
        PersonalMemoryEditor.CaretIndex = PersonalMemoryEditor.Text.Length;
        PersonalMemoryEditor.ScrollToEnd();
    }

    private void SynchronizeSelectedGroupMemory(MainWindowViewModel viewModel)
    {
        if (!viewModel.IsMemoryManagementVisible) return;
        GroupMemoryManagement.SelectGroup(viewModel.SelectedMemoryGroupId);
    }

    private bool TryOpenConversationMemory(MainWindowViewModel viewModel, GroupOptionViewModel conversation)
    {
        if (!viewModel.IsMemoryManagementVisible) return false;
        viewModel.SelectMemoryConversation(conversation);
        MemoryManagementTabs.SelectedIndex = 1;
        SynchronizeSelectedGroupMemory(viewModel);
        return true;
    }

}
