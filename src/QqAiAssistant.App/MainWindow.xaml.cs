using System.Windows;

namespace QqAiAssistant.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        MinHeight = Math.Min(560, SystemParameters.WorkArea.Height);
        MinWidth = Math.Min(980, SystemParameters.WorkArea.Width);
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
    }
}
