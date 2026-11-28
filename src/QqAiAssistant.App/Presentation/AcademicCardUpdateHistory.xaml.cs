using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicCardUpdateHistory : UserControl
{
    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource), typeof(IEnumerable), typeof(AcademicCardUpdateHistory));

    public static readonly DependencyProperty IsInitiallyExpandedProperty = DependencyProperty.Register(
        nameof(IsInitiallyExpanded), typeof(bool), typeof(AcademicCardUpdateHistory),
        new PropertyMetadata(false, (element, _) => ((AcademicCardUpdateHistory)element).ResetExpansion()));

    private Popup? _original;
    private bool _resettingExpansion;

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public bool IsInitiallyExpanded
    {
        get => (bool)GetValue(IsInitiallyExpandedProperty);
        set => SetValue(IsInitiallyExpandedProperty, value);
    }

    public AcademicCardUpdateHistory()
    {
        InitializeComponent();
        // A recycled row must not inherit another card's open history.
        DataContextChanged += (_, _) =>
        {
            ResetExpansion();
            if (_original is not null) _original.IsOpen = false;
        };
    }

    private void ResetExpansion()
    {
        _resettingExpansion = true;
        try { HistoryExpander.IsExpanded = IsInitiallyExpanded; }
        finally { _resettingExpansion = false; }
    }

    internal FrameworkElement? FindVersion(string key)
    {
        HistoryItems.UpdateLayout();
        return HistoryItems.Items.OfType<AcademicTimelineEntry>().FirstOrDefault(entry => entry.Version.Key == key) is { } match
            ? HistoryItems.ItemContainerGenerator.ContainerFromItem(match) as FrameworkElement
            : null;
    }

    private void History_OnExpanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        // The entries are generated on the first layout after expanding.
        Dispatcher.BeginInvoke(() =>
        {
            foreach (var host in SnapshotHosts(HistoryItems)) FillSnapshot(host);
        }, DispatcherPriority.Loaded);
    }

    private void History_OnCollapsed(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        foreach (var host in SnapshotHosts(HistoryItems))
        {
            host.Content = null;
            host.ContentTemplate = null;
        }
        if (_original is not null) _original.IsOpen = false;
        // Having opened and closed the history, the user has seen these updates.
        if (!_resettingExpansion && DataContext is AcademicDrawer.AcademicDrawerRow row) FindDrawer()?.MarkUpdatesSeen(row);
    }

    private void Snapshot_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (HistoryExpander.IsExpanded && sender is ContentControl host) FillSnapshot(host);
    }

    private void FillSnapshot(ContentControl host)
    {
        if (host.DataContext is not AcademicTimelineEntry { ShowsSnapshot: true } entry || host.Content is not null ||
            DataContext is not AcademicDrawer.AcademicDrawerRow owner || FindDrawer() is not { } drawer) return;
        // Snapshots start folded: the change line above already says what is different.
        if (AcademicDrawer.CreateActivityThreadVersionRow(owner, entry.Version, openDetails: false) is { } snapshot)
        {
            host.ContentTemplate = drawer.ActivityThreadCardTemplate;
            host.Content = snapshot;
        }
        else
        {
            host.ContentTemplate = null;
            host.Content = new TextBlock { Text = "当时的卡片版本当前无法核对。", FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(0x74, 0x64, 0x4E)) };
        }
    }

    private void Original_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AcademicTimelineEntry entry } button) return;
        e.Handled = true;
        _original ??= new Popup
        {
            StaysOpen = false, AllowsTransparency = true, Placement = PlacementMode.Bottom, PopupAnimation = PopupAnimation.Fade,
            Child = new ContentControl { ContentTemplate = (DataTemplate)Resources["OriginalPopupContent"], Focusable = false }
        };
        var content = (ContentControl)_original.Child;
        if (_original.IsOpen && ReferenceEquals(content.Content, entry))
        {
            _original.IsOpen = false;
            return;
        }
        content.Content = entry;
        _original.PlacementTarget = button;
        _original.IsOpen = true;
    }

    private async void OpenOriginal_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AcademicTimelineEntry { OriginalSource: { } source } }) return;
        e.Handled = true;
        if (_original is not null) _original.IsOpen = false;
        if (FindDrawer() is { } drawer) await drawer.OpenTimelineOriginalAsync(source);
    }

    private AcademicDrawer? FindDrawer()
    {
        for (DependencyObject? parent = this; parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is AcademicDrawer drawer) return drawer;
        return null;
    }

    private static IEnumerable<ContentControl> SnapshotHosts(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is ContentControl { Name: "SnapshotHost" } host) yield return host;
            else foreach (var nested in SnapshotHosts(child)) yield return nested;
        }
    }
}
