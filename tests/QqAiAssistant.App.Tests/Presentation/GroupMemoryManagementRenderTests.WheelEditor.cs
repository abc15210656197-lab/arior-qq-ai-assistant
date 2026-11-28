using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    private static void AssertAcademicWheelEditorRoundTrip()
    {
        var directory = Path.Combine(FixedRuntimeLayout.ProductionRoot, "Temp", "AcademicReplay", Guid.NewGuid().ToString("N"));
        try
        {
            using (var source = AcademicReplayDrawerSource.Open(directory, [], []))
                AsInApplication(() => ExerciseEditor(source));
            using var reopened = AcademicReplayDrawerSource.Open(directory, [], []);
            var saved = Assert.Single(reopened.GetSnapshot().Workflow!.Items).Value;
            Assert.Equal(new DateOnly(2026, 11, 22), saved.Date);
            Assert.Equal(AcademicClockTime.EndOfDay, saved.Time);
            Assert.Null(saved.EndTime);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }

        static void ExerciseEditor(AcademicReplayDrawerSource source)
        {
            var drawer = new AcademicDrawer(source);
            using var host = new HwndSource(new HwndSourceParameters("Academic editor test", 1000, 700)
            {
                PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000),
                ExtendedWindowStyle = 0x08000080 // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            });
            try
            {
                host.RootVisual = drawer;
                Layout(drawer);
                Drain(drawer.SnapshotRefreshTask);
                Click((Button)drawer.FindName("AddItemButton"));
                var title = (TextBox)drawer.FindName("TitleInput");
                var kind = (ComboBox)drawer.FindName("KindInput");
                var modal = (Grid)drawer.FindName("DrawerDialog");
                var date = Assert.IsAssignableFrom<UserControl>(drawer.FindName("DateInput"));
                var start = Assert.IsAssignableFrom<UserControl>(drawer.FindName("TimeInput"));
                var end = Assert.IsAssignableFrom<UserControl>(drawer.FindName("EndTimeInput"));
                title.Text = "悦读";
                ((TextBox)drawer.FindName("LocationInput")).Text = "教101";
                kind.SelectedIndex = 1;

                Open(date);
                var year = Wheel(date, "YearWheel");
                var month = Wheel(date, "MonthWheel");
                var day = Wheel(date, "DayWheel");
                var panel = Assert.IsAssignableFrom<FrameworkElement>(((Popup)date.FindName("WheelPopup")).Child);
                panel.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                panel.UpdateLayout();
                var centered = Assert.IsType<ListBoxItem>(year.ItemContainerGenerator.ContainerFromItem(year.SelectedItem));
                var center = centered.TranslatePoint(new Point(0, centered.ActualHeight / 2), year).Y;
                Assert.InRange(center, year.ActualHeight / 2 - 1, year.ActualHeight / 2 + 1);
                if (Environment.GetEnvironmentVariable("QQAI_LAYOUT_CAPTURE_DIR") is { Length: > 0 })
                {
                    var visualRoot = (UIElement)PresentationSource.FromVisual(panel)!.RootVisual;
                    var opacity = visualRoot.Opacity;
                    visualRoot.Opacity = panel.Opacity = 1;
                    try { CaptureWhenRequested(panel, "academic-date-wheel-synthetic.png"); }
                    finally { visualRoot.Opacity = opacity; }
                }
                year.SelectedItem = 2028;
                month.SelectedItem = 2;
                day.SelectedItem = 29;
                Assert.Equal(29, day.SelectedItem);
                year.SelectedItem = 2027;
                Assert.DoesNotContain(29, day.Items.OfType<int>());
                Assert.Equal(28, day.SelectedItem);
                year.SelectedItem = 2026;
                month.SelectedItem = 11;
                day.SelectedItem = 22;
                Apply(date);

                Open(start);
                Wheel(start, "HourWheel").SelectedItem = 18;
                var minute = Wheel(start, "MinuteWheel");
                minute.SelectedItem = 29;
                minute.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                    { RoutedEvent = Mouse.PreviewMouseWheelEvent });
                Assert.Equal(30, minute.SelectedItem);
                Apply(start);

                Open(end);
                var hour = Wheel(end, "HourWheel");
                Assert.DoesNotContain(24, hour.Items.OfType<int>());
                hour.SelectedItem = 19;
                hour.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, host, Environment.TickCount, Key.Down)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Assert.Equal(20, hour.SelectedItem);
                Wheel(end, "MinuteWheel").SelectedItem = 30;
                Apply(end);
                Save();
                var saved = Assert.Single(source.GetSnapshot().Workflow!.Items);
                Assert.Equal("悦读", saved.Value.Title);
                Assert.Equal("教101", saved.Value.Location);
                Assert.Equal(new DateOnly(2026, 11, 22), saved.Value.Date);
                Assert.Equal(new TimeOnly(18, 30), saved.Value.Time);
                Assert.Equal(new TimeOnly(20, 30), saved.Value.EndTime);

                Edit();
                Open(date);
                Assert.Equal(2026, year.SelectedItem);
                Assert.Equal(11, month.SelectedItem);
                Assert.Equal(22, day.SelectedItem);
                Clear(date);
                Open(start);
                Assert.Equal(18, Wheel(start, "HourWheel").SelectedItem);
                Assert.Equal(30, minute.SelectedItem);
                Clear(start);
                Open(end);
                Assert.Equal(20, hour.SelectedItem);
                Clear(end);
                Save();
                var cleared = Assert.Single(source.GetSnapshot().Workflow!.Items);
                Assert.Equal(saved.Id, cleared.Id);
                Assert.Null(cleared.Value.Date);
                Assert.Null(cleared.Value.Time);
                Assert.Null(cleared.Value.EndTime);

                Edit();
                kind.SelectedIndex = 0;
                Open(date);
                year.SelectedItem = 2026;
                month.SelectedItem = 11;
                day.SelectedItem = 22;
                Apply(date);
                Open(start);
                Wheel(start, "HourWheel").SelectedItem = 24;
                Assert.Equal(0, minute.SelectedItem);
                Apply(start);
                Save();

                void Edit()
                {
                    var rows = (ListBox)drawer.FindName("ItemList");
                    Layout(drawer);
                    var more = Assert.Single(Descendants(rows).OfType<Button>(), button =>
                        button.IsVisible && button.Name == "CardMoreActionsButton");
                    var menu = Assert.IsType<ContextMenu>(more.ContextMenu);
                    Assert.False(menu.IsOpen);
                    Click(more);
                    Assert.True(menu.IsOpen);
                    Assert.Same(more, menu.PlacementTarget);
                    Layout(drawer);
                    try
                    {
                        var edit = Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, "编辑"));
                        Assert.Equal(Visibility.Visible, edit.Visibility);
                        edit.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, edit));
                    }
                    finally { menu.IsOpen = false; }
                    Assert.Equal(Visibility.Visible, modal.Visibility);
                    Assert.Equal("悦读", title.Text);
                }

                void Save()
                {
                    Click((Button)drawer.FindName("SaveItemButton"));
                    var frame = new DispatcherFrame();
                    var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(5) };
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    timer.Tick += (_, _) => { if (modal.Visibility != Visibility.Visible || DateTime.UtcNow >= deadline) frame.Continue = false; };
                    timer.Start();
                    try { Dispatcher.PushFrame(frame); }
                    finally { timer.Stop(); }
                    Assert.Equal(Visibility.Collapsed, modal.Visibility);
                    Drain(drawer.SnapshotRefreshTask);
                }
            }
            finally { drawer.Detach(); }
        }

        static ListBox Wheel(UserControl picker, string name) => Assert.IsAssignableFrom<ListBox>(picker.FindName(name));
        static void Open(UserControl picker)
        {
            // Popup can clamp even an offscreen placement target back onto a monitor.
            // Hide its native visual while keeping the child available for layout and bitmap rendering.
            var popup = (Popup)picker.FindName("WheelPopup");
            var panel = (UIElement)popup.Child;
            popup.PopupAnimation = PopupAnimation.None;
            panel.Opacity = 0;
            Click((Button)picker.FindName("OpenButton"));
            if (PresentationSource.FromVisual(panel)?.RootVisual is UIElement root && !ReferenceEquals(root, panel))
            {
                root.Opacity = 0;
                panel.Opacity = 1;
            }
        }
        static void Apply(UserControl picker) => Click((Button)picker.FindName("ApplyButton"));
        static void Clear(UserControl picker) => Click((Button)picker.FindName("ClearButton"));
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }
}
