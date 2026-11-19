using System.Windows;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private void FileLibraryList_OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.WidthChanged && args.NewSize.Width > 0 && DataContext is MainWindowViewModel model)
            model.ResizeFileLibraryGallery(args.NewSize.Width);
    }

    private void ToggleFileLibrarySelection_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: FileLibraryItemViewModel item } &&
            DataContext is MainWindowViewModel model)
            model.ToggleFileLibrarySelection(item);
    }
}
