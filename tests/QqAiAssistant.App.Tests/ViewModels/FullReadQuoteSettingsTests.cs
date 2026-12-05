using System.Xml.Linq;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class FullReadQuoteSettingsTests
{
    [Fact]
    public void DuplicateCitationSettingIsAbsentFromTheModelSettings()
    {
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var modelSettings = layout.Descendants(ui + "TabItem").Single(tab => (string?)tab.Attribute("Header") == "模型与授权");

        Assert.DoesNotContain(modelSettings.Descendants(ui + "ComboBox"),
            box => (string?)box.Attribute("AutomationProperties.Name") == "全量总结遇到重复引文时");
    }
}
