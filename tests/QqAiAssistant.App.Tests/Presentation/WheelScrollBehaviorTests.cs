using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class WheelScrollBehaviorTests
{
    [Theory]
    [InlineData(-120, 36)]
    [InlineData(-15, 4.5)]
    [InlineData(-1200, 72)]
    [InlineData(120, -36)]
    public void Wheel_uses_bounded_pixels_rather_than_system_lines(int delta, double expected) => InSta(() =>
    {
        var content = new Border { Height = 2000 };
        var viewer = Scroller(content);
        var root = Host(viewer);
        viewer.ScrollToVerticalOffset(300);
        Drain(root);
        var before = viewer.VerticalOffset;

        var args = Wheel(content, delta);
        Drain(root);

        Assert.True(args.Handled);
        Assert.InRange(viewer.VerticalOffset - before, expected - .01, expected + .01);
    });

    [Fact]
    public void High_resolution_deltas_accumulate_without_promoting_each_to_a_notch() => InSta(() =>
    {
        var content = new Border { Height = 2000 };
        var viewer = Scroller(content);
        var root = Host(viewer);

        // Several input packets can arrive before WPF applies its pending scroll command.
        for (var index = 0; index < 8; index++) Assert.True(Wheel(content, -15).Handled);
        Drain(root);
        Assert.InRange(viewer.VerticalOffset, 35.99, 36.01);

        for (var index = 0; index < 120; index++) Assert.True(Wheel(content, -1).Handled);
        Drain(root);
        Assert.InRange(viewer.VerticalOffset, 71.99, 72.01);
    });

    [Fact]
    public void Innermost_scroller_consumes_once_and_only_an_edge_passes_to_parent() => InSta(() =>
    {
        var content = new Border { Height = 1200 };
        var inner = Scroller(content);
        inner.Height = 120;
        var stack = new StackPanel();
        stack.Children.Add(inner);
        stack.Children.Add(new Border { Height = 1200 });
        var outer = Scroller(stack);
        var root = Host(outer);

        Assert.True(Wheel(content, -120).Handled);
        Drain(root);
        Assert.InRange(inner.VerticalOffset, 35.99, 36.01);
        Assert.Equal(0, outer.VerticalOffset);

        inner.ScrollToVerticalOffset(inner.ScrollableHeight);
        Drain(root);
        var edge = inner.VerticalOffset;
        Assert.True(Wheel(content, -120).Handled);
        Drain(root);
        Assert.Equal(edge, inner.VerticalOffset);
        Assert.InRange(outer.VerticalOffset, 35.99, 36.01);

        // Reversing from that edge belongs to the inner scroller again.
        Assert.True(Wheel(content, 120).Handled);
        Drain(root);
        Assert.InRange(inner.VerticalOffset, edge - 36.01, edge - 35.99);
        Assert.InRange(outer.VerticalOffset, 35.99, 36.01);
    });

    [Fact]
    public void Wheel_does_not_capture_an_unscrollable_surface_or_a_disabled_scope() => InSta(() =>
    {
        var content = new Border { Height = 80 };
        var viewer = Scroller(content);
        var root = Host(viewer);
        Assert.False(Wheel(content, -120).Handled);
        content.Height = 2000;
        Layout(root);
        WheelScrollBehavior.SetIsEnabled(root, false);
        Assert.False(Wheel(content, -120).Handled);
        Drain(root);
        Assert.Equal(0, viewer.VerticalOffset);
    });

    [Fact]
    public void Native_scrollbar_or_keyboard_offset_is_used_by_the_next_wheel() => InSta(() =>
    {
        var content = new Border { Height = 2000 };
        var viewer = Scroller(content);
        var root = Host(viewer);
        Wheel(content, -120);
        Drain(root);
        viewer.ScrollToVerticalOffset(500);
        Drain(root);

        Wheel(content, -120);
        Drain(root);
        Assert.InRange(viewer.VerticalOffset, 535.99, 536.01);
    });

    [Fact]
    public void Tall_message_items_keep_virtualization_and_scroll_by_pixels() => InSta(() =>
    {
        var list = new ListBox { BorderThickness = new Thickness(0) };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(list, ScrollUnit.Pixel);
        for (var index = 0; index < 20; index++) list.Items.Add(new Border { Height = 500 });
        var root = Host(list);
        var viewer = Descendants(root).OfType<ScrollViewer>().Single();
        var source = (UIElement)list.ItemContainerGenerator.ContainerFromIndex(0);
        Assert.True(viewer.CanContentScroll);
        Assert.True(VirtualizingPanel.GetIsVirtualizing(list));
        Assert.True(viewer.ViewportHeight > 100);

        Assert.True(Wheel(source, -120).Handled);
        Drain(root);
        Assert.InRange(viewer.VerticalOffset, 35.99, 36.01);
        Assert.True(viewer.VerticalOffset < 500, "A wheel notch must not jump a whole long message.");
    });

    [Fact]
    public void All_main_window_lists_use_pixel_units()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var lists = document.Descendants(presentation + "ListBox").ToArray();
        Assert.Equal(6, lists.Length);
        Assert.Single(lists, list => (string?)list.Attribute("ItemsSource") == "{Binding FileLibraryItems}");
        Assert.All(lists, list => Assert.Equal("Pixel", (string?)list.Attribute("VirtualizingPanel.ScrollUnit")));
    }

    private static ScrollViewer Scroller(UIElement content) => new()
    {
        Content = content,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    };

    private static Border Host(UIElement content)
    {
        var root = new Border { Child = content, Width = 400, Height = 200 };
        WheelScrollBehavior.SetIsEnabled(root, true);
        Layout(root);
        return root;
    }

    private static MouseWheelEventArgs Wheel(UIElement source, int delta)
    {
        var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
        source.RaiseEvent(args);
        return args;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void Layout(FrameworkElement root)
    {
        root.Measure(new Size(400, 200));
        root.Arrange(new Rect(0, 0, 400, 200));
        root.UpdateLayout();
    }

    private static void Drain(FrameworkElement root)
    {
        root.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        root.UpdateLayout();
    }

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic wheel check timed out.");
        failure?.Throw();
    }
}
