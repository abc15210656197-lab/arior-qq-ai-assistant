using System.Windows;
using System.Windows.Controls;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private void SettingsColumns_OnLoaded(object sender, RoutedEventArgs args)
    { if (sender is Grid host) InstallSettingsColumns(host); }

    internal static SettingsColumnsPanel InstallSettingsColumns(Grid host)
    {
        if (host.Children.Count == 1 && host.Children[0] is SettingsColumnsPanel ready) return ready;
        var sections = host.Children.Cast<UIElement>().ToArray();
        host.Children.Clear();
        var panel = new SettingsColumnsPanel();
        foreach (var section in sections) panel.Children.Add(section);
        host.Children.Add(panel);
        return panel;
    }
}

/// <summary>Settings sections use the available content width; compact windows retain one readable column.</summary>
public sealed class SettingsColumnsPanel : Panel
{
    private const double Gap = 32;
    private const double TwoColumnThreshold = 680;
    private int Columns(double width) => width >= TwoColumnThreshold && InternalChildren.Count > 1 ? 2 : 1;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? Math.Max(0, availableSize.Width) : TwoColumnThreshold;
        var columns = Columns(width);
        var cellWidth = Math.Max(0, (width - Gap * (columns - 1)) / columns);
        var height = 0d;
        for (var start = 0; start < InternalChildren.Count; start += columns)
        {
            var rowHeight = 0d;
            for (var column = 0; column < columns && start + column < InternalChildren.Count; column++)
            {
                var child = InternalChildren[start + column];
                child.Measure(new(cellWidth, double.PositiveInfinity));
                rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            }
            height += rowHeight + (start + columns < InternalChildren.Count ? Gap : 0);
        }
        return new(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var columns = Columns(finalSize.Width);
        var cellWidth = Math.Max(0, (finalSize.Width - Gap * (columns - 1)) / columns);
        var top = 0d;
        for (var start = 0; start < InternalChildren.Count; start += columns)
        {
            var rowHeight = 0d;
            for (var column = 0; column < columns && start + column < InternalChildren.Count; column++)
                rowHeight = Math.Max(rowHeight, InternalChildren[start + column].DesiredSize.Height);
            for (var column = 0; column < columns && start + column < InternalChildren.Count; column++)
                InternalChildren[start + column].Arrange(new Rect(column * (cellWidth + Gap), top, cellWidth, rowHeight));
            top += rowHeight + Gap;
        }
        return finalSize;
    }
}
