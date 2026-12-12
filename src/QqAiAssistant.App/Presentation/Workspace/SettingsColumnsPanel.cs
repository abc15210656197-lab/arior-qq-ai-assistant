using System.Windows;
using System.Windows.Controls;

namespace QqAiAssistant.App.Presentation;

/// <summary>Single readable settings column, anchored on the left of wide pages.</summary>
public sealed class SettingsColumnsPanel : Panel
{
    private const double Gap = 32;
    internal const double MaximumColumnWidth = 760;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : MaximumColumnWidth;
        var cell = new Size(Math.Min(MaximumColumnWidth, width), double.PositiveInfinity);
        var height = Math.Max(0, InternalChildren.Count - 1) * Gap;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(cell);
            height += child.DesiredSize.Height;
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = Math.Min(MaximumColumnWidth, finalSize.Width);
        var top = 0d;
        foreach (UIElement child in InternalChildren)
        {
            child.Arrange(new Rect(0, top, width, child.DesiredSize.Height));
            top += child.DesiredSize.Height + Gap;
        }
        return finalSize;
    }
}
