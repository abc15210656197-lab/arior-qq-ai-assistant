using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed partial class GroupMemoryManagementRenderTests
{
    [Fact]
    public void AcademicDrawer_resolves_local_card_and_week_styles_without_replacing_application_defaults() => host.Run(() =>
    {
        var applicationInput = Application.Current.FindResource(typeof(TextBox));
        var drawer = new AcademicDrawer(new SyntheticSource());
        try
        {
            var input = Assert.IsType<Style>(drawer.FindResource(typeof(TextBox)));
            Assert.Same(applicationInput, input.BasedOn);
            Assert.Same(applicationInput, Application.Current.FindResource(typeof(TextBox)));

            var cardAction = Assert.IsType<Style>(drawer.FindResource("AcademicCardHeaderAction"));
            Assert.Same(Application.Current.FindResource("QuietButton"), cardAction.BasedOn);
            var weekAction = Assert.IsType<Style>(drawer.FindResource("WeekCardButton"));
            Assert.Same(drawer.FindResource("AcademicAction"), weekAction.BasedOn);
            var untimed = Assert.IsType<DataTemplate>(drawer.FindResource("WeekUntimedCardTemplate"));
            Assert.Same(weekAction, Assert.IsType<Button>(untimed.LoadContent()).Style);
            var columns = Assert.IsType<ItemsPanelTemplate>(drawer.FindResource("WeekDayColumns"));
            Assert.Equal(7, Assert.IsType<UniformGrid>(columns.LoadContent()).Columns);
        }
        finally { drawer.Detach(); }
    });
}
