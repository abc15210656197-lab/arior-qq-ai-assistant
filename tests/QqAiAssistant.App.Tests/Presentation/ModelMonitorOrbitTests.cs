using System.Runtime.ExceptionServices;
using System.Windows;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using Orbits = QqAiAssistant.App.Presentation.ModelMonitorMaterialOrbits;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelMonitorOrbitTests
{
    [Fact]
    public void Panels_clear_every_open_orbit_while_leaving_unrelated_balls_in_place()
    {
        var viewport = new Rect(12, 12, 976, 646);
        var first = new Point(300, 270);
        var second = new Point(690, 270);
        var unrelated = new Point(300, 430);
        var panelSize = new Size(340, 260);
        var shortPanelSize = new Size(340, 175);
        Rect[] openOrbits = [new(211, 181, 178, 178), new(601, 181, 178, 178)];

        var firstPanel = Assert.IsType<Rect>(ModelMonitorView.FindNearbyBounds(first, viewport, panelSize, [], openOrbits));
        var secondPanel = Assert.IsType<Rect>(ModelMonitorView.FindNearbyBounds(second, viewport, shortPanelSize, [firstPanel], openOrbits));

        Assert.True(viewport.Contains(firstPanel));
        Assert.True(viewport.Contains(secondPanel));
        Assert.Equal(shortPanelSize, secondPanel.Size);
        Assert.False(firstPanel.IntersectsWith(secondPanel));
        Assert.True(firstPanel.Contains(unrelated));
        foreach (var orbit in openOrbits)
        {
            Assert.False(firstPanel.IntersectsWith(orbit));
            Assert.False(secondPanel.IntersectsWith(orbit));
        }
    }

    [Fact]
    public void Last_panel_compacts_without_crossing_its_orbit_in_a_small_window()
    {
        var viewport = new Rect(12, 12, 321, 346);
        var anchor = new Point(242, 200);
        var orbit = new Rect(153, 111, 178, 178);
        var fullSize = new Size(260, 259);

        Assert.Null(ModelMonitorView.FindNearbyBounds(anchor, viewport, fullSize, [], [orbit]));
        var compact = ModelMonitorView.FindCompactBounds(anchor, viewport, fullSize, orbit);

        Assert.False(compact.IsEmpty);
        Assert.True(viewport.Contains(compact));
        Assert.False(compact.IntersectsWith(orbit));
    }

    [Fact]
    public void Percentage_and_text_updates_preserve_ball_positions_and_invalidate_no_orbit_layout() => InSta(() =>
    {
        var canvas = new ModelMonitorCanvas();
        canvas.Measure(new Size(1000, 670));
        canvas.Arrange(new Rect(0, 0, 1000, 670));
        var selection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic, CallId: "job");
        var materials = new ModelActivityMaterial(ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景", 100, 1, 5, "摘要");
        var planet = new MonitorPlanetVisualState("Academic", ModelPlanetKind.Academic, "job", "学业整理", true, true, false, 1, "准备中", [materials]);
        var state = new MonitorCanvasState("test", 1, false, "test", "调用中", [planet]);
        canvas.UpdateState(state);
        canvas.SettleLayoutForTest();
        var anchor = canvas.GetDetailAnchor(selection);
        Assert.True(anchor.Footprint.Width > canvas.GetSelectionAnchor(selection).Radius * 3);
        var positions = canvas.GetNodePositions(ModelPlanetKind.Academic, materials.Kind);
        var layoutChanges = 0;
        canvas.OrbitLayoutChanged += () => layoutChanges++;

        foreach (var percent in new[] { 9, 10, 99, 100 })
        {
            canvas.UpdateState(state with
            {
                Planets = [planet with { SubLabel = $"进度 {percent}%", Materials = [materials with { SharePercent = percent }] }]
            });
            Assert.Equal(anchor, canvas.GetDetailAnchor(selection));
            Assert.Equal(positions, canvas.GetNodePositions(ModelPlanetKind.Academic, materials.Kind));
        }
        Assert.Equal(0, layoutChanges);

        canvas.UpdateState(state with { Planets = [planet with { Materials = [] }] });
        Assert.Equal(1, layoutChanges);
    });

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public void Parallel_materials_clear_other_balls_and_can_be_selected_after_resizing(int lanes, bool differentHosts) => InSta(() =>
    {
        ModelMaterialKind[] kinds = [ModelMaterialKind.Rules, ModelMaterialKind.Dedup, ModelMaterialKind.GroupBackground,
            ModelMaterialKind.QqMessages, ModelMaterialKind.Profile];
        var materials = kinds.Select(kind => new ModelActivityMaterial(kind, kind.ToString(), kind.ToString(), 100, 1, 10, "摘要")).ToArray();
        MonitorPlanetVisualState[] idle =
        [
            new("Academic", ModelPlanetKind.Academic, null, "学业整理", false, true, false, 0, "空闲", []),
            new("Memory", ModelPlanetKind.Memory, null, "群聊记忆", false, true, false, 0, "空闲", [])
        ];
        var active = Enumerable.Range(1, lanes).Select(lane => new MonitorPlanetVisualState($"Chat-{lane}",
            ModelPlanetKind.Chat, $"call-{lane}", $"主对话 {lane}", true, true, false, 1, "处理中",
            materials.Where(material => !differentHosts || !(lane == 1 && material.Kind == ModelMaterialKind.Profile) &&
                !(lane == 3 && material.Kind == ModelMaterialKind.QqMessages)).ToArray())).ToArray();
        var state = new MonitorCanvasState("test", lanes, false, "test", "调用中", [.. idle, .. active]);
        var single = state with { TotalActiveCalls = 1, Planets = [.. idle, active[0]] };
        var targets = Enum.GetValues<ModelMaterialKind>()
            .Select(kind => new MonitorSelection(MonitorSelectionKind.Material, Material: kind)).ToArray();
        var obstacles = state.Planets.Select(planet => new MonitorSelection(MonitorSelectionKind.Planet,
                Planet: planet.Kind, CallId: planet.CallId))
            .Concat(targets).ToArray();

        var canvas = new ModelMonitorCanvas();
        var wide = new Size(1060, 670);
        Resize(wide);
        canvas.UpdateState(single);
        canvas.SettleLayoutForTest();
        canvas.UpdateState(state);
        canvas.SettleLayoutForTest();
        var initialPositions = VerifyPositions();
        Assert.Equal(new Point(wide.Width * 0.88, wide.Height * 0.76), initialPositions[(int)ModelMaterialKind.Images]);
        Assert.Equal(new Point(wide.Width * 0.88, wide.Height * 0.56), initialPositions[(int)ModelMaterialKind.ChatHistory]);

        if (lanes == 3)
        {
            Resize(new Size(1160, 720));
            VerifyPositions();
            Resize(new Size(1440, 820));
            VerifyPositions();
        }

        Resize(new Size(670, 455));
        var smallerPositions = VerifyPositions();
        Assert.NotEqual(initialPositions[0], smallerPositions[0]);
        var narrow = new Size(345, 370);
        Resize(narrow);
        var compactPositions = VerifyPositions(minimumGap: 9.0);
        Assert.NotEqual(smallerPositions[0], compactPositions[0]);
        Assert.NotEqual(new Point(narrow.Width * 0.88, narrow.Height * 0.56), compactPositions[(int)ModelMaterialKind.ChatHistory]);
        var narrowImageHome = new Point(narrow.Width * 0.88, narrow.Height * 0.76);
        if (lanes == 3)
            Assert.NotEqual(narrowImageHome, compactPositions[(int)ModelMaterialKind.Images]);
        else
            Assert.Equal(narrowImageHome, compactPositions[(int)ModelMaterialKind.Images]);
        Resize(wide);
        Assert.Equal(initialPositions, VerifyPositions());

        canvas.UpdateState(single);
        canvas.SettleLayoutForTest();
        canvas.UpdateState(state);
        canvas.SettleLayoutForTest();
        Assert.Equal(initialPositions, VerifyPositions());

        void Resize(Size size)
        {
            canvas.Measure(size);
            canvas.Arrange(new Rect(size));
            canvas.UpdateLayout();
        }

        Point[] VerifyPositions(double minimumGap = 14.0)
        {
            if (lanes == 3)
                AssertSharedTriangle(canvas.GetActivePlanetPositions(), canvas.ActualWidth);

            var points = new List<Point>();
            foreach (var selection in targets)
            {
                var (center, radius) = canvas.GetSelectionAnchor(selection);
                points.Add(center);
                Assert.InRange(center.X, radius, canvas.ActualWidth - radius);
                Assert.InRange(center.Y, radius, canvas.ActualHeight - radius);
                Vector[] offsets = [default, new(radius, 0), new(-radius, 0), new(0, radius), new(0, -radius)];
                foreach (var offset in offsets)
                    Assert.Equal<MonitorSelection?>(selection, canvas.GetSelectionAt(center + offset));

                foreach (var other in obstacles.Where(other => other != selection))
                {
                    var (otherCenter, otherRadius) = canvas.GetSelectionAnchor(other);
                    var gap = (center - otherCenter).Length - (radius + otherRadius);
                    Assert.True(gap >= minimumGap,
                        $"{selection.Material} and {other.Material?.ToString() ?? other.CallId ?? other.Planet?.ToString()} have {gap:F2} DIP clearance at {canvas.RenderSize}.");
                }

                canvas.SetOpenDetailTargets([selection]);
                Assert.Equal(center, canvas.GetSelectionAnchor(selection).Center);
                canvas.SetOpenDetailTargets([]);
            }
            return [.. points];
        }
    });

    internal static void AssertSharedTriangle(Point[] positions, double viewportWidth)
    {
        Assert.Equal(3, positions.Length);
        var (left, top, right) = (positions[0], positions[1], positions[2]);
        Assert.True(left.X < top.X && top.X < right.X);
        Assert.Equal(viewportWidth * 0.50, top.X, precision: 6);
        Assert.Equal(left.Y, right.Y, precision: 6);
        var span = right.X - left.X;
        Assert.InRange(span, 140.0, Math.Min(420.0, viewportWidth * 0.49));
        Assert.InRange((left.Y - top.Y) / span, 0.66, 0.76);
    }

    [Theory]
    [InlineData(false, 1160, 720)]
    [InlineData(true, 880, 545)]
    [InlineData(true, 1160, 720)]
    public void Two_real_shared_hosts_clear_room_for_both_lobes_at_a_normal_viewport(
        bool chatBackfill, double width, double height) => InSta(() =>
    {
        var canvas = new ModelMonitorCanvas();
        var qq = new ModelActivityMaterial(ModelMaterialKind.QqMessages, "QQ消息", "QQ消息", 100, 1, 10, "摘要");
        var academic = new MonitorPlanetVisualState("Academic", ModelPlanetKind.Academic, null, "学业整理", false, true, false, 0, "空闲", []);
        var memory = new MonitorPlanetVisualState("Memory", ModelPlanetKind.Memory, null, "群聊记忆", false, true, false, 0, "空闲", []);
        var left = new MonitorPlanetVisualState("Chat-1", ModelPlanetKind.Chat, "left", "主对话 1", true, true, false, 1, "处理中", [qq]);
        var right = left with { NodeKey = "Chat-2", CallId = "right", Name = "主对话 2" };
        MonitorPlanetVisualState[] idle = [academic, memory];
        if (chatBackfill)
        {
            ModelMaterialKind[] academicOnly = [ModelMaterialKind.Rules, ModelMaterialKind.Dedup, ModelMaterialKind.GroupBackground];
            var inputs = academicOnly.Select(kind => new ModelActivityMaterial(kind, kind.ToString(), kind.ToString(), 0, 0, 0, ""));
            left = academic with { IsActive = true, SubLabel = "准备中", Materials = [.. inputs, qq] };
            right = new MonitorPlanetVisualState("Chat", ModelPlanetKind.Chat, null, "主对话", true, true, false, 0, "补查归档", [], qq.Kind);
            idle = [memory];
        }
        var shared = new MonitorCanvasState("test", 2, false, "test", "调用中", [.. idle, left, right]);
        var unshared = shared with { Planets = [.. idle, left, right with { Materials = [], PreparingMaterial = null }] };

        var size = new Size(width, height);
        Resize(size);
        Update(unshared);
        var original = CurrentBodies();
        Assert.All(original[..idle.Length], body => Assert.Equal(size.Height * 0.57, body.Center.Y));

        Update(shared);
        var bodies = CurrentBodies();
        Assert.Equal(original[idle.Length..], bodies[idle.Length..]);
        for (var i = 0; i < idle.Length; i++)
            Assert.True(bodies[i].Center.Y > original[i].Center.Y);

        var hosts = bodies[idle.Length..];
        var starDepth = Math.Clamp(size.Height * 0.115, 58, 74);
        var materials = Enum.GetValues<ModelMaterialKind>().Select(kind =>
        {
            var (center, radius) = canvas.GetSelectionAnchor(new MonitorSelection(MonitorSelectionKind.Material, Material: kind));
            var edge = radius + 6.0;
            Orbits.Body[] materialHosts = kind == qq.Kind ? hosts
                : left.Materials.Any(material => material.Kind == kind) ? [hosts[0]] : [];
            return new Orbits.Material(center, radius + 5.0, materialHosts,
                new Rect(new Point(edge, starDepth + 8.0 + edge), new Point(size.Width - edge, size.Height - edge)));
        }).ToArray();
        var track = Orbits.Plan(materials, bodies)[(int)qq.Kind];
        var orbit = Assert.IsType<Orbits.Path>(track.Orbit);
        foreach (var host in hosts)
        {
            var angle = 0.0;
            for (var i = 0; i < orbit.Samples.Length; i++)
            {
                var from = orbit.Samples[i] - host.Center;
                var to = orbit.Samples[(i + 1) % orbit.Samples.Length] - host.Center;
                angle += Math.Atan2(Vector.CrossProduct(from, to), from * to);
            }
            Assert.Equal(1, (int)Math.Round(Math.Abs(angle) / Math.Tau));
        }

        Resize(new Size(345, 370));
        var narrow = CurrentBodies();
        var selection = new MonitorSelection(MonitorSelectionKind.Material, Material: qq.Kind);
        Assert.Equal<MonitorSelection?>(selection, canvas.GetSelectionAt(canvas.GetSelectionAnchor(selection).Center));
        Update(unshared);
        Assert.Equal(narrow, CurrentBodies());

        void Resize(Size viewport)
        {
            canvas.Measure(viewport);
            canvas.Arrange(new Rect(viewport));
            canvas.UpdateLayout();
        }

        void Update(MonitorCanvasState state)
        {
            canvas.UpdateState(state);
            canvas.SettleLayoutForTest();
        }

        Orbits.Body[] CurrentBodies() => shared.Planets.Select(planet =>
        {
            var (center, radius) = canvas.GetSelectionAnchor(new MonitorSelection(MonitorSelectionKind.Planet,
                Planet: planet.Kind, CallId: planet.CallId));
            return new Orbits.Body(center, radius + 4.0);
        }).ToArray();
    });

    [Fact]
    public void A_preparing_third_host_forms_the_shared_triangle_and_keeps_it_when_reporting_the_same_kind() => InSta(() =>
    {
        var canvas = new ModelMonitorCanvas();
        var size = new Size(1160, 720);
        canvas.Measure(size);
        canvas.Arrange(new Rect(size));
        var qq = new ModelActivityMaterial(ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", 0, 8, 0, "");
        var academic = new MonitorPlanetVisualState("Academic", ModelPlanetKind.Academic, null, "学业整理", true, true, false, 0, "准备中", [qq]);
        var memory = new MonitorPlanetVisualState("Memory", ModelPlanetKind.Memory, "memory", "群聊记忆", true, true, false, 1, "处理中", [qq]);
        var chat = new MonitorPlanetVisualState("Chat", ModelPlanetKind.Chat, null, "主对话", true, true, false, 0, "补查归档", [], qq.Kind);
        var state = new MonitorCanvasState("test", 3, false, "test", "调用中", [academic, memory, chat]);

        canvas.UpdateState(state);
        canvas.SettleLayoutForTest();
        var positions = canvas.GetActivePlanetPositions();
        AssertSharedTriangle(positions, size.Width);

        var layoutChanges = 0;
        canvas.OrbitLayoutChanged += () => layoutChanges++;
        canvas.UpdateState(state with { Planets = [academic, memory, chat with { Materials = [qq], PreparingMaterial = null }] });
        Assert.Equal(0, layoutChanges);
        Assert.Equal(positions, canvas.GetActivePlanetPositions());

        canvas.UpdateState(state with { Planets = [academic, memory, chat with { PreparingMaterial = null }] });
        Assert.Equal(1, layoutChanges);
        canvas.SettleLayoutForTest();
        var unshared = canvas.GetActivePlanetPositions();
        Assert.True(unshared[1].Y > unshared[0].Y);
    });

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "Monitor orbit test timed out.");
        failure?.Throw();
    }
}
