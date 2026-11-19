using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

public sealed class StorageUsageBar : FrameworkElement
{
    public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(
        nameof(Rows), typeof(IReadOnlyList<StorageUsageRow>), typeof(StorageUsageBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnRowsChanged));

    private readonly List<INotifyPropertyChanged> _observedRows = [];

    public IReadOnlyList<StorageUsageRow>? Rows
    {
        get => (IReadOnlyList<StorageUsageRow>?)GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    // The rows are updated in place on a refresh, so the bar follows the collection and each row, not only a new list.
    private static void OnRowsChanged(DependencyObject owner, DependencyPropertyChangedEventArgs change)
    {
        var bar = (StorageUsageBar)owner;
        if (change.OldValue is INotifyCollectionChanged old) old.CollectionChanged -= bar.OnCollectionChanged;
        if (change.NewValue is INotifyCollectionChanged current) current.CollectionChanged += bar.OnCollectionChanged;
        bar.ObserveRows();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs change) { ObserveRows(); InvalidateVisual(); }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs change) => InvalidateVisual();

    private void ObserveRows()
    {
        foreach (var row in _observedRows) row.PropertyChanged -= OnRowChanged;
        _observedRows.Clear();
        foreach (var row in Rows ?? []) { row.PropertyChanged += OnRowChanged; _observedRows.Add(row); }
    }

    protected override void OnRender(DrawingContext context)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var bounds = new Rect(RenderSize);
        var radius = ActualHeight / 2;
        context.PushClip(new RectangleGeometry(bounds, radius, radius));
        context.DrawRectangle(Brushes.Gainsboro, null, bounds);
        var left = 0d;
        foreach (var row in Rows ?? [])
        {
            var width = Math.Min(ActualWidth - left, ActualWidth * row.SharePercent / 100);
            if (width <= 0) continue;
            var color = (Color)ColorConverter.ConvertFromString(row.AccentColor);
            context.DrawRectangle(new SolidColorBrush(color), null, new Rect(left, 0, width, ActualHeight));
            left += width;
        }
        context.Pop();
    }
}
