using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

// Run this test by itself in Release. Compare measurements on the same machine,
// with only the application DLL changed. Dispatcher latency is not display FPS.
public sealed class AcademicDrawerProbeAttribute : FactAttribute
{
    public AcademicDrawerProbeAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ARIOR_DRAWER_PERF")))
            Skip = "Set ARIOR_DRAWER_PERF to a fresh JSON path in the project temp directory to measure the synthetic drawer.";
    }
}

public sealed partial class GroupMemoryManagementRenderTests
{
    [AcademicDrawerProbe]
    public void AcademicDrawerPerformance_synthetic_scroll_switch_and_refresh()
    {
        var path = Environment.GetEnvironmentVariable("ARIOR_DRAWER_PERF")!;
        Assert.True(Path.IsPathFullyQualified(path) && Path.GetExtension(path) == ".json" &&
            Path.GetFullPath(path).StartsWith(@"D:\QQ-AI-Assistant\Temp\", StringComparison.OrdinalIgnoreCase));
        for (var parent = new FileInfo(path).Directory; parent is not null; parent = parent.Parent)
            Assert.False(parent.Attributes.HasFlag(FileAttributes.ReparsePoint));

        const int pending = 360, read = 240;
        var now = new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.FromHours(8));
        var items = Enumerable.Range(0, pending + read).Select(i => new AcademicItem($"sample-{i}",
            new($"学习任务第 {i + 1} 项", AcademicItemKind.Task, "合成通知",
                Details: string.Concat(Enumerable.Repeat("请核对本周课程练习并在课前准备好作业，提交时附上说明。", 1 + i % 5))),
            AcademicItemStatus.Active, [new($"src-{i}", "synthetic-0", GroupName, now.AddMinutes(-i))])
        {
            Disposition = i < pending ? AcademicItemDisposition.Pending : AcademicItemDisposition.Read
        }).ToArray();
        var data = new AcademicWorkflowSnapshot(true, now, [], items, 0, 0, true, true, null, 1);
        var samples = new List<(string Action, double Ms, long Bytes)>();
        int cards = 0, visuals = 0;
        host.Run(() => AsInApplication(() =>
        {
            var source = new SyntheticSource(data, []);
            var clock = Stopwatch.GetTimestamp();
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var drawer = new AcademicDrawer(source);
            // Keep the sidebar geometry, without clock animation or weather requests in the samples.
            ((FrameworkElement)drawer.FindName("SidebarFlipClock")).Visibility = Visibility.Hidden;
            ((FrameworkElement)drawer.FindName("SidebarWeatherCard")).Visibility = Visibility.Hidden;
            var shell = HostDrawerWithSidebar(drawer);
            var window = new Window
            {
                Content = shell, Width = 1440, Height = 880, Left = -10000, Top = -10000,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false
            };
            try
            {
                window.Show();
                Drain(drawer.SnapshotRefreshTask);
                Settle();
                Record("open", clock, allocated);
                var list = Assert.IsType<ListBox>(drawer.FindName("ItemList"));
                var scroll = Assert.IsType<ScrollViewer>(list.Template.FindName("PART_ScrollViewer", list));
                Assert.Equal(pending, list.Items.Count);
                var readTab = Assert.IsType<ToggleButton>(drawer.FindName("ReadTab"));
                var agendaTab = Assert.IsType<ToggleButton>(drawer.FindName("AllAgendaTab"));
                var apply = typeof(AcademicDrawer).GetMethod("ApplySnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .CreateDelegate<Action<AcademicDrawerSnapshot>>(drawer);
                var snapshot = source.GetSnapshot();
                void Switch(ToggleButton tab) => tab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, tab));

                // Warm up both folders, bindings and recycling before taking steady-state samples.
                Switch(readTab);
                Settle();
                Switch(agendaTab);
                Settle();
                for (var i = 1; i <= 6; i++)
                {
                    scroll.ScrollToVerticalOffset(480 * i);
                    Settle();
                }
                const int smallSteps = 96, pageSteps = 24;
                for (var i = 1; i <= smallSteps + pageSteps; i++)
                {
                    var previous = scroll.VerticalOffset;
                    var delta = i <= smallSteps ? 96 : 720;
                    Measure(i <= smallSteps ? "scroll96" : "scroll720", () => scroll.ScrollToVerticalOffset(previous + delta));
                    Assert.True(scroll.VerticalOffset > previous);
                    if (i == smallSteps)
                    {
                        cards = Descendants(list).OfType<Border>().Count(b => b.Name == "ChecklistRowSurface");
                        visuals = Descendants(list).Count();
                        Assert.InRange(cards, 1, pending - 1);
                    }
                }
                for (var i = 0; i < 12; i++)
                {
                    Measure("switch", () => Switch(readTab));
                    Assert.Equal(read, list.Items.Count);
                    Measure("switch", () => Switch(agendaTab));
                    Assert.Equal(pending, list.Items.Count);
                }
                for (var i = 0; i < 24; i++) Measure("refresh", () => apply(snapshot));
                Assert.Equal(pending, list.Items.Count);

                // Capture only after timing. Compare the same two synthetic viewports pixel-for-pixel.
                scroll.ScrollToTop();
                Settle();
                Capture(list, "pending");
                Switch(readTab);
                scroll.ScrollToTop();
                Settle();
                Capture(list, "read");
            }
            finally
            {
                window.Close();
                drawer.Detach();
            }

            void Settle()
            {
                shell.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                shell.UpdateLayout();
            }

            void Capture(ListBox list, string folder)
            {
                // ContextIdle can occur mid-fade. Let the presentation clock finish
                // the navigation transition without including it in the UI work sample.
                Drain(Task.Delay(350));
                Settle();
                Assert.Equal(1d, list.Opacity);
                Assert.True(list.RenderTransform.Value.IsIdentity);
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(shell.ActualWidth),
                    (int)Math.Ceiling(shell.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(shell);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = new FileStream(Path.ChangeExtension(path, folder + ".png"),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None);
                encoder.Save(output);
            }

            void Measure(string action, Action change)
            {
                var start = Stopwatch.GetTimestamp();
                var before = GC.GetAllocatedBytesForCurrentThread();
                change();
                Settle();
                Record(action, start, before);
            }
        }));

        void Record(string action, long start, long before) => samples.Add((action,
            Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - before));

        var results = samples.GroupBy(x => x.Action).Select(group =>
        {
            var times = group.Select(x => x.Ms).Order().ToArray();
            return new
            {
                action = group.Key, count = times.Length,
                medianMs = (times[(times.Length - 1) / 2] + times[times.Length / 2]) / 2,
                p95Ms = times[(int)Math.Ceiling(times.Length * 0.95) - 1],
                meanUiBytes = group.Average(x => x.Bytes),
                samples = group.Select(x => new { x.Ms, x.Bytes })
            };
        });
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, new { pending, read, cards, visuals, results });
    }
}
