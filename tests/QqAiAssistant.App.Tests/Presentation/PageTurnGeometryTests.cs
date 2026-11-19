using System.Windows;
using System.Windows.Media.Media3D;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class PageTurnGeometryTests
{
    [Fact]
    public void TurnStartsFlatAndLiftsTheLowerLeftCornerTowardTheUpperRight()
    {
        var size = new Size(1000, 600);
        var flat = PageTurnDismissalView.Deform(size, 0);
        Assert.Equal(new Point3D(0, 600, 0), flat[0]);
        Assert.Equal(new Point3D(0, 0, 0), flat[1290]);
        var turning = PageTurnDismissalView.Deform(size, 0.4);
        Assert.True(turning[1290].X > 0 && turning[1290].Y > 0 && turning[1290].Z > 0);
        Assert.Equal(flat[42], turning[42]);
    }

    [Fact]
    public void MidTurnExposesBothFacesAndTheCompletedPageLeavesTheViewport()
    {
        var size = new Size(1000, 600);
        var turning = PageTurnDismissalView.Deform(size, 0.45);
        var front = false;
        var back = false;
        for (var row = 0; row < 30; row++)
        for (var column = 0; column < 42; column++)
        {
            var top = row * 43 + column;
            var normal = Vector3D.CrossProduct(turning[top + 43] - turning[top], turning[top + 1] - turning[top]);
            front |= normal.Z > 0;
            back |= normal.Z < 0;
        }
        Assert.True(front && back);
        var diagonal = Math.Sqrt(size.Width * size.Width + size.Height * size.Height);
        Assert.All(PageTurnDismissalView.Deform(size, 1), point =>
            Assert.True((point.X * size.Width + point.Y * size.Height) / diagonal > diagonal));
    }
}
