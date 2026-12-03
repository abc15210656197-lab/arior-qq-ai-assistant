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

        StreamGeometry? SharedGuide() => Drawings(VisualTreeHelper.GetDrawing(canvas))
            .Where(item => item.Pen?.DashStyle.Dashes is { Count: > 0 })
            .Select(item => item.Geometry).OfType<StreamGeometry>().SingleOrDefault();

        static IEnumerable<GeometryDrawing> Drawings(Drawing? drawing)
        {
            if (drawing is GeometryDrawing shape) yield return shape;
            if (drawing is not DrawingGroup group) yield break;
            foreach (var child in group.Children)
                foreach (var item in Drawings(child)) yield return item;
        }
    });
}
