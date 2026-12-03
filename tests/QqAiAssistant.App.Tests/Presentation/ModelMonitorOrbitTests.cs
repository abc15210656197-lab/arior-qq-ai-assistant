using System.Runtime.ExceptionServices;
using System.Windows;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;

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
