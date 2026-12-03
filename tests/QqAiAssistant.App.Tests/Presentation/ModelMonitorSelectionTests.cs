using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection("Memory rendering resources")]
public sealed class ModelMonitorSelectionTests(GroupMemoryManagementRenderTests.WpfHost host)
    : IClassFixture<GroupMemoryManagementRenderTests.WpfHost>
{
    private static readonly Color SelectedStroke = Color.FromRgb(0x7D, 0x5B, 0x27);
    private static readonly Color ActiveStroke = Color.FromRgb(0xA8, 0x83, 0x4A);
    private static readonly Color IdlePlanetStroke = Color.FromRgb(0xCF, 0xC0, 0xA5);
    private static readonly MonitorSelection Academic = new(MonitorSelectionKind.Planet,
        Planet: ModelPlanetKind.Academic, CallId: "demo-academic");
    private static readonly MonitorSelection Memory = new(MonitorSelectionKind.Planet,
        Planet: ModelPlanetKind.Memory, CallId: "demo-memory");
    private static readonly MonitorSelection Messages = new(MonitorSelectionKind.Material, Material: ModelMaterialKind.QqMessages);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Clicking_the_close_button_restores_the_node_outline(bool material) => host.Run(() =>
    {
        var monitor = new ModelMonitorView();
        try
        {
            monitor.SelectDemoScenario("dual");
            var canvas = Layout(monitor);
            var target = material ? Messages : Academic;
            monitor.ToggleDetail(target);
            var surface = Assert.IsType<Border>(Assert.Single(DetailHost(monitor).Children.Cast<UIElement>()));
            var detail = Assert.IsType<ModelMonitorDetails>(surface.Child);
            Assert.Equal(target, detail.Selection);
            Assert.Equal(SelectedStroke, Outline(canvas, target));

            ClickClose(detail);

            Assert.Empty(DetailHost(monitor).Children);
            Assert.Equal(ActiveStroke, Outline(canvas, target));
            monitor.RefreshInspectors();
            Assert.Equal(ActiveStroke, Outline(canvas, target));
        }
        finally { monitor.Detach(); }
    });

    [Fact]
    public void An_idle_planet_has_a_dark_outline_only_while_its_detail_is_open() => host.Run(() =>
    {
        var monitor = new ModelMonitorView();
        try
        {
            monitor.SelectDemoScenario("live");
            var canvas = Layout(monitor);
            var target = Academic with { CallId = null };
            Assert.Equal(IdlePlanetStroke, Outline(canvas, target));

            var detail = monitor.OpenDetail(target);
            Assert.Equal(SelectedStroke, Outline(canvas, target));

            ClickClose(detail);
            Assert.Empty(DetailHost(monitor).Children);
            Assert.Equal(IdlePlanetStroke, Outline(canvas, target));
        }
        finally { monitor.Detach(); }
    });

    [Fact]
    public void Closing_one_detail_preserves_the_outlines_of_other_open_details() => host.Run(() =>
    {
        var monitor = new ModelMonitorView();
        try
        {
            monitor.SelectDemoScenario("dual");
            var canvas = Layout(monitor);
            Assert.Equal(ActiveStroke, Outline(canvas, Academic));
            Assert.Equal(ActiveStroke, Outline(canvas, Messages));

            var planet = monitor.OpenDetail(Academic);
            var material = monitor.OpenDetail(Messages);
            Assert.Equal(2, DetailHost(monitor).Children.Count);
            Assert.Equal(SelectedStroke, Outline(canvas, Academic));
            Assert.Equal(SelectedStroke, Outline(canvas, Messages));

            Assert.Same(planet, monitor.OpenDetail(Academic));
            Assert.Equal(2, DetailHost(monitor).Children.Count);
            Assert.Equal(SelectedStroke, Outline(canvas, Academic));
            Assert.Equal(SelectedStroke, Outline(canvas, Messages));

            Assert.True(monitor.TryCloseTopDetailPane());
            Assert.Same(material.Parent, Assert.Single(DetailHost(monitor).Children.Cast<UIElement>()));
            Assert.Equal(SelectedStroke, Outline(canvas, Messages));
            Assert.Equal(ActiveStroke, Outline(canvas, Academic));

            planet = monitor.OpenDetail(Academic);
            ClickClose(material);
            Assert.Same(planet.Parent, Assert.Single(DetailHost(monitor).Children.Cast<UIElement>()));
            Assert.Equal(SelectedStroke, Outline(canvas, Academic));
            Assert.Equal(ActiveStroke, Outline(canvas, Messages));

            monitor.CloseAllDetailPanes();
            Assert.Empty(DetailHost(monitor).Children);
            Assert.Equal(ActiveStroke, Outline(canvas, Academic));

            monitor.ToggleDetail(Academic);
            Assert.Equal(SelectedStroke, Outline(canvas, Academic));
            monitor.ToggleDetail(Academic);
            Assert.Empty(DetailHost(monitor).Children);
            Assert.Equal(ActiveStroke, Outline(canvas, Academic));
        }
        finally { monitor.Detach(); }
    });

    [Fact]
    public void A_shared_material_stays_selected_until_its_last_detail_closes() => host.Run(() =>
    {
        var monitor = new ModelMonitorView();
        try
        {
            monitor.SelectDemoScenario("dual");
            var canvas = Layout(monitor);
            var academic = monitor.OpenDetail(Messages with { CallId = Academic.CallId });
            var memory = monitor.OpenDetail(Messages with { CallId = Memory.CallId });
            Assert.Equal(2, DetailHost(monitor).Children.Count);
            Assert.Equal(SelectedStroke, Outline(canvas, Messages));

            ClickClose(memory);
            Assert.Same(academic.Parent, Assert.Single(DetailHost(monitor).Children.Cast<UIElement>()));
            Assert.Equal(SelectedStroke, Outline(canvas, Messages));

            ClickClose(academic);
            Assert.Empty(DetailHost(monitor).Children);
            Assert.Equal(ActiveStroke, Outline(canvas, Messages));
        }
        finally { monitor.Detach(); }
    });

    [Fact]
    public void Crowding_and_switching_scenarios_clear_retired_node_outlines() => host.Run(() =>
    {
        var monitor = new ModelMonitorView();
        try
        {
            monitor.SelectDemoScenario("dual");
            var canvas = Layout(monitor);
            var academic = monitor.OpenDetail(Academic);
            var memory = monitor.OpenDetail(Memory);
            Assert.Equal(2, DetailHost(monitor).Children.Count);
            Assert.Equal(SelectedStroke, Outline(canvas, Academic));
            Assert.Equal(SelectedStroke, Outline(canvas, Memory));
            Assert.Same(academic, monitor.OpenDetail(Academic));

            var orbit = Assert.IsType<Grid>(monitor.FindName("OrbitHost"));
            orbit.Width = 345;
            orbit.Height = 370;
            Layout(monitor);
            Assert.Same(memory.Parent, Assert.Single(DetailHost(monitor).Children.Cast<UIElement>()));
            Assert.Null(VisualTreeHelper.GetParent(Assert.IsType<Border>(academic.Parent)));
            Assert.Equal(ActiveStroke, Outline(canvas, Academic));
            Assert.Equal(SelectedStroke, Outline(canvas, Memory));

            Assert.True(monitor.TryCloseTopDetailPane());
            Assert.Empty(DetailHost(monitor).Children);
            Assert.Equal(ActiveStroke, Outline(canvas, Memory));

            monitor.OpenDetail(Academic);
            Assert.Equal(SelectedStroke, Outline(canvas, Academic));
            monitor.SelectDemoScenario("single");
            Layout(monitor);
            Assert.Empty(DetailHost(monitor).Children);
            Assert.Equal(ActiveStroke, Outline(canvas, Academic));
        }
        finally { monitor.Detach(); }
    });

    private static Canvas DetailHost(ModelMonitorView monitor) => Assert.IsType<Canvas>(monitor.FindName("OrbitDetailHost"));

    private static void ClickClose(ModelMonitorDetails detail)
    {
        var button = Assert.IsType<Button>(detail.FindName("CloseDetailButton"));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    private static ModelMonitorCanvas Layout(ModelMonitorView monitor)
    {
        var size = new Size(1600, 900);
        monitor.Measure(size);
        monitor.Arrange(new Rect(size));
        monitor.UpdateLayout();
        var canvas = Assert.IsType<ModelMonitorCanvas>(monitor.FindName("OrbitCanvas"));
        canvas.SettleLayoutForTest();
        return canvas;
    }

    private static Color Outline(ModelMonitorCanvas canvas, MonitorSelection target)
    {
        canvas.UpdateLayout();
        var (center, radius) = canvas.GetSelectionAnchor(target);
        var drawing = Assert.IsType<DrawingGroup>(VisualTreeHelper.GetDrawing(canvas));
        var outline = Assert.Single(GeometryDrawings(drawing), item =>
            item.Brush is not null && item.Geometry is EllipseGeometry ellipse &&
            ellipse.Center == center && ellipse.RadiusX == radius && ellipse.RadiusY == radius);
        var pen = Assert.IsType<Pen>(outline.Pen);
        return Assert.IsType<SolidColorBrush>(pen.Brush).Color;
    }

    private static IEnumerable<GeometryDrawing> GeometryDrawings(Drawing drawing)
    {
        if (drawing is GeometryDrawing geometry) yield return geometry;
        if (drawing is not DrawingGroup group) yield break;
        foreach (var child in group.Children)
        foreach (var geometryDrawing in GeometryDrawings(child))
            yield return geometryDrawing;
    }
}
