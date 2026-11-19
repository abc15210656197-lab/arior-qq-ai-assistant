using System.Windows;
using System.Windows.Input;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicLearningReviewWindow : Window
{
    internal AcademicLearningReviewWindow(MainWindowViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 28);
        MaxWidth = Math.Max(MinWidth, SystemParameters.WorkArea.Width - 28);
        OwnedWindowMotion.Attach(this);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs args)
    {
        base.OnPreviewKeyDown(args);
        if (args.Handled || args.Key != Key.Escape) return;
        args.Handled = true;
        Close();
    }

    private void Close_OnClick(object sender, RoutedEventArgs args) => Close();
}
