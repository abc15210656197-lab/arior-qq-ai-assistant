using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void Material_motion_freezes_at_the_hit_position_until_the_last_real_detail_pane_finishes() => host.Run(() =>
    {
        // Native windows can be capped by the current work area and DPI. Give the
        // real monitor control a fixed viewport inside the non-activating window.
        var monitor = new ModelMonitorView { Width = 1660, Height = 960 };
        monitor.Resources["WorkspaceRailWidth"] = new GridLength(280);
        var viewport = new Canvas { Children = { monitor } };
        var window = new Window
        {
            Content = viewport,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000, Width = 1660, Height = 960,
            ShowInTaskbar = false, ShowActivated = false
        };
        monitor.Configure(new ModelActivityHub(), null, null);
        try
        {
            window.Show();
            var canvas = Assert.IsType<ModelMonitorCanvas>(monitor.FindName("OrbitCanvas"));
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsLoaded && canvas.ActualWidth > 1000),
                $"The offscreen monitor viewport did not load at its test size. Orbit canvas: {canvas.RenderSize}.");
            monitor.SelectDemoScenario("single");
            window.UpdateLayout();
            canvas.SettleLayoutForTest();

            var targets = Enum.GetValues<ModelMaterialKind>()
                .Select(kind => new MonitorSelection(MonitorSelectionKind.Material, Material: kind)).ToArray();
            var atRest = Centers();
            if (!SystemParameters.ClientAreaAnimation)
            {
                canvas.AdvanceMotionFrame(6);
                Assert.Equal(atRest, Centers());
                return;
            }

            canvas.AdvanceMotionFrame(1.0 / 30);
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsMaterialMotionReady));
            window.UpdateLayout();
            Assert.True(canvas.IsArrangeValid);
            canvas.AdvanceMotionFrame(20);
            Assert.True(canvas.IsArrangeValid);
            var frozen = Centers();
            Assert.Contains(frozen.Zip(atRest), pair => (pair.First - pair.Second).Length > 2);
            var drawing = Assert.IsType<DrawingGroup>(VisualTreeHelper.GetDrawing(canvas));
            var drawnBalls = DrawnCircles(drawing).ToArray();
            foreach (var target in targets)
            {
                var (center, radius) = canvas.GetSelectionAnchor(target);
                Assert.Contains(drawnBalls, circle => circle.Center == center && circle.RadiusX == radius);
            }

            var first = targets.Single(target => target.Material == ModelMaterialKind.QqMessages);
            OpenAtVisibleCenter(first);
            window.UpdateLayout();
            var nextTargets = targets.Where(target => target != first && HitAtVisibleCenter(target)).ToArray();
            Assert.NotEmpty(nextTargets);
            var second = nextTargets.MaxBy(target => (Center(target) - Center(first)).LengthSquared);
            OpenAtVisibleCenter(second);
            var detailHost = Assert.IsType<Canvas>(monitor.FindName("OrbitDetailHost"));
            Assert.Equal(2, detailHost.Children.Count);
            Assert.Equal(frozen, Centers());
            Assert.Equal(Center(first), canvas.GetDetailAnchor(first).Center);
            Assert.Equal(Center(second), canvas.GetDetailAnchor(second).Center);

            monitor.RefreshInspectors();
            canvas.AdvanceMotionFrame(6);
            Assert.Equal(frozen, Centers());

            Assert.True(monitor.TryCloseTopDetailPane());
            Assert.True(PumpMonitorMotionUntil(() => detailHost.Children.Count == 1));
            Assert.True(monitor.HasOpenDetailPanes);
            canvas.AdvanceMotionFrame(6);
            Assert.Equal(frozen, Centers());

            Assert.True(monitor.TryCloseTopDetailPane());
            Assert.False(monitor.HasOpenDetailPanes);
            Assert.Single(detailHost.Children);
            canvas.AdvanceMotionFrame(1);
            Assert.Equal(frozen, Centers());
            Assert.True(PumpMonitorMotionUntil(() => detailHost.Children.Count == 0));

            Assert.Equal(frozen, Centers());
            canvas.AdvanceMotionFrame(1.0 / 30);
            Assert.All(Centers().Zip(frozen), pair => Assert.InRange((pair.First - pair.Second).Length, 0, 0.15));
            canvas.AdvanceMotionFrame(6);
            var resumed = Centers();
            Assert.Contains(resumed.Zip(frozen), pair => (pair.First - pair.Second).Length > 1);

            // During an outgoing page animation its visuals still exist, but the canvas is no longer interactive.
            monitor.IsHitTestVisible = false;
            canvas.AdvanceMotionFrame(6);
            Assert.Equal(resumed, Centers());
            monitor.IsHitTestVisible = true;
            window.Hide();
            canvas.AdvanceMotionFrame(6);
            Assert.Equal(resumed, Centers());
            window.Show();
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsVisible && canvas.IsLoaded));
            Assert.Equal(resumed, Centers());
            canvas.AdvanceMotionFrame(6);
            Assert.Contains(Centers().Zip(resumed), pair => (pair.First - pair.Second).Length > 1);

            bool HitAtVisibleCenter(MonitorSelection target)
            {
                var center = Center(target);
                return canvas.GetSelectionAt(center) == target &&
                    ReferenceEquals(monitor.InputHitTest(canvas.TranslatePoint(center, monitor)), canvas);
            }

            void OpenAtVisibleCenter(MonitorSelection target)
            {
                Assert.True(HitAtVisibleCenter(target));
                monitor.ToggleDetail(canvas.GetSelectionAt(Center(target))!.Value);
            }

            Point Center(MonitorSelection target) => canvas.GetSelectionAnchor(target).Center;
            Point[] Centers() => targets.Select(Center).ToArray();
        }
        finally
        {
            monitor.Detach();
            window.Close();
        }
    });

    [Fact]
    public void Orbit_canvas_releases_composition_frames_when_closing_hidden_and_unloaded() => host.Run(() =>
    {
        var canvas = new ModelMonitorCanvas();
        canvas.UpdateState(new MonitorCanvasState("test", 1, false, "test", "调用中",
            [new("Chat", ModelPlanetKind.Chat, "call", "主对话", true, true, false, 1, "处理中", [])]));
        var panel = new Grid { Children = { canvas } };
        const int hiddenPopup = unchecked((int)0x80000000);
        using var source = new HwndSource(new HwndSourceParameters("Monitor orbit subscription", 1060, 670)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = hiddenPopup
        });
        source.RootVisual = panel;
        try
        {
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsOrbitRenderingSubscribed));
            panel.IsHitTestVisible = false;
            Assert.False(canvas.IsOrbitRenderingSubscribed);
            panel.IsHitTestVisible = true;
            Assert.True(canvas.IsOrbitRenderingSubscribed);
            panel.Visibility = Visibility.Collapsed;
            Assert.False(canvas.IsOrbitRenderingSubscribed);
            panel.Visibility = Visibility.Visible;
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsOrbitRenderingSubscribed));

            panel.Children.Remove(canvas);
            Assert.True(PumpMonitorMotionUntil(() => !canvas.IsLoaded && !canvas.IsOrbitRenderingSubscribed));
            panel.Children.Add(canvas);
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsLoaded && canvas.IsOrbitRenderingSubscribed));
        }
        finally
        {
            source.RootVisual = null;
        }
        Assert.True(PumpMonitorMotionUntil(() => !canvas.IsOrbitRenderingSubscribed));
    });

    private static IEnumerable<EllipseGeometry> DrawnCircles(Drawing drawing)
    {
        if (drawing is GeometryDrawing { Geometry: EllipseGeometry ellipse }) yield return ellipse;
        if (drawing is not DrawingGroup group) yield break;
        foreach (var child in group.Children)
        foreach (var circle in DrawnCircles(child))
            yield return circle;
    }
}
