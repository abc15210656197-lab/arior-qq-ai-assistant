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
    public void Percentage_and_text_updates_preserve_ball_positions_and_invalidate_no_orbit_layout()
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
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
            }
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
