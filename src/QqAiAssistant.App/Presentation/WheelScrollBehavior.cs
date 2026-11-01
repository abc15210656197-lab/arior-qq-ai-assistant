using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace QqAiAssistant.App.Presentation;

/// <summary>Uses small pixel steps for the assistant's wheel input, without changing system settings.</summary>
public static class WheelScrollBehavior
{
    private const double PixelsPerNotch = 36;
    private const double MaximumPixelsPerEvent = 72;
    private const double Epsilon = .001;
    private static readonly ConditionalWeakTable<ScrollViewer, ScrollState> States = new();

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(WheelScrollBehavior),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not UIElement owner) return;
        owner.PreviewMouseWheel -= OnPreviewMouseWheel;
        if ((bool)args.NewValue) owner.PreviewMouseWheel += OnPreviewMouseWheel;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs args)
    {
        // Leave modified gestures and touch/manipulation input to the native controls.
        if (args.Handled || args.Delta == 0 || Keyboard.Modifiers != ModifierKeys.None) return;
        var pixels = Math.Clamp(-(double)args.Delta / Mouse.MouseWheelDeltaForOneLine * PixelsPerNotch,
            -MaximumPixelsPerEvent, MaximumPixelsPerEvent);

        for (var current = args.OriginalSource as DependencyObject; current is not null; current = Parent(current))
        {
            if (current is ScrollViewer { IsEnabled: true } viewer &&
                viewer.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled && viewer.ScrollableHeight > Epsilon)
            {
                var state = States.GetValue(viewer, static _ => new ScrollState());
                var offset = state.EffectiveOffset(viewer);
                var next = Math.Clamp(offset + pixels, 0, viewer.ScrollableHeight);
                if (Math.Abs(next - offset) > Epsilon)
                {
                    // Retain fractional deltas and successive input that arrives before WPF applies its scroll command.
                    state.OffsetAtRequest = viewer.VerticalOffset;
                    state.RequestedOffset = next;
                    viewer.ScrollToVerticalOffset(next);
                    args.Handled = true;
                    return;
                }
            }

            if (ReferenceEquals(current, sender)) break;
        }
    }

    private static DependencyObject? Parent(DependencyObject element)
    {
        if (element is Visual or Visual3D) return VisualTreeHelper.GetParent(element);
        if (element is ContentElement content)
            return ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent;
        return LogicalTreeHelper.GetParent(element);
    }

    private sealed class ScrollState
    {
        public double? RequestedOffset { get; set; }
        public double OffsetAtRequest { get; set; }

        public double EffectiveOffset(ScrollViewer viewer)
        {
            // A native scrollbar/keyboard change wins over an older wheel request once it has been applied.
            if (RequestedOffset is { } pending && Math.Abs(viewer.VerticalOffset - OffsetAtRequest) < Epsilon)
                return Math.Clamp(pending, 0, viewer.ScrollableHeight);
            RequestedOffset = null;
            return viewer.VerticalOffset;
        }
    }
}
