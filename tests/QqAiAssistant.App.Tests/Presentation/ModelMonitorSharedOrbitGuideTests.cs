using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void Shared_route_is_drawn_under_the_moving_material_and_cleared_when_sharing_ends() => host.Run(() =>
    {
        var canvas = new ModelMonitorCanvas { Width = 1060, Height = 660 };
        var qq = new ModelActivityMaterial(ModelMaterialKind.QqMessages, "QQ消息", "原消息", 1, 1, 100, "");
        var academic = new MonitorPlanetVisualState("Academic", ModelPlanetKind.Academic, "a", "学业整理",
            true, true, false, 1, "准备中", [qq]);
        var chat = new MonitorPlanetVisualState("Chat", ModelPlanetKind.Chat, null, "主对话",
            true, true, false, 0, "发送前补查", [], qq.Kind);
        var memory = new MonitorPlanetVisualState("Memory", ModelPlanetKind.Memory, null, "群聊记忆",
            false, true, false, 0, "空闲", []);
        var state = new MonitorCanvasState("test", 1, false, "test", "处理中", [academic, memory, chat]);
        var selection = new MonitorSelection(MonitorSelectionKind.Material, Material: qq.Kind);
        using var window = new HwndSource(new HwndSourceParameters("Shared orbit guide", 1160, 720)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        window.RootVisual = canvas;
        try
        {
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsLoaded && canvas.ActualWidth > 1000));
            canvas.UpdateState(state);
            canvas.SettleLayoutForTest();
            canvas.AdvanceMotionFrame(0.03);
            Assert.True(PumpMonitorMotionUntil(() => SharedGuide() is not null));
            var guide = SharedGuide()!;
            Assert.True(guide.IsFrozen);
            var outline = PathGeometry.CreateFromGeometry(guide);
            Assert.True(Assert.Single(outline.Figures).IsClosed);
            if (SystemParameters.ClientAreaAnimation)
            {
                canvas.AdvanceMotionFrame(20);
                var hitStroke = new Pen(Brushes.Black, 3);
                for (var i = 0; i < 8; i++)
                {
                    Assert.True(guide.StrokeContains(hitStroke, canvas.GetSelectionAnchor(selection).Center));
                    canvas.AdvanceMotionFrame(3);
                }
            }
            canvas.SetOpenDetailTargets([selection]);
            var stopped = canvas.GetSelectionAnchor(selection).Center;
            canvas.AdvanceMotionFrame(15);
            Assert.Same(guide, SharedGuide());
            Assert.Equal(stopped, canvas.GetSelectionAnchor(selection).Center);

            canvas.SetOpenDetailTargets([]);
            canvas.UpdateState(state with { Planets = [academic, memory, chat with { PreparingMaterial = null }] });
            canvas.SettleLayoutForTest();
            canvas.AdvanceMotionFrame(0.03);
            Assert.Null(SharedGuide());
        }
        finally { window.RootVisual = null; }

        StreamGeometry? SharedGuide() => RenderedSharedGuides(canvas).SingleOrDefault();
    });

    [Theory]
    [InlineData(false, 1440, 960)]
    [InlineData(true, 1060, 660)]
    public void Shared_materials_follow_the_rendered_guide_for_their_exact_hosts(
        bool includeChat, double width, double height) => host.Run(() =>
    {
        var canvas = new ModelMonitorCanvas { Width = width, Height = height };
        var academic = Planet(ModelPlanetKind.Academic, true, ModelMaterialKind.Rules, ModelMaterialKind.Dedup,
            ModelMaterialKind.GroupBackground, ModelMaterialKind.QqMessages, ModelMaterialKind.Images);
        var memory = Planet(ModelPlanetKind.Memory, true, ModelMaterialKind.Rules, ModelMaterialKind.GroupBackground,
            ModelMaterialKind.QqMessages, ModelMaterialKind.Profile);
        var chat = includeChat
            ? Planet(ModelPlanetKind.Chat, true, ModelMaterialKind.GroupBackground, ModelMaterialKind.QqMessages,
                ModelMaterialKind.Profile, ModelMaterialKind.ChatHistory)
            : Planet(ModelPlanetKind.Chat, false);
        MonitorPlanetVisualState[] planets = [academic, memory, chat];
        var state = new MonitorCanvasState("test", includeChat ? 3 : 2, false, "test", "处理中", planets);
        var planetSelections = planets.Select(planet => new MonitorSelection(MonitorSelectionKind.Planet,
            Planet: planet.Kind, CallId: planet.CallId)).ToArray();
        var materialSelections = Enum.GetValues<ModelMaterialKind>().Select(kind =>
            new MonitorSelection(MonitorSelectionKind.Material, Material: kind)).ToArray();
        ModelMaterialKind[] common = [ModelMaterialKind.GroupBackground, ModelMaterialKind.QqMessages];
        (int[] Hosts, ModelMaterialKind[] Materials)[] routes = includeChat
            ? [([0, 1], [ModelMaterialKind.Rules]), ([1, 2], [ModelMaterialKind.Profile]), ([0, 1, 2], common)]
            : [([0, 1], [ModelMaterialKind.Rules, .. common])];

        using var window = new HwndSource(new HwndSourceParameters("Multiple shared orbit guides", 1800, 1200)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        window.RootVisual = canvas;
        try
        {
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsLoaded && canvas.RenderSize == new Size(width, height)));
            canvas.UpdateState(state);
            canvas.SettleLayoutForTest();
            canvas.AdvanceMotionFrame(0.03);
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsMaterialMotionReady, 10_000));

            var planetAnchors = planetSelections.Select(canvas.GetSelectionAnchor).ToArray();
            var guides = RenderedSharedGuides(canvas).SelectMany(guide =>
            {
                Assert.True(guide.IsFrozen);
                return PathGeometry.CreateFromGeometry(guide).Figures;
            }).Select(MeasureGuide).ToArray();
            Assert.Equal(routes.Length, guides.Length);
            var assigned = routes.Select(route =>
            {
                var expected = Enumerable.Range(0, planets.Length).Select(i => route.Hosts.Contains(i) ? 1 : 0);
                var guide = Assert.Single(guides, guide => guide.Windings.Select(winding => Math.Abs(winding)).SequenceEqual(expected));
                if (route.Hosts.Length == 2)
                    Assert.Equal(guide.Windings[route.Hosts[0]], -guide.Windings[route.Hosts[1]]);
                foreach (var i in route.Hosts)
                {
                    var (center, radius) = planetAnchors[i];
                    Vector[] offsets = [new(radius, 0), new(-radius, 0), new(0, radius), new(0, -radius)];
                    Assert.All(offsets, offset => Assert.Equal(guide.Windings[i], Winding(guide.Points, center + offset)));
                }
                return (route.Hosts, route.Materials, guide.Stroke);
            }).ToArray();

            if (!SystemParameters.ClientAreaAnimation) return;

            canvas.AdvanceMotionFrame(20);
            var initial = materialSelections.Select(canvas.GetSelectionAnchor).ToArray();
            var selections = planetSelections.Concat(materialSelections).ToArray();
            var viewport = new Rect(canvas.RenderSize);
            for (var frame = 0; frame <= 120; frame++)
            {
                foreach (var route in assigned)
                    foreach (var kind in route.Materials)
                    {
                        var (center, _) = canvas.GetSelectionAnchor(materialSelections[(int)kind]);
                        Assert.True(route.Stroke.FillContains(center), $"{kind} left its rendered guide at sample {frame}.");
                        if (frame == 1)
                            Assert.True((center - initial[(int)kind].Center).Length > 0.01, $"{kind} did not advance.");
                    }

                var positions = selections.Select(canvas.GetSelectionAnchor).ToArray();
                for (var i = planets.Length; i < positions.Length; i++)
                {
                    var (center, radius) = positions[i];
                    Assert.True(viewport.Contains(new Rect(center.X - radius, center.Y - radius, 2 * radius, 2 * radius)));
                    for (var j = 0; j < i; j++)
                        Assert.True((center - positions[j].Center).Length >= radius + positions[j].Radius,
                            $"{selections[i]} and {selections[j]} overlap at sample {frame}.");
                }
                if (frame < 120) canvas.AdvanceMotionFrame(0.5);
            }

            foreach (var route in assigned.Where(route => route.Hosts.Length == 3))
                foreach (var kind in route.Materials)
                {
                    var (center, _) = canvas.GetSelectionAnchor(materialSelections[(int)kind]);
                    Assert.InRange((center - initial[(int)kind].Center).Length, 0, 0.001);
                }

            (Point[] Points, int[] Windings, PathGeometry Stroke) MeasureGuide(PathFigure figure)
            {
                Assert.True(figure.IsClosed);
                var copy = figure.CloneCurrentValue();
                copy.IsFilled = true;
                var outline = new PathGeometry([copy]).GetFlattenedPathGeometry(0.04, ToleranceType.Absolute);
                var points = new List<Point> { copy.StartPoint };
                foreach (var segment in Assert.Single(outline.Figures).Segments)
                    if (segment is LineSegment line) points.Add(line.Point);
                    else points.AddRange(Assert.IsType<PolyLineSegment>(segment).Points);

                return ([.. points], planetAnchors.Select(planet => Winding(points, planet.Center)).ToArray(),
                    outline.GetWidenedPathGeometry(new Pen(Brushes.Black, 3)));
            }
        }
        finally { window.RootVisual = null; }

        static MonitorPlanetVisualState Planet(ModelPlanetKind kind, bool active, params ModelMaterialKind[] materials) =>
            new(kind.ToString(), kind, active ? $"{kind}-call" : null, kind.ToString(), active, true,
                false, active ? 1 : 0, "处理中", materials.Select(material =>
                    new ModelActivityMaterial(material, material.ToString(), material.ToString(), 900, 12, 12, "")).ToArray());

        static int Winding(IReadOnlyList<Point> points, Point center)
        {
            var previous = points[^1] - center;
            var angle = 0.0;
            foreach (var point in points)
            {
                var current = point - center;
                angle += Math.Atan2(Vector.CrossProduct(previous, current), previous * current);
                previous = current;
            }
            return (int)Math.Round(angle / Math.Tau);
        }
    });

    private static IEnumerable<StreamGeometry> RenderedSharedGuides(ModelMonitorCanvas canvas) =>
        Drawings(VisualTreeHelper.GetDrawing(canvas))
            .Where(item => item.Pen?.DashStyle.Dashes is { Count: > 0 })
            .Select(item => item.Geometry).OfType<StreamGeometry>();

    private static IEnumerable<GeometryDrawing> Drawings(Drawing? drawing)
    {
        if (drawing is GeometryDrawing shape) yield return shape;
        if (drawing is not DrawingGroup group) yield break;
        foreach (var child in group.Children)
            foreach (var item in Drawings(child)) yield return item;
    }
}
