using System.Windows.Input;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

public static class ClarificationPreferenceNavigation
{
    public static RoutedUICommand EditPreference { get; } =
        new("另记长期偏好", nameof(EditPreference), typeof(ClarificationPreferenceNavigation));

    static ClarificationPreferenceNavigation()
    {
        // Both clarification views navigate to the same user-edited document. No answer,
        // suggested option or group material is passed to the personal editor.
        CommandManager.RegisterClassCommandBinding(typeof(MainWindow), new CommandBinding(EditPreference,
            (sender, args) =>
            {
                ((MainWindow)sender).EditLongTermPreference();
                args.Handled = true;
            },
            (sender, args) =>
            {
                args.CanExecute = ((MainWindow)sender).DataContext is MainWindowViewModel vm &&
                    vm.CanOpenWorkspacePages && (vm.CanEditMemoryDocument || vm.IsAdditionalChatWindow);
                args.Handled = true;
            }));
    }
}
