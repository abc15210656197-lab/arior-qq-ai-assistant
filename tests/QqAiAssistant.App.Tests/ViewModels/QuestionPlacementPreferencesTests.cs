using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Tests.Presentation;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.ViewModels;

[Collection(WpfLayoutCollection.Name)]
public sealed class QuestionPlacementPreferencesTests
{
    [Fact]
    public void ActualSettingsSelectorSavesBothOrdersAndRestoresThemOnReopen()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { CheckSelectorRoundTrip(); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void CheckSelectorRoundTrip()
    {
        var directory = Path.Combine(@"D:\QQ-AI-Assistant\Temp\dev", $"question-placement-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "client-preferences.json");
        try
        {
            var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
            XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var markup = layout.Descendants(ui + "TabItem").Single(tab => (string?)tab.Attribute("Header") == "模型与授权")
                .Descendants(ui + "ComboBox").Single(box => (string?)box.Attribute("AutomationProperties.Name") == "对话提问的提示词顺序");
            ComboBox Reopen()
            {
                var prefs = ClientPreferences.LoadFromDirectory(directory);
                var picker = (ComboBox)XamlReader.Parse(markup.ToString());
                picker.DataContext = new { QuestionPlacement = new QuestionPlacementSetting(prefs.QuestionAfterMaterials, prefs.SaveQuestionAfterMaterials) };
                picker.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                return picker;
            }

            Assert.Equal(0, Reopen().SelectedIndex);
            File.WriteAllText(file, string.Empty);
            Assert.Equal(0, Reopen().SelectedIndex);
            File.WriteAllText(file, """{"schema":"qq-ai-client-preferences/v1","autoReceive":false,"displayName":"旧设置"}""");
            var selector = Reopen();
            Assert.Equal(0, selector.SelectedIndex);
            Assert.Equal(2, selector.Items.Count);
            Assert.Contains("之前", Assert.IsType<string>(Assert.IsType<ComboBoxItem>(selector.SelectedItem).Content));
            selector.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
            Assert.Contains("之后", Assert.IsType<string>(Assert.IsType<ComboBoxItem>(selector.SelectedItem).Content));
            var restored = ClientPreferences.LoadFromDirectory(directory);
            Assert.True(restored.QuestionAfterMaterials);
            Assert.False(restored.AutoReceiveEnabled);
            Assert.Equal("旧设置", restored.DisplayName);
            restored.SaveShowTimetable(false);
            selector = Reopen();
            Assert.Equal(1, selector.SelectedIndex);
            selector.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
            Assert.Equal(0, Reopen().SelectedIndex);
            using var document = JsonDocument.Parse(File.ReadAllBytes(file));
            Assert.False(document.RootElement.GetProperty("questionAfterMaterials").GetBoolean());
            Assert.False(document.RootElement.GetProperty("showTimetable").GetBoolean());
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(directory);
        }
    }
}
