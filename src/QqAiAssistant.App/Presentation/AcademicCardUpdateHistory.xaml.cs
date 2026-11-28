using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicCardUpdateHistory : UserControl
{
    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource), typeof(IEnumerable), typeof(AcademicCardUpdateHistory));

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public AcademicCardUpdateHistory()
    {
        InitializeComponent();
        // A recycled row must not inherit another card's open history.
        DataContextChanged += (_, _) => HistoryExpander.IsExpanded = false;
    }

    private void Snapshot_OnExpanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender) ||
            sender is not Expander { DataContext: AcademicCardUpdate update, Content: Border { Child: ContentControl host } }) return;

        for (DependencyObject? parent = this; parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not AcademicDrawer drawer) continue;
            var current = DataContext switch
            {
                AcademicDrawer.AcademicDrawerRow owner => owner,
                AcademicDrawer.AcademicCardVersionRow historical => drawer.FindActivityOwner(historical),
                _ => null
            };
            var row = current is null ? null : AcademicDrawer.CreateActivityThreadVersionRow(current, update.Version);
            if (row is not null)
            {
                host.ContentTemplate = drawer.ActivityThreadCardTemplate;
                host.Content = row;
            }
            else
            {
                host.Content = "当时的卡片版本当前无法核对。";
            }
            return;
        }
    }

    private void Snapshot_OnCollapsed(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) &&
            sender is Expander { Content: Border { Child: ContentControl host } })
        {
            host.Content = null;
            host.ContentTemplate = null;
        }
    }
}
