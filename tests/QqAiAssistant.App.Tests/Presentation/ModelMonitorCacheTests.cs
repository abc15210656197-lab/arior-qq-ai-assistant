using System.Collections;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void ModelMonitor_reuses_frozen_strands_and_labels_until_render_inputs_change() => host.Run(() =>
    {
        var canvas = new ModelMonitorCanvas { Width = 1060, Height = 660 };
        var planet = new MonitorPlanetVisualState("active", ModelPlanetKind.Academic, "call", "学业整理",
            true, true, false, 1, "处理中", []);
        var state = new MonitorCanvasState("test", 1, false, "test", "处理中", [planet]);
        canvas.UpdateState(state);
        using var window = new HwndSource(new HwndSourceParameters("Monitor drawing cache", 1400, 900)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        window.RootVisual = canvas;
        Assert.True(PumpMonitorMotionUntil(() => canvas.IsLoaded && canvas.RenderSize == new Size(1060, 660) &&
            VisualTreeHelper.GetDrawing(canvas) is not null));
        canvas.AdvanceMotionFrame(0.02);

        var labels = Assert.IsAssignableFrom<IDictionary>(typeof(ModelMonitorCanvas)
            .GetField("_labels", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(canvas));
        var first = BaseStrands();
        var firstLabels = labels.Values.Cast<FormattedText>().ToArray();
        Assert.NotEmpty(firstLabels);
        Assert.Equal(9, first.Length);
        Assert.All(first, strand =>
        {
            Assert.True(strand.Geometry.IsFrozen);
            Assert.True(strand.Pen!.IsFrozen);
            Assert.True(strand.Pen.Brush.IsFrozen);
        });

        var center = Assert.Single(canvas.GetActivePlanetPositions());
        var firstArc = ProgressArc();
        canvas.AdvanceMotionFrame(0.02);
        Assert.Equal(center, Assert.Single(canvas.GetActivePlanetPositions()));
        Assert.NotSame(firstArc, ProgressArc());
        var second = BaseStrands();
        Assert.Equal(first.Length, second.Length);
        for (var i = 0; i < first.Length; i++)
        {
            Assert.Same(first[i].Geometry, second[i].Geometry);
            Assert.Same(first[i].Pen, second[i].Pen);
        }
        var secondLabels = labels.Values.Cast<FormattedText>().ToArray();
        Assert.Equal(firstLabels.Length, secondLabels.Length);
        for (var i = 0; i < firstLabels.Length; i++)
            Assert.Same(firstLabels[i], secondLabels[i]);

        canvas.Width = 1120;
        canvas.Height = 690;
        Layout(canvas, 1120, 690);
        canvas.AdvanceMotionFrame(0.02);
        var resized = BaseStrands();
        Assert.NotSame(first[4].Geometry, resized[4].Geometry);
        Assert.NotEqual(first[4].Geometry.Bounds, resized[4].Geometry.Bounds);
        Assert.DoesNotContain(firstLabels[0], labels.Values.Cast<FormattedText>());

        typeof(ModelMonitorCanvas).GetMethod("OnDpiChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(canvas, [new DpiScale(1, 1), new DpiScale(1.25, 1.25)]);
        Assert.Empty(labels);
        canvas.AdvanceMotionFrame(0.02);
        var dpiChanged = BaseStrands();
        Assert.NotSame(resized[4].Geometry, dpiChanged[4].Geometry);
        Assert.NotEmpty(labels);

        typeof(ModelMonitorCanvas).GetMethod("OnOrbitSystemParametersChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(canvas, [null, new PropertyChangedEventArgs(nameof(SystemParameters.HighContrast))]);
        Assert.Empty(labels);
        canvas.AdvanceMotionFrame(0.02);
        Assert.NotSame(dpiChanged[4].Geometry, BaseStrands()[4].Geometry);

        for (var i = 0; i < 150; i++)
        {
            canvas.UpdateState(state with { StarHeadline = $"model {i}" });
            canvas.AdvanceMotionFrame(0.02);
        }
        Assert.InRange(labels.Count, 1, 128);

        GeometryDrawing[] BaseStrands() => Drawings(VisualTreeHelper.GetDrawing(canvas))
            .Where(drawing => drawing.Geometry is StreamGeometry &&
                drawing.Pen?.Brush is LinearGradientBrush { GradientStops.Count: 4 }).ToArray();

        Geometry ProgressArc() => Assert.Single(Drawings(VisualTreeHelper.GetDrawing(canvas)), drawing =>
            drawing.Geometry is StreamGeometry && drawing.Pen is { Thickness: 1.45, Brush: SolidColorBrush }).Geometry;
    });

    [Fact]
    public void ModelMonitor_detail_clip_reuses_frozen_geometry_when_obstructions_are_unchanged() => host.Run(() =>
    {
        var monitor = new ModelMonitorView();
        try
        {
            Layout(monitor, 1600, 900);
            var selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic);
            monitor.ToggleDetail(selection);
            var canvas = Assert.IsType<ModelMonitorCanvas>(monitor.FindName("OrbitCanvas"));
            var panel = Assert.IsType<Canvas>(monitor.FindName("OrbitDetailHost"));
            var surface = Assert.IsType<Border>(Assert.Single(panel.Children.Cast<UIElement>()));
            var footprint = canvas.GetDetailAnchor(selection).Footprint;
            var update = typeof(ModelMonitorView).GetMethod("UpdateDetailClips", BindingFlags.Instance | BindingFlags.NonPublic)!;

            Canvas.SetLeft(surface, footprint.Left - 10);
            Canvas.SetTop(surface, footprint.Top - 10);
            update.Invoke(monitor, null);
            var clip = Assert.IsAssignableFrom<Geometry>(surface.Clip);
            Assert.True(clip.IsFrozen);
            Assert.False(clip.FillContains(new Point(11, 11)));
            update.Invoke(monitor, null);
            Assert.Same(clip, surface.Clip);

            Canvas.SetLeft(surface, footprint.Left - 8);
            update.Invoke(monitor, null);
            Assert.NotSame(clip, surface.Clip);
            Assert.True(Assert.IsAssignableFrom<Geometry>(surface.Clip).IsFrozen);

            Canvas.SetLeft(surface, footprint.Right + 10);
            update.Invoke(monitor, null);
            Assert.Null(surface.Clip);
        }
        finally { monitor.Detach(); }
    });

    [Fact]
    public void ModelMonitor_coalesces_workspace_bursts_and_reads_the_latest_model() => host.Run(() =>
    {
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()), [],
            new(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(7), TimeZoneInfo.Utc));
        var monitor = new ModelMonitorView();
        using var window = new HwndSource(new HwndSourceParameters("Monitor workspace refresh", 1500, 900)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        window.RootVisual = monitor;
        try
        {
            Assert.True(PumpMonitorMotionUntil(() => monitor.IsLoaded && monitor.IsVisible));
            monitor.Configure(new ModelActivityHub(), null, viewModel);
            var canvas = Assert.IsType<ModelMonitorCanvas>(monitor.FindName("OrbitCanvas"));
            var state = typeof(ModelMonitorCanvas).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!;
            SetBurst("first", "second", "third");
            Assert.Equal("third", Assert.IsType<MonitorCanvasState>(state.GetValue(canvas)).StarHeadline);
            SetBurst("fourth", "fifth");
            Assert.Equal("fifth", Assert.IsType<MonitorCanvasState>(state.GetValue(canvas)).StarHeadline);
        }
        finally
        {
            monitor.Detach();
            window.RootVisual = null;
        }

        void SetBurst(params string[] modelNames)
        {
            var posted = 0;
            var hooks = monitor.Dispatcher.Hooks;
            hooks.OperationPosted += CountBackgroundWork;
            try
            {
                foreach (var modelName in modelNames) viewModel.SelectedAiModel = modelName;
            }
            finally { hooks.OperationPosted -= CountBackgroundWork; }
            Assert.Equal(1, posted);
            monitor.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

            void CountBackgroundWork(object? sender, DispatcherHookEventArgs args)
            {
                if (monitor.Dispatcher.CheckAccess() && args.Operation.Priority == DispatcherPriority.Background) posted++;
            }
        }
    });
}
