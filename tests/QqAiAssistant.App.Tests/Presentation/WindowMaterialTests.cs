using System.Windows;
using System.Xml.Linq;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class WindowMaterialTests
{
    [Fact]
    public void MaximizedFramedWindowIsInsetByExactlyThePartThatHangsOverTheWorkArea()
    {
        // Measured on a 2160x1368 work area at 150 %: Windows places the maximized window at -11,-11 to 2171,1379.
        var inset = WindowMaterial.Overhang(-11, -11, 2171, 1379, 0, 0, 2160, 1368, 1.5, 1.5);

        Assert.Equal(11 / 1.5, inset.Left, 9);
        Assert.Equal(11 / 1.5, inset.Top, 9);
        Assert.Equal(11 / 1.5, inset.Right, 9);
        Assert.Equal(11 / 1.5, inset.Bottom, 9);
        // Back in device pixels the inset is whole pixels, so the content edge lands exactly on the screen edge.
        Assert.Equal(11, inset.Left * 1.5, 9);
    }

    [Fact]
    public void WindowInsideTheWorkAreaGetsNoInset()
    {
        Assert.Equal(default, WindowMaterial.Overhang(300, 225, 1650, 1125, 0, 0, 2160, 1368, 1.5, 1.5));
        // A window that exactly fills the work area (no native caption style) needs none either.
        Assert.Equal(default, WindowMaterial.Overhang(0, 0, 2160, 1368, 0, 0, 2160, 1368, 1.5, 1.5));
    }

    [Fact]
    public void OnlyThePartBeyondTheWorkAreaCountsWhenTheTaskbarIsOnTheLeftOrTop()
    {
        // Taskbar 72 px wide on the left: the work area starts at x = 72 and the window hangs over it by 8 px.
        var inset = WindowMaterial.Overhang(64, -8, 1928, 1088, 72, 0, 1920, 1080, 1, 1);

        Assert.Equal(new Thickness(8, 8, 8, 8), inset);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(double.NaN, 1)]
    public void UnusableScaleGivesNoInsetInsteadOfABrokenLayout(double scaleX, double scaleY)
    {
        Assert.Equal(default, WindowMaterial.Overhang(-11, -11, 2171, 1379, 0, 0, 2160, 1368, scaleX, scaleY));
    }

    [Fact]
    public void TheMainWindowKeepsTheNativeCaptionStyleSoSystemAnimationsPlay()
    {
        // WindowStyle="None" removes the native caption style, and with it Windows' maximize, restore and
        // minimize animations. WindowChrome alone already hides the native title bar.
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));

        Assert.NotEqual("None", (string?)layout.Root!.Attribute("WindowStyle"));
    }

    [Fact]
    public void SystemTransitionSwitchIgnoresAWindowThatDoesNotExistYet()
    {
        WindowMaterial.SetSystemTransitions(0, enabled: false);
        WindowMaterial.SetSystemTransitions(0, enabled: true);
        Assert.Equal(default, WindowMaterial.MaximizedOverhang(0, 1.5, 1.5));
    }
}
