using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelMonitorShareTests
{
    [Fact]
    public void WholePercentagesUseOneDenominatorAndAccountForRounding()
    {
        Assert.Equal([34, 33, 33], ModelMaterialShares.FromBytes([1, 1, 1]));
        Assert.Equal([0, 0], ModelMaterialShares.FromBytes([0, 0]));
        Assert.Equal([50, 50], ModelMaterialShares.FromBytes([long.MaxValue, long.MaxValue]));
    }

    [Fact]
    public void OverviewUsesOneCompositionAcrossDifferentCalls()
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var canvas = new ModelMonitorCanvas();
                canvas.Measure(new Size(1500, 900));
                canvas.Arrange(new Rect(0, 0, 1500, 900));

                var text = new MonitorPlanetVisualState("Academic-1", ModelPlanetKind.Academic, "text", "学业整理 1",
                    true, true, false, 1, "整理中",
                    [Material(ModelMaterialKind.Rules, 22, 26), Material(ModelMaterialKind.Dedup, 34, 40),
                     Material(ModelMaterialKind.GroupBackground, 6, 7), Material(ModelMaterialKind.QqMessages, 22, 26),
                     Material(ModelMaterialKind.Profile, 1, 1)]);
                var visual = new MonitorPlanetVisualState("Academic-2", ModelPlanetKind.Academic, "visual", "学业整理 2",
                    true, true, false, 1, "看图中", [Material(ModelMaterialKind.Images, 15, 100)]);
                canvas.UpdateState(new("test", 2, false, "test", "调用中", [text, visual]));
                canvas.SettleLayoutForTest();

                var field = typeof(ModelMonitorCanvas).GetField("_materials", BindingFlags.Instance | BindingFlags.NonPublic);
                var nodes = Assert.IsAssignableFrom<Array>(field?.GetValue(canvas));
                var shares = nodes.Cast<object>().ToDictionary(node =>
                    (ModelMaterialKind)node.GetType().GetProperty("Kind")!.GetValue(node)!,
                    node => (int)node.GetType().GetProperty("SharePercent")!.GetValue(node)!);
                Assert.Equal(100, shares.Values.Sum());
                Assert.Equal(15, shares[ModelMaterialKind.Images]);
                Assert.Equal(34, shares[ModelMaterialKind.Dedup]);
                Assert.Equal(1, shares[ModelMaterialKind.Profile]);

                var layoutChanges = 0;
                canvas.OrbitLayoutChanged += () => layoutChanges++;
                canvas.UpdateState(new("test", 2, false, "test", "调用中",
                    [text with { CallId = "review", SubLabel = "核对中" }, visual]));
                Assert.Equal(0, layoutChanges);
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();

        static ModelActivityMaterial Material(ModelMaterialKind kind, long bytes, int share) =>
            new(kind, kind.ToString(), kind.ToString(), bytes, 1, share, "");
    }
}
