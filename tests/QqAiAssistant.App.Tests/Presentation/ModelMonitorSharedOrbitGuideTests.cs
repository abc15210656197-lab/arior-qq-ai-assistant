using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Theory]
    [InlineData(false, 1208, 919)]
    [InlineData(true, 1208, 919)]
    [InlineData(false, 780, 440)]
    [InlineData(false, 780, 520)]
    public void Five_materials_shared_by_two_chat_lanes_follow_one_horizontal_figure_eight(
        bool isReadingLane, double width, double height) => host.Run(() =>
    {
        var canvas = new ModelMonitorCanvas
        {
            Width = width,
            Height = height,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        ModelMaterialKind[] kinds =
        [
            ModelMaterialKind.Rules, ModelMaterialKind.Dedup, ModelMaterialKind.GroupBackground,
            ModelMaterialKind.QqMessages, ModelMaterialKind.Profile
        ];
        string[] names = ["任务规则", "日程/查重", "群聊背景", "QQ消息", "整体记忆"];
        var materials = kinds.Zip(names, (kind, name) =>
            new ModelActivityMaterial(kind, name, name, 1, 1, 100, "")).ToArray();
        var lanes = Enumerable.Range(1, 2).Select(slot => new MonitorPlanetVisualState(
            isReadingLane ? $"read:{slot}" : $"Chat:call:{slot}", ModelPlanetKind.Chat,
            $"call:{slot}", $"主对话 {slot}", true, true, false,
            1, "处理中", materials) { IsReadingLane = isReadingLane }).ToArray();
        MonitorPlanetVisualState[] planets =
        [
            new("Academic", ModelPlanetKind.Academic, null, "学业整理", false, true, false, 0, "空闲", []),
            new("Memory", ModelPlanetKind.Memory, null, "群聊记忆", false, true, false, 0, "空闲", []),
            .. lanes
        ];
        var selections = kinds.Select(kind => new MonitorSelection(MonitorSelectionKind.Material, Material: kind)).ToArray();
        var occupied = planets.Select(planet => new MonitorSelection(MonitorSelectionKind.Planet,
                Planet: planet.Kind, CallId: planet.CallId))
            .Concat(new[] { ModelMaterialKind.Images, ModelMaterialKind.ChatHistory }
                .Select(kind => new MonitorSelection(MonitorSelectionKind.Material, Material: kind))).ToArray();
        using var window = new HwndSource(new HwndSourceParameters("Two reading lanes", 2100, 1700)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        window.RootVisual = canvas;
        try
        {
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsLoaded && canvas.RenderSize == new Size(width, height)));
            canvas.UpdateState(new MonitorCanvasState("test", 2, false, "模型监控", "处理中", planets));
            canvas.SettleLayoutForTest();
            canvas.AdvanceMotionFrame(0.03);
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsMaterialMotionReady, 10_000));
            var guide = Assert.Single(RenderedSharedGuides(canvas));
            var guideDrawing = Assert.Single(Drawings(VisualTreeHelper.GetDrawing(canvas)), drawing => drawing.Geometry == guide);
            Assert.Equal(Color.FromArgb(0xD0, 0xE7, 0xCF, 0x8C), Assert.IsType<SolidColorBrush>(guideDrawing.Pen?.Brush).Color);
            var outline = PathGeometry.CreateFromGeometry(guide);
            Assert.True(Assert.Single(outline.Figures).IsClosed);
            var (left, right) = (canvas.GetSelectionAnchor(occupied[2]).Center, canvas.GetSelectionAnchor(occupied[3]).Center);
            Assert.True(left.X < right.X);
            Assert.Equal(left.Y, right.Y, 3);
            Assert.True(guide.Bounds.Left < left.X && guide.Bounds.Right > right.X);
            var winding = Winding(left);
            Assert.Equal(1, Math.Abs(winding));
            Assert.Equal(-winding, Winding(right));

            if (SystemParameters.ClientAreaAnimation)
            {
                canvas.AdvanceMotionFrame(20);
                var initial = selections.Select(canvas.GetSelectionAnchor).ToArray();
                var stroke = new Pen(Brushes.Black, 3);
                for (var frame = 0; frame <= 120; frame++)
                {
                    var moving = selections.Select(canvas.GetSelectionAnchor).ToArray();
                    var bodies = occupied.Select(canvas.GetSelectionAnchor).Concat(moving).ToArray();
                    for (var i = 0; i < moving.Length; i++)
                    {
                        var (center, radius) = moving[i];
                        Assert.True(guide.StrokeContains(stroke, center), $"{kinds[i]} left the shared orbit at frame {frame}.");
                        Assert.True(new Rect(canvas.RenderSize).Contains(new Rect(center.X - radius, center.Y - radius, 2 * radius, 2 * radius)));
                        foreach (var other in bodies.Take(occupied.Length + i))
                            Assert.True((center - other.Center).Length >= radius + other.Radius,
                                $"{kinds[i]} overlapped a planet at frame {frame}.");
                        if (frame == 1) Assert.True((center - initial[i].Center).Length > 0.01);
                        if (frame == 120) Assert.InRange((center - initial[i].Center).Length, 0, 0.001);
                    }
                    if (frame < 120) canvas.AdvanceMotionFrame(0.5);
                }

                var beforePause = selections.Select(canvas.GetSelectionAnchor).ToArray();
                canvas.SetOpenDetailTargets([selections[0]]);
                canvas.AdvanceMotionFrame(10);
                Assert.Equal(beforePause, selections.Select(canvas.GetSelectionAnchor).ToArray());
                Assert.Same(guide, Assert.Single(RenderedSharedGuides(canvas)));
            }

            if (!isReadingLane && width == 1208 &&
                Environment.GetEnvironmentVariable("ARIOR_CAPTURE_DUAL_READING_ORBIT_PNG") is { Length: > 0 } path)
            {
                const double dpi = 120;
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(canvas.ActualWidth * dpi / 96),
                    (int)Math.Ceiling(canvas.ActualHeight * dpi / 96), dpi, dpi, PixelFormats.Pbgra32);
                bitmap.Render(canvas);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(path);
                encoder.Save(file);
            }

            int Winding(Point center)
            {
                var previous = outline.Figures[0].StartPoint - center;
                var angle = 0.0;
                for (var step = 1; step <= 256; step++)
                {
                    outline.GetPointAtFractionLength(step / 256.0, out var point, out _);
                    var current = point - center;
                    angle += Math.Atan2(Vector.CrossProduct(previous, current), previous * current);
                    previous = current;
                }
                return (int)Math.Round(angle / Math.Tau);
            }
        }
        finally { window.RootVisual = null; }
    });

    [Fact]
    public void Reading_trefoil_stays_in_place_during_an_empty_slot_and_batch_replacement() => host.Run(() =>
    {
        var canvas = new ModelMonitorCanvas { Width = 1060, Height = 660 };
        var first = Lane(1, "one", ModelMaterialKind.QqMessages);
        var second = Lane(2, "two", ModelMaterialKind.Images);
        var third = Lane(3, "three", ModelMaterialKind.ChatHistory);
        var background = new MonitorPlanetVisualState("memory", ModelPlanetKind.Memory, "other", "群聊记忆",
            true, true, false, 1, "处理中", []);
        var state = new MonitorCanvasState("test", 4, false, "test", "处理中", [background, first, second, third]);
        using var window = new HwndSource(new HwndSourceParameters("Stable full read orbit guide", 1160, 720)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        window.RootVisual = canvas;
        try
        {
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsLoaded && canvas.RenderSize == new Size(1060, 660)));
            Apply(state);
            var guide = Assert.Single(RenderedSharedGuides(canvas));
            Assert.True(Assert.Single(PathGeometry.CreateFromGeometry(guide).Figures).IsClosed);
            var centers = new[] { first, second, third }.Select(Anchor).ToArray();
            Assert.True(centers[0].X < centers[1].X && centers[1].X < centers[2].X);
            Assert.True(centers[1].Y < centers[0].Y);
            Assert.Equal(centers[0].Y, centers[2].Y);

            Apply(state with
            {
                TotalActiveCalls = 3,
                Planets = [background, first, second with { CallId = null, IsActive = false, ActiveCallCount = 0, Materials = [] }, third]
            });
            Assert.Same(guide, Assert.Single(RenderedSharedGuides(canvas)));
            Assert.Null(canvas.GetSelectionAt(centers[1]));
            Assert.Equal(centers[0], Anchor(first));
            Assert.Equal(centers[2], Anchor(third));

            var replacement = Lane(2, "four", ModelMaterialKind.Profile);
            Apply(state with { Planets = [background, first, replacement, third] });
            Assert.Same(guide, Assert.Single(RenderedSharedGuides(canvas)));
            Assert.Equal(centers[1], Anchor(replacement));
            Assert.Equal("four", canvas.GetSelectionAt(centers[1])?.CallId);

            Apply(state with { TotalActiveCalls = 1, Planets = [background] });
            Assert.Empty(RenderedSharedGuides(canvas));
        }
        finally { window.RootVisual = null; }

        void Apply(MonitorCanvasState next)
        {
            canvas.UpdateState(next);
            canvas.SettleLayoutForTest();
            canvas.AdvanceMotionFrame(0.03);
        }

        Point Anchor(MonitorPlanetVisualState planet) => canvas.GetSelectionAnchor(
            new MonitorSelection(MonitorSelectionKind.Planet, Planet: planet.Kind, CallId: planet.CallId)).Center;

        static MonitorPlanetVisualState Lane(int slot, string callId, ModelMaterialKind kind) => new(
            $"read:{slot}", ModelPlanetKind.Chat, callId, $"主对话 {slot}", true, true, false, 1,
            "处理中", [new ModelActivityMaterial(kind, kind.ToString(), "材料", 1, 1, 100, "")]) { IsReadingLane = true };
    });

    [Fact]
    public void Material_shared_by_three_reading_slots_follows_the_only_trefoil_guide() => host.Run(() =>
    {
        var canvas = new ModelMonitorCanvas { Width = 1440, Height = 960 };
        var qq = new ModelActivityMaterial(ModelMaterialKind.QqMessages, "QQ消息", "原消息", 1, 1, 100, "");
        var lanes = Enumerable.Range(1, 3).Select(slot => new MonitorPlanetVisualState(
            $"read:{slot}", ModelPlanetKind.Chat, $"call:{slot}", $"主对话 {slot}", true, true, false,
            1, "处理中", [qq]) { IsReadingLane = true }).ToArray();
        var state = new MonitorCanvasState("test", 3, false, "test", "处理中", lanes);
        using var window = new HwndSource(new HwndSourceParameters("Shared reading guide", 1500, 1000)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        window.RootVisual = canvas;
        try
        {
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsLoaded && canvas.RenderSize == new Size(1440, 960)));
            canvas.UpdateState(state);
            canvas.SettleLayoutForTest();
            canvas.AdvanceMotionFrame(0.03);
            Assert.Single(RenderedSharedGuides(canvas));
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsMaterialMotionReady, 10_000));
            var guide = Assert.Single(RenderedSharedGuides(canvas));
            Assert.True(Assert.Single(PathGeometry.CreateFromGeometry(guide).Figures).IsClosed);
            if (!SystemParameters.ClientAreaAnimation) return;

            var selection = new MonitorSelection(MonitorSelectionKind.Material, Material: qq.Kind);
            var pen = new Pen(Brushes.Black, 3);
            canvas.AdvanceMotionFrame(20);
            for (var i = 0; i < 8; i++)
            {
                Assert.True(guide.StrokeContains(pen, canvas.GetSelectionAnchor(selection).Center));
                canvas.AdvanceMotionFrame(3);
            }
        }
        finally { window.RootVisual = null; }
    });

    [Fact]
    public void Three_live_tools_keep_the_trefoil_as_material_sharing_changes() => host.Run(() =>
    {
        var canvas = new ModelMonitorCanvas { Width = 1060, Height = 660 };
        var academic = Planet(ModelPlanetKind.Academic, true, ModelMaterialKind.Rules);
        var memory = Planet(ModelPlanetKind.Memory, true, ModelMaterialKind.Profile);
        var chat = Planet(ModelPlanetKind.Chat, true, ModelMaterialKind.QqMessages);
        var state = new MonitorCanvasState("test", 3, false, "test", "处理中", [academic, memory, chat]);
        using var window = new HwndSource(new HwndSourceParameters("Three live tools", 1160, 720)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        window.RootVisual = canvas;
        try
        {
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsLoaded && canvas.RenderSize == new Size(1060, 660)));
            Apply(state);
            var centers = canvas.GetActivePlanetPositions();
            Assert.True(centers[0].X < centers[1].X && centers[1].X < centers[2].X);
            Assert.True(centers[1].Y < centers[0].Y);
            Assert.Equal(centers[0].Y, centers[2].Y);
            var initialGuide = Assert.Single(RenderedSharedGuides(canvas));

            Apply(state with { Planets = [academic with { Materials = chat.Materials }, memory with { Materials = chat.Materials }, chat] });
            Assert.Equal(centers, canvas.GetActivePlanetPositions());
            Assert.Same(initialGuide, Assert.Single(RenderedSharedGuides(canvas)));
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsMaterialMotionReady, 10_000));
            var sharedGuide = Assert.Single(RenderedSharedGuides(canvas));
            Assert.True(Assert.Single(PathGeometry.CreateFromGeometry(sharedGuide).Figures).IsClosed);

            Apply(state);
            Assert.Equal(centers, canvas.GetActivePlanetPositions());
            Assert.Same(sharedGuide, Assert.Single(RenderedSharedGuides(canvas)));
        }
        finally { window.RootVisual = null; }

        void Apply(MonitorCanvasState next)
        {
            canvas.UpdateState(next);
            canvas.SettleLayoutForTest();
            canvas.AdvanceMotionFrame(0.03);
        }
    });

    [Fact]
    public void Three_ordinary_calls_keep_their_lobes_when_one_call_is_replaced() => host.Run(() =>
    {
        var canvas = new ModelMonitorCanvas();
        var size = new Size(1060, 660);
        canvas.Measure(size);
        canvas.Arrange(new Rect(size));
        var chat = Planet(ModelPlanetKind.Chat, true);
        var first = chat with { NodeKey = "Chat-A", CallId = "A" };
        var second = chat with { NodeKey = "Chat-B", CallId = "B" };
        var third = chat with { NodeKey = "Chat-C", CallId = "C" };
        var replacement = chat with { NodeKey = "Chat-D", CallId = "D" };
        var state = new MonitorCanvasState("test", 3, false, "test", "处理中", [first, second, third]);

        canvas.UpdateState(state);
        canvas.SettleLayoutForTest();
        var left = Anchor(first);
        var top = Anchor(second);
        var right = Anchor(third);
        Assert.True(left.X < top.X && top.X < right.X && top.Y < left.Y);

        canvas.UpdateState(state with { Planets = [second, third, replacement] });
        canvas.SettleLayoutForTest();
        Assert.Equal(left, Anchor(replacement));
        Assert.Equal(top, Anchor(second));
        Assert.Equal(right, Anchor(third));

        Point Anchor(MonitorPlanetVisualState planet) => canvas.GetSelectionAnchor(
            new MonitorSelection(MonitorSelectionKind.Planet, Planet: planet.Kind, CallId: planet.CallId)).Center;
    });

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

    private static MonitorPlanetVisualState Planet(ModelPlanetKind kind, bool active, params ModelMaterialKind[] materials) =>
        new(kind.ToString(), kind, active ? $"{kind}-call" : null, kind.ToString(), active, true,
            false, active ? 1 : 0, "处理中", materials.Select(material =>
                new ModelActivityMaterial(material, material.ToString(), material.ToString(), 900, 12, 12, "")).ToArray());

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
