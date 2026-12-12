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
    [InlineData(1060, 660)]
    [InlineData(670, 455)]
    [InlineData(345, 370)]
    public void Docked_materials_follow_their_guides_from_the_first_frame_and_across_lane_changes(
        int width, int height) => host.Run(() =>
    {
        var canvas = new ModelMonitorCanvas
        {
            Width = width, Height = height,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
        };
        using var source = new HwndSource(new HwndSourceParameters("Docking transitions", 1500, 1000)
        {
            PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000)
        });
        source.SizeToContent = SizeToContent.WidthAndHeight;
        source.RootVisual = canvas;
        try
        {
            Assert.True(PumpMonitorMotionUntil(() => canvas.IsLoaded && canvas.RenderSize == new Size(width, height)));
            string[] labels = ["任务规则", "日程/查重", "群聊背景", "QQ消息", "图片附件", "整体记忆", "对话历史"];
            var items = Enum.GetValues<ModelMaterialKind>().Select((kind, i) =>
                new ModelActivityMaterial(kind, labels[i], labels[i], 100, 1, 10, "")).ToArray();
            var selections = items.Select(item => new MonitorSelection(MonitorSelectionKind.Material, Material: item.Kind)).ToArray();
            var pen = new Pen(Brushes.Black, 3);
            Apply("one", [1, 1, 1, 1, 1, 1, 1], 1);
            Apply("pair", [3, 3, 3, 3, 3, 3, 3], 2);
            Apply("pair-mixed", [3, 1, 3, 3, 1, 2, 0], 2);
            Apply("pair-disjoint", [1, 1, 1, 2, 1, 2, 0], 2);
            Apply("pair-preparing", [1, 1, 1, 3, 1, 1, 0], 2);
            Apply("pair-answering", [3, 3, 3, 3, 1, 3, 0], 2);
            Apply("triple", [7, 7, 7, 7, 7, 7, 7], 3);
            Apply("triple-mixed", [3, 1, 7, 7, 1, 6, 4], 3);
            Apply("two-of-three", [5, 5, 5, 5, 1, 0, 4], 3, idleSlot: 1);
            Apply("six", [63, 63, 63, 63, 63, 63, 63], 6);

            void Apply(string scenario, int[] membership, int lanes, int idleSlot = -1)
            {
                var planets = Enumerable.Range(0, lanes).Select(i =>
                    new MonitorPlanetVisualState($"lane:{i}", ModelPlanetKind.Chat, i == idleSlot ? null : $"call:{i}",
                        $"主对话 {i + 1}", i != idleSlot, i != idleSlot, false, i == idleSlot ? 0 : 1,
                        i == idleSlot ? "等待下一批" : "处理中", items.Where((_, j) => (membership[j] & (1 << i)) != 0).ToArray())
                    { IsReadingLane = lanes == 3 }).ToArray();
                var planetSelections = planets.Select(p => new MonitorSelection(
                    MonitorSelectionKind.Planet, Planet: p.Kind, CallId: p.CallId)).ToArray();
                canvas.UpdateState(new MonitorCanvasState("test", planets.Count(p => p.IsActive), false, "合成模型", "处理中", planets));
                canvas.UpdateLayout();
                Assert.True(canvas.IsMaterialMotionReady, scenario);
                var shared = RenderedSharedGuides(canvas).ToArray();
                if (lanes > 1)
                    Assert.Single(PathGeometry.CreateFromGeometry(Assert.Single(shared)).Figures);
                else
                    Assert.Empty(shared);
                var circles = Drawings(VisualTreeHelper.GetDrawing(canvas))
                    .Where(item => item.Pen?.DashStyle.Dashes is { Count: > 0 })
                    .Select(item => item.Geometry).OfType<EllipseGeometry>().Where(ellipse => ellipse.RadiusX > 0)
                    .ToArray();
                var bodies = planetSelections.Select(canvas.GetSelectionAnchor).ToArray();
                CheckFrame();
                if (scenario is "pair-preparing" or "pair-answering" or "pair-disjoint")
                {
                    var opening = items.Take(6).Select(item => canvas.GetMaterialDock(item.Kind)!.Value.At(0)).ToArray();
                    Assert.Equal(3, opening.Count(point => point.X < width / 2.0));
                    Assert.Equal(3, opening.Count(point => point.X > width / 2.0));
                }
                if (scenario == "pair-mixed")
                {
                    var a = canvas.GetSelectionAnchor(selections[0]).Center;
                    var b = canvas.GetSelectionAnchor(selections[2]).Center;
                    var c = canvas.GetSelectionAnchor(selections[3]).Center;
                    Assert.True(Math.Abs(Vector.CrossProduct(b - a, c - a)) > width * height * 0.001,
                        "The three shared materials must not open in a row on one connector.");
                }
                var directory = Environment.GetEnvironmentVariable("ARIOR_CAPTURE_DOCKED_ORBITS");
                if (string.IsNullOrEmpty(directory) &&
                    Environment.GetEnvironmentVariable("ARIOR_CAPTURE_DUAL_READING_ORBIT_PNG") is { Length: > 0 } capture &&
                    Path.GetDirectoryName(capture) is { Length: > 0 } parent)
                    directory = Path.Combine(parent, "orbits");
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                    var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(canvas);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(directory, $"{width}-{scenario}.png"));
                    encoder.Save(file);
                }
                var frozen = selections.Select(canvas.GetSelectionAnchor).ToArray();
                canvas.SetOpenDetailTargets([selections[0]]);
                canvas.AdvanceMotionFrame(12);
                Assert.Equal(frozen, selections.Select(canvas.GetSelectionAnchor).ToArray());
                canvas.SetOpenDetailTargets([]);
                if (!SystemParameters.ClientAreaAnimation) return;
                canvas.AdvanceMotionFrame(1);
                var start = selections.Select(canvas.GetSelectionAnchor).ToArray();
                for (var frame = 1; frame <= 60; frame++)
                {
                    canvas.AdvanceMotionFrame(1);
                    CheckFrame();
                    if (frame is not (1 or 60)) continue;
                    for (var i = 0; i < selections.Length; i++)
                    {
                        if (membership[i] == 0) continue;
                        var distance = (canvas.GetSelectionAnchor(selections[i]).Center - start[i].Center).Length;
                        Assert.True(frame == 1 ? distance > 0.01 : distance < 0.001, $"{scenario} {i} at {frame}s");
                    }
                }

                void CheckFrame()
                {
                    var occupied = bodies.ToList();
                    for (var i = 0; i < selections.Length; i++)
                    {
                        var (center, radius) = canvas.GetSelectionAnchor(selections[i]);
                        Assert.Equal<MonitorSelection?>(selections[i], canvas.GetSelectionAt(center));
                        Assert.True(new Rect(canvas.RenderSize).Contains(new Rect(center.X - radius, center.Y - radius, 2 * radius, 2 * radius)));
                        Assert.DoesNotContain(occupied, other => (center - other.Center).Length < radius + other.Radius);
                        occupied.Add((center, radius));
                        var dock = canvas.GetMaterialDock(items[i].Kind);
                        if (membership[i] == 0)
                        {
                            Assert.Null(dock);
                            continue;
                        }
                        Assert.Equal(Math.Min(3, lanes), dock?.Orbit.HostCount);
                        if (lanes > 1)
                            Assert.True(shared[0].StrokeContains(pen, center), $"{scenario}, active material {i}");
                        else
                            Assert.True(circles.Any(guide => guide.StrokeContains(pen, center)), $"{scenario}, single material {i}");
                    }
                }
            }
        }
        finally { source.RootVisual = null; }
    });
}
