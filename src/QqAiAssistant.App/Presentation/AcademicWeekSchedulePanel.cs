using System.Windows;
using System.Windows.Controls;

namespace QqAiAssistant.App.Presentation;

/// <summary>Places schedule cards using the projected minute positions and relative column widths.</summary>
public sealed class AcademicWeekSchedulePanel : Panel
{
    public static readonly DependencyProperty StartOffsetProperty = RegisterPosition("StartOffset", 0);
    public static readonly DependencyProperty CardHeightProperty = RegisterPosition("CardHeight", 0);
    public static readonly DependencyProperty ColumnLeftProperty = RegisterPosition("ColumnLeft", 0);
    public static readonly DependencyProperty ColumnWidthProperty = RegisterPosition("ColumnWidth", 1);

    public static void SetStartOffset(DependencyObject element, double value) => element.SetValue(StartOffsetProperty, value);
    public static double GetStartOffset(DependencyObject element) => (double)element.GetValue(StartOffsetProperty);
    public static void SetCardHeight(DependencyObject element, double value) => element.SetValue(CardHeightProperty, value);
    public static double GetCardHeight(DependencyObject element) => (double)element.GetValue(CardHeightProperty);
    public static void SetColumnLeft(DependencyObject element, double value) => element.SetValue(ColumnLeftProperty, value);
    public static double GetColumnLeft(DependencyObject element) => (double)element.GetValue(ColumnLeftProperty);
    public static void SetColumnWidth(DependencyObject element, double value) => element.SetValue(ColumnWidthProperty, value);
    public static double GetColumnWidth(DependencyObject element) => (double)element.GetValue(ColumnWidthProperty);

    private static DependencyProperty RegisterPosition(string name, double defaultValue) =>
        DependencyProperty.RegisterAttached(name, typeof(double), typeof(AcademicWeekSchedulePanel),
            new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsParentMeasure |
                FrameworkPropertyMetadataOptions.AffectsParentArrange));

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (UIElement card in InternalChildren)
            card.Measure(new Size(availableSize.Width * GetColumnWidth(card), GetCardHeight(card)));
        return new Size();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (UIElement card in InternalChildren)
            card.Arrange(new Rect(GetColumnLeft(card) * finalSize.Width, GetStartOffset(card),
                GetColumnWidth(card) * finalSize.Width, GetCardHeight(card)));
        return finalSize;
    }
}
